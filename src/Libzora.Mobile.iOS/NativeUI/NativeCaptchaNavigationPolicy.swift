import Foundation

/// Only the account challenge can be a top-level page. Turnstile needs local
/// blank and srcdoc subframes in addition to its HTTPS iframe origin.
enum NativeCaptchaNavigationPolicy {
    static func isChallengePage(_ url: URL?, expected: URL) -> Bool {
        guard let url else { return false }
        return url.scheme == "https" && url.host == expected.host && url.port == expected.port
            && url.path == expected.path && url.query == expected.query
            && url.user == nil && url.password == nil && url.fragment == nil
    }

    static func allows(_ url: URL, expected: URL, isSubframe: Bool) -> Bool {
        if isChallengePage(url, expected: expected) { return true }
        guard isSubframe else { return false }
        if url.absoluteString == "about:blank" || url.absoluteString == "about:srcdoc" { return true }
        return url.scheme == "https" && url.host == "challenges.cloudflare.com"
            && (url.port == nil || url.port == 443) && url.user == nil && url.password == nil
    }
}
