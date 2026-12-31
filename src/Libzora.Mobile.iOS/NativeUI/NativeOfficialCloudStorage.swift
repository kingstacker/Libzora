import Foundation

/// A display-only snapshot; the bridge and server enforce account ownership.
struct NativeOfficialCloudStorage: Decodable, Equatable {
    enum State: String, Decodable, Equatable {
        case available, notEnrolled, expired, disabled, unavailable, notApplicable
    }

    enum Display: Equatable {
        case capacity(total: Int64, remaining: Int64)
        case notEnrolled, expired, disabled, unavailable, notApplicable, stale
    }

    enum TrialPresentation: Equatable {
        case notOffered, unavailable
        case offer(bytes: Int64)
        case active(bytes: Int64, expiresAt: Date)

        var capacity: Int64? {
            switch self {
            case .offer(let bytes), .active(let bytes, _): return bytes
            case .notOffered, .unavailable: return nil
            }
        }
    }

    /// Legacy standard offers only. Invited Beta quota must come from the server.
    static let trialOfferBytes: Int64 = 1_000_000_000
    static let internationalRegion = 1

    struct PeriodUsage: Decodable, Equatable {
        let periodStartMs: Int64
        let periodEndMs: Int64?
        let measuredSinceMs: Int64
        let putRequests, getRequests, headRequests, listRequests, deleteRequests, downloadBytes: Int64
        let downloadUnlimited: Bool
        var incompleteDownloads: Int64? = nil

        var totalRequests: Decimal {
            Decimal(putRequests) + Decimal(getRequests) + Decimal(headRequests)
                + Decimal(listRequests) + Decimal(deleteRequests)
        }
    }

    let usage: PeriodUsage?
    let state: State
    let quotaBytes: Int64
    let remainingBytes: Int64
    let usedBytes: Int64?
    let pendingBytes: Int64?
    let neverExpires: Bool?
    /// Only explicit evidence for the effective quota, never derived from plan, size or retention.
    let subscriptionSource: String?
    let subscriptionAutoRenew: Bool?
    let subscriptionInGracePeriod: Bool?
    let subscriptionInBillingRetry: Bool?
    let pendingUpgradeExpiresAtMs: Int64?
    let expiresAtMs: Int64?
    let sessionExpiresAtMs: Int64?
    let plan: String?
    let trialEnabled: Bool?
    let trialOfferQuotaBytes: Int64?
    let paidPlanQuotas: [String: Int64]?
    // Present only on the sync page's scoped, device-checked status response.
    let syncOffered: Bool?
    let syncUntil: Int64?
    let trialDays: Int?
    let betaState: String?
    let betaExpiresAtMs: Int64?
    let betaExportUntilMs: Int64?
    let cloudDataStatus: String?
    let membershipExpiresAtMs: Int64?
    let retentionExpiresAtMs: Int64?

    enum Retention: Equatable {
        case readOnly(Date), pending, deleted
    }

    // Server confirms deletion, never the device clock. A late view can
    // disable an action but cannot acquire new access or delete anything.
    func retention(at now: Date) -> Retention? {
        guard let session = Self.date(sessionExpiresAtMs), now < session else { return nil }
        switch cloudDataStatus {
        case "deleted": return .deleted
        case "deletion_pending": return .pending
        case "readonly", "active":
            guard let expiry = Self.date(membershipExpiresAtMs), let end = Self.date(retentionExpiresAtMs),
                  expiry < end, now >= expiry else { return nil }
            return now < end ? .readOnly(end) : .pending
        default: return nil
        }
    }

    enum BetaDisplay: Equatable {
        case internalAccount, unclaimed, unavailable, active(Date, Date), readOnly(Date), expired
    }

    /// Only legacy production services have a documented default. A missing
    /// Beta field or a stale offer must not silently select the legacy term.
    static func displayedTrialDays(_ advertised: Int?, fullBeta: Bool, access: Self?, at now: Date) -> Int? {
        if !fullBeta && advertised == nil { return 7 }
        guard let advertised, (1...30).contains(advertised) else { return nil }
        if fullBeta, let access, access.betaState != nil {
            guard access.trialDays == advertised else { return nil }
            switch access.betaDisplay(at: now) {
            case .internalAccount, .unclaimed: break
            default: return nil
            }
        }
        return advertised
    }

