import Foundation

@main
struct NativeAccountSecurityLogicTests {
    static func main() {
        let passwords: [(String, Bool)] = [
            ("12345678", true), ("1234567", false),
            (String(repeating: "a", count: 128), true), (String(repeating: "a", count: 129), false),
            (String(repeating: "😀", count: 4), true), (String(repeating: "😀", count: 3), false),
            (String(repeating: "😀", count: 64), true), (String(repeating: "😀", count: 65), false),
            (String(repeating: "e\u{301}", count: 4), true),
            (String(repeating: " ", count: 8), false), (String(repeating: "\u{85}", count: 8), false),
            (String(repeating: "\u{a0}", count: 8), false), ("       x", true),
            (String(repeating: "\u{200b}", count: 8), true)
        ]
        for (password, expected) in passwords {
            precondition(NativeAccountSecurityPolicy.isPassword(password) == expected,
                "Password validation differs from the shared UTF-16 rule")
        }
        precondition(NativeAccountSecurityPolicy.passwordsMatch("password😀", "password😀"))
        precondition(!NativeAccountSecurityPolicy.passwordsMatch("épassword", "e\u{301}password"))
        for valid in ["abc", "Reader_1-2.3", String(repeating: "a", count: 32)] {
            precondition(NativeAccountSecurityPolicy.isUsername(valid))
        }
        for invalid in ["ab", "a b", "读者账号", "😀😀😀", String(repeating: "a", count: 33)] {
            precondition(!NativeAccountSecurityPolicy.isUsername(invalid))
        }
        for state: NativeAppleCredentialState in [.authorized, .revoked, .notFound, .transferred, .unavailable] {
            precondition(NativeAccountSecurityPolicy.shouldInvalidateAppleCredential(
                hasPassword: false, appleLinked: true, state: state) == (state == .revoked || state == .notFound))
            precondition(!NativeAccountSecurityPolicy.shouldInvalidateAppleCredential(
                hasPassword: true, appleLinked: true, state: state))
            precondition(!NativeAccountSecurityPolicy.shouldInvalidateAppleCredential(
                hasPassword: false, appleLinked: false, state: state))
        }
        let scope = NativeAccountScope(region: 1, accountId: "fictional-account")
        precondition(scope == NativeAccountScope(region: 1, accountId: "fictional-account"))
        precondition(scope != NativeAccountScope(region: 0, accountId: "fictional-account"))
        precondition(scope != NativeAccountScope(region: 1, accountId: "another-account"))
        precondition(scope != NativeAccountScope(region: 1, accountId: "fictional-account", serverUrl: "https://other.example.test"))
        precondition(scope != NativeAccountScope(region: 1, accountId: "fictional-account", sessionGeneration: 1))
        passwordResetContinuation()
        print("Native account security: UTF-16 bounds, Unicode whitespace, username, revoked credentials, scope isolation and password reset continuation passed")
    }

