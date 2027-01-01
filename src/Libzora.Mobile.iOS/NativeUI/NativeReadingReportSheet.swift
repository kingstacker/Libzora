import SwiftUI
import UIKit

/// Minimalist iOS preview and share sheet for Libzora reading report posters,
/// with template/period switchers, privacy toggles, 1440 x 1920 PNG share/copy,
/// and secondary CSV export.
struct NativeReadingReportSheet: View {
    @ObservedObject var store: NativeStore
    let dashboardSnapshot: DashboardSnapshot
    let initialPeriod: Int

    @Environment(\.dismiss) private var dismiss
    @State private var options = NativeReadingReportOptions()
    @State private var coverLookup: [String: UIImage] = [:]
    @State private var shareImage: UIImage?
    @State private var showingShareSheet = false
    @State private var exportingCsv = false
    @State private var initialized = false

    private var reportSnapshot: NativeReadingReportSnapshot {
        let d = dashboardSnapshot.dashboard
        let input = NativeReadingReportInput(
            todayKey: dashboardSnapshot.today,
            totalSeconds: d.totalSeconds,
            listeningSeconds: d.listeningSeconds ?? 0,
            totalWords: d.totalWords ?? 0,
            booksStarted: d.booksStarted,
            booksFinished: d.booksFinished,
            annotationCount: d.annotationCount,
            bookmarkCount: d.bookmarkCount,
            streakDays: dashboardSnapshot.streak,
            peakReadingHour: d.peakReadingHour,
            peakListeningHour: d.peakListeningHour,
            dailyReading: d.dailyReading.map {
                NativeReadingReportInputDay(date: $0.date, activeSeconds: $0.activeSeconds, listeningSeconds: $0.listeningSeconds ?? 0)
            },
            books: (d.books.isEmpty ? d.recentBooks : d.books).map { b in
                let libBook = store.library.first(where: { $0.id == b.bookId })
                return NativeReadingReportInputBook(
                    id: b.bookId,
                    title: b.title.isEmpty ? (libBook?.title ?? L("未知书名")) : b.title,
                    author: (b.author?.isEmpty == false ? b.author! : libBook?.authors) ?? "",
                    coverPath: b.coverPath ?? libBook?.coverPath,
                    progressPercent: b.progressPercent,
                    cumulativeSeconds: b.cumulativeSeconds,
                    listeningSeconds: b.listeningSeconds ?? 0,
                    hasFinished: b.isFinished,
                    updatedAt: b.updatedAt
                )
            }
        )
        return NativeReadingReportCalculator.build(input: input, options: options)
    }

    private var companionDisplay: NativeReadingReportCompanionDisplay {
        let root = KkSnapshotStore.groupRootURL
        let raw = ReadingCompanion.load(from: root)
        let role = raw.effective(member: store.memberPerksUnlocked)
        let appearance = role.appearances.isEmpty ? nil : role.appearance(from: root)
        let lang = WidgetLocalization.resolve([NativeLocalization.language])
        let customName = store.account?.user?.companionNames?[role.rawValue]
        let displayName = role.displayName(customName: customName, language: lang)
        let totalSeconds = dashboardSnapshot.dashboard.totalSeconds
        let stage = KkTreeStage.stage(forTotalSeconds: totalSeconds)
        let stageTitle: String
        if role == .tree {
            stageTitle = stage.title(for: lang)
        } else {
            stageTitle = role.isAnimal ? stage.petTitle(lang) : stage.plantTitle(role, lang)
        }
        return NativeReadingReportCompanionDisplay(
            role: role,
            appearance: appearance,
            displayName: displayName,
            totalReadingSeconds: totalSeconds,
            booksFinished: dashboardSnapshot.dashboard.booksFinished,
            annotationCount: dashboardSnapshot.dashboard.annotationCount,
            streakDays: dashboardSnapshot.streak,
            stageTitle: stageTitle
        )
    }