    func betaDisplay(at now: Date) -> BetaDisplay {
        if betaState == "expired" { return .expired }
        guard let session = Self.date(sessionExpiresAtMs), now < session else { return .unavailable }
        if betaState == "internal" { return .internalAccount }
        if betaState == "unclaimed", let trialDays, (1...30).contains(trialDays),
           betaExpiresAtMs == nil, betaExportUntilMs == nil { return .unclaimed }
        guard betaState == "active" || betaState == "read_only",
              let expires = Self.date(betaExpiresAtMs), let end = Self.date(betaExportUntilMs),
              expires < end else { return .unavailable }
        if now >= end { return .expired }
        return now >= expires || betaState == "read_only" ? .readOnly(end) : .active(expires, end)
    }

    init(state: State, quotaBytes: Int64, remainingBytes: Int64, expiresAtMs: Int64?, sessionExpiresAtMs: Int64?,
         plan: String? = nil, trialEnabled: Bool? = nil, syncOffered: Bool? = nil, syncUntil: Int64? = nil,
         usedBytes: Int64? = nil, pendingBytes: Int64? = nil, subscriptionSource: String? = nil,
         trialOfferQuotaBytes: Int64? = nil, paidPlanQuotas: [String: Int64]? = nil, pendingUpgradeExpiresAtMs: Int64? = nil,
         subscriptionInBillingRetry: Bool? = nil, usage: PeriodUsage? = nil, neverExpires: Bool? = nil) {
        self.usage = usage
        self.state = state
        self.quotaBytes = quotaBytes
        self.remainingBytes = remainingBytes
        self.usedBytes = usedBytes
        self.pendingBytes = pendingBytes
        self.neverExpires = neverExpires
        self.subscriptionSource = subscriptionSource
        self.subscriptionAutoRenew = nil
        self.subscriptionInGracePeriod = nil
        self.subscriptionInBillingRetry = subscriptionInBillingRetry
        self.expiresAtMs = expiresAtMs
        self.sessionExpiresAtMs = sessionExpiresAtMs
        self.plan = plan
        self.trialEnabled = trialEnabled
        self.trialOfferQuotaBytes = trialOfferQuotaBytes
        self.paidPlanQuotas = paidPlanQuotas
        self.pendingUpgradeExpiresAtMs = pendingUpgradeExpiresAtMs
        self.syncOffered = syncOffered
        self.syncUntil = syncUntil
        self.trialDays = nil
        self.betaState = nil
        self.betaExpiresAtMs = nil
        self.betaExportUntilMs = nil
        self.cloudDataStatus = nil
        self.membershipExpiresAtMs = nil
        self.retentionExpiresAtMs = nil
    }

    static let freshness: TimeInterval = 120

    /// Official access is distinct from self-hosted membership. Never reuse a
    /// zero/lifetime deadline or a quota-only reply as a cloud storage grant.
    func syncDeadline(at now: Date, checkedAt: Date) -> Int64? {
        guard syncOffered == true, let syncUntil, syncUntil > 0,
              let sessionExpiresAtMs,
              case .capacity = display(at: now, checkedAt: checkedAt),
              let plan, ["trial", "cloud", "cloud_plus"].contains(plan) else { return nil }
        var end = min(syncUntil, sessionExpiresAtMs,
                      Int64(checkedAt.addingTimeInterval(Self.freshness).timeIntervalSince1970 * 1000))
        if neverExpires != true {
            guard let expiresAtMs else { return nil }
            end = min(end, expiresAtMs)
        }
        return Double(end) > now.timeIntervalSince1970 * 1000 ? end : nil
    }

    var actualAccountEnd: Date? { state == .available ? Self.date(expiresAtMs) : nil }

    func transitions(after checkedAt: Date, accountPresentation: Bool = false) -> [Date] {
        let freshnessEnd = checkedAt.addingTimeInterval(
            accountPresentation ? NativeAccountPresentationCache.displayAge : Self.freshness)
        return Set([freshnessEnd, Self.date(expiresAtMs), Self.date(sessionExpiresAtMs),
                    Self.date(betaExpiresAtMs), Self.date(betaExportUntilMs),
                    Self.date(membershipExpiresAtMs), Self.date(retentionExpiresAtMs)]
            .compactMap { $0 }.filter { $0 > checkedAt }).sorted()
    }

