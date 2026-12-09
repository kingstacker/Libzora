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
        print("Native account security: UTF-16 bounds, Unicode whitespace, username, revoked credentials and scope isolation passed")
    }
}
