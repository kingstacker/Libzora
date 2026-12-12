import SwiftUI
import WidgetKit

@available(iOS 17.0, *)
struct NativeCompanionSettings: View {
    static let isInstalled: Bool = {
        guard let plugins = Bundle.main.builtInPlugInsURL else { return false }
        return FileManager.default.fileExists(atPath: plugins.appendingPathComponent("LibzoraWidgets.appex").path)
    }()

    private static let root: URL? = {
        #if DEBUG
        if Bundle.main.bundleIdentifier == "com.kingstacker.libzora.iossafetycheck" { return nil }
        #endif
        return KkSnapshotStore.groupRootURL
    }()

    // The picker follows the host's language override; WidgetKit follows iOS.
    static var language: WidgetLanguage { WidgetLocalization.resolve([NativeLocalization.language]) }

    @State private var selection: ReadingCompanion = .tree
    @State private var failed = false

    var body: some View {
        NativeForm {
            Section {
                ForEach(ReadingCompanion.allCases, id: \.self) { role in
                    Button { choose(role) } label: {
                        HStack(spacing: 12) {
                            icon(role)
                                .frame(width: 60, height: 60)
                                .accessibilityHidden(true)
                            Text(title(role))
                                .font(NativeTheme.font())
                                .foregroundStyle(NativeTheme.ink)
                            Spacer(minLength: 8)
                            if selection == role {
                                Image(systemName: "checkmark")
                                    .font(.system(size: 14, weight: .semibold))
                                    .foregroundStyle(Color(uiColor: .systemBlue))
                            }
                        }
                        .contentShape(Rectangle())
                    }
                    .accessibilityLabel(title(role))
                    .accessibilityAddTraits(selection == role ? .isSelected : [])
                    .accessibilityIdentifier("profile.companion.option.\(role.rawValue)")
                }
            } footer: {
                Text(WidgetLocalization.companionDescription(Self.language))
                    .font(NativeTheme.font(12, relativeTo: .caption))
                    .foregroundStyle(NativeTheme.muted)
            }
        }
        .onAppear { selection = ReadingCompanion.load(from: Self.root) }
        .alert(L("操作失败"), isPresented: $failed) {
            Button(L("好"), role: .cancel) {}
        }
        .navigationTitle(WidgetLocalization.companionTitle(Self.language))
        .navigationBarTitleDisplayMode(.inline)
        .navigationBarHidden(false)
        .nativeBackButton()
    }

    private func title(_ role: ReadingCompanion) -> String {
        WidgetLocalization.companionPickerName(role, Self.language)
    }

    @ViewBuilder private func icon(_ role: ReadingCompanion) -> some View {
        if role == .tree {
            NativeTreeBookplate()
        } else {
            Canvas { context, size in
                CompanionPortrait(character: role, reading: true)
                    .draw(in: context, frame: CGRect(origin: .zero, size: size))
            }
        }
    }

    private func choose(_ role: ReadingCompanion) {
        guard role != selection else { return }
        do {
            try role.select(in: Self.root) {
                WidgetCenter.shared.reloadTimelines(ofKind: ReadingCompanion.widgetKind)
            }
            selection = role
            UISelectionFeedbackGenerator().selectionChanged()
        } catch {
            failed = true
        }
    }
}

/// The settings portrait sits on the same baseline as the book-reading pets.
/// No timeline, growth state or WidgetKit art is needed for this small mark.
@available(iOS 17.0, *)
private struct NativeTreeBookplate: View {
    var body: some View {
        Canvas { context, size in
            let unit = min(size.width, size.height) / 60
            context.translateBy(x: size.width / 2, y: size.height / 2)
            context.scaleBy(x: unit, y: unit)
            context.translateBy(x: -30, y: -30)

            let ink = NativeTheme.ink
            let pen = StrokeStyle(lineWidth: 1.15, lineCap: .round, lineJoin: .round)
            func point(_ x: CGFloat, _ y: CGFloat) -> CGPoint { CGPoint(x: x, y: y) }

            let crown = Path { p in
                p.move(to: point(29, 32))
                p.addCurve(to: point(16, 19), control1: point(16, 39), control2: point(6, 25))
                p.addCurve(to: point(24, 12), control1: point(16, 14), control2: point(19, 11))
                p.addCurve(to: point(39, 15), control1: point(29, 4), control2: point(39, 7))
                p.addCurve(to: point(44, 22), control1: point(43, 15), control2: point(45, 18))
                p.addCurve(to: point(29, 32), control1: point(53, 30), control2: point(40, 39))
                p.closeSubpath()
            }
            context.fill(crown, with: .color(ink.opacity(0.14)))
            context.stroke(crown, with: .color(ink), style: pen)

            let drawing = Path { p in
                // The trunk meets the spine of the open book.
                p.move(to: point(30, 41))
                p.addQuadCurve(to: point(30, 20), control: point(28, 30))
                p.move(to: point(29, 29))
                p.addQuadCurve(to: point(21, 23), control: point(24, 27))
                p.move(to: point(29.5, 26))
                p.addQuadCurve(to: point(37, 21), control: point(35, 24))
                for side: CGFloat in [-1, 1] {
                    p.move(to: point(30, 41))
                    p.addQuadCurve(to: point(30 + 16 * side, 38), control: point(30 + 7 * side, 36))
                    p.addLine(to: point(30 + 16 * side, 47))
                    p.addQuadCurve(to: point(30, 50), control: point(30 + 7 * side, 46))
                    p.move(to: point(30 + 19 * side, 41))
                    p.addLine(to: point(30 + 19 * side, 50))
                    p.addQuadCurve(to: point(30, 53), control: point(30 + 8 * side, 49))
                }
                p.move(to: point(30, 41))
                p.addLine(to: point(30, 50))
            }
            context.stroke(drawing, with: .color(ink), style: pen)
            let ribbon = Path { p in
                p.move(to: point(37, 47.5))
                p.addLine(to: point(37, 54))
                p.addLine(to: point(39, 52))
                p.addLine(to: point(41, 53.5))
                p.addLine(to: point(41, 47))
                p.closeSubpath()
            }
            context.fill(ribbon, with: .color(ink))
        }
    }
}