    func planQuotas(at now: Date, checkedAt: Date) -> [String: Int64] {
        guard state == .available || state == .notEnrolled || state == .expired,
              let end = Self.date(sessionExpiresAtMs), now < end, now >= checkedAt,
              now < checkedAt.addingTimeInterval(Self.freshness), let paidPlanQuotas, paidPlanQuotas.count == 2,
              let basic = paidPlanQuotas["cloud"], let plus = paidPlanQuotas["cloud_plus"],
              basic > 0, plus > 0 else { return [:] }
        return ["cloud": basic, "cloud_plus": plus]
    }

    func display(at now: Date, checkedAt: Date, accountPresentation: Bool = false) -> Display {
        if state == .notApplicable { return .notApplicable }
        if let sessionEnd = Self.date(sessionExpiresAtMs), sessionEnd <= now { return .notApplicable }
        guard now >= checkedAt else { return .stale }
        if state == .available, let end = Self.date(expiresAtMs), end <= now { return .expired }
        let maximumAge = accountPresentation ? NativeAccountPresentationCache.displayAge : Self.freshness
        guard now < checkedAt.addingTimeInterval(maximumAge) else { return .stale }

        switch state {
        case .available:
            let nonExpiring = neverExpires == true && expiresAtMs == nil
            guard quotaBytes > 0, (0...quotaBytes).contains(remainingBytes),
                  (nonExpiring || Self.date(expiresAtMs) != nil), Self.date(sessionExpiresAtMs) != nil
            else { return .unavailable }
            return .capacity(total: quotaBytes, remaining: remainingBytes)
        case .notEnrolled: return .notEnrolled
        case .expired: return .expired
        case .disabled: return .disabled
        case .unavailable: return .unavailable
        case .notApplicable: return .notApplicable
        }
    }

    func periodUsage(at now: Date, checkedAt: Date) -> PeriodUsage? {
        let skewMs = now.addingTimeInterval(300).timeIntervalSince1970 * 1000
        let nonExpiring = neverExpires == true && expiresAtMs == nil
        guard case .capacity = display(at: now, checkedAt: checkedAt, accountPresentation: true),
              let usage, usage.periodStartMs > 0,
              Double(usage.periodStartMs) <= skewMs,
              usage.measuredSinceMs >= usage.periodStartMs,
              Double(usage.measuredSinceMs) <= skewMs,
              usage.putRequests >= 0, usage.getRequests >= 0, usage.headRequests >= 0,
              usage.listRequests >= 0, usage.deleteRequests >= 0, usage.downloadBytes >= 0,
              usage.downloadUnlimited, (usage.incompleteDownloads ?? 0) >= 0 else { return nil }
        if nonExpiring {
            return usage.periodEndMs == nil ? usage : nil
        }
        guard let end = usage.periodEndMs, usage.periodStartMs < end, end == expiresAtMs,
              usage.measuredSinceMs <= end else { return nil }
        return usage
    }

    enum PaidPlan: String {
        case cloud, cloudPlus = "cloud_plus"
        var name: String { self == .cloud ? "Cloud" : "Cloud Plus" }
    }

    /// Account presentation, not an activation or an inference from display quota.
    /// Older servers may not attach retention metadata to active subscriptions;
    /// the source itself is withheld by the server for inactive/read-only grants.
    func paidPlan(at now: Date, checkedAt: Date, fullBeta: Bool, accountPresentation: Bool = false) -> PaidPlan? {
        guard subscriptionSource == (fullBeta ? "app_store_sandbox" : "app_store"),
              let plan, let paid = PaidPlan(rawValue: plan),
              cloudDataStatus == nil || cloudDataStatus == "active",
              membershipExpiresAtMs == nil || membershipExpiresAtMs == expiresAtMs,
              case .capacity = display(at: now, checkedAt: checkedAt, accountPresentation: accountPresentation) else { return nil }
        return paid
    }

    enum SubscriptionRenewalStatus: Equatable {
        case autoRenewing, cancelled(Date), gracePeriod(Date), billingRetry
    }

