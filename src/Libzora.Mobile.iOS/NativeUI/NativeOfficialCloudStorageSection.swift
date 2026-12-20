import SwiftUI

/// Shown only in the signed-in international account page. No disk cache,
/// subscription action, or data from a self-hosted/iCloud provider.
struct NativeOfficialCloudStorageSection: View {
    let observation: NativeOfficialCloudStorageObservation?
    let loading: Bool
    let failed: Bool
    let refresh: () -> Void
    var accountPresentation = false
    @Environment(\.dynamicTypeSize) private var textSize

    var body: some View {
        Section(L("官方云空间")) {
            if let observation {
                TimelineView(.explicit(accountPresentation ? observation.accountRedrawDates : observation.redrawDates)) { _ in
                    let now = Date()
                    status(observation.value.display(at: now, checkedAt: observation.receivedAt, accountPresentation: accountPresentation),
                           trial: observation.value.trial(at: now, checkedAt: observation.receivedAt,
                                                          eligible: false, activeMembership: false, accountPresentation: accountPresentation))
                }
            } else if loading {
                ProgressView(L("正在读取官方云空间…"))
                    .accessibilityIdentifier("membership.officialCloud.loading")
            } else {
                status(failed ? .unavailable : .stale, trial: .notOffered)
            }
        }
    }

