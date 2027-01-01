import SwiftUI
import UIKit

/// One display cache per login, shared by Profile and Account. Neither this
/// cache nor its display grace is a purchase, sync, or device credential.
@MainActor final class NativeAccountMembershipReads: ObservableObject {
    private enum Source { case official, summary, beta }
    private struct Request {
        let id: UUID
        let key: NativeMembershipReadKey
        let task: Task<Void, Never>
    }

    @Published private var official = NativeScopedMembershipRead<NativeOfficialCloudStorage>()
    @Published private var summary = NativeScopedMembershipRead<AccountMembership>()
    @Published private var beta = NativeScopedMembershipRead<NativeBetaMembershipAccess>(freshness: 120)
    @Published private var manual: (scope: NativeAccountScope, revision: UInt64)?
    private var inFlight: [Source: Request] = [:]

    func request(scope: NativeAccountScope?, foreground: Bool, automatic: Bool) -> NativeMembershipReadKey {
        // Device list mutations have their own revision and never invalidate this presentation cache.
        let identity = scope.map { NativeMembershipReadKey.Identity(scope: $0, deviceRevision: 0) }
        return .init(identity: identity, foreground: foreground, automatic: automatic,
                     manualRevision: scope != nil && manual?.scope == scope ? manual?.revision : nil)
    }

    func clearSession() {
        for request in inFlight.values { request.task.cancel() }
        inFlight.removeAll()
        official.clearSession()
        summary.clearSession()
        beta.clearSession()
        manual = nil
    }

    func refresh(_ scope: NativeAccountScope, discardCurrent: Bool = false) {
        if discardCurrent {
            inFlight.removeValue(forKey: .official)?.task.cancel()
            inFlight.removeValue(forKey: .summary)?.task.cancel()
            official = NativeScopedMembershipRead()
            summary = NativeScopedMembershipRead()
        }
        manual = (scope, (manual?.revision ?? 0) &+ 1)
    }

    func officialObservation(for key: NativeMembershipReadKey) -> NativeOfficialCloudStorageObservation? {
        official.snapshot(for: key, at: .now, displayGrace: true).map { .init(value: $0.value, receivedAt: $0.receivedAt) }
    }
    func officialLoading(for key: NativeMembershipReadKey) -> Bool { official.loading(for: key) }
    func officialFailed(for key: NativeMembershipReadKey) -> Bool { official.failed(for: key) }
    func summaryObservation(for key: NativeMembershipReadKey, at now: Date = .now) -> AccountMembership? {
        summary.snapshot(for: key, at: now, displayGrace: true)?.value
    }
    func nextRead(for key: NativeMembershipReadKey) -> Date? {
        [official.nextRefresh(for: key, actualEnd: officialObservation(for: key)?.value.actualAccountEnd),
         summary.nextRefresh(for: key, actualEnd: summaryObservation(for: key)?.featureExpiresAtDate)]
            .compactMap { $0 }.min()
    }

    // Role proof is short-lived and checkout-only. Its TTL is not renewed by
    // opening the account/profile page, nor by the display cache's timer.
    func betaDeadline(for key: NativeMembershipReadKey) -> Date? {
        guard let snapshot = beta.snapshot(for: key, at: .now) else { return nil }
        return snapshot.value.internalProofDeadline(checkedAt: snapshot.receivedAt)
    }
    func allowsPaidCatalog(for key: NativeMembershipReadKey, at now: Date = .now) -> Bool {
        guard let snapshot = beta.snapshot(for: key, at: now),
              let end = snapshot.value.internalProofDeadline(checkedAt: snapshot.receivedAt) else { return false }
        return now < end
    }
    func betaLoading(for key: NativeMembershipReadKey) -> Bool { beta.loading(for: key) }
    func betaFailed(for key: NativeMembershipReadKey) -> Bool { beta.failed(for: key) }
    func betaObserved(for key: NativeMembershipReadKey, at now: Date = .now) -> Bool {
        beta.snapshot(for: key, at: now) != nil
    }

