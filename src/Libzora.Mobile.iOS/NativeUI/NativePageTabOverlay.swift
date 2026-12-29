import SwiftUI

struct NativePageTabOverlay: View {
    let tabs: [NativePageTab]
    let expanded: Bool
    let margin: CGFloat
    let top: CGFloat
    let bottom: CGFloat
    let onExpand: () -> Void
    let onOpen: (NativePageTab) -> Void

    var body: some View {
        GeometryReader { geometry in
            let placements = NativePageTabLayout.placements(tabs, in: geometry.size, expanded: expanded,
                                                            margin: margin, top: top, bottom: bottom)
            // Keep the transparent area out of hit testing. Only individual
            // paper buttons have a content shape, inside their local frames.
            ForEach(placements) { placement in
                NativePageTabButton(placement: placement, expanded: expanded,
                                    onExpand: onExpand, onOpen: onOpen)
                    .position(x: placement.hitFrame.midX, y: placement.hitFrame.midY)
            }
            .transaction { $0.animation = nil }
        }
    }
}

private struct NativePageTabButton: View {
    let placement: NativePageTabLayout.Placement
    let expanded: Bool
    let onExpand: () -> Void
    let onOpen: (NativePageTab) -> Void
    @State private var choosing = false
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private var tab: NativePageTab { placement.tabs[0] }
    private var grouped: Bool { placement.tabs.count > 1 }
    private var dark: Bool { scheme == .dark }

    var body: some View {
        Button {
            if !expanded { onExpand() }
            else if grouped { choosing = true }
            else { onOpen(tab) }
        } label: {
            paper
                .frame(width: placement.paperWidth, height: placement.hitFrame.height)
                .animation(reduceMotion ? nil : .easeOut(duration: 0.18), value: expanded)
                .frame(width: placement.hitFrame.width, alignment: tab.left ? .leading : .trailing)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(grouped ? L("{0} 条", placement.tabs.count) : tab.title)
        .accessibilityHint(expanded ? L("编辑页边贴") : L("展开"))
        .accessibilityIdentifier(expanded ? (grouped ? "reader.pageTab.group" : "reader.pageTab.open")
                                          : "reader.pageTab.expand")
        // The reader can retract a temporary reveal while the chooser is open.
        // Keep the presentation attached to the same button in both states.
        .confirmationDialog(L("编辑页边贴"), isPresented: $choosing, titleVisibility: .visible) {
            ForEach(placement.tabs) { item in
                Button { onOpen(item) } label: { Text(verbatim: choiceTitle(item)) }
            }
            Button(L("取消"), role: .cancel) {}
        }
    }

    private func choiceTitle(_ item: NativePageTab) -> String {
        let excerpt = item.quote.prefix(28).split(whereSeparator: \.isWhitespace).joined(separator: " ")
        return excerpt.isEmpty || excerpt == item.title ? item.title : "\(item.title) · \(excerpt)"
    }

    private var paper: some View {
        let shape = PageTabPaper(left: tab.left, radius: expanded ? 8 : 2)
        let tint = NativeHighlightPalette.color(for: tab.color) ?? .yellow
        let shade = dark ? Color.black : Color.white
        return shape.fill(tint)
            .overlay(shape.fill(LinearGradient(colors: [shade.opacity(dark ? 0.54 : 0.2),
                                                        shade.opacity(dark ? 0.65 : 0.03)],
                                               startPoint: .top, endPoint: .bottom)))
            .overlay(shape.stroke(dark ? Color.white.opacity(0.15) : Color.black.opacity(0.06), lineWidth: 0.5))
            .shadow(color: .black.opacity(dark ? 0.32 : 0.17), radius: expanded ? 1.6 : 0.8, y: 1.4)
            .overlay {
                if expanded {
                    caption.foregroundStyle(dark ? Color.white : Color.black.opacity(0.9))
                }
            }
    }

    @ViewBuilder private var caption: some View {
        if grouped {
            VStack(spacing: 3) {
                Image(systemName: "square.stack").font(.system(size: 11))
                Text(verbatim: String(placement.tabs.count))
                    .font(.system(size: 11, weight: .semibold, design: .rounded))
                    .lineLimit(1).minimumScaleFactor(0.6)
            }
            .padding(.horizontal, 1)
        } else {
            let title = tab.title.trimmingCharacters(in: .whitespacesAndNewlines)
            if title.allSatisfy(\.isASCII) {
                Text(verbatim: title)
                    .font(.system(size: 13, weight: .medium, design: .serif))
                    .lineLimit(1).minimumScaleFactor(0.7)
                    .frame(width: 44, height: placement.paperWidth)
                    .rotationEffect(.degrees(tab.left ? -90 : 90))
            } else {
                let glyphs = Array(title.lazy.filter { !$0.isWhitespace }.prefix(4))
                let size: CGFloat = glyphs.count == 4 ? 10.5 : (glyphs.count == 3 ? 12.5 : 13.5)
                VStack(spacing: glyphs.count <= 2 ? 3 : 0) {
                    ForEach(glyphs.indices, id: \.self) { index in
                        Text(verbatim: String(glyphs[index]))
                            .font(.system(size: size, design: .serif))
                            .lineLimit(1)
                            .frame(height: size + 1)
                    }
                }
            }
        }
    }
}

private struct PageTabPaper: Shape {
    let left: Bool
    let radius: CGFloat

    func path(in rect: CGRect) -> Path {
        let corners: UIRectCorner = left ? [.topRight, .bottomRight] : [.topLeft, .bottomLeft]
        return Path(UIBezierPath(roundedRect: rect, byRoundingCorners: corners,
                                 cornerRadii: CGSize(width: radius, height: radius)).cgPath)
    }
}