    func isSubscriptionInBillingRetry(at now: Date, checkedAt: Date, fullBeta: Bool,
                                      accountPresentation: Bool = false) -> Bool {
        guard subscriptionInBillingRetry == true,
              paidPlan(at: now, checkedAt: checkedAt, fullBeta: fullBeta, accountPresentation: accountPresentation) == nil,
              knowsSubscriptionState(at: now, checkedAt: checkedAt, accountPresentation: accountPresentation) else { return false }
        return true
    }

    func subscriptionRenewalStatus(at now: Date, checkedAt: Date, fullBeta: Bool,
                                   accountPresentation: Bool = false) -> SubscriptionRenewalStatus? {
        if paidPlan(at: now, checkedAt: checkedAt, fullBeta: fullBeta, accountPresentation: accountPresentation) != nil {
            guard let expires = Self.date(expiresAtMs) else { return nil }
            if subscriptionInGracePeriod == true { return .gracePeriod(expires) }
            if subscriptionAutoRenew == false { return .cancelled(expires) }
            if subscriptionAutoRenew == true { return .autoRenewing }
            return nil
        }
        return isSubscriptionInBillingRetry(at: now, checkedAt: checkedAt, fullBeta: fullBeta, accountPresentation: accountPresentation)
            ? .billingRetry : nil
    }

    func pendingUpgradeDeadline(at now: Date, checkedAt: Date, fullBeta: Bool) -> Date? {
        guard fullBeta, paidPlan(at: now, checkedAt: checkedAt, fullBeta: true, accountPresentation: true) == .cloud,
              let deadline = Self.date(pendingUpgradeExpiresAtMs), now < deadline,
              deadline <= checkedAt.addingTimeInterval(20 * 60) else { return nil }
        return deadline
    }

    /// Do not label a signed-in account Free during a missing or failed read.
    func knowsSubscriptionState(at now: Date, checkedAt: Date, accountPresentation: Bool = false) -> Bool {
        let maxAge = accountPresentation ? NativeAccountPresentationCache.displayAge : Self.freshness
        guard let session = Self.date(sessionExpiresAtMs), now < session,
              now >= checkedAt, now < checkedAt.addingTimeInterval(maxAge) else { return false }
        // A formerly active period ending locally proves only that the old
        // period ended, not that the provider did not renew it.
        if accountPresentation, let end = actualAccountEnd, now >= end { return false }
        switch display(at: now, checkedAt: checkedAt, accountPresentation: accountPresentation) {
        case .capacity, .notEnrolled, .expired: return true
        default: return false
        }
    }

    struct PaidUsage: Equatable {
        let usedBytes: Int64
        let remainingBytes: Int64
        let quotaBytes: Int64
        let pendingBytes: Int64

        var isOverQuota: Bool { usedBytes > quotaBytes }
        var usedFraction: Double { min(1, Double(usedBytes) / Double(quotaBytes)) }
        var reservedFraction: Double {
            min(1 - usedFraction, Double(pendingBytes) / Double(quotaBytes))
        }
    }

    struct QuotaSummary: Equatable {
        let usedBytes: Int64
        let remainingBytes: Int64
        let quotaBytes: Int64
        let pendingBytes: Int64

        var isOverQuota: Bool { usedBytes > quotaBytes }
        var usedFraction: Double { quotaBytes > 0 ? min(1, max(0, Double(usedBytes) / Double(quotaBytes))) : 0 }
        var reservedFraction: Double {
            guard quotaBytes > 0, !isOverQuota else { return 0 }
            return min(1 - usedFraction, max(0, Double(pendingBytes) / Double(quotaBytes)))
        }
    }

    func activeQuotaSummary(at now: Date, checkedAt: Date, accountPresentation: Bool = false) -> QuotaSummary? {
        guard case .capacity(let total, let remaining) = display(at: now, checkedAt: checkedAt, accountPresentation: accountPresentation),
              total > 0 else { return nil }
        let pending = max(0, pendingBytes ?? 0)
        let used = usedBytes.map { max(0, $0) } ?? max(0, total - remaining - pending)
        return .init(usedBytes: used, remainingBytes: remaining, quotaBytes: total, pendingBytes: pending)
    }

    func retainedUsedBytes(at now: Date) -> Int64? {
        guard retention(at: now) != nil, let usedBytes, usedBytes >= 0 else { return nil }
        return usedBytes
    }

