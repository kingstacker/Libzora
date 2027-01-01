import SwiftUI

/// One coherent update per bridge event. A finished operation cannot leave its
/// byte count, title or file name on the next operation's spinner.
struct NativeDataProgress {
    let title: String?
    let message: String
    let detail: String?
    let fraction: Double?
    let completedBytes: Int64?
    let totalBytes: Int64?
    let importing: Bool

    init?(_ event: NativeEvent) {
        guard event.busy == true else { return nil }
        title = event.operationTitle
        message = event.message ?? ""
        detail = event.operationDetail
        importing = event.direction == "import"
        if event.indeterminate != true, let value = event.progress, value.isFinite {
            fraction = min(1, max(0, value))
        } else {
            fraction = nil
        }
        completedBytes = event.completedBytes
        totalBytes = event.totalBytes
    }
}

struct NativeDataProgressDialog: View {
    let value: NativeDataProgress
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.dynamicTypeSize) private var textSize

    var body: some View {
        ZStack {
            Color.black.opacity(0.22).ignoresSafeArea().accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 12) {
                if let title = value.title {
                    HStack(spacing: 10) {
                        Image(systemName: value.importing ? "square.and.arrow.down" : "square.and.arrow.up")
                            .accessibilityHidden(true)
                        Text(title).accessibilityIdentifier("shell.busy.title")
                    }
                    .font(NativeTheme.font(17, relativeTo: .headline).weight(.semibold))
                }
                if let detail = value.detail, !detail.isEmpty {
                    Text(verbatim: detail)
                        .font(NativeTheme.font(14, relativeTo: .subheadline))
                        .lineLimit(2).truncationMode(.middle).privacySensitive()
                        .accessibilityIdentifier("shell.busy.content")
                }
                if let fraction = value.fraction {
                    ProgressView(value: fraction, total: 1)
                        .progressViewStyle(.linear).tint(NativeTheme.ink)
                        .animation(reduceMotion ? nil : .linear(duration: 0.12), value: fraction)
                        .accessibilityIdentifier("shell.busy.progress")
                }
                HStack(spacing: 8) {
                    if value.fraction == nil { ProgressView().accessibilityHidden(true) }
                    Text(value.message)
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .fixedSize(horizontal: false, vertical: true)
                        .accessibilityIdentifier("shell.busy.message")
                }
                .foregroundStyle(NativeTheme.secondary)
                if let fraction = value.fraction {
                    Text(NativeOfficialCloudStorage.formatBusyProgressDetail(
                        progress: fraction, completedBytes: value.completedBytes,
                        totalBytes: value.totalBytes, locale: NativeLocalization.locale))
                        .font(NativeTheme.font(13, relativeTo: .caption).weight(.medium))
                        .monospacedDigit().fixedSize(horizontal: false, vertical: true)
                        .accessibilityIdentifier("shell.busy.detail")
                }
            }
            .foregroundStyle(NativeTheme.ink)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(22).frame(maxWidth: textSize.isAccessibilitySize ? 440 : 330)
            .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 22, style: .continuous))
            .shadow(color: .black.opacity(0.09), radius: 18, y: 6)
            .padding(.horizontal, 22)
            .accessibilityElement(children: .contain)
            .accessibilityAddTraits(.isModal)
            .accessibilityIdentifier("shell.busy.dialog")
        }
    }
}
