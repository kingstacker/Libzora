import Foundation

@main enum NativeOfficialCloudStorageTests {
    static func main() throws {
        let checked = Date(timeIntervalSince1970: 2_000_000_000)
        func time(_ seconds: TimeInterval) -> Date { checked.addingTimeInterval(seconds) }
        func wire(_ seconds: TimeInterval) -> Int64 { Int64(time(seconds).timeIntervalSince1970 * 1_000) }

        let dto = """
        {"state":"available","quotaBytes":5000000000,"remainingBytes":3500000000,
         "expiresAtMs":\(wire(60)),"sessionExpiresAtMs":\(wire(100))}
        """
        let value = try JSONDecoder().decode(NativeOfficialCloudStorage.self, from: Data(dto.utf8))
        precondition(value.betaDisplay(at: checked) == .unavailable)
        precondition(value.retention(at: checked) == nil)
        for span in [7.0 * 86400, 30.0 * 86400] {
            let retained = """
            {"state":"expired","quotaBytes":0,"remainingBytes":0,"cloudDataStatus":"readonly",
             "membershipExpiresAtMs":\(wire(0)),"retentionExpiresAtMs":\(wire(span)),
             "sessionExpiresAtMs":\(wire(span + 100))}
            """
            func parse(_ status: String) throws -> NativeOfficialCloudStorage {
                try JSONDecoder().decode(NativeOfficialCloudStorage.self,
                    from: Data(retained.replacingOccurrences(of: "readonly", with: status).utf8))
            }
            let window = try parse("readonly")
            precondition(window.retention(at: time(-1)) == nil)
            precondition(window.retention(at: checked) == .readOnly(time(span)))
            precondition(window.retention(at: time(span - 1)) == .readOnly(time(span)))
            precondition(window.retention(at: time(span)) == .pending)
            precondition(window.retention(at: time(span + 100)) == nil)
            precondition(window.syncDeadline(at: checked, checkedAt: checked) == nil)
            let deleted = try parse("deleted")
            precondition(deleted.retention(at: checked) == .deleted)
        }
        let offerJSON = """
        {"state":"notEnrolled","quotaBytes":0,"remainingBytes":0,"trialEnabled":true,
         "betaState":"unclaimed","trialDays":12,"sessionExpiresAtMs":\(wire(100))}
        """
        let pending = try JSONDecoder().decode(NativeOfficialCloudStorage.self, from: Data(offerJSON.utf8))
        precondition(pending.betaDisplay(at: checked) == .unclaimed)
        precondition(pending.trial(at: checked, checkedAt: checked, eligible: true, activeMembership: false) == .unavailable)
        let invitedJSON = offerJSON.replacingOccurrences(of: "\"trialDays\":12", with: "\"trialDays\":30,\"trialOfferQuotaBytes\":5000000000")
        let invited = try JSONDecoder().decode(NativeOfficialCloudStorage.self, from: Data(invitedJSON.utf8))
        precondition(invited.trial(at: checked, checkedAt: checked, eligible: true, activeMembership: false) == .offer(bytes: 5_000_000_000))
        precondition(invited.syncDeadline(at: checked, checkedAt: checked) == nil)
        precondition(invited.trial(at: time(101), checkedAt: checked, eligible: true, activeMembership: false) == .unavailable)
        let days = NativeOfficialCloudStorage.displayedTrialDays
        precondition(days(nil, false, nil, checked) == 7)
        precondition(days(5, false, nil, checked) == 5)
        precondition(days(31, false, nil, checked) == nil)
        precondition(days(nil, true, pending, checked) == nil)
        precondition(days(12, true, pending, checked) == 12)
        precondition(days(12, true, pending, time(100)) == nil)
        precondition(days(14, true, pending, checked) == nil)
        precondition(days(14, true, nil, checked) == 14)
        precondition(pending.syncDeadline(at: checked, checkedAt: checked) == nil)
        let betaJSON = """
        {"state":"available","quotaBytes":500000000,"remainingBytes":210000000,
         "betaState":"active","betaExpiresAtMs":\(wire(30)),"betaExportUntilMs":\(wire(50)),
         "expiresAtMs":\(wire(30)),"sessionExpiresAtMs":\(wire(120))}
        """
        let beta = try JSONDecoder().decode(NativeOfficialCloudStorage.self, from: Data(betaJSON.utf8))
        precondition(beta.betaDisplay(at: checked) == .active(time(30), time(50)))
        precondition(beta.betaDisplay(at: time(30)) == .readOnly(time(50)))
        precondition(beta.betaDisplay(at: time(50)) == .expired)
        let restricted = try JSONDecoder().decode(NativeOfficialCloudStorage.self,
            from: Data(betaJSON.replacingOccurrences(of: "active", with: "read_only").utf8))
        precondition(restricted.betaDisplay(at: checked) == .readOnly(time(50)))
        let malformed = try JSONDecoder().decode(NativeOfficialCloudStorage.self,
            from: Data(betaJSON.replacingOccurrences(of: "betaExpiresAtMs", with: "absent").utf8))
        precondition(malformed.betaDisplay(at: checked) == .unavailable)
        // A quota-only reply must never unlock the switch, even for paid members.
        precondition(value.syncDeadline(at: checked, checkedAt: checked) == nil)
        for (tier, bytes): (String, Int64) in [("trial", 500_000_000), ("cloud", 5_000_000_000), ("cloud_plus", 20_000_000_000)] {
            let sample = """
            {"state":"available","quotaBytes":\(bytes),"remainingBytes":0,
             "expiresAtMs":\(wire(200)),"sessionExpiresAtMs":\(wire(190)),"plan":"\(tier)",
             "syncOffered":true,"syncUntil":\(wire(180))}
            """
            let grant = try JSONDecoder().decode(NativeOfficialCloudStorage.self, from: Data(sample.utf8))
            precondition(grant.syncDeadline(at: checked, checkedAt: checked) == wire(120))
            precondition(grant.syncDeadline(at: time(120), checkedAt: checked) == nil)
            precondition(grant.syncDeadline(at: time(-1), checkedAt: checked) == nil)
        }
        for (plan, offered, until): (String, Bool, Int64?) in [
            ("lifetime", true, wire(30)), ("cloud", false, wire(30)), ("cloud", true, nil),
            ("trial", true, 0), ("cloud_plus", true, wire(-1))
        ] {
            let denied = NativeOfficialCloudStorage(state: .available, quotaBytes: 500_000_000, remainingBytes: 0,
                expiresAtMs: wire(60), sessionExpiresAtMs: wire(30), plan: plan, syncOffered: offered, syncUntil: until)
            precondition(denied.syncDeadline(at: checked, checkedAt: checked) == nil)
        }
        precondition(value.display(at: checked, checkedAt: checked)
            == .capacity(total: 5_000_000_000, remaining: 3_500_000_000))
        precondition(value.display(at: time(59), checkedAt: checked)
            == .capacity(total: 5_000_000_000, remaining: 3_500_000_000))
        precondition(value.display(at: time(60), checkedAt: checked) == .expired)
        precondition(value.display(at: time(100), checkedAt: checked) == .notApplicable)
        precondition(value.display(at: time(-1), checkedAt: checked) == .stale)
        precondition(value.transitions(after: checked) == [time(60), time(100), time(120)])
        let ample = NativeOfficialCloudStorage(state: .available, quotaBytes: 20_000_000_000,
                                              remainingBytes: 0, expiresAtMs: wire(2_000), sessionExpiresAtMs: wire(3_000))
        precondition(ample.display(at: time(119), checkedAt: checked)
            == .capacity(total: 20_000_000_000, remaining: 0))
        precondition(ample.display(at: time(120), checkedAt: checked) == .stale)

        typealias Model = NativeOfficialCloudStorage
        func assertPaidPlan(_ value: Bool) { precondition(value) }
        for (state, outcome): (Model.State, Model.Display) in [
            (.notEnrolled, .notEnrolled), (.expired, .expired), (.disabled, .disabled),
            (.unavailable, .unavailable), (.notApplicable, .notApplicable)
        ] {
            // Stray wire numeric fields never appear without an affirmative available state.
            let status = Model(state: state, quotaBytes: 5_000_000_000, remainingBytes: 4_000_000_000,
                               expiresAtMs: wire(2_000), sessionExpiresAtMs: wire(3_000))
            precondition(status.display(at: checked, checkedAt: checked) == outcome)
        }
        for (quota, remaining, expires, session) in [
            (Int64(0), Int64(0), wire(60), wire(100)),
            (100, -1, wire(60), wire(100)),
            (100, 101, wire(60), wire(100)),
            (100, 99, 0, wire(100)),
            (100, 99, wire(60), 0)
        ] {
            let malformed = Model(state: .available, quotaBytes: quota, remainingBytes: remaining,
                                  expiresAtMs: expires, sessionExpiresAtMs: session)
            precondition(malformed.display(at: checked, checkedAt: checked) == .unavailable)
        }
        let en = Locale(identifier: "en-US")
        let de = Locale(identifier: "de-DE")
        precondition(Model.formatBytes(5_000_000_000, locale: en) == "5\u{00A0}GB")
        precondition(Model.formatBytes(1_250_000_000, locale: en) == "1.25\u{00A0}GB")
        precondition(Model.formatBytes(1_250_000_000, locale: de) == "1,25\u{00A0}GB")
        precondition(Model.formatBytes(15_500_000, locale: en) == "15.5\u{00A0}MB")
        precondition(Model.formatBytes(0, locale: en) == "0\u{00A0}B")
        let metered = Model.PeriodUsage(periodStartMs: wire(-86_400), periodEndMs: wire(60), measuredSinceMs: wire(-20),
            putRequests: 12, getRequests: 34, headRequests: 5, listRequests: 6, deleteRequests: 7,
            downloadBytes: 9_000_000_000_000, downloadUnlimited: true)
        precondition(metered.totalRequests == 64)
        let largeUsage = Model.PeriodUsage(periodStartMs: wire(-86_400), periodEndMs: wire(60), measuredSinceMs: wire(-20),
            putRequests: .max, getRequests: .max, headRequests: .max, listRequests: .max, deleteRequests: .max,
            downloadBytes: 0, downloadUnlimited: true)
        precondition(largeUsage.totalRequests.formatted(.number.locale(en)) == "46,116,860,184,273,879,035")
        let meteredCloud = Model(state: .available, quotaBytes: 5_000_000_000, remainingBytes: 2_000_000_000,
            expiresAtMs: wire(60), sessionExpiresAtMs: wire(100), usage: metered)
        precondition(meteredCloud.periodUsage(at: checked, checkedAt: checked) == metered)
        precondition(meteredCloud.periodUsage(at: time(60), checkedAt: checked) == nil)
        precondition(meteredCloud.periodUsage(at: time(-1), checkedAt: checked) == nil)
        precondition(value.periodUsage(at: checked, checkedAt: checked) == nil)
        precondition(meteredCloud.periodUsage(at: time(100), checkedAt: checked) == nil)
        let otherPeriod = Model(state: .available, quotaBytes: 5_000_000_000, remainingBytes: 2_000_000_000,
            expiresAtMs: wire(50), sessionExpiresAtMs: wire(100), usage: metered)
        precondition(otherPeriod.periodUsage(at: checked, checkedAt: checked) == nil)
        let nonExpiringUsage = Model.PeriodUsage(periodStartMs: wire(-86_400), periodEndMs: nil, measuredSinceMs: wire(-20),
            putRequests: 2, getRequests: 3, headRequests: 1, listRequests: 1, deleteRequests: 0,
            downloadBytes: 4096, downloadUnlimited: true)
        let nonExpiringCloud = Model(state: .available, quotaBytes: 500_000_000, remainingBytes: 499_000_000,
            expiresAtMs: nil, sessionExpiresAtMs: wire(100), plan: "cloud", syncOffered: true, syncUntil: wire(100),
            usage: nonExpiringUsage, neverExpires: true)
        precondition(nonExpiringCloud.display(at: checked, checkedAt: checked) == .capacity(total: 500_000_000, remaining: 499_000_000))
        precondition(nonExpiringCloud.periodUsage(at: checked, checkedAt: checked) == nonExpiringUsage)
        precondition(nonExpiringCloud.syncDeadline(at: checked, checkedAt: checked) == wire(100))
        let missingExpiryWithoutFlag = Model(state: .available, quotaBytes: 500_000_000, remainingBytes: 499_000_000,
            expiresAtMs: nil, sessionExpiresAtMs: wire(100), plan: "cloud")
        precondition(missingExpiryWithoutFlag.display(at: checked, checkedAt: checked) == .unavailable)
        print("Cloud period usage: scoped expiry, non-expiring cloud, old-server absence, freshness and unlimited download bytes passed")

        let oldDTO = """
        {"state":"notEnrolled","quotaBytes":0,"remainingBytes":0,"sessionExpiresAtMs":\(wire(100))}
        """
        let legacy = try JSONDecoder().decode(Model.self, from: Data(oldDTO.utf8))
        precondition(legacy.trial(at: checked, checkedAt: checked, eligible: true, activeMembership: false) == .unavailable)
        let offer = Model(state: .notEnrolled, quotaBytes: 0, remainingBytes: 0, expiresAtMs: nil,
                          sessionExpiresAtMs: wire(200), trialEnabled: true)
        precondition(offer.trial(at: checked, checkedAt: checked, eligible: true, activeMembership: false)
            == .offer(bytes: 1_000_000_000))
        precondition(offer.trial(at: checked, checkedAt: checked, eligible: false, activeMembership: false) == .notOffered)
        precondition(offer.trial(at: checked, checkedAt: checked, eligible: false, activeMembership: true) == .unavailable)
        precondition(offer.trial(at: time(120), checkedAt: checked, eligible: true, activeMembership: false) == .unavailable)
        precondition(offer.trial(at: time(200), checkedAt: checked, eligible: true, activeMembership: false) == .unavailable)

        let cloudTrial = Model(state: .available, quotaBytes: 500_000_000, remainingBytes: 240_000_000,
                               expiresAtMs: wire(60), sessionExpiresAtMs: wire(200),
                               plan: "trial", trialEnabled: false)
        precondition(cloudTrial.trial(at: checked, checkedAt: checked, eligible: false, activeMembership: false)
            == .active(bytes: 500_000_000, expiresAt: time(60)))
        precondition(cloudTrial.display(at: checked, checkedAt: checked)
            == .capacity(total: 500_000_000, remaining: 240_000_000))
        precondition(cloudTrial.trial(at: time(60), checkedAt: checked, eligible: false, activeMembership: true) == .unavailable)
        precondition(cloudTrial.transitions(after: checked) == [time(60), time(120), time(200)])
        let activeWhenNewClaimsEnabled = Model(state: .available, quotaBytes: 500_000_000, remainingBytes: 240_000_000,
                                              expiresAtMs: wire(60), sessionExpiresAtMs: wire(200),
                                              plan: "trial", trialEnabled: true)
        precondition(activeWhenNewClaimsEnabled.trial(at: time(60), checkedAt: checked,
                                                     eligible: true, activeMembership: false) == .unavailable)
        let paid = Model(state: .available, quotaBytes: 5_000_000_000, remainingBytes: 1_000_000,
                         expiresAtMs: wire(500), sessionExpiresAtMs: wire(600), plan: "cloud", trialEnabled: true)
        precondition(paid.trial(at: checked, checkedAt: checked, eligible: true, activeMembership: true) == .notOffered)
        let disabled = Model(state: .disabled, quotaBytes: 0, remainingBytes: 0, expiresAtMs: nil,
                             sessionExpiresAtMs: wire(200), trialEnabled: true)
        precondition(disabled.trial(at: checked, checkedAt: checked, eligible: true, activeMembership: false) == .unavailable)
        precondition(Model.formatBytes(Model.trialOfferBytes, locale: en) == "1\u{00A0}GB")
        let paidFixture: [String: Any] = [
            "state":"available", "plan":"cloud", "quotaBytes":5_000_000_000 as Int64,
            "usedBytes":1_000_000_000 as Int64, "pendingBytes":500_000_000 as Int64,
            "remainingBytes":3_500_000_000 as Int64, "subscriptionSource":"app_store",
            "expiresAtMs":wire(400), "membershipExpiresAtMs":wire(400), "retentionExpiresAtMs":wire(40 * 86400),
            "sessionExpiresAtMs":wire(300), "cloudDataStatus":"active"
        ]
        func usage(_ overrides: [String: Any] = [:], at moment: Date? = nil, beta: Bool = false) throws -> Model.PaidUsage? {
            let data = try JSONSerialization.data(withJSONObject: paidFixture.merging(overrides, uniquingKeysWith: { _, new in new }))
            return try JSONDecoder().decode(Model.self, from: data).paidUsage(at: moment ?? checked, checkedAt: checked, fullBeta: beta)
        }
        func plan(_ overrides: [String: Any] = [:], at moment: Date? = nil, beta: Bool = true) throws -> Model.PaidPlan? {
            let data = try JSONSerialization.data(withJSONObject: paidFixture.merging(overrides, uniquingKeysWith: { _, new in new }))
            return try JSONDecoder().decode(Model.self, from: data).paidPlan(at: moment ?? checked, checkedAt: checked, fullBeta: beta)
        }
        let betaBasic: [String: Any] = ["subscriptionSource": "app_store_sandbox", "quotaBytes": 500_000_000,
                                         "remainingBytes": 500_000_000, "usedBytes": 0, "pendingBytes": 0]
        assertPaidPlan(try plan(betaBasic) == .cloud)
        assertPaidPlan(try usage(betaBasic, beta: true)?.quotaBytes == 500_000_000)
        let betaPlus = betaBasic.merging(["plan": "cloud_plus"], uniquingKeysWith: { _, new in new })
        assertPaidPlan(try plan(betaPlus) == .cloudPlus)
        assertPaidPlan(try usage(betaPlus, beta: true)?.quotaBytes == 500_000_000)
        assertPaidPlan(try plan(betaBasic, beta: false) == nil)
        assertPaidPlan(try plan(beta: false) == .cloud)
        assertPaidPlan(try plan(["subscriptionSource": NSNull()]) == nil)
        assertPaidPlan(try plan(["subscriptionSource": "admin"]) == nil)
        assertPaidPlan(try plan(["subscriptionSource": "app_store_sandbox", "plan": "trial"]) == nil)
        assertPaidPlan(try plan(betaBasic.merging(["cloudDataStatus": "readonly"], uniquingKeysWith: { _, new in new })) == nil)
        assertPaidPlan(try plan(betaBasic, at: time(120)) == nil)
        assertPaidPlan(try plan(betaBasic.merging(["expiresAtMs": wire(1), "membershipExpiresAtMs": wire(1)], uniquingKeysWith: { _, new in new }), at: time(1)) == nil)
        func pendingStatus(_ fields: [String: Any] = [:], at moment: Date? = nil, beta: Bool = true) throws -> Date? {
            let data = try JSONSerialization.data(withJSONObject: paidFixture.merging(betaBasic, uniquingKeysWith: { _, new in new })
                .merging(fields, uniquingKeysWith: { _, new in new }))
            return try JSONDecoder().decode(Model.self, from: data)
                .pendingUpgradeDeadline(at: moment ?? checked, checkedAt: checked, fullBeta: beta)
        }
        assertPaidPlan(try pendingStatus() == nil)
        assertPaidPlan(try pendingStatus(["pendingUpgradeExpiresAtMs": wire(40)]) == time(40))
        assertPaidPlan(try pendingStatus(["pendingUpgradeExpiresAtMs": wire(40)], at: time(40)) == nil)
        assertPaidPlan(try pendingStatus(["pendingUpgradeExpiresAtMs": wire(40)], beta: false) == nil)
        assertPaidPlan(try pendingStatus(["pendingUpgradeExpiresAtMs": wire(40), "plan": "cloud_plus"]) == nil)
        assertPaidPlan(try pendingStatus(["pendingUpgradeExpiresAtMs": wire(40), "subscriptionSource": "admin"]) == nil)
        assertPaidPlan(try pendingStatus(["pendingUpgradeExpiresAtMs": wire(40), "cloudDataStatus": "readonly"]) == nil)
        assertPaidPlan(try pendingStatus(["pendingUpgradeExpiresAtMs": wire(1201)]) == nil)
        assertPaidPlan(try pendingStatus(["pendingUpgradeExpiresAtMs": wire(80), "sessionExpiresAtMs": wire(2)], at: time(2)) == nil)
        print("Old snapshots and optional server upgrade hint: 9 assertions passed")
        precondition(legacy.knowsSubscriptionState(at: checked, checkedAt: checked))
        precondition(!disabled.knowsSubscriptionState(at: checked, checkedAt: checked))
        precondition(!legacy.knowsSubscriptionState(at: time(100), checkedAt: checked))

        var paidUsageChecks = 0
        func check(_ condition: Bool) { precondition(condition); paidUsageChecks += 1 }
        let ordinary = try usage()
        check(ordinary?.usedBytes == 1_000_000_000 && ordinary?.remainingBytes == 3_500_000_000)
        check(ordinary?.usedFraction == 0.2 && ordinary?.reservedFraction == 0.1)
        let empty = try usage(["usedBytes":0, "pendingBytes":0, "remainingBytes":5_000_000_000 as Int64])
        check(empty?.usedFraction == 0 && empty?.reservedFraction == 0 && empty?.remainingBytes == 5_000_000_000)
        let over = try usage(["usedBytes":Int64.max, "pendingBytes":Int64.max, "remainingBytes":0])
        check(over?.usedFraction == 1 && over?.reservedFraction == 0 && over?.remainingBytes == 0 && over?.usedBytes == Int64.max)
        check(ordinary?.isOverQuota == false && over?.isOverQuota == true)
        let reserved = try usage(["pendingBytes":Int64.max, "remainingBytes":0])
        check(reserved?.usedFraction == 0.2 && reserved?.reservedFraction == 0.8 && reserved?.remainingBytes == 0)
        let plus = try usage(["plan":"cloud_plus", "quotaBytes":20_000_000_000 as Int64, "remainingBytes":18_500_000_000 as Int64])
        check(plus?.quotaBytes == 20_000_000_000 && plus?.remainingBytes == 18_500_000_000)
        check(try usage(["subscriptionSource":"app_store_sandbox"], beta: true) != nil)
        check(try usage(["subscriptionSource":"app_store_sandbox"]) == nil)
        check(try usage(beta: true) == nil)
        check(try usage(at: time(-1)) == nil)
        check(try usage(at: time(119)) != nil)
        check(try usage(at: time(120)) == nil)
        check(try usage(["expiresAtMs":wire(5), "membershipExpiresAtMs":wire(5)], at: time(5)) == nil)
        check(try usage(["sessionExpiresAtMs":wire(5)], at: time(5)) == nil)
        for invalid: [String: Any] in [
            ["subscriptionSource":NSNull()], ["subscriptionSource":"admin"], ["subscriptionSource":"icloud"],
            ["subscriptionSource":"verified_analytics"], ["usedBytes":NSNull()], ["pendingBytes":NSNull()],
            ["cloudDataStatus":"readonly"], ["cloudDataStatus":"deleted"], ["cloudDataStatus":NSNull()],
            ["plan":"trial", "quotaBytes":500_000_000, "remainingBytes":0],
            ["plan":"free"], ["plan":"lifetime"], ["quotaBytes":0, "remainingBytes":0],
            ["usedBytes":-1], ["pendingBytes":-1], ["remainingBytes":4_000_000_000 as Int64],
            ["membershipExpiresAtMs":wire(399)], ["state":"unavailable"], ["state":"disabled"]
        ] {
            check(try usage(invalid) == nil)
        }
        print("Verified official-cloud paid usage card fixtures passed: \(paidUsageChecks)")
        let accountDTO = try JSONDecoder().decode(Model.self, from: JSONSerialization.data(withJSONObject:
            paidFixture.merging(["subscriptionSource": "app_store_sandbox", "quotaBytes": 500_000_000,
                "remainingBytes": 500_000_000, "usedBytes": 0, "pendingBytes": 0,
                "expiresAtMs": wire(310), "membershipExpiresAtMs": wire(310), "sessionExpiresAtMs": wire(500),
                "syncOffered": true, "syncUntil": wire(450)], uniquingKeysWith: { _, new in new })))
        precondition(accountDTO.paidPlan(at: time(299), checkedAt: checked, fullBeta: true, accountPresentation: true) == .cloud)
        precondition(accountDTO.paidUsage(at: time(300), checkedAt: checked, fullBeta: true, accountPresentation: true)?.quotaBytes == 500_000_000)
        precondition(accountDTO.paidPlan(at: time(310), checkedAt: checked, fullBeta: true, accountPresentation: true) == nil)
        precondition(!accountDTO.knowsSubscriptionState(at: time(310), checkedAt: checked, accountPresentation: true))
        precondition(accountDTO.syncDeadline(at: time(119), checkedAt: checked) == wire(120))
        precondition(accountDTO.syncDeadline(at: time(120), checkedAt: checked) == nil)
        precondition(accountDTO.paidPlan(at: time(121), checkedAt: checked, fullBeta: true) == nil)
        func renewal(_ fields: [String: Any]) throws -> Model.SubscriptionRenewalStatus? {
            let data = try JSONSerialization.data(withJSONObject: paidFixture.merging([
                "subscriptionSource": "app_store_sandbox", "quotaBytes": 500_000_000,
                "remainingBytes": 500_000_000, "usedBytes": 0, "pendingBytes": 0,
                "expiresAtMs": wire(310), "membershipExpiresAtMs": wire(310), "sessionExpiresAtMs": wire(500)
            ], uniquingKeysWith: { _, new in new }).merging(fields, uniquingKeysWith: { _, new in new }))
            return try JSONDecoder().decode(Model.self, from: data)
                .subscriptionRenewalStatus(at: checked, checkedAt: checked, fullBeta: true, accountPresentation: true)
        }
        let noneRenewal = try renewal([:])
        let autoRenewal = try renewal(["subscriptionAutoRenew": true])
        let cancelledRenewal = try renewal(["subscriptionAutoRenew": false])
        let graceRenewal = try renewal(["subscriptionAutoRenew": false, "subscriptionInGracePeriod": true])
        precondition(noneRenewal == nil)
        precondition(autoRenewal == .autoRenewing)
        precondition(cancelledRenewal == .cancelled(time(310)))
        precondition(graceRenewal == .gracePeriod(time(310)))

        let billingRetryModel = try JSONDecoder().decode(Model.self, from: JSONSerialization.data(withJSONObject: [
            "state": "expired", "quotaBytes": 0, "remainingBytes": 0, "sessionExpiresAtMs": wire(500),
            "subscriptionInBillingRetry": true
        ]))
        precondition(billingRetryModel.paidPlan(at: checked, checkedAt: checked, fullBeta: true, accountPresentation: true) == nil)
        precondition(billingRetryModel.syncDeadline(at: checked, checkedAt: checked) == nil)
        precondition(billingRetryModel.subscriptionRenewalStatus(at: checked, checkedAt: checked, fullBeta: true, accountPresentation: true) == .billingRetry)
        precondition(billingRetryModel.subscriptionRenewalStatus(at: time(319), checkedAt: checked, fullBeta: true, accountPresentation: true) == .billingRetry)
        precondition(billingRetryModel.subscriptionRenewalStatus(at: time(320), checkedAt: checked, fullBeta: true, accountPresentation: true) == nil)
        precondition(Model.formatBusyProgressDetail(progress: 0.25, completedBytes: 12_500_000, totalBytes: 50_000_000, locale: en) == "12.5\u{00A0}MB / 50\u{00A0}MB · 25%")
        precondition(Model.formatBusyProgressDetail(progress: 1.4, completedBytes: 60_000_000, totalBytes: 50_000_000, locale: en) == "50\u{00A0}MB / 50\u{00A0}MB · 100%")
        precondition(Model.formatBusyProgressDetail(progress: -0.2, completedBytes: nil, totalBytes: nil, locale: en) == "0%")
        precondition(Model.formatBusyProgressDetail(progress: .nan, completedBytes: 100, totalBytes: 0, locale: en) == "0%")
        let activeModel = try JSONDecoder().decode(Model.self, from: JSONSerialization.data(withJSONObject: [
            "state": "available", "quotaBytes": 500_000_000 as Int64, "remainingBytes": 350_000_000 as Int64,
            "usedBytes": 100_000_000 as Int64, "pendingBytes": 50_000_000 as Int64,
            "expiresAtMs": wire(310), "sessionExpiresAtMs": wire(500), "plan": "trial"
        ]))
        let activeSummary = activeModel.activeQuotaSummary(at: checked, checkedAt: checked, accountPresentation: true)
        precondition(activeSummary == .init(usedBytes: 100_000_000, remainingBytes: 350_000_000, quotaBytes: 500_000_000, pendingBytes: 50_000_000))
        precondition(activeSummary?.usedFraction == 0.2 && activeSummary?.reservedFraction == 0.1 && activeSummary?.isOverQuota == false)
        precondition(activeModel.retainedUsedBytes(at: checked) == nil)
        let retainedModel = try JSONDecoder().decode(Model.self, from: JSONSerialization.data(withJSONObject: [
            "state": "expired", "quotaBytes": 0, "remainingBytes": 0, "usedBytes": 42_500_000 as Int64,
            "cloudDataStatus": "readonly", "membershipExpiresAtMs": wire(0), "retentionExpiresAtMs": wire(7 * 86400),
            "sessionExpiresAtMs": wire(500)
        ]))
        precondition(retainedModel.activeQuotaSummary(at: checked, checkedAt: checked, accountPresentation: true) == nil)
        precondition(retainedModel.retainedUsedBytes(at: checked) == 42_500_000)
        print("5-minute account presentation plus short no-flash grace cannot extend Cloud entitlement or sync authorization.")
        print("Official cloud space and sync authorization assertions passed (quota, trial capability, offer and active state, expiry, freshness and units)")
    }
}
