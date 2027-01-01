import SwiftUI
import UIKit

struct NativePageTabOverlay: View {
    let tabs: [NativePageTab]
    let currentIDs: Set<String>
    let layout: NativePageTabLayout
    @Binding var scrollTarget: String?
    let onInteraction: (Bool) -> Void
    let onExpand: () -> Void
    let onJump: (NativePageTab) -> Void
    let onEdit: (NativePageTab) -> Void

    private func activate(_ tab: NativePageTab) {
        if layout.tapExpands { onExpand() } else { onJump(tab) }
    }

    var body: some View {
        ScrollViewReader { proxy in
            ScrollView(.vertical, showsIndicators: false) {
                LazyVStack(spacing: NativePageTabLayout.spacing) {
                    ForEach(tabs) { tab in
                        NativePageTabButton(tab: tab, current: currentIDs.contains(tab.id), layout: layout, onJump: activate, onEdit: onEdit)
                    }
                }
                .overlay {
                    // Coordinates belong to the scrolling content, not the viewport.
                    // Gaps absorb touches too, but don't activate a neighbouring row.
                    PageTabTouchSurface(onInteraction: onInteraction, onSwipeLeft: layout.tapExpands ? onExpand : nil) { y, editing in
                        let pitch = layout.rowHeight + NativePageTabLayout.spacing
                        guard y >= 0, y.truncatingRemainder(dividingBy: pitch) < layout.rowHeight else { return }
                        let row = Int(y / pitch)
                        guard tabs.indices.contains(row) else { return }
                        (editing ? onEdit : activate)(tabs[row])
                    }
                }
            }
            .frame(width: layout.hitWidth, height: layout.frame.height)
            .clipped()
            .contentShape(Rectangle())
            .task(id: scrollTarget) {
                guard let id = scrollTarget else { return }
                // Wait until the new row belongs to this scroll view, even if
                // the editor was covering the rail when the event arrived.
                await Task.yield()
                guard !Task.isCancelled, scrollTarget == id else { return }
                proxy.scrollTo(id)
                scrollTarget = nil
            }
        }
        .frame(width: layout.hitWidth, height: layout.frame.height)
    }
}

/// A real UIKit hit target above the sibling Avalonia reader. UIKit keeps the
/// original target when a finger leaves the rail, even if a tap fails. Keeping
/// this inside the ScrollView lets its ancestor pan recognizer scroll normally.
private struct PageTabTouchSurface: UIViewRepresentable {
    let onInteraction: (Bool) -> Void
    let onSwipeLeft: (() -> Void)?
    let onActivate: (CGFloat, Bool) -> Void

