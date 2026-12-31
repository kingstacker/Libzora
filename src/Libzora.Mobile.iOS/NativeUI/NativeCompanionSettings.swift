import SwiftUI
import WidgetKit

@available(iOS 17.0, *)
struct NativeCompanionSettings: View {
    @ObservedObject var store: NativeStore
    static let isInstalled: Bool = {
        guard let plugins = Bundle.main.builtInPlugInsURL else { return false }
        return FileManager.default.fileExists(atPath: plugins.appendingPathComponent("LibzoraWidgets.appex").path)
    }()

    static let root: URL? = {
        #if DEBUG
        if Bundle.main.bundleIdentifier == "com.kingstacker.libzora.iossafetycheck" { return nil }
        #endif
        return KkSnapshotStore.groupRootURL
    }()

    // Preserve historical device-only names as international guest preferences; never
    // reuse them for an account or when the library is in a different region.
    static func guestRoot(_ region: Int) -> URL? {
        switch region {
        case NativeAccountRegionPolicy.internationalRegion: return root
        case NativeAccountRegionPolicy.chinaRegion: return root?.appendingPathComponent("guest-china", isDirectory: true)
        default: return nil
        }
    }

    // The picker follows the host's language override; WidgetKit follows iOS.
    static var language: WidgetLanguage { WidgetLocalization.resolve([NativeLocalization.language]) }

    @State private var selection: ReadingCompanion = .tree
    @State private var appearances: [ReadingCompanion: CompanionAppearance] = [:]
    @State private var customNames: [ReadingCompanion: String] = [:]
    @State private var renaming = false
    @State private var renameRole = ReadingCompanion.tree
    @State private var renameScope: NativeAccountScope?
    @State private var renameRegion: Int?
    @State private var saving = false
    @State private var renameDraft = ""
    @State private var failed = false
    @State private var failureMessage = ""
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
                    KkReadingTreeCanvas(profile: growth, companion: effectiveSelection,
                                        appearance: appearances[effectiveSelection])
                        .frame(width: 106, height: 106)
                    VStack(alignment: .leading, spacing: 4) {
                        HStack(spacing: 6) {
                            Text(title(effectiveSelection))
                                .font(NativeTheme.font(17, relativeTo: .headline).weight(.semibold))
                                .foregroundStyle(NativeTheme.ink)
                                .lineLimit(1)
                            Button { beginRename() } label: {
                                Image(systemName: "pencil")
                                    .font(.system(size: 13, weight: .medium))
                                    .foregroundStyle(NativeTheme.secondary)
                                    .frame(width: 28, height: 28)
                                    .contentShape(Rectangle())
                            }
                            .buttonStyle(.plain)
                            .disabled(saving || store.account == nil || store.account?.requiresDataRestart == true
                                      || (store.account?.isLoggedIn == true && store.accountAvatarScope == nil))
                            .accessibilityLabel(L("重命名"))
                            .accessibilityIdentifier("profile.companion.rename")
                        }
                        Text(growth.companionTitle(effectiveSelection, Self.language))
                            .font(NativeTheme.font(13, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.secondary)
                        Text(growth.companionHint(effectiveSelection, Self.language))
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(NativeTheme.muted)
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                }
                .accessibilityElement(children: .contain)
                .accessibilityIdentifier("profile.companion.preview")
                if !effectiveSelection.appearances.isEmpty {
                    appearancePicker(effectiveSelection)
                }
            }

