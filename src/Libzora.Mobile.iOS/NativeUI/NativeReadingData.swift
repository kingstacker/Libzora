import SwiftUI
import UIKit

// Keep the cover at full opacity and let the chevron alone indicate expansion.
private struct MaterialHeaderButtonStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
    }
}

struct NativeMaterials: View {
    @ObservedObject var store: NativeStore
    @State private var entries: [MaterialRecord] = []
    @State private var filter = "all"
    @State private var loading = true
    @State private var loadRevision = NativeMaterialLoadRevision()
    @State private var exporting = false
    @State private var openedEntryId: String?
    @State private var collapsedBookIds: Set<String> = []
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var pendingDeletes = NativePendingMaterialDeletes()
    @State private var editingReflection: (bookId: String, title: String)?
    private var mutedText: Color { store.isColorfulModeActive ? NativeTheme.mutedOnColorful : NativeTheme.muted }
    private struct BookGroup: Identifiable {
        let id: String
        var records: [MaterialRecord]
    }
    private func matches(_ item: MaterialRecord) -> Bool { filter == "all" || item.kind == filter }
    private var emptyState: (title: String, subtitle: String) {
        switch filter {
        case "highlight": return (L("还没有划线"), L("阅读时添加的划线会汇集在这里"))
        case "note": return (L("还没有笔记"), L("阅读时写下的笔记会汇集在这里"))
        case "bookmark": return (L("还没有书签"), L("阅读时添加的书签会汇集在这里"))
        case "reflection": return (L("还没有思考"), L("为书籍写下的思考会汇集在这里"))
        default: return (L("还没有阅读资料"), L("划线、笔记、书签与思考会汇集在这里"))
        }
    }
    /// One pass over the entries. They arrive newest first, so the order in
    /// which books first appear also sorts the books by their latest entry.
    private var groups: [BookGroup] {
        var groups: [BookGroup] = []
        var index: [String: Int] = [:]
        for item in entries where matches(item) {
            if let position = index[item.bookId] { groups[position].records.append(item) }
            else { index[item.bookId] = groups.count; groups.append(BookGroup(id: item.bookId, records: [item])) }
        }
        return groups.map { group in
            let sorted = group.records.sorted { lhs, rhs in
                let lhsReflection = lhs.kind == "reflection"
                let rhsReflection = rhs.kind == "reflection"
                if lhsReflection != rhsReflection { return lhsReflection }
                return false
            }
            return BookGroup(id: group.id, records: sorted)
        }
    }