    func readAccount(_ key: NativeMembershipReadKey, store: NativeStore) async {
        guard key.foreground, let scope = key.identity?.scope else { return }
        async let member: Void = read(.summary, key: key, store: store, command: "settings.membership.summary",
            state: \NativeAccountMembershipReads.summary, preserveLatest: true,
            actualEnd: summaryObservation(for: key)?.featureExpiresAtDate) {
                $0.accountId == scope.accountId && $0.region == scope.region
            }
        if scope.region == NativeOfficialCloudStorage.internationalRegion {
            await read(.official, key: key, store: store, command: "settings.membership.officialCloudStatus",
                state: \NativeAccountMembershipReads.official, preserveLatest: true,
                actualEnd: officialObservation(for: key)?.value.actualAccountEnd) { $0.state != .unavailable }
        }
        await member
    }

    func readWhenDue(_ key: NativeMembershipReadKey, at deadline: Date, store: NativeStore) async {
        guard key.foreground, key.automatic else { return }
        let seconds = max(0, deadline.timeIntervalSinceNow) + 0.02
        do { try await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000)) }
        catch { return }
        guard !Task.isCancelled, store.canRefreshAutomatically,
              UIApplication.shared.applicationState != .background,
              key.identity?.scope == store.account?.scope else { return }
        await readAccount(key, store: store)
    }

    func readBetaForCheckout(_ key: NativeMembershipReadKey, store: NativeStore, earlierEnd: Date? = nil) async {
        await read(.beta, key: key, store: store, command: "settings.membership.betaAccess",
                   state: \NativeAccountMembershipReads.beta, actualEnd: earlierEnd) { _ in true }
    }

    /// Only an on-screen checkout starts this cancellable task. Refresh the
    /// role proof at its normal deadline, not account devices or the Apple receipt.
    /// Failure stops the timer; explicit revisit or refresh can try again.
    func readBetaWhileCheckoutVisible(_ key: NativeMembershipReadKey, store: NativeStore) async {
        while !Task.isCancelled, key.foreground, key.identity?.scope == store.account?.scope,
              UIApplication.shared.applicationState != .background {
            let prior = betaDeadline(for: key)
            await readBetaForCheckout(key, store: store, earlierEnd: prior)
            guard !Task.isCancelled, key.automatic, let next = betaDeadline(for: key),
                  next > .now, !beta.failed(for: key) else { return }
            let delay = max(0.02, next.timeIntervalSinceNow + 0.02)
            do { try await Task.sleep(nanoseconds: UInt64(delay * 1_000_000_000)) }
            catch { return }
        }
    }

    private func read<Value: Decodable>(_ source: Source, key: NativeMembershipReadKey, store: NativeStore,
                                        command: String,
                                        state: ReferenceWritableKeyPath<NativeAccountMembershipReads, NativeScopedMembershipRead<Value>>,
                                        preserveLatest: Bool = false, actualEnd: Date? = nil, accepts: @escaping (Value) -> Bool) async {
        guard !Task.isCancelled, key.foreground, UIApplication.shared.applicationState != .background,
              let scope = key.identity?.scope, scope == store.account?.scope else { return }
        if let current = inFlight[source], current.key == key {
            await current.task.value
            return
        }
        inFlight.removeValue(forKey: source)?.task.cancel()
        guard let ticket = self[keyPath: state].begin(key, at: .now, actualEnd: actualEnd) else { return }
        let id = UUID()
        let task = Task { [weak self, weak store] in
            guard let self, let store else { return }
            var value: Value?
            do {
                let reply: Value = try await store.request(command, scope.bridgeArguments, timeoutNanoseconds: 10_000_000_000)
                if accepts(reply) { value = reply }
            } catch is CancellationError {
                self[keyPath: state].cancel(ticket)
                return
            } catch {}
            guard !Task.isCancelled, UIApplication.shared.applicationState != .background,
                  store.account?.scope == scope, store.account?.requiresDataRestart == false else {
                self[keyPath: state].cancel(ticket)
                return
            }
            _ = self[keyPath: state].finish(ticket, current: key, value: value, at: .now,
                                           preserveFreshOnFailure: preserveLatest)
        }
        inFlight[source] = Request(id: id, key: key, task: task)
        await task.value
        if inFlight[source]?.id == id { inFlight[source] = nil }
    }
}
