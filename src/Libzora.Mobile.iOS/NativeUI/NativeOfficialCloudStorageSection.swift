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