    private static func passwordResetContinuation() {
        typealias Scope = NativePasswordResetFlow.Scope
        func scope(_ username: String = "reader", region: Int = 1,
                   url: String = "https://accounts.example.test", generation: Int64 = 1) -> Scope {
            Scope(region: region, serverUrl: url, sessionGeneration: generation, username: username)
        }
        let now = Date(timeIntervalSince1970: 123456)
        let cooldown = now.addingTimeInterval(60)
        let reader = scope()
        var flow = NativePasswordResetFlow()
        precondition(!flow.canResume(reader, now: now))
        flow.recordRequest(reader, accepted: true, retryAfter: 60, now: now)

        // Back to login drops form secrets, not the pending request. Only resend waits.
        precondition(flow.canResume(scope(" reader\n"), now: now))
        precondition(flow.blockedUntil(reader, resend: false, now: now) <= now)
        precondition(flow.blockedUntil(reader, resend: true, now: now) == cooldown)
        precondition(flow.canResume(reader, now: cooldown))
        precondition(flow.blockedUntil(reader, resend: true, now: cooldown) <= cooldown)
        for other in [scope("Reader"), scope(region: 0), scope(url: "https://other.example.test"),
                      scope(generation: 2)] {
            precondition(!flow.canResume(other, now: now))
            precondition(flow.blockedUntil(other, resend: false, now: now) <= now)
        }
        precondition(scope("é") != scope("e\u{301}"))

        // A failed request never creates or replaces a pending scope.
        flow.recordRequest(scope("other"), accepted: false, retryAfter: 60, now: now)
        precondition(!flow.canResume(scope("other"), now: now))
        precondition(flow.blockedUntil(scope("other"), resend: false, now: now) == cooldown)
        flow.recordRequest(reader, accepted: false, retryAfter: 30, now: cooldown)
        precondition(flow.canResume(reader, now: cooldown))
        precondition(flow.blockedUntil(reader, resend: true, now: cooldown) == cooldown.addingTimeInterval(30))
        precondition(!flow.canResume(reader, now: now.addingTimeInterval(1800)))

        // Explicit resend renews the local window. Server expiry still wins.
        flow.recordRequest(reader, accepted: true, retryAfter: 60, now: now.addingTimeInterval(90))
        precondition(flow.canResume(reader, now: now.addingTimeInterval(1800)))
        flow.expireCode()
        precondition(!flow.canResume(reader, now: now.addingTimeInterval(91)))
        precondition(flow.blockedUntil(reader, resend: false, now: now.addingTimeInterval(91))
            == now.addingTimeInterval(150))
        flow.recordRequest(reader, accepted: true, retryAfter: nil, now: now.addingTimeInterval(151))
        flow.recordRequest(scope("other"), accepted: true, retryAfter: nil, now: now.addingTimeInterval(152))
        precondition(!flow.canResume(reader, now: now.addingTimeInterval(153)))
        precondition(flow.canResume(scope("other"), now: now.addingTimeInterval(153)))

        let account = NativeAccountScope(region: 1, accountId: "fixture-a", serverUrl: "https://test.invalid", sessionGeneration: 1)
        let otherSession = NativeAccountScope(region: 1, accountId: "fixture-a", serverUrl: "https://test.invalid", sessionGeneration: 2)
        let otherAccount = NativeAccountScope(region: 1, accountId: "fixture-b", serverUrl: "https://test.invalid", sessionGeneration: 1)
        var erasure = NativeAccountErasureConfirmation()
        precondition(!erasure.take(scope: account, now: now))
        erasure.review(scope: account, now: now)
        precondition(!erasure.take(scope: otherAccount, now: now))
        precondition(!erasure.take(scope: account, now: now))
        erasure.review(scope: account, now: now)
        precondition(!erasure.take(scope: otherSession, now: now))
        erasure.review(scope: account, now: now)
        precondition(!erasure.take(scope: nil, now: now))
        erasure.review(scope: account, now: now)
        precondition(!erasure.take(scope: account, now: now.addingTimeInterval(-1)))
        erasure.review(scope: account, now: now)
        precondition(!erasure.take(scope: account, now: now.addingTimeInterval(60)))
        erasure.review(scope: account, now: now)
        erasure.cancel()
        precondition(!erasure.take(scope: account, now: now))
        erasure.review(scope: account, now: now)
        precondition(erasure.take(scope: account, now: now.addingTimeInterval(59)))
        precondition(!erasure.take(scope: account, now: now.addingTimeInterval(59)))
        print("Account deletion confirmation 10/10: two-step, account change, expiry, cancellation and no replay")
        typealias Progress = NativeDeletionProgressPolicy
        precondition(Progress.showsEntry(isLoggedIn: false, hasReceipt: false))
        precondition(Progress.showsEntry(isLoggedIn: false, hasReceipt: true))
        precondition(!Progress.showsEntry(isLoggedIn: true, hasReceipt: false))
        precondition(Progress.showsEntry(isLoggedIn: true, hasReceipt: true))
        precondition(!Progress.canRefresh(hasLocalResult: false, status: "unknown"))
        precondition(Progress.canRefresh(hasLocalResult: true, status: "unknown"))
        precondition(Progress.canRefresh(hasLocalResult: true, status: "pending"))
        precondition(Progress.canRefresh(hasLocalResult: true, status: "review"))
        precondition(!Progress.canRefresh(hasLocalResult: true, status: "deleted"))
        precondition(Progress.acceptsCallback(sameEndpoint: true, currentIsLoggedIn: false, requested: account, current: nil))
        precondition(Progress.acceptsCallback(sameEndpoint: true, currentIsLoggedIn: true, requested: account, current: account))
        precondition(!Progress.acceptsCallback(sameEndpoint: false, currentIsLoggedIn: false, requested: account, current: nil))
        precondition(!Progress.acceptsCallback(sameEndpoint: true, currentIsLoggedIn: true, requested: account, current: otherAccount))
        precondition(!Progress.acceptsCallback(sameEndpoint: true, currentIsLoggedIn: true, requested: account, current: otherSession))
        precondition(!Progress.acceptsCallback(sameEndpoint: true, currentIsLoggedIn: true, requested: nil, current: nil))
        print("Account deletion progress 15/15: pre-login entry, terminal receipt, and endpoint/account isolation")
    }
}