            Section {
                ForEach(ReadingCompanion.allCases, id: \.self) { role in
                    let isLocked = role.isMemberRole && !store.memberPerksUnlocked
                    let label = isLocked ? defaultTitle(role) : title(role)
                    Button { choose(role) } label: {
                        HStack(spacing: 12) {
                            icon(role)
                                .frame(width: 60, height: 60)
                                .accessibilityHidden(true)
                            Text(label)
                                .font(NativeTheme.font())
                                .foregroundStyle(NativeTheme.ink)
                                .lineLimit(1)
                            Spacer(minLength: 8)
                            if isLocked {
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
                    .accessibilityLabel(label)
                    .accessibilityAddTraits(effectiveSelection == role ? .isSelected : [])
                    .accessibilityHint(isLocked ? L("需要试用会员或永久会员。") : "")
                    .disabled(isLocked)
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
            for role in ReadingCompanion.allCases where !role.appearances.isEmpty {
                appearances[role] = role.appearance(from: Self.root)
            }
            reloadNames()
            snapshot = Self.root == nil ? nil : KkSnapshotStore.load()
            if store.accountAvatarScope != nil {
                Task { try? await store.reloadAccount(validate: true) }
            }
        }
        .onChange(of: store.account) { previous, current in
            if previous?.region != current?.region || previous?.scope != current?.scope || current?.requiresDataRestart == true {
                renaming = false
                saving = false
            }
            reloadNames()
        }
        .alert(L("重命名阅读伙伴"), isPresented: $renaming) {
            TextField(defaultTitle(effectiveSelection), text: $renameDraft)
            Button(L("保存")) { saveRename(renameDraft) }
            if customNames[effectiveSelection] != nil {
                Button(L("恢复默认")) { saveRename(nil) }
            }
            Button(L("取消"), role: .cancel) {}
        } message: {
            Text(L("留空可恢复默认名称"))
        }
        .alert(L("操作失败"), isPresented: $failed) {
            Button(L("好"), role: .cancel) { failureMessage = "" }
        } message: {
            Text(failureMessage)
        }
        .nativePageBar(title: WidgetLocalization.companionTitle(Self.language))
    }

    private func defaultTitle(_ role: ReadingCompanion) -> String {
        WidgetLocalization.companionPickerName(role, Self.language)
    }

    private func title(_ role: ReadingCompanion) -> String {
        role.displayName(customNames: customNames, language: Self.language)
    }

    private func beginRename() {
        renameScope = store.accountAvatarScope
        renameRegion = store.account?.region
        renameRole = effectiveSelection
        renameDraft = customNames[renameRole] ?? ""
        renaming = true
    }

    private func saveRename(_ raw: String?) {
        let role = renameRole
        guard !saving, let account = store.account, !account.requiresDataRestart,
              store.accountAvatarScope == renameScope, account.region == renameRegion, role == effectiveSelection else { return }
        if let scope = renameScope {
            let normalized = ReadingCompanion.normalizeCustomName(raw)
            if normalized == customNames[role] { return }
            saving = true
            var args = scope.bridgeArguments
            args["role"] = role.rawValue
            args["name"] = normalized.map { $0 as Any } ?? NSNull()
            Task { @MainActor in
                defer { if store.accountAvatarScope == scope { saving = false } }
                do {
                    let _: AccountStatus = try await store.request("settings.account.companion-name.save", args)
                    // accountChanged carries the canonical map (and concurrent edits).
                    guard store.accountAvatarScope == scope else { return }
                    UISelectionFeedbackGenerator().selectionChanged()
                } catch {
                    if store.accountAvatarScope == scope {
                        failureMessage = error.localizedDescription
                        failed = true
                    }
                }
            }
            return
        }
        guard !account.isLoggedIn else { return }
        do {
            let saved = try role.saveCustomName(raw, in: Self.guestRoot(account.region)) {
                WidgetCenter.shared.reloadTimelines(ofKind: ReadingCompanion.widgetKind)
            }
            customNames[role] = saved
            if account.region != NativeAccountRegionPolicy.internationalRegion {
                let payload = Dictionary(uniqueKeysWithValues: customNames.map { ($0.key.rawValue, $0.value) })
                try ReadingCompanion.projectAccountNames(payload, in: Self.root) {
                    WidgetCenter.shared.reloadTimelines(ofKind: ReadingCompanion.widgetKind)
                }
            }
            UISelectionFeedbackGenerator().selectionChanged()
        } catch {
            failed = true
        }
    }

    private func reloadNames() {
        guard let account = store.account, !account.requiresDataRestart else { customNames = [:]; return }
        if account.isLoggedIn {
            customNames = store.accountAvatarScope == nil ? [:] :
                ReadingCompanion.recognizedNames(account.user?.companionNames ?? [:])
        } else {
            customNames = ReadingCompanion.loadCustomNames(from: Self.guestRoot(account.region))
        }
    }

    private func icon(_ role: ReadingCompanion) -> some View {
        // Show the mature silhouette even when the current profile is a seed.
        // The live preview above still follows actual reading time.
        KkReadingTreeCanvas(profile: Self.pickerProfile, companion: role, appearance: appearances[role],
                            showMilestoneDetails: false)
    }

    private static let pickerProfile = KkReadingTreeProfile(
        totalSeconds: KkTreeStage.ancient.minimumSeconds, todaySeconds: 0,
        streakDays: 0, booksFinished: 0, annotationCount: 0, atmosphere: .standard)

    private func appearancePicker(_ role: ReadingCompanion) -> some View {
        let choices = role.appearances
        let selected = appearances[role] ?? choices.first
        return VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text(L("外观"))
                Spacer()
                Text(selected?.title ?? "").foregroundStyle(NativeTheme.secondary)
            }
            .font(NativeTheme.font(14, relativeTo: .subheadline))
            ViewThatFits(in: .horizontal) {
                appearanceRow(role, choices: choices, selected: selected)
                VStack(spacing: 6) {
                    appearanceRow(role, choices: Array(choices.prefix(3)), selected: selected)
                    appearanceRow(role, choices: Array(choices.dropFirst(3)), selected: selected)
                }
            }
        }
    }

    private func appearanceRow(_ role: ReadingCompanion, choices: [CompanionAppearance],
                               selected: CompanionAppearance?) -> some View {
        HStack(spacing: 4) {
            ForEach(choices, id: \.self) { choice in
                let active = choice == selected
                Button { chooseAppearance(choice, for: role) } label: {
                    KkReadingTreeCanvas(profile: Self.pickerProfile, companion: role, appearance: choice,
                                        showMilestoneDetails: false)
                        .aspectRatio(1, contentMode: .fit)
                        .frame(minWidth: 44, idealWidth: 44, maxWidth: 68, minHeight: 44)
                        .background(Color.accentColor.opacity(active ? 0.09 : 0), in: RoundedRectangle(cornerRadius: 12))
                        .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(active ? Color.accentColor : .clear, lineWidth: 1.5))
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel(choice.title)
                .accessibilityAddTraits(active ? .isSelected : [])
                .accessibilityIdentifier("profile.companion.appearance.\(choice.rawValue)")
            }
        }
    }

    private func chooseAppearance(_ choice: CompanionAppearance, for role: ReadingCompanion) {
        guard role == effectiveSelection, choice != appearances[role] else { return }
        do {
            try role.selectAppearance(choice, in: Self.root) {
                WidgetCenter.shared.reloadTimelines(ofKind: ReadingCompanion.widgetKind)
            }
            appearances[role] = choice
            UISelectionFeedbackGenerator().selectionChanged()
        } catch {
            failureMessage = L("请稍后重试。")
            failed = true
        }
    }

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

private extension CompanionAppearance {
    var title: String {
        switch self {
        case .gray: return L("灰猫")
        case .orange: return L("橘猫")
        case .tabby: return L("狸花猫")
        case .tuxedo: return L("奶牛猫")
        case .calico: return L("三花猫")
        case .ragdoll: return L("布偶猫")
        case .golden: return L("金毛")
        case .shiba: return L("柴犬")
        case .corgi: return L("柯基")
        case .samoyed: return L("萨摩耶")
        case .collie: return L("边牧")
        case .labrador: return L("拉布拉多")
        }
    }
}