    var body: some View {
        let groups = self.groups
        let count = groups.reduce(0) { $0 + $1.records.count }
        let canExport = NativeMaterialExportPolicy.canExport(count: count, loading: loading, busy: exporting || store.dataBusy)
        let books = Dictionary(store.library.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
        return ScrollView {
            VStack(spacing: 0) {
                HStack(spacing: 0) {
                    if #available(iOS 16, *), NativeLocalization.language == "en-US" {
                        ViewThatFits(in: .horizontal) {
                            NativePageTitle(title: L("阅读资料"), identifier: "page.materials").fixedSize()
                            NativePageTitle(title: NativeLocalization.compact("notes", fallback: L("阅读资料")),
                                            identifier: "page.materials")
                                .accessibilityLabel(Text(L("阅读资料")))
                        }
                    } else {
                        NativePageTitle(title: L("阅读资料"), identifier: "page.materials")
                    }
                    Spacer(minLength: NativeLocalization.language == "en-US" ? 10 : 0)
                    Text(count == 1 ? L("1 条") : L("{0} 条", count))
                        .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(mutedText)
                        .lineLimit(1).padding(.trailing, 10)
                        .layoutPriority(NativeLocalization.language == "en-US" ? 1 : 0)
                    Menu {
                        Button(L("导出 Markdown")) { export(true) }; Button(L("导出纯文本")) { export(false) }
                    } label: {
                        Text(L("导出"))
                            .font(NativeTheme.font(14))
                            .foregroundStyle(canExport ? NativeTheme.ink : Color(uiColor: .tertiaryLabel))
                            .lineLimit(1)
                            .fixedSize(horizontal: true, vertical: false)
                            .padding(.horizontal, 8)
                            .frame(minWidth: 44, minHeight: 44)
                    }
                    .disabled(!canExport)
                    .accessibilityLabel(L("导出阅读资料"))
                    .accessibilityIdentifier("materials.export")
                }.modifier(NativePageMasthead())
                NativeFilterPicker(selection: $filter, options: [
                    ("all", L("全部"), ""), ("highlight", L("划线"), "highlighter"),
                    ("note", L("笔记"), "note.text"), ("bookmark", L("书签"), "bookmark"),
                    ("reflection", L("思考"), "lightbulb")
                ])
                .frame(maxWidth: NativeAdaptiveLayout.libraryFilterMaxWidth)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, NativeAdaptiveLayout.pageInset)
                .padding(.top, 8)
                .padding(.bottom, 8)
                .accessibilityIdentifier("materials.filter")
                .onChange(of: filter) { _ in openedEntryId = nil }
                LazyVStack(alignment: .leading, spacing: 0) {
                    if loading { ProgressView(L("正在读取阅读资料…")).frame(maxWidth: .infinity).padding(.top, 96) }
                    if !loading && count == 0 {
                        let empty = emptyState
                        VStack(spacing: 6) {
                            Image(systemName: "note.text").font(.system(size: 34, weight: .ultraLight)).foregroundStyle(mutedText)
                            Text(empty.title).font(NativeTheme.font(17)).padding(.top, 8)
                            Text(empty.subtitle).font(NativeTheme.font(13)).foregroundStyle(mutedText)
                        }.frame(maxWidth: .infinity).padding(.top, 96)
                    }
                    ForEach(groups) { group in
                        let id = group.id
                        let records = group.records
                        let book = books[id]
                        let bookTitle = book?.title ?? records.first?.bookTitle ?? L("未知书名")
                        let coverKey = "materials:\(id)"
                        let collapsed = collapsedBookIds.contains(id)
                        // Give the lazy stack one stable child per book. Only its entries come and go.
                        VStack(alignment: .leading, spacing: 0) {
                            Button {
                                openedEntryId = nil
                                var transaction = Transaction(animation: reduceMotion ? nil : .easeInOut(duration: 0.22))
                                transaction.disablesAnimations = reduceMotion
                                withTransaction(transaction) {
                                    if collapsed { collapsedBookIds.remove(id) }
                                    else { collapsedBookIds.insert(id) }
                                }
                            } label: {
                                HStack(spacing: 14) {
                                    if let book {
                                        BookCover(book: book, width: 48, height: 68)
                                            .trackBookOpenFrame(key: coverKey)
                                    } else {
                                        BookCover(title: bookTitle, coverPath: records.first?.bookCoverPath,
                                                  updatedAt: records.first?.updatedAt ?? "", width: 48, height: 68)
                                    }
                                    VStack(alignment: .leading, spacing: 6) {
                                        Text(bookTitle + (book == nil ? L("（已移出书库）") : ""))
                                            .font(NativeTheme.font(15)).lineLimit(2)
                                        Text(records.count == 1 ? L("1 条资料") : L("{0} 条资料", records.count))
                                            .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(mutedText)
                                    }.frame(maxWidth: .infinity, alignment: .leading)
                                    Image(systemName: "chevron.right")
                                        .font(.system(size: 12, weight: .medium)).foregroundStyle(mutedText)
                                        .frame(width: 16, height: 16)
                                        .rotationEffect(.degrees(collapsed ? 0 : 90))
                                        // Button release can supply its own animation even after a nonanimated toggle.
                                        .transaction { if reduceMotion { $0.animation = nil } }
                                        .accessibilityHidden(true)
                                }.padding(.vertical, 12).contentShape(Rectangle())
                            }
                                .buttonStyle(MaterialHeaderButtonStyle())
                                .allowsHitTesting(!store.openingReader)
                                .accessibilityValue(collapsed ? L("展开") : L("收起"))
                                .accessibilityIdentifier("materials.book.\(id)")

                            if !collapsed {
                                VStack(spacing: 6) {
                                    ForEach(records) { item in
                                        materialEntry(item, book: book, coverKey: coverKey)
                                    }
                                }
                                .padding(.bottom, 14)
                            }
                        }
                    }
                }.padding(.horizontal, NativeAdaptiveLayout.pageInset).padding(.top, 4).padding(.bottom, 28)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .accessibilityElement(children: .contain).accessibilityIdentifier("materials.content")
        }.refreshable {
            openedEntryId = nil
            await store.refreshWithSync()
            guard !Task.isCancelled else { return }
            _ = await load()
        }
            .background(NativeAmbientBackground()).navigationBarHidden(true)
            .overlay(alignment: .top) { NativeStatusBarGlass() }
            .task(id: "\(store.uiLanguage):\(store.readerCloseRevision)") { _ = await load() }
            .onChange(of: store.activeTab) { tab in
                openedEntryId = nil
                if tab == 1 { Task { _ = await load() } }
            }
            .onChange(of: store.readingMaterialsRevision) { _ in
                if store.activeTab == 1 { Task { _ = await load() } }
            }
            .onChange(of: store.openingReader) { opening in
                if opening { openedEntryId = nil }
            }
            .onChange(of: store.readerBook == nil) { closed in
                guard closed, store.activeTab == 1, store.closingBookTransition == nil else { return }
                Task { _ = await load() }
            }
            .onChange(of: store.closingBookTransition == nil) { settled in
                guard settled, store.readerBook == nil, store.activeTab == 1 else { return }
                Task { _ = await load() }
            }
            .sheet(isPresented: Binding(
                get: { editingReflection != nil },
                set: { if !$0 { editingReflection = nil } }
            )) {
                if let target = editingReflection {
                    NativeBookReflectionEditor(store: store, bookId: target.bookId, bookTitle: target.title) { _ in
                        Task { _ = await load() }
                    }
                }
            }
    }

