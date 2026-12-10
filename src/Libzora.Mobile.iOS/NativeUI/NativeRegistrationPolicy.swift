import Foundation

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

    mutating func update(_ pending: NativeRegistrationPending, now: Date) {
        self.pending = pending
        resendAt = now.addingTimeInterval(TimeInterval(min(86400, max(1, pending.retryAfterSeconds ?? 60))))
    }
    mutating func applyRetry(after seconds: Int, now: Date) {
        resendAt = max(resendAt, now.addingTimeInterval(TimeInterval(min(86400, max(1, seconds)))))
    }
    mutating func clear() { pending = nil; resendAt = .distantPast }
    /// Editing credentials invalidates the code, not the server's resend limit.
    mutating func invalidatePending() { pending = nil }
    func canRequestCode(_ now: Date) -> Bool { resendSeconds(now) == 0 }
    func remainingSeconds(_ now: Date) -> Int {
        guard let expiry = pending?.expiry else { return 0 }
        return max(0, Int(ceil(expiry.timeIntervalSince(now))))
    }
    func resendSeconds(_ now: Date) -> Int { max(0, Int(ceil(resendAt.timeIntervalSince(now)))) }
    func canResend(_ now: Date) -> Bool { remainingSeconds(now) > 0 && resendSeconds(now) == 0 }
    func canConfirm(_ code: String, now: Date) -> Bool {
        remainingSeconds(now) > 0 && (code.utf8.count == 6 || code.utf8.count == 8) && code.utf8.allSatisfy { $0 >= 48 && $0 <= 57 }
    }
}