    // Use an actual observed usage count. Remaining already accounts for
    // outstanding reservations, so subtracting it from quota is not "used."
    func paidUsage(at now: Date, checkedAt: Date, fullBeta: Bool, accountPresentation: Bool = false) -> PaidUsage? {
        guard paidPlan(at: now, checkedAt: checkedAt, fullBeta: fullBeta, accountPresentation: accountPresentation) != nil,
              cloudDataStatus == "active", let membershipExpiresAtMs, membershipExpiresAtMs == expiresAtMs,
              case .capacity(let total, let remaining) = display(at: now, checkedAt: checkedAt, accountPresentation: accountPresentation),
              let usedBytes, usedBytes >= 0, let pendingBytes, pendingBytes >= 0,
              remaining == max(0, max(0, total - usedBytes) - pendingBytes) else { return nil }
        return .init(usedBytes: usedBytes, remainingBytes: remaining, quotaBytes: total, pendingBytes: pendingBytes)
    }

    func trial(at now: Date, checkedAt: Date, eligible: Bool, activeMembership: Bool, accountPresentation: Bool = false) -> TrialPresentation {
        let fallback: TrialPresentation = eligible || activeMembership ? .unavailable : .notOffered
        switch display(at: now, checkedAt: checkedAt, accountPresentation: accountPresentation) {
        case .capacity(let total, _):
            guard plan == "trial", let expiresAt = Self.date(expiresAtMs) else {
                return .notOffered // A current paid tier wins; no additive trial quota.
            }
            return .active(bytes: total, expiresAt: expiresAt)
        case .notEnrolled, .expired:
            // A locally timed-out active snapshot cannot become a fresh offer.
            guard state != .available, eligible, trialEnabled == true, let sessionEnd = Self.date(sessionExpiresAtMs),
                  sessionEnd > now else { return fallback }
            let advertised = trialOfferQuotaBytes.flatMap { $0 > 0 ? $0 : nil }
            if betaState == "unclaimed" && advertised == nil { return .unavailable }
            let bytes = advertised ?? Self.trialOfferBytes
            return .offer(bytes: bytes)
        case .disabled, .unavailable, .stale, .notApplicable:
            return fallback
        }
    }

    static func formatExpiry(_ expiry: Date, locale: Locale) -> String {
        let formatter = DateFormatter()
        formatter.locale = locale
        formatter.timeZone = .autoupdatingCurrent
        formatter.dateStyle = .medium
        formatter.timeStyle = .short
        return formatter.string(from: expiry)
    }

    /// The official capacity contract uses decimal GB, not GiB; use the
    /// user's selected UI locale for separators and keep units unambiguous.
    static func formatBytes(_ bytes: Int64, locale: Locale) -> String {
        let units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"]
        var amount = Double(max(0, bytes))
        var index = 0
        while amount >= 1_000, index < units.count - 1 {
            amount /= 1_000
            index += 1
        }
        let formatter = NumberFormatter()
        formatter.locale = locale
        formatter.numberStyle = .decimal
        formatter.maximumFractionDigits = index == 0 ? 0 : 2
        let number = formatter.string(from: NSNumber(value: amount)) ?? String(amount)
        return number + "\u{00A0}" + units[index]
    }

    static func formatBusyProgressDetail(progress: Double, completedBytes: Int64?, totalBytes: Int64?, locale: Locale) -> String {
        let clamped = progress.isFinite ? min(1, max(0, progress)) : 0
        let percent = "\(Int((clamped * 100).rounded()))%"
        if let total = totalBytes, total > 0, let completed = completedBytes {
            let shown = min(max(0, completed), total)
            return "\(formatBytes(shown, locale: locale)) / \(formatBytes(total, locale: locale)) · \(percent)"
        }
        return percent
    }

    private static func date(_ milliseconds: Int64?) -> Date? {
        guard let milliseconds, milliseconds > 0 else { return nil }
        return Date(timeIntervalSince1970: Double(milliseconds) / 1_000)
    }
}


struct NativeOfficialCloudStorageObservation {
    let value: NativeOfficialCloudStorage
    let receivedAt: Date

    var redrawDates: [Date] { [receivedAt] + value.transitions(after: receivedAt) }
    var accountRedrawDates: [Date] { [receivedAt] + value.transitions(after: receivedAt, accountPresentation: true) }
}
