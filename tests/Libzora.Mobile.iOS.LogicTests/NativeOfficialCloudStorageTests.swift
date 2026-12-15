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
        precondition(pending.trial(at: checked, checkedAt: checked, eligible: true, activeMembership: false) == .offer(bytes: 500_000_000))
        let days = NativeOfficialCloudStorage.displayedTrialDays
        precondition(days(nil, false, nil, checked) == 7)
        precondition(days(5, false, nil, checked) == 5)
        precondition(days(31, false, nil, checked) == nil)
        precondition(days(nil, true, pending, checked) == nil)
        precondition(days(12, true, pending, checked) == 12)
        precondition(days(12, true, pending, time(100)) == nil)
        precondition(days(14, true, pending, checked) == nil)
        precondition(days(14, true, nil, checked) == nil)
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
        let oldDTO = """
        {"state":"notEnrolled","quotaBytes":0,"remainingBytes":0,"sessionExpiresAtMs":\(wire(100))}
        """
        let legacy = try JSONDecoder().decode(Model.self, from: Data(oldDTO.utf8))
        precondition(legacy.trial(at: checked, checkedAt: checked, eligible: true, activeMembership: false) == .unavailable)
        let offer = Model(state: .notEnrolled, quotaBytes: 0, remainingBytes: 0, expiresAtMs: nil,
                          sessionExpiresAtMs: wire(200), trialEnabled: true)
        precondition(offer.trial(at: checked, checkedAt: checked, eligible: true, activeMembership: false)
            == .offer(bytes: 500_000_000))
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
        precondition(Model.formatBytes(Model.trialOfferBytes, locale: en) == "500\u{00A0}MB")
        print("Official cloud space and sync authorization assertions passed (quota, trial capability, offer and active state, expiry, freshness and units)")
    }
}