    var body: some View {
        let snapshot = reportSnapshot
        let companion = companionDisplay

        NavigationView {
            ScrollView {
                VStack(spacing: 20) {
                    // Live scaled poster preview (3:4 aspect ratio)
                    GeometryReader { proxy in
                        let w = min(proxy.size.width, 420)
                        let scale = w / 720.0
                        NativeReadingReportPosterView(
                            snapshot: snapshot,
                            companion: companion,
                            coverLookup: coverLookup
                        )
                        .scaleEffect(scale, anchor: .topLeading)
                        .frame(width: w, height: w * 4.0 / 3.0, alignment: .topLeading)
                        .clipShape(RoundedRectangle(cornerRadius: 8))
                        .overlay(RoundedRectangle(cornerRadius: 8).stroke(Color.black.opacity(0.12), lineWidth: 0.75))
                        .shadow(color: Color.black.opacity(0.14), radius: 14, x: 0, y: 6)
                        .frame(maxWidth: .infinity)
                    }
                    .aspectRatio(3.0 / 4.0, contentMode: .fit)
                    .frame(maxWidth: 420)

                    // Controls
                    VStack(alignment: .leading, spacing: 14) {
                        VStack(alignment: .leading, spacing: 6) {
                            Text(L("报告样式"))
                                .font(NativeTheme.font(12, relativeTo: .caption))
                                .foregroundStyle(NativeTheme.muted)
                            Picker(L("报告样式"), selection: $options.template) {
                                Text(L("阅读简报")).tag(NativeReadingReportTemplate.brief)
                                Text(L("阅读书墙")).tag(NativeReadingReportTemplate.shelf)
                                Text(L("年度档案")).tag(NativeReadingReportTemplate.annual)
                            }
                            .pickerStyle(.segmented)
                            .onChange(of: options.template) { next in
                                if next == .annual && (options.period == .week || options.period == .month) {
                                    options.period = .year
                                }
                            }
                        }

                        VStack(alignment: .leading, spacing: 6) {
                            Text(L("统计周期"))
                                .font(NativeTheme.font(12, relativeTo: .caption))
                                .foregroundStyle(NativeTheme.muted)
                            Picker(L("统计周期"), selection: $options.period) {
                                Text(L("本周")).tag(NativeReadingReportPeriod.week)
                                Text(L("本月")).tag(NativeReadingReportPeriod.month)
                                Text(L("今年")).tag(NativeReadingReportPeriod.year)
                                Text(L("全部")).tag(NativeReadingReportPeriod.all)
                            }
                            .pickerStyle(.segmented)
                        }

                        VStack(spacing: 0) {
                            Toggle(L("显示书封与书名"), isOn: $options.showBooks)
                                .padding(.vertical, 8)
                            Divider()
                            Toggle(L("显示听书数据"), isOn: $options.showListening)
                                .padding(.vertical, 8)
                            Divider()
                            Toggle(L("显示阅读字数"), isOn: $options.showWords)
                                .padding(.vertical, 8)
                            Divider()
                            Toggle(L("显示批注数量"), isOn: $options.showAnnotations)
                                .padding(.vertical, 8)
                        }
                        .font(NativeTheme.font(14))
                        .tint(NativeTheme.systemSwitchTint)
                        .padding(.horizontal, 14)
                        .padding(.vertical, 4)
                        .background(NativeTheme.sunk, in: RoundedRectangle(cornerRadius: 14))
                    }

                    // Primary Share + Copy actions
                    HStack(spacing: 12) {
                        Button {
                            if let img = renderHighResPoster(snapshot: snapshot, companion: companion) {
                                shareImage = img
                                showingShareSheet = true
                            }
                        } label: {
                            Label(L("分享图片"), systemImage: "square.and.arrow.up")
                                .font(NativeTheme.font(15).weight(.medium))
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 12)
                                .background(NativeTheme.ink, in: RoundedRectangle(cornerRadius: 12))
                                .foregroundStyle(Color(uiColor: .systemBackground))
                        }
                        .buttonStyle(.plain)

                        Button {
                            if let img = renderHighResPoster(snapshot: snapshot, companion: companion) {
                                UIPasteboard.general.image = img
                                store.showToast(L("已复制图片到剪贴板"))
                            }
                        } label: {
                            Label(L("复制图片"), systemImage: "doc.on.doc")
                                .font(NativeTheme.font(15))
                                .frame(maxWidth: .infinity)
                                .padding(.vertical, 12)
                                .background(NativeTheme.sunk, in: RoundedRectangle(cornerRadius: 12))
                                .foregroundStyle(NativeTheme.ink)
                        }
                        .buttonStyle(.plain)
                    }
                }
                .padding(.horizontal, NativeAdaptiveLayout.pageInset)
                .padding(.top, 12)
                .padding(.bottom, 28)
            }
            .background(NativeAmbientBackground())
            .navigationTitle(L("分享阅读报告"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("关闭")) { dismiss() }
                }
                ToolbarItem(placement: .primaryAction) {
                    Menu {
                        Button {
                            exportCsv()
                        } label: {
                            Label(L("导出 CSV"), systemImage: "tablecells")
                        }
                        .disabled(exportingCsv)
                    } label: {
                        Image(systemName: "ellipsis.circle")
                            .accessibilityLabel(L("更多"))
                    }
                }
            }
        }
        .navigationViewStyle(.stack)
        .onAppear {
            if !initialized {
                initialized = true
                switch initialPeriod {
                case 1:
                    options.period = .month
                    options.template = .shelf
                case 2:
                    options.period = .year
                    options.template = .annual
                default:
                    options.period = .week
                    options.template = .brief
                }
                loadCoverImages()
            }
        }
        .sheet(isPresented: $showingShareSheet) {
            if let img = shareImage {
                NativeReportActivitySheet(items: [img])
            }
        }
    }

    private func loadCoverImages() {
        var loaded: [String: UIImage] = [:]
        let books = dashboardSnapshot.dashboard.books.isEmpty
            ? dashboardSnapshot.dashboard.recentBooks
            : dashboardSnapshot.dashboard.books
        for book in books.prefix(16) {
            let path = book.coverPath ?? store.library.first(where: { $0.id == book.bookId })?.coverPath
            if let path, !path.isEmpty, let img = UIImage(contentsOfFile: path) {
                loaded[book.bookId] = img
            }
        }
        coverLookup = loaded
    }

    @MainActor
    private func renderHighResPoster(
        snapshot: NativeReadingReportSnapshot,
        companion: NativeReadingReportCompanionDisplay
    ) -> UIImage? {
        let poster = NativeReadingReportPosterView(
            snapshot: snapshot,
            companion: companion,
            coverLookup: coverLookup
        )
        if #available(iOS 16.0, *) {
            let renderer = ImageRenderer(content: poster)
            renderer.scale = 2.0 // 720 x 960 -> 1440 x 1920 px
            return renderer.uiImage
        }
        let host = UIHostingController(rootView: poster)
        host.view.bounds = CGRect(x: 0, y: 0, width: 720, height: 960)
        host.view.backgroundColor = .clear
        let format = UIGraphicsImageRendererFormat()
        format.scale = 2.0
        let renderer = UIGraphicsImageRenderer(size: CGSize(width: 720, height: 960), format: format)
        return renderer.image { _ in
            host.view.drawHierarchy(in: host.view.bounds, afterScreenUpdates: true)
        }
    }

    private func exportCsv() {
        exportingCsv = true
        store.perform {
            defer { exportingCsv = false }
            try await store.command("dashboard.exportCsv", [:])
        }
    }
}

private struct NativeReportActivitySheet: UIViewControllerRepresentable {
    let items: [Any]
    func makeUIViewController(context: Context) -> UIActivityViewController {
        UIActivityViewController(activityItems: items, applicationActivities: nil)
    }
    func updateUIViewController(_ uiViewController: UIActivityViewController, context: Context) {}
}