    private func materialEntry(_ item: MaterialRecord, book: LibraryBook?, coverKey: String) -> some View {
        NativeSwipeDeleteCard(
            itemId: item.id,
            openedEntryId: $openedEntryId,
            disabled: store.openingReader,
            cardIdentifier: "materials.entry.\(item.id)",
            deleteIdentifier: "materials.delete.\(item.id)",
            cornerRadius: 10,
            onOpen: {
                if item.kind == "reflection" {
                    editingReflection = (item.bookId, book?.title ?? item.bookTitle)
                } else if let book {
                    store.perform {
                        try await store.openReader(
                            book,
                            location: item.location.foundationValue as? [String: Any],
                            sourceKey: coverKey,
                            source: .materials
                        )
                    }
                } else { store.showToast(L("这本书已不在书库中")) }
            },
            onDelete: { await delete(item) }
        ) {
            HStack(alignment: .top, spacing: 8) {
                if item.kind == "highlight" || item.kind == "note" {
                    NativeHighlightVerticalIndicator(style: item.underlineStyle, colorHex: item.highlightColor)
                        .frame(width: 18, alignment: .center)
                } else {
                    Image(systemName: item.kind == "bookmark" ? "bookmark" : "square.and.pencil")
                        .font(.system(size: 17, weight: .regular)).foregroundStyle(mutedText).frame(width: 18).padding(.top, 1)
                }
                VStack(alignment: .leading, spacing: 5) {
                    Text("\(item.kindLabel) · \(item.locationText)").font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(mutedText).lineLimit(1)
                    if item.kind == "reflection" {
                        NativeMarkdownView(
                            item.note,
                            fontSize: 14,
                            muted: false,
                            imageMaxHeight: 240,
                            selectable: false,
                            blockSpacing: 10,
                            materialCardLayout: true
                        )
                        .frame(maxWidth: .infinity, alignment: .leading)
                    } else {
                        NativeMaterialBodyText(text: item.quote, fontSize: 14, secondary: false)
                        if !item.note.isEmpty {
                            NativeMaterialBodyText(text: item.note, fontSize: 13, secondary: true)
                        }
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(.horizontal, 12).padding(.vertical, 11).background(NativeTheme.sunk, in: RoundedRectangle(cornerRadius: 10))
        }
    }

    private func delete(_ item: MaterialRecord) async {
        guard pendingDeletes.begin(item.id) else { return }
        defer { pendingDeletes.finish(item.id) }
        do {
            let result: NativeDeletionResult = try await store.request("materials.delete", ["id": item.id, "kind": item.kind])
            guard result.deleted else { store.showToast(L("操作已取消")); return }
            _ = loadRevision.next()
            loading = false
            withAnimation(.easeInOut(duration: 0.22)) { entries.removeAll { $0.id == item.id } }
            if openedEntryId == item.id { openedEntryId = nil }
        } catch {
            // End filtering before refreshing; a failed delete still exists in the database.
            pendingDeletes.finish(item.id)
            _ = await load()
            if !Task.isCancelled { store.failure = error.localizedDescription }
        }
    }

    @discardableResult
    private func load() async -> Bool {
        let revision = loadRevision.next()
        defer {
            if loadRevision.isCurrent(revision) {
                loading = false
                if !Task.isCancelled { store.readyWidgetTabs.insert(1) }
            }
        }
        do {
            let loaded: [MaterialRecord] = try await store.request("materials.get")
            guard !Task.isCancelled, loadRevision.isCurrent(revision) else { return false }
            let visible = loaded.filter { item in
                !pendingDeletes.includes(item.id) || entries.contains(where: { $0.id == item.id })
            }
            guard visible != entries else { return false }
            entries = visible
            return true
        }
        catch {
            if !Task.isCancelled && loadRevision.isCurrent(revision) { store.failure = error.localizedDescription }
            return false
        }
    }
    private func export(_ markdown: Bool) {
        let ids = entries.filter(matches).map(\.id)
        guard NativeMaterialExportPolicy.canExport(count: ids.count, loading: loading, busy: exporting || store.dataBusy) else { return }
        exporting = true
        store.perform { defer { exporting = false }; try await store.command("materials.export", ["ids": ids, "markdown": markdown]) }
    }
}

struct NativeReadingDashboard: View {
    @ObservedObject var store: NativeStore
    @State private var value: DashboardSnapshot?
    @State private var period = 0
    @State private var picked: String?
    @ScaledMetric(relativeTo: .caption2) private var chartLabelHeight: CGFloat = 18
    @State private var allMedals = false
    @State private var loadRevision = 0
    @State private var showingReportSheet = false
    private var dashboard: ReadingDashboard? { value?.dashboard }
    private var mutedText: Color { store.isColorfulModeActive ? NativeTheme.mutedOnColorful : NativeTheme.muted }
    private var secondaryText: Color { store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary }

    var body: some View {
        GeometryReader { geometry in
            let width = NativeAdaptiveLayout.pageWidth(viewportWidth: geometry.size.width)
            ScrollView {
            VStack(spacing: 0) {
                HStack(spacing: 0) {
                    NativePageTitle(title: L("阅读数据"), identifier: "page.dashboard")
                    Spacer(minLength: 0)
                    Button {
                        showingReportSheet = true
                    } label: {
                        Text(L("分享报告"))
                            .font(NativeTheme.font(14))
                            .foregroundStyle(value != nil ? NativeTheme.ink : Color(uiColor: .tertiaryLabel))
                            .lineLimit(1)
                            .fixedSize(horizontal: true, vertical: false)
                            .padding(.horizontal, 8)
                            .frame(minWidth: 44, minHeight: 44)
                    }
                    .disabled(value == nil)
                    .accessibilityLabel(L("分享阅读报告"))
                    .accessibilityIdentifier("dashboard.shareReport")
                }.modifier(NativePageMasthead())
            VStack(alignment: .leading, spacing: 28) {
                if let value {
                    VStack(alignment: .leading, spacing: 4) {
                        Text(L("累计阅读")).font(NativeTheme.font(13)).foregroundStyle(mutedText)
                        HStack(alignment: .firstTextBaseline, spacing: 6) {
                            Text(durationValue(value.dashboard.totalSeconds)).font(NativeTheme.font(48, relativeTo: .largeTitle))
                                .lineLimit(1).minimumScaleFactor(0.6)
                            Text(value.dashboard.totalSeconds < 3600 ? L("分钟") : L("小时")).font(NativeTheme.font(16)).foregroundStyle(secondaryText)
                        }
                        if let listening = value.dashboard.listeningSeconds, listening > 0 {
                            Text(L("连续阅读 {0} 天 · 含听书 {1}", value.streak, readingDuration(listening)))
                                .font(NativeTheme.font(13)).foregroundStyle(mutedText)
                        } else {
                            Text(L("连续阅读 {0} 天", value.streak)).font(NativeTheme.font(13)).foregroundStyle(mutedText)
                        }
                    }
                    LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 10),
                        count: NativeAdaptiveLayout.dashboardColumns(pageWidth: width)), spacing: 10) {
                        statistic(L("已阅"), value.dashboard.totalWordsText)
                        statistic(L("阅读均速"), value.dashboard.averageSpeedText)
                        statistic(L("已开始"), L("{0} 本", value.dashboard.booksStarted), detail: String(format: L("平均进度 %.1f%%"), value.dashboard.averageProgress))
                        statistic(NativeLocalization.compact("finished", fallback: L("已读完")), L("{0} 本", value.dashboard.booksFinished), detail: L("共 {0} 本书", value.dashboard.books.count))
                        statistic(NativeLocalization.compact("bookmarks", fallback: L("书签")), "\(value.dashboard.bookmarkCount)")
                        statistic(L("划线与笔记"), "\(value.dashboard.annotationCount)")
                    }
                    dailyChart(value)
                    Text(L("最近在读")).font(NativeTheme.font(16, relativeTo: .headline))
                    if value.dashboard.recentBooks.isEmpty { Text(L("还没有阅读记录")).foregroundStyle(secondaryText) }
                    NativeRecentReadingBooks(store: store, items: Array(value.dashboard.recentBooks.prefix(10)))
                    Text(L("读得最久")).font(NativeTheme.font(16, relativeTo: .headline))
                    VStack(alignment: .leading, spacing: 16) {
                        ForEach(value.dashboard.mostReadBooks.filter { $0.cumulativeSeconds > 0 }.prefix(5)) { item in dashboardBook(item, detail: readingDuration(item.cumulativeSeconds)) }
                    }
                    progressDistribution(value.dashboard.books)
                    HStack { Text(L("阅读勋章")).font(NativeTheme.font(17, relativeTo: .headline)); Spacer(); Button(allMedals ? L("已解锁") : L("全部")) { allMedals.toggle() }.font(NativeTheme.font(12, relativeTo: .caption)) }
                    Text(L("已解锁 {0} / {1}", value.medals.filter(\.isUnlocked).count, value.medals.count)).font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(secondaryText)
                    LazyVGrid(columns: [GridItem(.adaptive(minimum: 100))], spacing: 18) {
                        ForEach(value.medals.filter { allMedals || $0.isUnlocked }) { medal in
                            Button { store.showToast(medal.rule + (medal.isUnlocked ? "" : String(format: "（%.0f%%）", medal.fraction * 100))) } label: {
                                VStack(spacing: 9) {
                                    NativeMedalEmblem(icon: medal.icon, fraction: medal.fraction)
                                        .frame(width: 50, height: 50).accessibilityHidden(true)
                                    Text(medal.name).font(NativeTheme.font(12, relativeTo: .caption)).multilineTextAlignment(.center)
                                }.frame(maxWidth: .infinity)
                            }.buttonStyle(.plain).accessibilityIdentifier("dashboard.medal.\(medal.name)")
                        }
                    }
                } else { ProgressView(L("正在读取阅读数据…")).frame(maxWidth: .infinity).padding(.top, 70) }
            }.padding(.horizontal, NativeAdaptiveLayout.pageInset).padding(.top, 16).padding(.bottom, 36)
            }
            .frame(width: width)
            .accessibilityElement(children: .contain).accessibilityIdentifier("dashboard.content")
            .frame(maxWidth: .infinity)
            }.refreshable {
                await store.refreshWithSync()
                guard !Task.isCancelled else { return }
                await load()
            }
                .background(NativeAmbientBackground()).navigationBarHidden(true)
                .overlay(alignment: .top) { NativeStatusBarGlass() }
                .task(id: "\(period):\(store.uiLanguage):\(store.readerCloseRevision):\(store.closingReader):\(store.readerBook == nil)") { await load() }
                .onChange(of: store.activeTab) { tab in
                    if tab == 2 { Task { await load() } }
                }
                .onChange(of: store.readingMaterialsRevision) { _ in
                    if store.activeTab == 2 { Task { await load() } }
                }
                .sheet(isPresented: $showingReportSheet) {
                    if let snapshot = value {
                        NativeReadingReportSheet(
                            store: store,
                            dashboardSnapshot: snapshot,
                            initialPeriod: period
                        )
                    }
                }
        }
    }
    private func durationValue(_ seconds: Int64) -> String {
        String(format: "%.1f", Double(seconds) / (seconds < 3600 ? 60 : 3600))
    }
    private func statistic(_ name: String, _ value: String, detail: String = "") -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(name).font(NativeTheme.font(12.5, relativeTo: .caption)).foregroundStyle(NativeTheme.muted)
            Text(value).font(NativeTheme.font(24, relativeTo: .title2)).lineLimit(1).minimumScaleFactor(0.7)
            if !detail.isEmpty { Text(detail).font(NativeTheme.font(11.5, relativeTo: .caption2)).foregroundStyle(NativeTheme.muted) }
        }.frame(maxWidth: .infinity, minHeight: 70, alignment: .topLeading).padding(16)
            .background(NativeTheme.sunk, in: RoundedRectangle(cornerRadius: 18))
    }
    private func dailyChart(_ snapshot: DashboardSnapshot) -> some View {
        let values = snapshot.buckets
        let maximum = max(1, values.map(\.activeSeconds).max() ?? 1)
        let selected = values.first { $0.id == picked } ?? values.first { $0.contains(snapshot.today) }
        let title = snapshot.period == 0 ? L("本周阅读时长") : snapshot.period == 1 ? L("本月阅读时长") : L("今年阅读时长")
        let periodKey = snapshot.period == 0 ? "thisWeek" : snapshot.period == 1 ? "thisMonth" : "thisYear"
        let detail = (selected?.startDate ?? "") > snapshot.today ? L("尚未到来") : readingDuration(selected?.activeSeconds ?? 0)
        return VStack(alignment: .leading, spacing: 16) {
            let heading = Text(NativeLocalization.compact(periodKey, fallback: title))
                .font(NativeTheme.font(16, relativeTo: .headline)).accessibilityLabel(Text(title))
            let picker = Picker(L("阅读周期"), selection: $period) { Text(L("周")).tag(0); Text(L("月")).tag(1); Text(L("年")).tag(2) }
                .pickerStyle(.segmented).accessibilityIdentifier("dashboard.period")
            if #available(iOS 16, *) {
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: 10) {
                        heading.fixedSize()
                        Spacer(minLength: 0)
                        picker.frame(width: NativeLocalization.isCjk ? 120 : 182)
                    }
                    VStack(alignment: .leading, spacing: 10) { heading; picker }
                }
            } else {
                VStack(alignment: .leading, spacing: 10) { heading; picker }
            }
            Text("\(bucketLabel(selected, yearly: snapshot.period == 2)) · \(detail)")
                .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
            GeometryReader { proxy in
                let slot = NativeAdaptiveLayout.chartBucketWidth(availableWidth: proxy.size.width, count: values.count)
                ScrollViewReader { scroll in
                    ScrollView(.horizontal, showsIndicators: false) {
                        HStack(alignment: .bottom, spacing: 0) {
                            ForEach(values) { day in
                                let label = bucketLabel(day, yearly: snapshot.period == 2)
                                Button { picked = day.id } label: {
                                    VStack(spacing: 6) {
                                        RoundedRectangle(cornerRadius: 4)
                                            .fill(day.activeSeconds > 0 ? NativeTheme.ink : NativeTheme.strong)
                                            .frame(width: 16, height: max(3, 124 * Double(day.activeSeconds) / Double(maximum)))
                                            .frame(height: 124, alignment: .bottom)
                                        Text(verbatim: String(label.suffix(2)))
                                            .font(NativeTheme.font(11, relativeTo: .caption2).monospacedDigit())
                                            .foregroundStyle(selected?.id == day.id ? NativeTheme.ink : NativeTheme.secondary)
                                    }
                                    .frame(width: slot).contentShape(Rectangle())
                                }.buttonStyle(.plain).id(day.id)
                                .accessibilityLabel("\(label)，\(readingDuration(day.activeSeconds))")
                                .accessibilityAddTraits(selected?.id == day.id ? .isSelected : [])
                                .accessibilityIdentifier("dashboard.bucket.\(day.id)")
                            }
                        }
                    }
                    .onAppear { if let id = selected?.id { scroll.scrollTo(id, anchor: .center) } }
                    .onChange(of: proxy.size.width) { _ in
                        if let id = selected?.id { scroll.scrollTo(id, anchor: .center) }
                    }
                }.id(snapshot.period)
            }.frame(height: 130 + chartLabelHeight)
        }.padding(16).background(NativeTheme.sunk, in: RoundedRectangle(cornerRadius: 18))
    }
    private func bucketLabel(_ bucket: ReadingPeriodBucket?, yearly: Bool) -> String {
        guard let bucket else { return "" }
        return yearly ? String(bucket.startDate.prefix(7)) : bucket.startDate
    }
    @ViewBuilder private func dashboardBook(_ item: DashboardBook, detail: String) -> some View {
        let totalSeconds = max(0, item.cumulativeSeconds)
        let listeningSeconds = min(totalSeconds, max(0, item.listeningSeconds ?? 0))
        let visualSeconds = max(0, totalSeconds - listeningSeconds)
        let maxTotal = Double(dashboard?.mostReadBooks.map(\.cumulativeSeconds).max() ?? 1)
        let listeningColor = NativeTheme.listeningInk

        if let book = store.library.first(where: { $0.id == item.bookId }) {
            let coverKey = "dashboardMostRead:\(book.id)"
            Button {
                let frame = NativeBookCoverFrames.get(coverKey)
                store.perform {
                    try await store.openReader(book, sourceFrame: frame, sourceKey: coverKey, source: .dashboard)
                }
            } label: {
                dashboardBookRow(
                    title: book.title,
                    detail: detail,
                    totalSeconds: totalSeconds,
                    visualSeconds: visualSeconds,
                    listeningSeconds: listeningSeconds,
                    maxTotal: maxTotal,
                    listeningColor: listeningColor
                ) {
                    BookCover(book: book, width: 38, height: 54)
                        .trackBookOpenFrame(key: coverKey)
                        .opacity(store.isBookCoverHidden(forKey: coverKey) ? 0 : 1)
                }
            }.buttonStyle(.plain).allowsHitTesting(!store.openingReader)
                .accessibilityLabel(listeningSeconds > 0
                    ? "\(book.title)，\(L("{0}，含听书 {1}", detail, readingDuration(listeningSeconds)))"
                    : "\(book.title)，\(detail)")
                .accessibilityIdentifier("dashboard.mostRead.\(book.id)")
        } else {
            let baseTitle = item.title.isEmpty ? L("未知书名") : item.title
            let removedTitle = baseTitle + L("（已移出书库）")
            dashboardBookRow(
                title: removedTitle,
                detail: detail,
                totalSeconds: totalSeconds,
                visualSeconds: visualSeconds,
                listeningSeconds: listeningSeconds,
                maxTotal: maxTotal,
                listeningColor: listeningColor
            ) {
                BookCover(title: baseTitle, coverPath: item.coverPath, updatedAt: item.updatedAt ?? "", width: 38, height: 54)
            }
            .accessibilityElement(children: .combine)
            .accessibilityLabel(listeningSeconds > 0
                ? "\(removedTitle)，\(L("{0}，含听书 {1}", detail, readingDuration(listeningSeconds)))"
                : "\(removedTitle)，\(detail)")
        }
    }

    private func dashboardBookRow<Cover: View>(
        title: String,
        detail: String,
        totalSeconds: Int64,
        visualSeconds: Int64,
        listeningSeconds: Int64,
        maxTotal: Double,
        listeningColor: Color,
        @ViewBuilder cover: () -> Cover
    ) -> some View {
        HStack(spacing: 14) {
            cover()
            VStack(alignment: .leading, spacing: 7) {
                HStack {
                    Text(title).font(NativeTheme.font(14)).lineLimit(1)
                    Spacer()
                    Text(detail)
                        .font(NativeTheme.font(12.5, relativeTo: .caption))
                        .foregroundStyle(mutedText)
                }
                if listeningSeconds > 0 {
                    NativeSplitReadingProgress(
                        reading: Double(visualSeconds),
                        listening: Double(listeningSeconds),
                        total: maxTotal,
                        listeningColor: listeningColor
                    )
                    HStack(spacing: 12) {
                        if visualSeconds > 0 {
                            durationLegend(color: NativeTheme.ink, text: L("阅读 {0}", readingDuration(visualSeconds)))
                        }
                        durationLegend(color: listeningColor, text: L("听书 {0}", readingDuration(listeningSeconds)))
                    }
                    .font(NativeTheme.font(11.5, relativeTo: .caption2))
                    .foregroundStyle(mutedText)
                } else {
                    NativeThinProgress(value: Double(totalSeconds), total: maxTotal, height: 4)
                }
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .contentShape(Rectangle())
    }

    private func durationLegend(color: Color, text: String) -> some View {
        HStack(spacing: 5) {
            Circle()
                .fill(color)
                .frame(width: 8, height: 8)
            Text(text)
        }
    }
    private func progressDistribution(_ books: [DashboardBook]) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(L("进度分布")).font(NativeTheme.font(16, relativeTo: .headline))
            Text(L("平均 {0}% · 共 {1} 本", String(format: "%.0f", locale: NativeLocalization.locale, dashboard?.averageProgress ?? 0), books.count)).font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
            ForEach(0..<5) { index in
                let count = books.filter { ($0.isFinished ? 4 : min(3, max(0, Int($0.progressPercent / 25)))) == index }.count
                HStack {
                    Text(index == 4 ? L("已读完") : "\(index * 25)–\(index * 25 + 24)%")
                        .frame(minWidth: 70, alignment: .leading)
                        .lineLimit(1).minimumScaleFactor(0.8)
                    NativeThinProgress(value: Double(count), total: Double(max(1, books.count)), height: 4)
                    Text(L("{0} 本", count))
                        .frame(minWidth: 44, alignment: .trailing)
                        .lineLimit(1).fixedSize(horizontal: true, vertical: false)
                }.font(NativeTheme.font(12, relativeTo: .caption))
            }
        }.padding(16).background(NativeTheme.sunk, in: RoundedRectangle(cornerRadius: 18))
    }
    private func load() async {
        // Do not consume a reorder underneath the reader or while its closing
        // cover is still flying to the old slot. Close completion saves the
        // reading record before triggering the next visible refresh. An initial
        // load is allowed during widget handoff: it must mark the destination
        // ready before backend teardown, and has no existing cards to reorder.
        guard store.activeTab == 2, store.readerBook == nil,
              !store.closingReader || value == nil else { return }
        loadRevision += 1
        let revision = loadRevision
        defer { if !Task.isCancelled && revision == loadRevision { store.readyWidgetTabs.insert(2) } }
        do {
            let result: DashboardSnapshot = try await store.request("dashboard.get", ["period": period])
            if !Task.isCancelled && revision == loadRevision && store.activeTab == 2
                && store.readerBook == nil && (!store.closingReader || value == nil) {
                if !result.buckets.contains(where: { $0.id == picked }) { picked = nil }
                value = result
            }
        }
        catch { if !Task.isCancelled && revision == loadRevision { store.failure = error.localizedDescription } }
    }
}

