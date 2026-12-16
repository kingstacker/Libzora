import Foundation

@main enum NativeMembershipReadPolicyTests {
    static func main() {
        let start = Date(timeIntervalSince1970: 1_750_000_000)
        let a = NativeAccountScope(region: 1, accountId: "account-A", serverUrl: "https://example.invalid", sessionGeneration: 5)
        let nextSession = NativeAccountScope(region: 1, accountId: "account-A", serverUrl: a.serverUrl, sessionGeneration: 6)
        let b = NativeAccountScope(region: 1, accountId: "account-B", serverUrl: a.serverUrl, sessionGeneration: 7)
        let aElsewhere = NativeAccountScope(region: 1, accountId: "account-A", serverUrl: "https://other.invalid", sessionGeneration: 5)
        func key(_ scope: NativeAccountScope? = a, _ rev: Int = 1, foreground: Bool = true,
                 auto: Bool = false, manual: UInt64? = nil) -> NativeMembershipReadKey {
            .init(identity: scope.map { .init(scope: $0, deviceRevision: rev) },
                  foreground: foreground, automatic: auto, manualRevision: manual)
        }
        let manual = key(manual: 1)
        let current = key(a, 2, manual: 1)
        var count = 0
        func check(_ got: Bool) {
            precondition(got, "failed assertion \(count + 1)")
            count += 1
        }

        var catalog = NativeMembershipCatalogFreshness<NativeAccountScope>()
        check(catalog.shouldLoad(a, at: start))
        catalog.record(a, at: start)
        for seconds in 0..<12 { check(!catalog.shouldLoad(a, at: start.addingTimeInterval(Double(seconds)))) }
        check(catalog.shouldLoad(a, at: start, force: true))
        check(catalog.shouldLoad(nextSession, at: start))
        check(catalog.shouldLoad(b, at: start))
        check(catalog.shouldLoad(aElsewhere, at: start))
        check(catalog.shouldLoad(a, at: start.addingTimeInterval(120)))
        check(catalog.shouldLoad(a, at: start.addingTimeInterval(-1)))
        catalog.reset()
        check(catalog.shouldLoad(a, at: start))

        var state = NativeScopedMembershipRead<String>()
        check(state.begin(key(), at: start) == nil)
        let first = state.begin(manual, at: start)!
        check(state.loading(for: manual))
        state.cancel(first)
        check(!state.loading(for: manual))
        let second = state.begin(manual, at: start)!
        check(state.begin(key(foreground: false, manual: 1), at: start) == nil)
        check(!state.finish(second, current: manual, value: "late inactive", at: start))
        let third = state.begin(manual, at: start)!
        let fourth = state.begin(current, at: start)!
        check(!state.finish(third, current: current, value: "late device", at: start))
        state.cancel(third)
        check(state.loading(for: current))
        check(state.finish(fourth, current: current, value: "fresh", at: start))
        check(state.begin(current, at: start) == nil)
        check(state.snapshot(for: current, at: start)?.value == "fresh")
        check(state.snapshot(for: manual, at: start) == nil)
        check(state.snapshot(for: key(a, 2, foreground: false), at: start) == nil)
        check(state.snapshot(for: key(nextSession, 2), at: start) == nil)
        check(state.snapshot(for: key(b, 2), at: start) == nil)
        check(state.snapshot(for: key(aElsewhere, 2), at: start) == nil)
        check(state.snapshot(for: key(nil), at: start) == nil)
        check(state.snapshot(for: current, at: start.addingTimeInterval(-1)) == nil)
        check(state.snapshot(for: current, at: start.addingTimeInterval(299.999)) != nil)
        check(state.snapshot(for: current, at: start.addingTimeInterval(300)) == nil)
        check(state.snapshot(for: current, at: start.addingTimeInterval(300), displayGrace: true)?.value == "fresh")
        check(state.snapshot(for: current, at: start.addingTimeInterval(320), displayGrace: true) == nil)

        let failedKey = key(a, 2, manual: 2)
        let failedRead = state.begin(failedKey, at: start)!
        check(state.finish(failedRead, current: failedKey, value: nil, at: start))
        check(state.failed(for: failedKey))
        check(state.snapshot(for: failedKey, at: start) == nil)
        check(state.begin(failedKey, at: start) == nil)
        let retryKey = key(a, 2, manual: 3)
        let staleRetry = state.begin(retryKey, at: start)!
        let currentB = key(b, 2, auto: true)
        let newOwner = state.begin(currentB, at: start)!
        check(!state.finish(staleRetry, current: currentB, value: "wrong owner", at: start))
        check(state.finish(newOwner, current: currentB, value: "owner B", at: start))
        check(state.snapshot(for: currentB, at: start)?.value == "owner B")
        check(state.snapshot(for: retryKey, at: start) == nil)

        let ms = Int64(start.timeIntervalSince1970 * 1000)
        func proof(_ isInternal: Bool, _ expiry: Int64?) -> Date? {
            NativeBetaMembershipAccess(internalAccount: isInternal, sessionExpiresAtMs: expiry)
                .internalProofDeadline(checkedAt: start)
        }
        check(proof(false, ms + 60_000) == nil)
        check(proof(true, nil) == nil)
        check(proof(true, ms) == nil)
        check(proof(true, ms + 60_000) == start.addingTimeInterval(60))
        check(proof(true, ms + 180_000) == start.addingTimeInterval(120))
        // Paid catalog needs a fresh role even when independent cloud storage failed.
        var roleState = NativeScopedMembershipRead<NativeBetaMembershipAccess>()
        var cloudState = NativeScopedMembershipRead<Int>()
        let roleRead = roleState.begin(manual, at: start)!
        let cloudRead = cloudState.begin(manual, at: start)!
        check(roleState.finish(roleRead, current: manual,
                               value: .init(internalAccount: true, sessionExpiresAtMs: ms + 60_000), at: start))
        check(cloudState.finish(cloudRead, current: manual, value: nil, at: start))
        check(roleState.snapshot(for: manual, at: start)?.value.internalProofDeadline(checkedAt: start) != nil)
        check(cloudState.snapshot(for: manual, at: start) == nil)
        // UIKit/UIHostingController remains in the foreground while a
        // system overlay is presented, even if SwiftUI's phase says inactive.
        var foreground = NativeMembershipForeground(uiKitIsBackground: false)
        check(foreground.isForeground)
        var hostedRead = NativeScopedMembershipRead<String>()
        let foregroundMan = key(foreground: foreground.isForeground, manual: 11)
        let activeHostRead = hostedRead.begin(foregroundMan, at: start)!
        check(!foreground.observe(.willResignActive))
        check(foreground.isForeground)
        let overlayKey = key(foreground: foreground.isForeground, manual: 11)
        check(overlayKey == foregroundMan) // SwiftUI task ID unchanged
        check(hostedRead.loading(for: overlayKey))
        check(hostedRead.finish(activeHostRead, current: overlayKey, value: "complete under overlay", at: start))
        check(hostedRead.snapshot(for: overlayKey, at: start)?.value == "complete under overlay")
        check(!foreground.observe(.didBecomeActive)) // no transaction/device resume
        check(!foreground.observe(.didBecomeActive))
        check(hostedRead.begin(overlayKey, at: start) == nil)
        // A real background suspends reads and resumes once. Returning within
        // freshness reuses the result; expiry and explicit checks still work.
        check(!foreground.observe(.didEnterBackground))
        check(!foreground.isForeground)
        let hiddenKey = key(foreground: foreground.isForeground, auto: true, manual: 11)
        check(hostedRead.begin(hiddenKey, at: start) == nil)
        check(hostedRead.snapshot(for: hiddenKey, at: start) == nil)
        check(foreground.observe(.didBecomeActive))
        check(foreground.isForeground)
        check(!foreground.observe(.didBecomeActive))
        let resumed = key(foreground: foreground.isForeground, auto: true, manual: 11)
        check(hostedRead.begin(resumed, at: start) == nil)
        let dueTime = start.addingTimeInterval(300)
        let dueRead = hostedRead.begin(resumed, at: dueTime)!
        check(hostedRead.finish(dueRead, current: resumed, value: "due recheck", at: dueTime))
        let hand = key(foreground: foreground.isForeground, manual: 12)
        let explicitRead = hostedRead.begin(hand, at: dueTime)!
        check(hostedRead.finish(explicitRead, current: hand, value: nil, at: dueTime))
        check(hostedRead.failed(for: hand))
        let retry = key(foreground: foreground.isForeground, manual: 13)
        let wrongSessionRead = hostedRead.begin(retry, at: dueTime)!
        let switched = key(nextSession, foreground: foreground.isForeground, manual: 13)
        check(hostedRead.snapshot(for: switched, at: dueTime) == nil)
        let newSessionRead = hostedRead.begin(switched, at: dueTime)!
        check(!hostedRead.finish(wrongSessionRead, current: switched, value: "old-session", at: dueTime))
        check(hostedRead.finish(newSessionRead, current: switched, value: "new-session", at: dueTime))
        check(!foreground.observe(.snapshot(background: true)))
        check(!foreground.isForeground)
        check(!foreground.observe(.snapshot(background: false))) // active, view joining after notification
        check(foreground.isForeground)
        check(!foreground.observe(.didBecomeActive))
        // Profile and the account plan list observe the same immutable, scoped result.
        // Accepting a purchase refreshes that result without advancing the device-list key.
        var paidCloud = NativeScopedMembershipRead<NativeOfficialCloudStorage>()
        let initialKey = key(a, 4, auto: true)
        let acceptedKey = key(a, 4, auto: true, manual: 1)
        let transientFailureKey = key(a, 4, auto: true, manual: 2)
        let revokedKey = key(a, 4, auto: true, manual: 3)
        let noCloud = NativeOfficialCloudStorage(state: .notEnrolled, quotaBytes: 0, remainingBytes: 0,
                      expiresAtMs: nil, sessionExpiresAtMs: ms + 180_000)
        let active = NativeOfficialCloudStorage(state: .available, quotaBytes: 500_000_000, remainingBytes: 500_000_000,
                     expiresAtMs: ms + 60_000, sessionExpiresAtMs: ms + 180_000,
                     plan: "cloud", subscriptionSource: "app_store_sandbox")
        func label(_ key: NativeMembershipReadKey, at time: Date) -> String? {
            paidCloud.snapshot(for: key, at: time).flatMap {
                $0.value.paidPlan(at: time, checkedAt: $0.receivedAt, fullBeta: true)?.name
            }
        }
        let beforePay = paidCloud.begin(initialKey, at: start)!
        check(paidCloud.finish(beforePay, current: initialKey, value: noCloud, at: start))
        check(label(initialKey, at: start) == nil)
        let verifiedPay = paidCloud.begin(acceptedKey, at: start)!
        check(initialKey.identity?.deviceRevision == acceptedKey.identity?.deviceRevision)
        check(paidCloud.finish(verifiedPay, current: acceptedKey, value: active, at: start))
        check(label(acceptedKey, at: start) == "Cloud")
        check(label(initialKey, at: start) == "Cloud")
        check(paidCloud.begin(acceptedKey, at: start) == nil) // second observer reuses the same result
        check(label(key(nextSession, 4), at: start) == nil)
        check(label(key(b, 4), at: start) == nil)
        check(label(acceptedKey, at: start.addingTimeInterval(60)) == nil)
        let retryFailure = paidCloud.begin(transientFailureKey, at: start)!
        check(paidCloud.finish(retryFailure, current: transientFailureKey, value: nil, at: start, preserveFreshOnFailure: true))
        check(paidCloud.failed(for: transientFailureKey))
        check(label(acceptedKey, at: start) == "Cloud")
        check(label(acceptedKey, at: start.addingTimeInterval(60)) == nil)
        let revoke = paidCloud.begin(revokedKey, at: start)!
        check(paidCloud.finish(revoke, current: revokedKey, value: noCloud, at: start))
        check(label(acceptedKey, at: start) == nil)
        // 5-minute exact boundary, one in-flight provider lookup for both
        // page observers. A known natural expiry can trigger earlier.
        var five = NativeScopedMembershipRead<String>()
        let automatic = key(a, 4, auto: true)
        let firstLaunch = five.begin(automatic, at: start)!
        check(five.begin(automatic, at: start) == nil)
        check(five.finish(firstLaunch, current: automatic, value: "active", at: start))
        check(five.nextRefresh(for: automatic) == start.addingTimeInterval(300))
        check(five.begin(automatic, at: start.addingTimeInterval(299.999)) == nil)
        let expiry = start.addingTimeInterval(200)
        check(five.nextRefresh(for: automatic, actualEnd: expiry) == expiry)
        check(five.begin(automatic, at: expiry.addingTimeInterval(-0.001), actualEnd: expiry) == nil)
        let early = five.begin(automatic, at: expiry, actualEnd: expiry)!
        check(five.begin(automatic, at: expiry, actualEnd: expiry) == nil)
        check(five.finish(early, current: automatic, value: "expired", at: expiry))
        check(five.begin(automatic, at: expiry, actualEnd: expiry) == nil)
        let refreshAt = expiry.addingTimeInterval(300)
        let dueAfterFive = five.begin(automatic, at: refreshAt)!
        check(five.snapshot(for: automatic, at: refreshAt, displayGrace: true)?.value == "expired")
        check(five.begin(automatic, at: refreshAt) == nil)
        check(five.finish(dueAfterFive, current: automatic, value: nil, at: refreshAt, preserveFreshOnFailure: true))
        check(five.nextRefresh(for: automatic) == nil) // failed request cannot create a retry loop
        check(five.snapshot(for: automatic, at: refreshAt, displayGrace: true)?.value == "expired")
        check(five.snapshot(for: automatic, at: refreshAt.addingTimeInterval(20), displayGrace: true) == nil)
        check(five.snapshot(for: key(b, 4, auto: true), at: refreshAt, displayGrace: true) == nil)
        var checkoutProof = NativeScopedMembershipRead<String>(freshness: 120)
        let proofRequest = checkoutProof.begin(automatic, at: start)!
        check(checkoutProof.finish(proofRequest, current: automatic, value: "checkout only", at: start))
        check(checkoutProof.snapshot(for: automatic, at: start.addingTimeInterval(120)) == nil)
        var expiringRole = NativeScopedMembershipRead<NativeBetaMembershipAccess>(freshness: 120)
        let initialRoleRead = expiringRole.begin(automatic, at: start)!
        let shortenedRole = NativeBetaMembershipAccess(internalAccount: true, sessionExpiresAtMs: ms + 60_000)
        check(expiringRole.finish(initialRoleRead, current: automatic, value: shortenedRole, at: start))
        let roleEnd = shortenedRole.internalProofDeadline(checkedAt: start)!
        check(expiringRole.begin(automatic, at: roleEnd.addingTimeInterval(-0.001), actualEnd: roleEnd) == nil)
        let dueRoleRead = expiringRole.begin(automatic, at: roleEnd, actualEnd: roleEnd)!
        check(expiringRole.begin(automatic, at: roleEnd, actualEnd: roleEnd) == nil)
        check(expiringRole.finish(dueRoleRead, current: automatic, value: nil, at: roleEnd))
        check(expiringRole.snapshot(for: automatic, at: roleEnd) == nil)
        check(expiringRole.failed(for: automatic))
        check(expiringRole.nextRefresh(for: automatic, actualEnd: roleEnd) == nil)
        check(expiringRole.snapshot(for: key(nextSession, 4, auto: true), at: roleEnd) == nil)
        // Erasure acceptance removes A immediately, even if the display
        // cache is fresh and the last account request has not returned.
        var closureCache = NativeScopedMembershipRead<String>()
        let closureA = key(a, 0, auto: true, manual: 1)
        let initialClosureRead = closureCache.begin(closureA, at: start)!
        check(closureCache.finish(initialClosureRead, current: closureA, value: "A paid cloud", at: start))
        let pendingBeforeClosure = key(a, 0, auto: true, manual: 2)
        let lateA = closureCache.begin(pendingBeforeClosure, at: start)!
        check(closureCache.snapshot(for: closureA, at: start, displayGrace: true)?.value == "A paid cloud")
        closureCache.clearSession()
        check(closureCache.snapshot(for: closureA, at: start, displayGrace: true) == nil)
        check(closureCache.snapshot(for: key(nil, 0), at: start, displayGrace: true) == nil)
        check(!closureCache.loading(for: pendingBeforeClosure))
        check(!closureCache.failed(for: pendingBeforeClosure))
        check(closureCache.nextRefresh(for: closureA) == nil)
        check(!closureCache.finish(lateA, current: pendingBeforeClosure, value: "late A", at: start))
        let postEraseB = key(b, 0, auto: true, manual: 1)
        let firstB = closureCache.begin(postEraseB, at: start)!
        check(!closureCache.finish(lateA, current: postEraseB, value: "late A replacement", at: start))
        check(closureCache.finish(firstB, current: postEraseB, value: "B verified", at: start))
        check(closureCache.snapshot(for: postEraseB, at: start)?.value == "B verified")
        check(closureCache.snapshot(for: closureA, at: start, displayGrace: true) == nil)
        print("Scoped membership role / cloud refresh policy: \(count)/\(count)")
    }
}
