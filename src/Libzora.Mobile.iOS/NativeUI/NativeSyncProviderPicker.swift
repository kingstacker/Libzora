import SwiftUI
import UIKit

/// Remembers the user's chosen sync provider (per account scope, never across
/// regions) and non-secret form drafts across leaving and re-entering the sync
/// screen. Credentials and encryption keys are never stored here.
@MainActor
enum NativeSyncDraftStore {
    struct Draft {
        let providerId: String
        let automaticSyncEnabled: Bool
        let downloadBookFilesOnSync: Bool
        let prefix: String
        let pathStyle: Bool
        let skipTlsVerify: Bool
        let endpoint: String
        let bucket: String
        let region: String
        let webDavEndpoint: String
        let webDavUsername: String
    }

    private static let keyPrefix = "libzora.sync.preferredProvider."
    private static var drafts: [String: Draft] = [:]

    private static func defaultsKey(for scope: NativeAccountScope) -> String {
        "\(keyPrefix)\(scope.region).\(scope.accountId)"
    }

    static func preferredProviderID(for scope: NativeAccountScope) -> String? {
        let key = defaultsKey(for: scope)
        if let draft = drafts[key], !draft.providerId.isEmpty {
            return draft.providerId
        }
        let stored = UserDefaults.standard.string(forKey: key)
        return stored?.isEmpty == false ? stored : nil
    }

    static func draft(for scope: NativeAccountScope) -> Draft? {
        drafts[defaultsKey(for: scope)]
    }

    static func saveSelection(from form: SyncForm, for scope: NativeAccountScope) {
        let providerId = form.selectedProviderID
        guard !providerId.isEmpty else { return }
        let key = defaultsKey(for: scope)
        UserDefaults.standard.set(providerId, forKey: key)
        drafts[key] = Draft(
            providerId: providerId,
            automaticSyncEnabled: form.automaticSyncEnabled,
            downloadBookFilesOnSync: form.downloadBookFilesOnSync,
            prefix: form.prefix,
            pathStyle: form.pathStyle,
            skipTlsVerify: form.skipTlsVerify,
            endpoint: form.endpoint,
            bucket: form.bucket,
            region: form.region,
            webDavEndpoint: form.webDavEndpoint,
            webDavUsername: form.webDavUsername
        )
    }

    static func saveCommittedProvider(_ providerId: String, for scope: NativeAccountScope) {
        guard !providerId.isEmpty else { return }
        let key = defaultsKey(for: scope)
        UserDefaults.standard.set(providerId, forKey: key)
        drafts.removeValue(forKey: key)
    }

    static func apply(_ draft: Draft, to form: inout SyncForm) {
        guard draft.providerId == form.selectedProviderID else { return }
        form.automaticSyncEnabled = draft.automaticSyncEnabled
        form.downloadBookFilesOnSync = draft.downloadBookFilesOnSync
        if !draft.prefix.isEmpty { form.prefix = draft.prefix }
        form.pathStyle = draft.pathStyle
        form.skipTlsVerify = draft.skipTlsVerify
        if !draft.endpoint.isEmpty { form.endpoint = draft.endpoint }
        if !draft.bucket.isEmpty { form.bucket = draft.bucket }
        if !draft.region.isEmpty { form.region = draft.region }
        if !draft.webDavEndpoint.isEmpty { form.webDavEndpoint = draft.webDavEndpoint }
        if !draft.webDavUsername.isEmpty { form.webDavUsername = draft.webDavUsername }
    }
}

/// Session-scoped presentation cache for the Sync Settings page so revisiting
/// does not re-probe the server or flash a loading spinner. Actual transfers
/// and saves still re-verify live rights on the bridge and server.
struct NativeSyncSettingsCache {
    let scope: NativeAccountScope
    let syncAccessRevision: Int
    let accountDevicesRevision: Int
    let snapshot: SyncFormSnapshot
    let official: NativeOfficialCloudStorageObservation?
    let officialAccess: NativeSyncAccess?
    let officialFailed: Bool