/// Draw the same catalog artwork and clockwise progress reveal as the desktop.
private struct NativeSplitReadingProgress: View {
    let reading: Double
    let listening: Double
    let total: Double
    let listeningColor: Color

    var body: some View {
        GeometryReader { geometry in
            let safeTotal = max(1, total)
            let readingWidth = geometry.size.width * min(1, max(0, reading / safeTotal))
            let combinedWidth = geometry.size.width * min(1, max(0, (reading + listening) / safeTotal))
            let listeningWidth = max(0, combinedWidth - readingWidth)
            ZStack(alignment: .leading) {
                NativeTheme.strong
                HStack(spacing: 0) {
                    if readingWidth > 0 {
                        NativeTheme.ink.frame(width: readingWidth)
                    }
                    if listeningWidth > 0 {
                        listeningColor.frame(width: listeningWidth)
                    }
                }
                if readingWidth >= 2 && listeningWidth >= 2 {
                    NativeTheme.sunk.frame(width: 2).offset(x: readingWidth - 1)
                }
            }
            .clipShape(Capsule())
        }
        .frame(height: 4)
        .accessibilityHidden(true)
    }
}

private struct NativeMedalEmblem: View {
    let icon: String
    let fraction: Double

    var body: some View {
        let artwork = NativeMedalPath.parse(icon)
        let progress = min(1, max(0, fraction.isFinite ? fraction : 0))
        ZStack {
            if progress < 1 {
                layer(artwork, color: NativeTheme.secondary.opacity(0.35))
            }
            if progress >= 1 {
                layer(artwork, color: NativeTheme.ink)
            } else if progress > 0 {
                layer(artwork, color: NativeTheme.ink)
                    .clipShape(NativeMedalReveal(fraction: progress))
            }
        }
    }

