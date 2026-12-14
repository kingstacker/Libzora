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
    @State private var snapshot: KkSnapshot?

    private var profile: KkReadingTreeProfile {
        if let snapshot { return KkReadingTreeProfile(snapshot: snapshot) }
        return KkReadingTreeProfile(totalSeconds: 0, todaySeconds: 0, streakDays: 0, booksFinished: 0,
                                   annotationCount: 0, atmosphere: .resolve(for: Date()))
    }

    private var effectiveSelection: ReadingCompanion {
        selection.effective(member: store.memberPerksUnlocked)
    }

    var body: some View {
        NativeForm {
            Section {
                let growth = profile
                HStack(spacing: 14) {
                    KkReadingTreeCanvas(profile: growth, companion: effectiveSelection)
                        .frame(width: 106, height: 106)
                    VStack(alignment: .leading, spacing: 4) {
                        Text(title(effectiveSelection))
                            .font(NativeTheme.font(17, relativeTo: .headline).weight(.semibold))
                            .foregroundStyle(NativeTheme.ink)
                        Text(growth.companionTitle(effectiveSelection, Self.language))
                            .font(NativeTheme.font(13, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.secondary)
                        Text(growth.companionHint(effectiveSelection, Self.language))
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(NativeTheme.muted)
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                }
                .accessibilityElement(children: .combine)
                .accessibilityIdentifier("profile.companion.preview")
            }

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
                            if !store.memberPerksUnlocked && role.isMemberRole {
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
                    .accessibilityHint(role.isMemberRole && !store.memberPerksUnlocked ? L("需要 7 天试用会员或永久会员。") : "")
                    .disabled(role.isMemberRole && !store.memberPerksUnlocked)
                    .accessibilityIdentifier("profile.companion.option.\(role.rawValue)")
                }
            } footer: {
                Text(WidgetLocalization.companionDescription(Self.language))
                    .font(NativeTheme.font(12, relativeTo: .caption))
                    .foregroundStyle(NativeTheme.muted)
            }
        }
        .onAppear {
            selection = ReadingCompanion.load(from: Self.root)
            snapshot = Self.root == nil ? nil : KkSnapshotStore.load()
        }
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

    private func icon(_ role: ReadingCompanion) -> some View {
        // Show the mature silhouette even when the current profile is a seed.
        // The live preview above still follows actual reading time.
        KkReadingTreeCanvas(profile: Self.pickerProfile, companion: role)
    }

    private static let pickerProfile = KkReadingTreeProfile(
        totalSeconds: KkTreeStage.ancient.minimumSeconds, todaySeconds: 0,
        streakDays: 0, booksFinished: 0, annotationCount: 0, atmosphere: .standard)

    private func choose(_ role: ReadingCompanion) {
        guard store.memberPerksUnlocked || !role.isMemberRole, role != effectiveSelection else { return }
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