    func makeUIView(context: Context) -> UIView {
        let view = UIView()
        view.isAccessibilityElement = false // The SwiftUI rows expose both actions.
        let coordinator = context.coordinator
        let tap = UITapGestureRecognizer(target: coordinator, action: #selector(Coordinator.tap(_:)))
        let edit = UILongPressGestureRecognizer(target: coordinator, action: #selector(Coordinator.edit(_:)))
        edit.minimumPressDuration = 0.45
        edit.allowableMovement = 8
        tap.require(toFail: edit)
        view.addGestureRecognizer(tap)
        view.addGestureRecognizer(edit)

        // Observe the entire contact, not just the period before tap/hold
        // recognition fails. Scrolling can recycle the row under the finger.
        let contact = UILongPressGestureRecognizer(target: coordinator, action: #selector(Coordinator.contact(_:)))
        contact.minimumPressDuration = 0
        contact.cancelsTouchesInView = false
        contact.delegate = coordinator
        view.addGestureRecognizer(contact)
        return view
    }

    func makeCoordinator() -> Coordinator { Coordinator(self) }
    func updateUIView(_ view: UIView, context: Context) { context.coordinator.surface = self }
    static func dismantleUIView(_ view: UIView, coordinator: Coordinator) { coordinator.releaseContact() }

    @MainActor final class Coordinator: NSObject, UIGestureRecognizerDelegate {
        var surface: PageTabTouchSurface
        private var pressed = false
        private var revealOrigin: CGPoint?

        init(_ surface: PageTabTouchSurface) { self.surface = surface }

        // Remember the original window coordinate before edge gestures or the scroll view
        // delay recognition. Content coordinates move while scrolling the rail.
        func gestureRecognizer(_ gestureRecognizer: UIGestureRecognizer, shouldReceive touch: UITouch) -> Bool {
            revealOrigin = surface.onSwipeLeft == nil ? nil : touch.location(in: nil)
            return true
        }

        func gestureRecognizer(_ gestureRecognizer: UIGestureRecognizer,
                               shouldRecognizeSimultaneouslyWith otherGestureRecognizer: UIGestureRecognizer) -> Bool {
            true // Only the passive contact observer has this delegate.
        }

        private func trackReveal(_ point: CGPoint) {
            guard let start = revealOrigin else { return }
            let left = start.x - point.x
            let vertical = abs(point.y - start.y)
            if (vertical >= 10 && vertical >= left) || left < -10 {
                revealOrigin = nil
            } else if left >= 20 && left > vertical * 1.5 {
                revealOrigin = nil
                surface.onSwipeLeft?()
            }
        }

        @objc func contact(_ gesture: UILongPressGestureRecognizer) {
            switch gesture.state {
            case .began:
                pressed = true
                surface.onInteraction(true)
                trackReveal(gesture.location(in: nil))
            case .changed: trackReveal(gesture.location(in: nil))
            case .ended:
                trackReveal(gesture.location(in: nil))
                releaseContact()
            case .cancelled, .failed: releaseContact()
            default: break
            }
        }

        func releaseContact() {
            revealOrigin = nil
            guard pressed else { return }
            pressed = false
            surface.onInteraction(false)
        }

        @objc func tap(_ gesture: UITapGestureRecognizer) {
            surface.onActivate(gesture.location(in: gesture.view).y, false)
        }

        @objc func edit(_ gesture: UILongPressGestureRecognizer) {
            guard gesture.state == .began else { return }
            revealOrigin = nil
            surface.onActivate(gesture.location(in: gesture.view).y, true)
        }
    }
}

private struct NativePageTabButton: View {
    let tab: NativePageTab
    let current: Bool
    let layout: NativePageTabLayout
    let onJump: (NativePageTab) -> Void
    let onEdit: (NativePageTab) -> Void
    @Environment(\.colorScheme) private var scheme

    private var tip: CGFloat { layout.tipWidth(current: current) }
    private var dark: Bool { scheme == .dark }

    var body: some View {
        paper
            .frame(width: layout.paperWidth + tip, height: layout.rowHeight)
            .frame(width: layout.hitWidth, alignment: .trailing)
            .contentShape(Rectangle())
            .accessibilityElement(children: .ignore)
            .accessibilityAddTraits(current ? [.isButton, .isSelected] : .isButton)
            .accessibilityLabel(Text(verbatim: tab.title))
            .accessibilityHint(layout.tapExpands ? L("展开全部") : L("跳转到原文"))
            .accessibilityAction { onJump(tab) }
            .accessibilityAction(named: Text(L("编辑页边贴"))) { onEdit(tab) }
            .accessibilityIdentifier(layout.tapExpands ? "reader.pageTab.expand" : "reader.pageTab.jump")
    }

    private var paper: some View {
        let shape = PageTabPaper(tip: tip)
        let tint = NativeHighlightPalette.color(for: tab.color) ?? .yellow
        let shade = dark ? Color.black : Color.white
        return shape.fill(tint)
            .overlay(shape.fill(LinearGradient(colors: [shade.opacity(dark ? 0.46 : 0.13),
                                                        shade.opacity(dark ? 0.58 : 0.01)],
                                               startPoint: .top, endPoint: .bottom)))
            .overlay(shape.stroke(dark ? Color.white.opacity(0.15) : Color.black.opacity(0.19), lineWidth: 0.5))
            .shadow(color: .black.opacity(dark ? 0.32 : 0.17), radius: layout.showsTitle ? 1.6 : 0.8, y: 1.4)
            .overlay(alignment: .trailing) {
                if layout.showsTitle {
                    caption.foregroundStyle(dark ? Color.white : Color.black.opacity(0.9))
                        .frame(width: layout.paperWidth)
                }
            }
    }

    @ViewBuilder private var caption: some View {
        let title = tab.title.trimmingCharacters(in: .whitespacesAndNewlines)
        if title.allSatisfy(\.isASCII) {
            Text(verbatim: title)
                .font(.system(size: 15, weight: .semibold, design: .serif))
                .lineLimit(1).minimumScaleFactor(0.7)
                .frame(width: layout.rowHeight - 8, height: layout.paperWidth)
                .rotationEffect(.degrees(90))
        } else {
            let glyphs = Array(title.lazy.filter { !$0.isWhitespace }.prefix(4))
            let size = min(16, (layout.rowHeight - 10) / CGFloat(max(1, glyphs.count)))
            VStack(spacing: glyphs.count <= 2 ? 3 : 0) {
                ForEach(glyphs.indices, id: \.self) { index in
                    Text(verbatim: String(glyphs[index]))
                        .font(.system(size: size, weight: .medium, design: .serif))
                        .lineLimit(1)
                        .frame(height: size + 1)
                }
            }
        }
    }
}

private struct PageTabPaper: Shape {
    let tip: CGFloat

    func path(in rect: CGRect) -> Path {
        var path = Path()
        path.move(to: CGPoint(x: rect.minX + tip, y: rect.minY))
        path.addLine(to: CGPoint(x: rect.maxX, y: rect.minY))
        path.addLine(to: CGPoint(x: rect.maxX, y: rect.maxY))
        path.addLine(to: CGPoint(x: rect.minX + tip, y: rect.maxY))
        if tip > 0 { path.addLine(to: CGPoint(x: rect.minX, y: rect.midY)) }
        path.closeSubpath()
        return path
    }
}