    private func layer(_ artwork: CGPath?, color: Color) -> some View {
        GeometryReader { geometry in
            let size = min(geometry.size.width, geometry.size.height)
            ZStack {
                // Keep the ring inside the bounds so partial-progress clipping never shaves cardinal edges.
                Circle().strokeBorder(color, lineWidth: size * 1.45 / 42)
                if let artwork {
                    NativeMedalGlyph(artwork: Path(artwork))
                        .stroke(color, style: StrokeStyle(lineWidth: size * 1.35 / 42, lineCap: .round, lineJoin: .round))
                }
            }.frame(width: geometry.size.width, height: geometry.size.height)
        }
    }
}

/// Fit the actual path bounds, not its original coordinate canvas, in the badge.
private struct NativeMedalGlyph: Shape {
    let artwork: Path
    func path(in rect: CGRect) -> Path {
        let bounds = artwork.cgPath.boundingBoxOfPath
        guard !bounds.isNull && !bounds.isEmpty else { return Path() }
        let scale = min(rect.width, rect.height) * 20 / 42 / max(bounds.width, bounds.height)
        let transform = CGAffineTransform(a: scale, b: 0, c: 0, d: scale,
                                          tx: rect.midX - bounds.midX * scale,
                                          ty: rect.midY - bounds.midY * scale)
        return artwork.applying(transform)
    }
}