    func matches(scope: NativeAccountScope?, syncAccessRevision: Int, accountDevicesRevision: Int, at now: Date = .now) -> Bool {
        guard let scope, self.scope == scope,
              self.syncAccessRevision == syncAccessRevision,
              self.accountDevicesRevision == accountDevicesRevision else { return false }
        if let access = snapshot.access, !access.active(at: now) { return false }
        if let officialAccess, !officialAccess.active(at: now) { return false }
        return true
    }

    @MainActor
    static func initialForm(from value: SyncFormSnapshot, scope: NativeAccountScope?,
                            personalProviders: [NativeSyncProviderOption],
                            requiresDataRestart: Bool, accountRegion: Int?,
                            internationalAvailable: Bool) -> SyncForm {
        var initial = value.settings
        if let scope {
            let preferred = NativeSyncDraftStore.preferredProviderID(for: scope)
            let cachedDraft = NativeSyncDraftStore.draft(for: scope)
            let officialEligible = value.officialCandidate == true
                && !requiresDataRestart
                && accountRegion == NativeOfficialCloudStorage.internationalRegion
                && internationalAvailable
            // Default to Official Cloud only before the user has ever configured
            // or explicitly selected a sync provider; never auto-enable it.
            let defaultToOfficial = preferred == nil
                && !value.enabled
                && !value.settings.providerChosenByUser
                && !value.settings.hasSavedPersonalConfiguration
                && officialEligible
            let canPreferOfficial = (preferred == NativeSyncProviderKind.officialCloud.bridgeID || defaultToOfficial)
                && officialEligible
            if canPreferOfficial {
                initial.provider = NativeSyncProviderKind.officialCloud.rawValue
                initial.providerId = NativeSyncProviderKind.officialCloud.bridgeID
                initial.enabled = value.enabled && value.settings.selectedProviderID == NativeSyncProviderKind.officialCloud.bridgeID
            } else if let preferred, preferred != initial.selectedProviderID,
                      let choice = personalProviders.first(where: { $0.id == preferred }) {
                initial.provider = choice.provider
                initial.providerId = choice.id
                initial.enabled = value.enabled && value.settings.selectedProviderID == choice.id
            }
            if let cachedDraft, !initial.enabled {
                NativeSyncDraftStore.apply(cachedDraft, to: &initial)
            }
        }
        return initial
    }

    static func sessionOfficialDeadline(for snapshot: NativeOfficialCloudStorage, at now: Date) -> Int64? {
        guard snapshot.syncOffered == true, snapshot.state == .available,
              let syncUntil = snapshot.syncUntil, syncUntil > 0,
              let sessionExpiresAtMs = snapshot.sessionExpiresAtMs,
              let plan = snapshot.plan, ["trial", "cloud", "cloud_plus"].contains(plan) else { return nil }
        var end = min(syncUntil, sessionExpiresAtMs)
        if snapshot.neverExpires != true {
            guard let expiresAtMs = snapshot.expiresAtMs else { return nil }
            end = min(end, expiresAtMs)
        }
        return Double(end) > now.timeIntervalSince1970 * 1000 ? end : nil
    }
}

struct NativeSyncProviderOptionPage: View {
    let providers: [NativeSyncProviderOption]
    @Binding var selectedID: String

    var body: some View {
        NativeForm {
            Section {
                ForEach(providers) { provider in
                    let isSelected = provider.id == selectedID
                    Button {
                        guard !isSelected else { return }
                        UISelectionFeedbackGenerator().selectionChanged()
                        selectedID = provider.id
                    } label: {
                        HStack(spacing: 12) {
                            Text(verbatim: provider.displayName)
                                .font(NativeTheme.font())
                                .foregroundStyle(NativeTheme.ink)
                            Spacer(minLength: 12)
                            if isSelected {
                                Image(systemName: "checkmark")
                                    .font(.system(size: 14, weight: .semibold))
                                    .foregroundStyle(Color(uiColor: .systemBlue))
                            }
                        }
                        .frame(minHeight: 26)
                        .contentShape(Rectangle())
                    }
                    .accessibilityLabel(provider.displayName)
                    .accessibilityAddTraits(isSelected ? .isSelected : [])
                    .accessibilityIdentifier("sync.provider.option.\(provider.id)")
                }
            }
        }
        .nativePageBar(title: L("同步方式"))
    }
}
