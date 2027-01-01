import Foundation

@main
struct NativeCaptchaNavigationTests {
    static func main() {
        let page = URL(string: "https://api.example.com/account-challenge?action=register&language=zh-cn")!
        let cases: [(String, Bool, Bool)] = [
            (page.absoluteString, false, true),
            ("https://api.example.com/account-challenge?action=login", false, false),
            ("https://api.example.com/account-challenge?action=register&language=zh-cn#extra", false, false),
            ("https://api.example.com/admin", false, false),
            ("https://challenges.cloudflare.com/turnstile/", false, false),
            ("https://challenges.cloudflare.com/turnstile/", true, true),
            ("https://challenges.cloudflare.com:443/turnstile/", true, true),
            ("https://challenges.cloudflare.com:8443/turnstile/", true, false),
            ("http://challenges.cloudflare.com/turnstile/", true, false),
            ("https://challenges.cloudflare.com.example.com/", true, false),
            ("https://user@challenges.cloudflare.com/", true, false),
            ("about:blank", true, true),
            ("about:srcdoc", true, true),
            ("about:blank", false, false),
            ("about:srcdoc", false, false),
            ("about:blank?query", true, false),
            ("file:///private/path", true, false),
            ("https://another.example.com/", true, false)
        ]
        for (raw, subframe, allowed) in cases {
            guard NativeCaptchaNavigationPolicy.allows(URL(string: raw)!, expected: page, isSubframe: subframe) == allowed else {
                fatalError("Unexpected challenge navigation decision: \(raw), subframe=\(subframe)")
            }
        }
        print("Passed \(cases.count) account challenge navigation assertions.")
    }
}
