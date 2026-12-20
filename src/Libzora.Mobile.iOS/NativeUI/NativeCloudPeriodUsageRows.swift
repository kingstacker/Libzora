import SwiftUI

/// Text rows use the same authenticated membership-period snapshot as cloud capacity.
struct NativeCloudPeriodUsageRows: View {
    let usage: NativeOfficialCloudStorage.PeriodUsage
    @Environment(\.dynamicTypeSize) private var textSize

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            NativeTheme.divider.frame(height: 1)
            if (usage.incompleteDownloads ?? 0) > 0 {
                Text(L("部分下载流量尚未更新。"))
                    .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
            }
            row(L("下载流量"), value: NativeOfficialCloudStorage.formatBytes(usage.downloadBytes, locale: NativeLocalization.locale), id: "downloadBytes")
            row(L("PUT 请求"), value: count(usage.putRequests), id: "putRequests")
            row(L("GET 请求"), value: count(usage.getRequests), id: "getRequests")
            row(L("HEAD 请求"), value: count(usage.headRequests), id: "headRequests")
            row(L("LIST 请求"), value: count(usage.listRequests), id: "listRequests")
            row(L("DELETE 请求"), value: count(usage.deleteRequests), id: "deleteRequests")
            Text(usage.periodEndMs.map { L("本期：{0} 至 {1}", date(usage.periodStartMs), date($0)) }
                ?? L("本期：{0} 起 · 长期有效", date(usage.periodStartMs)))
                .font(NativeTheme.font(12, relativeTo: .caption))
                .foregroundStyle(NativeTheme.secondary)
                .fixedSize(horizontal: false, vertical: true)
                .accessibilityIdentifier("membership.cloudUsage.period")
            Text(L("统计自 {0} · 下载不限总流量", date(usage.measuredSinceMs)))
                .font(NativeTheme.font(12, relativeTo: .caption))
                .foregroundStyle(NativeTheme.secondary)
                .fixedSize(horizontal: false, vertical: true)
                .accessibilityIdentifier("membership.cloudUsage.unlimited")
        }
    }

    private func row(_ title: String, value: String, id: String) -> some View {
        Group {
            if textSize.isAccessibilitySize {
                VStack(alignment: .leading, spacing: 4) { label(title); number(value) }
            } else {
                HStack(alignment: .firstTextBaseline, spacing: 12) {
                    label(title)
                    Spacer(minLength: 8)
                    number(value)
                }
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("membership.cloudUsage.\(id)")
    }

    private func label(_ title: String) -> some View {
        Text(title).font(NativeTheme.font(13, relativeTo: .subheadline)).foregroundStyle(NativeTheme.secondary)
    }
    private func number(_ value: String) -> some View {
        Text(value).font(NativeTheme.font(14, relativeTo: .subheadline).weight(.medium))
            .foregroundStyle(NativeTheme.ink).monospacedDigit().fixedSize(horizontal: false, vertical: true)
    }
    private func count(_ value: Int64) -> String {
        let formatter = NumberFormatter()
        formatter.locale = NativeLocalization.locale
        formatter.numberStyle = .decimal
        formatter.maximumFractionDigits = 0
        return formatter.string(from: NSNumber(value: value)) ?? String(value)
    }
    private func date(_ milliseconds: Int64) -> String {
        let formatter = DateFormatter()
        formatter.locale = NativeLocalization.locale
        formatter.dateStyle = .medium
        formatter.timeStyle = .none
        return formatter.string(from: Date(timeIntervalSince1970: Double(milliseconds) / 1000))
    }
}