private struct NativeMedalReveal: Shape {
    let fraction: Double
    func path(in rect: CGRect) -> Path {
        guard fraction < 1 else { return Path(rect) }
        guard fraction > 0 else { return Path() }
        let center = CGPoint(x: rect.midX, y: rect.midY)
        let radius = hypot(rect.width, rect.height) / 2 + 2
        var path = Path()
        path.move(to: center)
        path.addLine(to: CGPoint(x: center.x, y: center.y - radius))
        path.addArc(center: center, radius: radius, startAngle: .degrees(-90),
                    endAngle: .degrees(-90 + 360 * fraction), clockwise: false)
        path.closeSubpath()
        return path
    }
}

/// Justified, non-interactive body text for material cards. Disables iOS's
/// default push-out line-break strategy so CJK excerpts and notes align cleanly
/// to the trailing card margin without ragged right-side gaps.
struct NativeMaterialBodyText: View {
    let text: String
    let fontSize: CGFloat
    let secondary: Bool
    var lineLimit: Int = 0

    var body: some View {
        NativeMaterialBodyTextView(
            text: text,
            fontSize: fontSize,
            secondary: secondary,
            lineLimit: lineLimit
        )
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(text)
    }
}

private struct NativeMaterialBodyTextView: UIViewRepresentable {
    @Environment(\.nativeUiFont) private var uiFont
    @Environment(\.sizeCategory) private var sizeCategory
    let text: String
    let fontSize: CGFloat
    let secondary: Bool
    let lineLimit: Int

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeUIView(context: Context) -> SelfSizingTextView {
        let view = SelfSizingTextView()
        view.isEditable = false
        view.isSelectable = false
        view.isScrollEnabled = false
        view.isUserInteractionEnabled = false
        view.isAccessibilityElement = false
        view.backgroundColor = .clear
        view.textContainerInset = .zero
        view.textContainer.lineFragmentPadding = 0
        view.adjustsFontForContentSizeCategory = true
        view.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        view.setContentHuggingPriority(.required, for: .vertical)
        view.setContentCompressionResistancePriority(.required, for: .vertical)
        return view
    }

