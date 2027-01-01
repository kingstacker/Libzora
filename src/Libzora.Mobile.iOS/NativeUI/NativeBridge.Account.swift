import AuthenticationServices
import Combine
import Foundation
import Security
import UIKit
import WidgetKit

/// Apple identifiers stay in this app's device-only Keychain, never in preferences,
/// account-server requests, library data, sync objects or backups. Each endpoint/region/account is separate.
@MainActor
enum NativeAppleCredentialStore {
    private static var service: String {
        (Bundle.main.bundleIdentifier ?? "libzora") + ".apple-credential"
    }

    private static func query(_ scope: NativeAccountScope) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: service,
         kSecAttrAccount as String: "\(scope.region):\(scope.serverUrl):\(scope.accountId.lowercased())"]
    }

    static func remember(_ identifier: String, for scope: NativeAccountScope) -> OSStatus {
        guard !identifier.isEmpty else { return errSecParam }
        let data = Data(identifier.utf8)
        let attributes: [String: Any] = [
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleWhenUnlockedThisDeviceOnly,
            kSecAttrSynchronizable as String: false
        ]
        let result = SecItemUpdate(query(scope) as CFDictionary, attributes as CFDictionary)
        guard result == errSecItemNotFound else { return result }
        return SecItemAdd(query(scope).merging(attributes) { _, value in value } as CFDictionary, nil)
    }

    static func identifier(for scope: NativeAccountScope) -> String? {
        var request = query(scope)
        request[kSecReturnData as String] = true
        request[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        guard SecItemCopyMatching(request as CFDictionary, &result) == errSecSuccess,
              let data = result as? Data,
              let value = String(data: data, encoding: .utf8), !value.isEmpty else { return nil }
        return value
    }

    static func forget(_ scope: NativeAccountScope) {
        SecItemDelete(query(scope) as CFDictionary)
    }

    static func state(for identifier: String) async -> NativeAppleCredentialState {
        await withCheckedContinuation { continuation in
            ASAuthorizationAppleIDProvider().getCredentialState(forUserID: identifier) { state, error in
                guard error == nil else {
                    continuation.resume(returning: .unavailable)
                    return
                }
                switch state {
                case .authorized: continuation.resume(returning: .authorized)
                case .revoked: continuation.resume(returning: .revoked)
                case .notFound: continuation.resume(returning: .notFound)
                case .transferred: continuation.resume(returning: .transferred)
                @unknown default: continuation.resume(returning: .unavailable)
                }
            }
        }
    }
}

extension NativeStore {
    func acceptSnapshot(_ value: AccountStatus, revision: Int) {
        guard !Task.isCancelled, revision == accountRevision,
              (value.sessionGeneration ?? 0) >= (account?.sessionGeneration ?? 0) else { return }
        // A foreground credential recheck is still a revision barrier, but
        // publishing an identical snapshot invalidates the entire visible shell.
        if account == value { accountRevision += 1 }
        else { account = value }
    }

    func reloadAccount(validate: Bool = false) async throws {
        let revision = accountRevision
        let value: AccountStatus = try await request("settings.account.get", ["validateSession": validate])
        acceptSnapshot(value, revision: revision)
    }

    func observeAppleCredentials() -> AnyCancellable {
        Publishers.Merge(
            NotificationCenter.default.publisher(for: ASAuthorizationAppleIDProvider.credentialRevokedNotification)
                .map { _ in true },
            NotificationCenter.default.publisher(for: UIApplication.protectedDataDidBecomeAvailableNotification)
                .map { _ in false }
        )
        .receive(on: DispatchQueue.main)
        .sink { [weak self] revoked in self?.refreshAccountForCredentialCheck(revocationNotification: revoked) }
    }

