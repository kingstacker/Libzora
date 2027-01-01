import Foundation

@main
struct NativeRegistrationLogicTests {
    static func main() throws {
        let now = Date(timeIntervalSince1970: 1_800_000_000)
        let formatter = ISO8601DateFormatter()
        let pending = NativeRegistrationPending(registrationId: UUID().uuidString,
            expiresAt: formatter.string(from: now.addingTimeInterval(900)))
        var policy = NativeRegistrationPolicy()
        precondition(!policy.canConfirm("12345678", now: now))
        let address = "reader@example.invalid"
        precondition(policy.offersContinuation(email: address, code: "123456", hasNewCredentials: false))
        precondition(policy.offersContinuation(email: address, code: "12345678", hasNewCredentials: false))
        precondition(!policy.offersContinuation(email: address, code: "123456", hasNewCredentials: true))
        for code in ["", "12345", "1234567", "12345a", "１２３４５６"] {
            precondition(!policy.offersContinuation(email: address, code: code, hasNewCredentials: false))
        }
        for email in ["", "@", "name@", "@domain", "not-an-address", "a b@domain", "a@b@domain"] {
            precondition(!policy.offersContinuation(email: email, code: "123456", hasNewCredentials: false))
        }
        policy.update(pending, now: now)
        precondition(!policy.offersContinuation(email: address, code: "123456", hasNewCredentials: false))
        precondition(policy.pending?.registrationId == pending.registrationId)
        precondition(policy.remainingSeconds(now) == 900)
        precondition(!policy.canResend(now))
        precondition(policy.resendSeconds(now.addingTimeInterval(59)) == 1)
        precondition(policy.canResend(now.addingTimeInterval(60)))
        precondition(policy.canConfirm("123456", now: now))
        precondition(policy.canConfirm("12345678", now: now)) // Already issued legacy code.
        precondition(!policy.canConfirm("12345", now: now))
        precondition(!policy.canConfirm("1234567", now: now))
        precondition(!policy.canConfirm("１２３４５６７８", now: now))
        precondition(!policy.canConfirm("1234567a", now: now))
        precondition(!policy.canConfirm("12345678", now: now.addingTimeInterval(900)))
        precondition(!policy.canResend(now.addingTimeInterval(900)))
        let renewed = NativeRegistrationPending(registrationId: pending.registrationId,
            expiresAt: formatter.string(from: now.addingTimeInterval(960)))
        policy.update(renewed, now: now.addingTimeInterval(60))
        precondition(policy.remainingSeconds(now.addingTimeInterval(60)) == 900)
        precondition(!policy.canResend(now.addingTimeInterval(60)))
        policy.invalidatePending()
        precondition(policy.pending == nil)
        precondition(!policy.canConfirm("12345678", now: now.addingTimeInterval(60)))
        precondition(!policy.canRequestCode(now.addingTimeInterval(60)))
        precondition(policy.canRequestCode(now.addingTimeInterval(120)))
        policy.clear()
        precondition(policy.canRequestCode(now))
        // A rejected first request still enforces Retry-After with no pending ID.
        policy.applyRetry(after: 90, now: now)
        precondition(policy.pending == nil)
        precondition(!policy.canRequestCode(now.addingTimeInterval(89)))
        precondition(policy.canRequestCode(now.addingTimeInterval(90)))
        // Local continuation restores the remaining cooldown, never another full minute.
        policy.clear()
        var saved = pending
        saved.retryAfterSeconds = 0
        policy.update(saved, now: now, resumed: true)
        precondition(policy.isResumed && policy.canResend(now) && policy.canConfirm("123456", now: now))
        policy.update(renewed, now: now)
        precondition(policy.isResumed && !policy.canResend(now))
        policy.invalidatePending()
        precondition(!policy.isResumed)
        policy.update(saved, now: now, resumed: true)
        precondition(policy.resendSeconds(now) == 60)
        for code in ["registration_expired", "OTP_EXPIRED", "registration_already_completed",
                     "registration_not_allowed", "beta_invitation_required", "beta_capacity_reached"] {
            precondition(NativeRegistrationPolicy.endsRegistration(code))
        }
        for code in ["registration_limit_reached", "invalid_registration_code", "EMAIL_COOLDOWN", "rate_limited"] {
            precondition(!NativeRegistrationPolicy.endsRegistration(code))
        }
        // Regional availability: International is open by default; China and unknown regions fail closed.
        precondition(NativeAccountRegionPolicy.isAccountAvailable(region: NativeAccountRegionPolicy.internationalRegion))
        precondition(NativeAccountRegionPolicy.isRegistrationAvailable(region: NativeAccountRegionPolicy.internationalRegion))
        precondition(!NativeAccountRegionPolicy.isAccountAvailable(region: NativeAccountRegionPolicy.chinaRegion))
        precondition(!NativeAccountRegionPolicy.isRegistrationAvailable(region: NativeAccountRegionPolicy.chinaRegion))
        precondition(!NativeAccountRegionPolicy.isAccountAvailable(region: 99))
        precondition(!NativeAccountRegionPolicy.isRegistrationAvailable(region: -1))
        precondition(!NativeAccountRegionPolicy.isAccountAvailable(region: NativeAccountRegionPolicy.internationalRegion, internationalAvailable: false))
        precondition(NativeAccountRegionPolicy.isPresented(1))
        for region in [nil, 0, -1, 99] as [Int?] {
            precondition(!NativeAccountRegionPolicy.isPresented(region))
            guard let region else { continue }
            precondition(!NativeAccountRegionPolicy.isAccountAvailable(region: region, internationalAvailable: true))
            precondition(!NativeAccountRegionPolicy.isRegistrationAvailable(region: region, internationalAvailable: true))
        }
        print("Native registration logic: region policy, pending, six digits and legacy compatibility, expiry, resend cooldown, editing and Retry-After passed")
    }
}