    func updateUIView(_ view: SelfSizingTextView, context: Context) {
        let useSystem = uiFont == 1 || NativeTheme.useSystemFont
        let key = Coordinator.Key(
            text: text,
            fontSize: fontSize,
            secondary: secondary,
            lineLimit: lineLimit,
            useSystemFont: useSystem,
            sizeCategory: sizeCategory
        )
        if context.coordinator.lastKey == key { return }
        context.coordinator.lastKey = key

        view.textContainer.maximumNumberOfLines = max(0, lineLimit)
        view.textContainer.lineBreakMode = lineLimit > 0 ? .byTruncatingTail : .byWordWrapping

        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = .justified
        paragraph.lineSpacing = 4
        paragraph.lineBreakMode = .byWordWrapping
        paragraph.lineBreakStrategy = []

        let font = UIFontMetrics(forTextStyle: .body)
            .scaledFont(for: NativeTheme.uiKitFont(fontSize, useSystem: useSystem))
        let color = UIColor { traits in
            let hex: UInt32 = secondary
                ? (traits.userInterfaceStyle == .dark ? 0xb0b0b0 : 0x5e5e5e)
                : (traits.userInterfaceStyle == .dark ? 0xededed : 0x1c1c1c)
            return UIColor(
                red: CGFloat((hex >> 16) & 0xff) / 255,
                green: CGFloat((hex >> 8) & 0xff) / 255,
                blue: CGFloat(hex & 0xff) / 255,
                alpha: 1
            )
        }
        view.attributedText = NSAttributedString(
            string: text,
            attributes: [.font: font, .foregroundColor: color, .paragraphStyle: paragraph]
        )
        view.invalidateIntrinsicContentSize()
    }

