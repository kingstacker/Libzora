import Foundation

/// Control Center, Notification Center and system sheets can briefly resign
/// active without leaving the foreground. Only a real background transition
/// suspends reads or queues a resume; SwiftUI scene phase is not authoritative
/// in the UIHostingController shell.
struct NativeMembershipForeground: Equatable {
    enum UIKitEvent {
        case snapshot(background: Bool)
        case didBecomeActive
        case willResignActive
        case didEnterBackground
    }
    private(set) var isForeground: Bool

    init(uiKitIsBackground: Bool) { isForeground = !uiKitIsBackground }

    /// True exactly once on resuming from a previously observed background.
    @discardableResult
    mutating func observe(_ event: UIKitEvent) -> Bool {
        switch event {
        case .snapshot(let background):
            isForeground = !background
        case .willResignActive:
            break
        case .didEnterBackground:
            isForeground = false
        case .didBecomeActive:
            guard !isForeground else { return false }
            isForeground = true
            return true
        }
        return false
    }
}

/// Identity changes always invalidate data. Route/lifecycle changes schedule work
/// but cannot themselves assign the previous request to a new account.
struct NativeMembershipReadKey: Equatable {
    struct Identity: Equatable {
        let scope: NativeAccountScope
        let deviceRevision: Int
    }

    let identity: Identity?
    let foreground: Bool
    let automatic: Bool
    let manualRevision: UInt64?
}

enum NativeAccountPresentationCache {
    static let freshness: TimeInterval = 300
    // Grace only for labels drawn while the next request is in flight.
    static let displayAge = freshness + 20
}

struct NativeScopedMembershipRead<Value> {
    struct Ticket {
        fileprivate let id: UUID
        let key: NativeMembershipReadKey
    }

    struct Observation {
        let value: Value
        let receivedAt: Date
        fileprivate let identity: NativeMembershipReadKey.Identity
    }

    private var active: Ticket?
    private var observed: Observation?
    private var failed: NativeMembershipReadKey.Identity?
    private var finishedManual: (scope: NativeAccountScope, revision: UInt64)?
    let freshness: TimeInterval

    init(freshness: TimeInterval = NativeAccountPresentationCache.freshness) { self.freshness = freshness }

    // A signed-out or replaced account must not retain any display grace or
    // accept completion of work issued under its old receipt/session scope.
    mutating func clearSession() {
        active = nil
        observed = nil
        failed = nil
        finishedManual = nil
    }

    func snapshot(for key: NativeMembershipReadKey, at now: Date, displayGrace: Bool = false) -> Observation? {
        let age = displayGrace ? NativeAccountPresentationCache.displayAge : freshness
        guard key.foreground, let observed, observed.identity == key.identity,
              now >= observed.receivedAt, now < observed.receivedAt.addingTimeInterval(age)
        else { return nil }
        return observed
    }

    func nextRefresh(for key: NativeMembershipReadKey, actualEnd: Date? = nil) -> Date? {
        guard key.foreground, key.automatic, key.identity == observed?.identity, !failed(for: key)
        else { return nil }
        guard let observed else { return nil }
        let normal = observed.receivedAt.addingTimeInterval(freshness)
        if let actualEnd, actualEnd > observed.receivedAt { return min(normal, actualEnd) }
        return normal
    }

    func loading(for key: NativeMembershipReadKey) -> Bool { key.foreground && active?.key == key }
    func failed(for key: NativeMembershipReadKey) -> Bool { key.foreground && failed != nil && failed == key.identity }

    mutating func begin(_ key: NativeMembershipReadKey, at now: Date, actualEnd: Date? = nil) -> Ticket? {
        // A replacement task may begin before cancellation has unwound on the previous task.
        if active?.key == key { return nil }
        active = nil
        guard key.foreground, let identity = key.identity else { return nil }
        if observed?.identity != identity { observed = nil }
        if failed != identity { failed = nil }
        let manual = key.manualRevision.map { revision in
            finishedManual?.scope != identity.scope || revision > (finishedManual?.revision ?? 0)
        } ?? false
        guard key.automatic || manual else { return nil }
        let crossedDeadline = actualEnd.map { end in
            end <= now && (observed.map { $0.identity == identity && $0.receivedAt < end } ?? false)
        } ?? false
        guard manual || crossedDeadline || snapshot(for: key, at: now) == nil else { return nil }
        let ticket = Ticket(id: UUID(), key: key)
        active = ticket
        failed = nil
        return ticket
    }

    mutating func cancel(_ ticket: Ticket) {
        if active?.id == ticket.id { active = nil }
        // Do not consume an interrupted manual request.
    }

    @discardableResult
    mutating func finish(_ ticket: Ticket, current key: NativeMembershipReadKey, value: Value?, at now: Date,
                         preserveFreshOnFailure: Bool = false) -> Bool {
        guard let identity = key.identity, key.foreground, key == ticket.key, active?.id == ticket.id else {
            cancel(ticket)
            return false
        }
        active = nil
        if let revision = ticket.key.manualRevision { finishedManual = (identity.scope, revision) }
        if let value {
            observed = Observation(value: value, receivedAt: now, identity: identity)
        } else if !preserveFreshOnFailure || snapshot(for: key, at: now, displayGrace: true) == nil {
            observed = nil
        }
        failed = value == nil ? identity : nil
        return true
    }
}

struct NativeBetaMembershipAccess: Decodable, Equatable {
    let internalAccount: Bool
    let sessionExpiresAtMs: Int64?

    func internalProofDeadline(checkedAt: Date) -> Date? {
        guard internalAccount, let sessionExpiresAtMs, sessionExpiresAtMs > 0 else { return nil }
        let end = Date(timeIntervalSince1970: Double(sessionExpiresAtMs) / 1000)
        return end > checkedAt ? min(end, checkedAt.addingTimeInterval(120)) : nil
    }
}


/// Tracks a display observation only; neither purchase nor auth may depend on it.
struct NativeMembershipCatalogFreshness<Scope: Equatable> {
    private var observation: (scope: Scope, time: Date)?
    private static var ttl: TimeInterval { 120 }

    func shouldLoad(_ scope: Scope, at now: Date, force: Bool = false) -> Bool {
        guard !force, let observation, observation.scope == scope,
              now >= observation.time, now.timeIntervalSince(observation.time) < Self.ttl else { return true }
        return false
    }

    mutating func record(_ scope: Scope, at now: Date) { observation = (scope, now) }
    mutating func reset() { observation = nil }
}