    func observeMembershipResumption() -> AnyCancellable {
        Publishers.Merge(
            NotificationCenter.default.publisher(for: UIApplication.didEnterBackgroundNotification)
                .map { _ in NativeMembershipForeground.UIKitEvent.didEnterBackground },
            NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)
                .map { _ in NativeMembershipForeground.UIKitEvent.didBecomeActive }
        )
        .receive(on: DispatchQueue.main)
        .sink { [weak self] event in
            guard let self, self.membershipForeground.observe(event) else { return }
            self.refreshAccountForCredentialCheck()
            self.syncPurchase.resumeDelivery()
            self.cloudPurchase.resumeDelivery()
        }
    }

    func refreshAccountForCredentialCheck(revocationNotification: Bool = false) {
        pendingAppleRevocation = pendingAppleRevocation || revocationNotification
        accountRefreshTask?.cancel()
        let revision = accountRevision
        accountRefreshTask = Task { @MainActor [weak self] in
            guard let self else { return }
            do {
                // Load protected local state even on the shelf/reader. This never validates over HTTP.
                let status: AccountStatus = try await self.request("settings.account.get")
                guard !Task.isCancelled else { return }
                self.acceptSnapshot(status, revision: revision)
                if let pending = self.pendingAppleWrite, pending.scope == self.account?.scope {
                    self.rememberAppleCredentialIdentifier(pending.id, for: status)
                }
                self.validateAppleCredential()
            } catch {
                // An unavailable local store is not evidence that Apple revoked a credential.
            }
        }
    }

    func projectCompanionNames() {
        guard #available(iOS 17.0, *) else { return }
        // Unknown identity is not a guest session. Clear any prior account
        // projection on cold start and failed/invalidated account loads.
        let projection: [String: String]?
        if let account {
            if account.isLoggedIn || account.requiresDataRestart {
                projection = accountAvatarScope == nil ? [:] : account.user?.companionNames ?? [:]
            } else if account.region == NativeAccountRegionPolicy.internationalRegion {
                projection = nil
            } else {
                let local = ReadingCompanion.loadCustomNames(from: NativeCompanionSettings.guestRoot(account.region))
                projection = Dictionary(uniqueKeysWithValues: local.map { ($0.key.rawValue, $0.value) })
            }
        } else {
            projection = [:]
        }
        do {
            try ReadingCompanion.projectAccountNames(projection, in: NativeCompanionSettings.root) {
                WidgetCenter.shared.reloadTimelines(ofKind: ReadingCompanion.widgetKind)
            }
        } catch { /* App UI uses the verified account map directly. */ }
    }

    func accountDidChange(from previous: AccountStatus?) {
        syncAccountAvatar(from: previous)
        if previous?.scope != account?.scope || previous?.region != account?.region
            || previous?.user?.companionNames != account?.user?.companionNames
            || previous?.requiresDataRestart != account?.requiresDataRestart || account == nil {
            projectCompanionNames()
        }
        if previous?.scope != account?.scope { membershipReads.clearSession() }
        if pendingAppleWrite?.scope != account?.scope { pendingAppleWrite = nil }
        if previous?.scope != nil, previous?.scope != account?.scope {
            pendingAppleRevocation = false // Never carry an old notification into a newly authorized session.
        }
        if previous?.scope == account?.scope,
           previous?.user?.appleLinked == account?.user?.appleLinked,
           previous?.user?.passwordConfigured == account?.user?.passwordConfigured { return }
        if let scope = previous?.scope, scope.accountId == account?.scope?.accountId, scope.region == account?.region, scope.serverUrl == account?.serverUrl,
           previous?.user?.appleLinked == true, account?.user?.appleLinked != true {
            NativeAppleCredentialStore.forget(scope)
        }
        validateAppleCredential()
    }

    func rememberAppleCredentialIdentifier(_ identifier: String, for status: AccountStatus) {
        if let scope = status.scope, status.user?.appleLinked == true {
            guard scope == account?.scope else { return }
            let result = NativeAppleCredentialStore.remember(identifier, for: scope)
            let firstFailure = pendingAppleWrite == nil
            pendingAppleWrite = nil
            if result != errSecSuccess {
                if result == errSecInteractionNotAllowed || result == errSecNotAvailable { pendingAppleWrite = (scope, identifier) }
                if firstFailure { showToast(L("无法保存 Apple 授权状态，请解锁设备后重试。")) }
                return
            }
            if account?.scope == scope { validateAppleCredential() }
        }
    }

    func validateAppleCredential() {
        appleCredentialCheckTask?.cancel()
        // A local snapshot may arrive while the welcome screen is still visible.
        // Only a confirmed acceptance can authorize a check with Apple.
        guard canRefreshAutomatically, let current = account else { return }
        guard let scope = current.scope, current.user?.appleLinked == true,
              current.user?.passwordConfigured == false else { pendingAppleRevocation = false; return }
        let identifier = NativeAppleCredentialStore.identifier(for: scope)
        // An inaccessible Keychain is not evidence of revocation.
        guard let identifier else { return }
        appleCredentialCheckTask = Task { @MainActor [weak self] in
            let state = await NativeAppleCredentialStore.state(for: identifier)
            guard let self, !Task.isCancelled, self.account?.scope == scope,
                  NativeAppleCredentialStore.identifier(for: scope) == identifier else { return }
            if state == .unavailable { return } // Keep a pending revocation until a definitive check completes.
            self.pendingAppleRevocation = false
            guard NativeAccountSecurityPolicy.shouldInvalidateAppleCredential(
                hasPassword: self.account?.user?.passwordConfigured ?? true,
                appleLinked: self.account?.user?.appleLinked == true, state: state) else { return }
            do {
                // This command clears protected local state without contacting the account server.
                let _: AccountStatus = try await self.request("settings.account.apple.revoked",
                    scope.bridgeArguments.merging(["accountId": scope.accountId, "region": scope.region]) { _, value in value })

            } catch {
                if self.account?.scope == scope { self.pendingAppleRevocation = true }
                if !Task.isCancelled { self.showToast(error.localizedDescription) }
            }
        }
    }
}
