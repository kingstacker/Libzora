import SwiftUI

/// Bounded, auto-scrolling recent sync log shown below the "Sync Now" section.
struct NativeSyncHistorySection: View {
    let entries: [NativeSyncHistoryEntry]

    private static let timeFormatter: DateFormatter = {
        let formatter = DateFormatter()
        formatter.dateFormat = "HH:mm:ss"
        return formatter
    }()

    var body: some View {
        Section(L("最近同步历史")) {
            if entries.isEmpty {
                Text(L("暂无同步记录"))
                    .font(NativeTheme.font(12, relativeTo: .caption))
                    .foregroundStyle(NativeTheme.muted)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.vertical, 4)
                    .accessibilityIdentifier("sync.history.empty")
            } else {
                ScrollViewReader { proxy in
                    ScrollView(.vertical, showsIndicators: true) {
                        LazyVStack(alignment: .leading, spacing: 6) {
                            ForEach(entries) { entry in
                                HStack(alignment: .firstTextBaseline, spacing: 8) {
                                    Text(Self.timeFormatter.string(from: entry.timestamp))
                                        .font(NativeTheme.font(11, relativeTo: .caption2).monospacedDigit())
                                        .foregroundStyle(NativeTheme.muted)
                                    Text(entry.message)
                                        .font(NativeTheme.font(12, relativeTo: .caption))
                                        .foregroundStyle(entry.isError ? NativeTheme.warning : NativeTheme.secondary)
                                        .fixedSize(horizontal: false, vertical: true)
                                        .textSelection(.enabled)
                                }
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .id(entry.id)
                            }
                        }
                        .padding(.vertical, 4)
                    }
                    .frame(height: min(156, max(52, CGFloat(entries.count) * 26 + 12)))
                    .onAppear {
                        if let last = entries.last {
                            proxy.scrollTo(last.id, anchor: .bottom)
                        }
                    }
                    .onChange(of: entries.last?.id) { lastID in
                        guard let lastID else { return }
                        withAnimation(.easeOut(duration: 0.22)) {
                            proxy.scrollTo(lastID, anchor: .bottom)
                        }
                    }
                }
                .accessibilityIdentifier("sync.history")
            }
        }
    }
}
