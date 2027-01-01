import Foundation

/// iOS exposes only the launched account service. This is not a data-region
/// resolver: never remap an existing local library to the international store.
enum NativeAccountRegionPolicy {
    static let chinaRegion = 0
    static let internationalRegion = 1

    static func isPresented(_ region: Int?) -> Bool {
        region == internationalRegion
    }

    static func isAccountAvailable(region: Int, internationalAvailable: Bool = true) -> Bool {
        isPresented(region) && internationalAvailable
    }

    static func isRegistrationAvailable(region: Int, internationalAvailable: Bool = true) -> Bool {
        isAccountAvailable(region: region, internationalAvailable: internationalAvailable)
    }
}

struct NativeRegistrationPending: Decodable {
    let registrationId: String
    let expiresAt: String
    var retryAfterSeconds: Int? = nil

    var expiry: Date? {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = formatter.date(from: expiresAt) { return date }
        formatter.formatOptions = [.withInternetDateTime]
        return formatter.date(from: expiresAt)
    }
}

/// Anonymous UI state only. Applying pending or resend never supplies a login.
struct NativeRegistrationPolicy {
    private(set) var pending: NativeRegistrationPending?
    private(set) var resendAt = Date.distantPast

    private(set) var isResumed = false

    mutating func update(_ pending: NativeRegistrationPending, now: Date, resumed: Bool = false) {
        isResumed = resumed || (isResumed && self.pending?.registrationId == pending.registrationId)
        self.pending = pending
        let delay = min(86400, max(resumed ? 0 : 1, pending.retryAfterSeconds ?? 60))
        let next = now.addingTimeInterval(TimeInterval(delay))
        resendAt = resumed ? max(resendAt, next) : next
    }
    mutating func applyRetry(after seconds: Int, now: Date) {
        resendAt = max(resendAt, now.addingTimeInterval(TimeInterval(min(86400, max(1, seconds)))))
    }
    // Keep the verification form in sync with AccountApiException.EndsRegistration.
    static func endsRegistration(_ code: String) -> Bool {
        switch code {
        case "registration_expired", "OTP_EXPIRED", "registration_already_completed",
             "registration_not_allowed", "beta_invitation_required", "beta_capacity_reached": return true
        default: return false
        }
    }
    mutating func clear() { invalidatePending(); resendAt = .distantPast }
    /// Editing credentials invalidates the code, not the server's resend limit.
    mutating func invalidatePending() { pending = nil; isResumed = false }
    func canRequestCode(_ now: Date) -> Bool { resendSeconds(now) == 0 }
    func remainingSeconds(_ now: Date) -> Int {
        guard let expiry = pending?.expiry else { return 0 }
        return max(0, Int(ceil(expiry.timeIntervalSince(now))))
    }
    func resendSeconds(_ now: Date) -> Int { max(0, Int(ceil(resendAt.timeIntervalSince(now)))) }
    func canResend(_ now: Date) -> Bool { remainingSeconds(now) > 0 && resendSeconds(now) == 0 }
    // Only offer a local lookup after an explicit tap. Never silently reuse
    // saved details instead of submitting newly entered credentials.
    func offersContinuation(email: String, code: String, hasNewCredentials: Bool) -> Bool {
        guard pending == nil, !hasNewCredentials, Self.isCode(code) else { return false }
        let address = email.trimmingCharacters(in: .whitespacesAndNewlines)
        let parts = address.split(separator: "@", omittingEmptySubsequences: false)
        return parts.count == 2 && parts.allSatisfy { !$0.isEmpty } && !address.contains(where: { $0.isWhitespace })
    }
    func canConfirm(_ code: String, now: Date) -> Bool {
        remainingSeconds(now) > 0 && Self.isCode(code)
    }
    private static func isCode(_ code: String) -> Bool {
        (code.utf8.count == 6 || code.utf8.count == 8) && code.utf8.allSatisfy { $0 >= 48 && $0 <= 57 }
    }
}
