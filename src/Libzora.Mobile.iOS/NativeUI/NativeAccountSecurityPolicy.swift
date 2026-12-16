import Foundation

/// Keep native validation in the same UTF-16 coordinate space as AccountValidation.
enum NativeAccountSecurityPolicy {
    static func isPassword(_ value: String) -> Bool {
        (8...128).contains(value.utf16.count) && !value.unicodeScalars.allSatisfy {
            switch $0.value {
            case 0x09...0x0D, 0x85: return true
            default:
                return $0.properties.generalCategory == .spaceSeparator
                    || $0.properties.generalCategory == .lineSeparator
                    || $0.properties.generalCategory == .paragraphSeparator
            }
        }
    }

    static func passwordsMatch(_ first: String, _ second: String) -> Bool {
        first.utf16.elementsEqual(second.utf16)
    }

    static func isUsername(_ value: String) -> Bool {
        (3...32).contains(value.utf16.count) && value.utf8.allSatisfy {
            (48...57).contains($0) || (65...90).contains($0) || (97...122).contains($0)
                || $0 == 46 || $0 == 95 || $0 == 45
        }
    }

    static func shouldInvalidateAppleCredential(hasPassword: Bool, appleLinked: Bool,
                                                state: NativeAppleCredentialState) -> Bool {
        !hasPassword && appleLinked && (state == .revoked || state == .notFound)
    }
}

enum NativeAppleCredentialState {
    case authorized, revoked, notFound, transferred, unavailable
}

/// Responses and credential checks may only change the account that started them.
struct NativeAccountScope: Equatable {
    let region: Int
    let accountId: String
    let serverUrl: String
    let sessionGeneration: Int64

    init(region: Int, accountId: String, serverUrl: String = "", sessionGeneration: Int64 = 0) {
        self.region = region; self.accountId = accountId; self.serverUrl = serverUrl
        self.sessionGeneration = sessionGeneration
    }

    var bridgeArguments: [String: Any] {
        ["expectedAccountId": accountId, "expectedRegion": region, "expectedServerUrl": serverUrl,
         "expectedSessionGeneration": sessionGeneration]
    }
}

/// A local, short-lived, one-shot confirmation. Server re-authentication remains mandatory.
struct NativeAccountErasureConfirmation {
    private var pending: (scope: NativeAccountScope, began: Date)?

    mutating func review(scope: NativeAccountScope, now: Date) {
        pending = (scope, now)
    }

    mutating func take(scope: NativeAccountScope?, now: Date) -> Bool {
        let attempt = pending
        pending = nil
        guard let attempt, let scope, attempt.scope == scope, now >= attempt.began,
              now < attempt.began.addingTimeInterval(60) else { return false }
        return true
    }

    mutating func cancel() { pending = nil }
}

/// Only the current view owns this state. Never retain a password or an OTP here.
struct NativePasswordResetFlow {
    struct Scope: Hashable {
        let region: Int
        let serverUrl: String
        let sessionGeneration: Int64
        let identifier: String

        init(region: Int, serverUrl: String, sessionGeneration: Int64, username: String) {
            self.region = region
            self.serverUrl = serverUrl
            self.sessionGeneration = sessionGeneration
            identifier = username.trimmingCharacters(in: .whitespacesAndNewlines)
        }

        // Match the shared service's ordinal comparison, not Swift's Unicode equivalence.
        static func == (lhs: Scope, rhs: Scope) -> Bool {
            lhs.region == rhs.region && lhs.sessionGeneration == rhs.sessionGeneration
                && lhs.serverUrl.utf8.elementsEqual(rhs.serverUrl.utf8)
                && lhs.identifier.utf8.elementsEqual(rhs.identifier.utf8)
        }
    }

    private var pending: (scope: Scope, expiresAt: Date)?
    private var cooldowns: [Scope: Date] = [:]

    func canResume(_ scope: Scope, now: Date) -> Bool {
        guard let pending else { return false }
        return pending.scope == scope && now < pending.expiresAt
    }

    func blockedUntil(_ scope: Scope, resend: Bool, now: Date) -> Date {
        if !resend && canResume(scope, now: now) { return .distantPast }
        return cooldowns[scope] ?? .distantPast
    }

    mutating func recordRequest(_ scope: Scope, accepted: Bool, retryAfter: Int?, now: Date) {
        if accepted {
            // Match AccountService's single 30-minute pending scope. The server
            // independently enforces the emailed code's (possibly shorter) lifetime.
            pending = (scope, now.addingTimeInterval(30 * 60))
        }
        cooldowns = cooldowns.filter { $0.value > now }
        if let retryAfter {
            let deadline = now.addingTimeInterval(TimeInterval(min(86400, max(1, retryAfter))))
            cooldowns[scope] = max(cooldowns[scope] ?? .distantPast, deadline)
        }
    }

    mutating func expireCode() {
        pending = nil
    }
}

enum NativeDeletionProgressPolicy {
    static func showsEntry(isLoggedIn: Bool, hasReceipt: Bool) -> Bool {
        !isLoggedIn || hasReceipt
    }

    static func canRefresh(hasLocalResult: Bool, status: String?) -> Bool {
        hasLocalResult && status != "deleted"
    }

    /// An accepted receipt can sign out its original account. It can never
    /// populate UI for a different endpoint, region or newly signed-in scope.
    static func acceptsCallback(sameEndpoint: Bool, currentIsLoggedIn: Bool,
                                requested: NativeAccountScope?, current: NativeAccountScope?) -> Bool {
        guard sameEndpoint else { return false }
        if !currentIsLoggedIn { return true }
        guard let requested, let current else { return false }
        return requested == current
    }
}
