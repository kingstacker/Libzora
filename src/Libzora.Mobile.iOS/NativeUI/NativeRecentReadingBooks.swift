import SwiftUI

/// Keep each card's book identity across refreshes so a recently read book
/// slides to the leading slot rather than being replaced in place.
struct NativeRecentReadingBooks: View {
    @ObservedObject var store: NativeStore
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let items: [DashboardBook]
    private var mutedText: Color { store.preferences.colorfulMode ? NativeTheme.mutedOnColorful : NativeTheme.muted }
    private var reorderAnimation: Animation? {
        reduceMotion ? nil : .easeInOut(duration: 0.4)
    }

    var body: some View {
        let library = Dictionary(store.library.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
        let visibleItems = items.filter { library[$0.bookId] != nil }
        let ids = visibleItems.map(\.bookId)
        ScrollViewReader { proxy in
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(alignment: .top, spacing: 14) {
                    ForEach(visibleItems) { item in
                        if let book = library[item.bookId] {
                            recentBook(item, book: book).id(book.id)
                        }
                    }
                }
                .padding(.vertical, 4)
                .animation(reorderAnimation, value: ids)
            }
            .accessibilityIdentifier("dashboard.recentBooks")
            .onChange(of: ids.first) { first in
                guard let first else { return }
                // Also reveal the promoted card when the user had scrolled
                // further along the strip before opening another book.
                withAnimation(reorderAnimation) { proxy.scrollTo(first, anchor: .leading) }
            }
        }
    }

    private func recentBook(_ item: DashboardBook, book: LibraryBook) -> some View {
        let coverKey = "dashboardRecent:\(book.id)"
        return Button {
            let frame = NativeBookCoverFrames.get(coverKey)
            store.perform {
                try await store.openReader(book, sourceFrame: frame, sourceKey: coverKey, source: .dashboard)
            }
        } label: {
            VStack(alignment: .leading, spacing: 6) {
                BookCover(book: book, width: 96, height: 138)
                    .trackBookOpenFrame(key: coverKey)
                    .opacity(store.isBookCoverHidden(forKey: coverKey) ? 0 : 1)
                Text(book.title).font(NativeTheme.font(13)).lineLimit(1)
                HStack(spacing: 6) {
                    NativeThinProgress(value: item.progressPercent)
                    Text("\(item.progressPercent, specifier: "%.0f")%")
                        .font(NativeTheme.font(11, relativeTo: .caption2)).foregroundStyle(mutedText)
                }
            }.frame(width: 96).contentShape(Rectangle())
        }.buttonStyle(.plain).allowsHitTesting(!store.openingReader && !store.closingReader)
            .accessibilityIdentifier("dashboard.recent.\(book.id)")
    }
}