    @available(iOS 16.0, *)
    func sizeThatFits(_ proposal: ProposedViewSize, uiView: SelfSizingTextView, context: Context) -> CGSize? {
        let width = proposal.width ?? uiView.bounds.width
        guard width > 0 else { return nil }
        let fitted = uiView.sizeThatFits(CGSize(width: width, height: .greatestFiniteMagnitude))
        return CGSize(width: width, height: ceil(fitted.height))
    }

    final class Coordinator {
        struct Key: Equatable {
            let text: String
            let fontSize: CGFloat
            let secondary: Bool
            let lineLimit: Int
            let useSystemFont: Bool
            let sizeCategory: ContentSizeCategory
        }
        var lastKey: Key?
    }

    final class SelfSizingTextView: UITextView {
        private var lastLayoutWidth: CGFloat = 0

        override var intrinsicContentSize: CGSize {
            let width = bounds.width > 0 ? bounds.width : UIScreen.main.bounds.width
            let fitted = sizeThatFits(CGSize(width: width, height: .greatestFiniteMagnitude))
            return CGSize(width: UIView.noIntrinsicMetric, height: ceil(fitted.height))
        }

        override func layoutSubviews() {
            super.layoutSubviews()
            if bounds.width > 0 && abs(bounds.width - lastLayoutWidth) > 0.5 {
                lastLayoutWidth = bounds.width
                invalidateIntrinsicContentSize()
            }
        }
    }
}