    @ViewBuilder
    private func status(_ state: NativeOfficialCloudStorage.Display,
                        trial: NativeOfficialCloudStorage.TrialPresentation) -> some View {
        switch state {
        case .capacity(let total, let remaining):
            VStack(alignment: .leading, spacing: 9) {
                if case .active(_, let expiresAt) = trial {
                    Text(L("官方云试用有效至 {0}", NativeOfficialCloudStorage.formatExpiry(expiresAt, locale: NativeLocalization.locale)))
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .foregroundStyle(NativeTheme.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                        .accessibilityIdentifier("membership.officialCloud.trialExpiry")
                }
                metric(L("总容量"), bytes: total, id: "total")
                metric(L("剩余容量"), bytes: remaining, id: "remaining")
            }
            .padding(.vertical, 3)
        case .notEnrolled:
            message(L("当前账号尚未开通官方云空间。"))
        case .expired:
            message(L("官方云空间权益已失效。"))
        case .disabled:
            message(L("官方云空间暂未开放。"))
        case .unavailable:
            message(L("暂时无法读取官方云空间。"), refresh: true)
        case .notApplicable:
            message(L("重新登录后可查看官方云空间。"))
        case .stale:
            message(L("刷新后查看官方云空间。"), refresh: true)
        }
    }

    private func metric(_ title: String, bytes: Int64, id: String) -> some View {
        let value = Text(NativeOfficialCloudStorage.formatBytes(bytes, locale: NativeLocalization.locale))
            .font(NativeTheme.font(16, relativeTo: .body).weight(.semibold))
            .foregroundStyle(NativeTheme.ink)
            .monospacedDigit()
            .fixedSize(horizontal: false, vertical: true)
        let label = Text(title).font(NativeTheme.font(13, relativeTo: .subheadline))
            .foregroundStyle(NativeTheme.secondary)
        return Group {
            if textSize.isAccessibilitySize {
                VStack(alignment: .leading, spacing: 4) { label; value }
                    .frame(maxWidth: .infinity, alignment: .leading)
            } else {
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    label
                    Spacer(minLength: 0)
                    value
                }
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("membership.officialCloud.\(id)")
    }

    @ViewBuilder
    private func message(_ text: String, refresh: Bool = false) -> some View {
        Text(text).font(NativeTheme.font(13, relativeTo: .subheadline))
            .foregroundStyle(NativeTheme.secondary)
            .accessibilityIdentifier("membership.officialCloud.status")
        if refresh {
            Button(L("刷新"), action: self.refresh)
                .accessibilityIdentifier("membership.officialCloud.refresh")
        }
    }
}

/// Visual active quota summary for the Account page's "官方云空间" section.
struct NativeAccountCloudQuotaRow: View {
    let summary: NativeOfficialCloudStorage.QuotaSummary
    var trialExpiresAt: Date? = nil
    var usage: NativeOfficialCloudStorage.PeriodUsage? = nil
    @Environment(\.dynamicTypeSize) private var textSize

    private var locale: Locale { NativeLocalization.locale }

    private var usedText: String { NativeOfficialCloudStorage.formatBytes(summary.usedBytes, locale: locale) }
    private var remainingText: String {
        summary.isOverQuota
            ? L("已超出配额（{0}）", NativeOfficialCloudStorage.formatBytes(summary.quotaBytes, locale: locale))
            : NativeOfficialCloudStorage.formatBytes(summary.remainingBytes, locale: locale)
    }

    private var footerMeta: String {
        var parts = [L("总额度 {0}", NativeOfficialCloudStorage.formatBytes(summary.quotaBytes, locale: locale))]
        if summary.pendingBytes > 0 {
            parts.append(L("上传预留 {0}", NativeOfficialCloudStorage.formatBytes(summary.pendingBytes, locale: locale)))
        }
        if let trialExpiresAt {
            parts.append(L("官方云试用有效至 {0}", NativeOfficialCloudStorage.formatExpiry(trialExpiresAt, locale: locale)))
        }
        return parts.joined(separator: " · ")
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            if textSize.isAccessibilitySize {
                VStack(alignment: .leading, spacing: 6) {
                    metricBlock(title: L("已使用"), value: usedText, color: summary.isOverQuota ? NativeTheme.warning : NativeTheme.ink, align: .leading)
                        .accessibilityIdentifier("membership.cloudQuota.used")
                    metricBlock(title: L("剩余"), value: remainingText, color: summary.isOverQuota ? NativeTheme.warning : NativeTheme.ink, align: .leading)
                        .accessibilityIdentifier("membership.cloudQuota.remaining")
                }
            } else {
                HStack(alignment: .lastTextBaseline, spacing: 12) {
                    metricBlock(title: L("已使用"), value: usedText, color: summary.isOverQuota ? NativeTheme.warning : NativeTheme.ink, align: .leading)
                        .accessibilityIdentifier("membership.cloudQuota.used")
                    Spacer(minLength: 8)
                    metricBlock(title: L("剩余"), value: remainingText, color: summary.isOverQuota ? NativeTheme.warning : NativeTheme.ink, align: .trailing)
                        .accessibilityIdentifier("membership.cloudQuota.remaining")
                }
            }

            GeometryReader { geometry in
                let width = max(0, geometry.size.width)
                let usedWidth = width * summary.usedFraction
                let reservedWidth = width * summary.reservedFraction
                ZStack(alignment: .leading) {
                    Capsule()
                        .fill(NativeTheme.secondary.opacity(0.16))
                    if reservedWidth > 0 {
                        Capsule()
                            .fill(NativeTheme.secondary.opacity(0.45))
                            .frame(width: min(width, usedWidth + reservedWidth))
                    }
                    if usedWidth > 0 {
                        Capsule()
                            .fill(summary.isOverQuota ? NativeTheme.warning : NativeTheme.ink)
                            .frame(width: max(6, usedWidth))
                    }
                }
            }
            .frame(height: 8)
            .accessibilityHidden(true)

            Text(footerMeta)
                .font(NativeTheme.font(12, relativeTo: .caption))
                .foregroundStyle(NativeTheme.secondary)
                .fixedSize(horizontal: false, vertical: true)
                .accessibilityIdentifier("membership.cloudQuota.total")
            if let usage {
                NativeCloudPeriodUsageRows(usage: usage)
            } else {
                Text(L("本期使用统计暂不可用。"))
                    .font(NativeTheme.font(12, relativeTo: .caption))
                    .foregroundStyle(NativeTheme.secondary)
                    .accessibilityIdentifier("membership.cloudUsage.unavailable")
            }
        }
        .padding(.vertical, 4)
    }

    private func metricBlock(title: String, value: String, color: Color, align: HorizontalAlignment) -> some View {
        VStack(alignment: align, spacing: 2) {
            Text(title)
                .font(NativeTheme.font(12, relativeTo: .caption))
                .foregroundStyle(NativeTheme.secondary)
            Text(value)
                .font(NativeTheme.font(16, relativeTo: .body).weight(.semibold))
                .foregroundStyle(color)
                .monospacedDigit()
                .fixedSize(horizontal: false, vertical: true)
        }
        .accessibilityElement(children: .combine)
    }
}

/// Compact used-space header row shown inside "官方云空间" after expiration.
struct NativeRetainedCloudUsedRow: View {
    let usedBytes: Int64
    @Environment(\.dynamicTypeSize) private var textSize

    private var formatted: String {
        NativeOfficialCloudStorage.formatBytes(usedBytes, locale: NativeLocalization.locale)
    }

    var body: some View {
        let label = Text(L("已使用空间"))
            .font(NativeTheme.font(13, relativeTo: .subheadline))
            .foregroundStyle(NativeTheme.secondary)
        let value = Text(formatted)
            .font(NativeTheme.font(15, relativeTo: .body).weight(.semibold))
            .foregroundStyle(NativeTheme.ink)
            .monospacedDigit()
            .fixedSize(horizontal: false, vertical: true)
        Group {
            if textSize.isAccessibilitySize {
                VStack(alignment: .leading, spacing: 3) { label; value }
            } else {
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    label
                    Spacer(minLength: 8)
                    value
                }
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("membership.cloudQuota.used")
    }
}
