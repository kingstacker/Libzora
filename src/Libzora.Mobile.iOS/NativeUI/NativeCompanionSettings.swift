import SwiftUI
import WidgetKit

@available(iOS 17.0, *)
struct NativeCompanionSettings: View {
    @ObservedObject var store: NativeStore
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

    private var effectiveSelection: ReadingCompanion {
        store.memberPerksUnlocked ? selection : .tree
    }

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
                            if !store.memberPerksUnlocked && role != .tree {
                                Image(systemName: "lock")
                                    .foregroundStyle(NativeTheme.secondary)
                                    .accessibilityHidden(true)
                            } else if effectiveSelection == role {
                                Image(systemName: "checkmark")
                                    .font(.system(size: 14, weight: .semibold))
                                    .foregroundStyle(Color(uiColor: .systemBlue))
                            }
                        }
                        .contentShape(Rectangle())
                    }
                    .accessibilityLabel(title(role))
                    .accessibilityAddTraits(effectiveSelection == role ? .isSelected : [])
                    .accessibilityHint(role != .tree && !store.memberPerksUnlocked ? L("需要 7 天试用会员或永久会员。") : "")
                    .disabled(role != .tree && !store.memberPerksUnlocked)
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
            // Match the WidgetKit gallery, not the user's private reading history.
            // Scale the completed scene so minimum stroke widths shrink with it.
            let profile = KkReadingTreeProfile(snapshot: .sample(language: Self.language), isPreview: true)
            let canvas = KkTreeSkeleton.canonicalCanvasSize
            GeometryReader { proxy in
                KkReadingTreeCanvas(profile: profile)
                    .frame(width: canvas.width, height: canvas.height)
                    .scaleEffect(min(proxy.size.width / canvas.width, proxy.size.height / canvas.height))
                    .position(x: proxy.size.width / 2, y: proxy.size.height / 2)
            }
            .clipped()
        } else {
            Canvas { context, size in
                CompanionPortrait(character: role, reading: true)
                    .draw(in: context, frame: CGRect(origin: .zero, size: size))
            }
        }
    }

    private func choose(_ role: ReadingCompanion) {
        guard store.memberPerksUnlocked || role == .tree, role != effectiveSelection else { return }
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
