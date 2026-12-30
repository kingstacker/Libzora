import SwiftUI
import UIKit

struct NativeProfilePage: View {
    @ObservedObject var store: NativeStore
    @Environment(\.colorScheme) private var scheme
    @Environment(\.horizontalSizeClass) private var sizeClass
    @State private var summary: ProfileSummary?
    @State private var showingAiSettings = false
    @State private var membershipForeground = NativeMembershipForeground(
        uiKitIsBackground: UIApplication.shared.applicationState == .background)
    @ObservedObject private var membershipReads: NativeAccountMembershipReads

    init(store: NativeStore) {
        self.store = store
        self.membershipReads = store.membershipReads
    }

    private var account: AccountStatus? { store.account }
    private var membership: AccountMembership? { membershipReads.summaryObservation(for: membershipKey) }
    private var membershipKey: NativeMembershipReadKey {
        let scope = account.flatMap { value in
            !value.requiresDataRestart && store.isAccountAvailable(for: value.region) ? value.scope : nil
        }
        return membershipReads.request(scope: scope,
                                       foreground: membershipForeground.isForeground,
                                       automatic: store.canRefreshAutomatically)
    }
    private var cloudMembership: NativeOfficialCloudStorageObservation? {
        membershipReads.officialObservation(for: membershipKey)
    }
    private var fullBeta: Bool {
        Bundle.main.object(forInfoDictionaryKey: "LibzoraAccountDeployment") as? String == "full-beta"
    }

    private var cardOuterInset: CGFloat { sizeClass == .regular ? NativeAdaptiveLayout.pageInset : 16 }
    private var secondaryColor: Color { store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary }
    private var detailColor: Color { store.isColorfulModeActive ? NativeTheme.mutedOnColorful : NativeTheme.muted }
    private var cardDividerColor: Color {
        if store.isColorfulModeActive {
            return scheme == .dark ? Color.white.opacity(0.10) : Color.black.opacity(0.08)
        }
        return scheme == .dark ? Color.white.opacity(0.08) : Color.black.opacity(0.07)
    }

    var body: some View {
        ScrollView {
            VStack(spacing: 0) {
                HStack(spacing: 0) {
                    NativePageTitle(title: L("我的"), identifier: "page.profile")
                    Spacer(minLength: 0)
                }.modifier(NativePageMasthead())
                profileContent
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .accessibilityElement(children: .contain).accessibilityIdentifier("profile.content")
        }
        .background { profileBackground }
        .navigationBarHidden(true)
        .overlay(alignment: .top) { NativeStatusBarGlass() }
        .onAppear {
            let state = UIApplication.shared.applicationState
            if state != .inactive { membershipForeground.observe(.snapshot(background: state == .background)) }
            if showAccountEntry, store.account?.isLoggedIn == true, store.canRefreshAutomatically {
                Task { try? await store.reloadAccount(validate: true) }
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
            membershipForeground.observe(.didBecomeActive)
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didEnterBackgroundNotification)) { _ in
            membershipForeground.observe(.didEnterBackground)
        }
        .task(id: membershipKey) {
            if showAccountEntry { await membershipReads.readAccount(membershipKey, store: store) }
        }
        .task(id: membershipReads.nextRead(for: membershipKey)) {
            let key = membershipKey
            if showAccountEntry, let deadline = membershipReads.nextRead(for: key) {
                await membershipReads.readWhenDue(key, at: deadline, store: store)
            }
        }
        .task(id: store.accountAvatarScope) {
            if let scope = store.accountAvatarScope { try? await store.loadAccountAvatar(for: scope) }
        }
        .task(id: store.uiLanguage) {
            do {
                let revision = store.accountRevision
                let result: ProfileSummary = try await store.request("settings.profile")
                guard !Task.isCancelled else { return }
                summary = result; store.acceptSnapshot(result.account, revision: revision)
            }
            catch { if !Task.isCancelled { store.failure = error.localizedDescription } }
        }
    }

    @ViewBuilder private var profileBackground: some View {
        if store.isColorfulModeActive {
            NativeAmbientBackground()
        } else {
            Color(uiColor: .systemGroupedBackground).ignoresSafeArea()
        }
    }

    private var profileContent: some View {
        VStack(alignment: .leading, spacing: 0) {
            accountSection

            groupLabel(L("阅读与外观"))
            profileCard {
                themeRow
                cardDivider()
                uiFontRow
                cardDivider()
                languageRow
                cardDivider()
                NavigationLink { NativeLibrarySettings(store: store) } label: {
                    profileRow(title: L("书库设置"))
                }.accessibilityIdentifier("profile.librarySettings")
            }

            groupLabel(L("服务与扩展"))
            profileCard {
                Button {
                    store.perform {
                        let allowed: Bool = try await store.request("settings.ai.enter")
                        if allowed && !Task.isCancelled { showingAiSettings = true }
                    }
                } label: {
                    profileRow(title: L("AI 助手"), value: summary?.ai ?? "")
                }
                .buttonStyle(NativeProfileCardRowButtonStyle())
                .accessibilityIdentifier("profile.ai")
                .background {
                    NavigationLink(isActive: $showingAiSettings) {
                        NativeAiSettings(store: store)
                    } label: { EmptyView() }.hidden()
                }
                cardDivider()
                NavigationLink { NativeEmailSettings(store: store) } label: {
                    profileRow(title: L("发送到 Kindle"), value: summary?.kindle ?? "")
                }.accessibilityIdentifier("profile.kindle")
                if #available(iOS 17.0, *), NativeCompanionSettings.isInstalled {
                    cardDivider()
                    NavigationLink { NativeCompanionSettings(store: store) } label: {
                        profileRow(title: WidgetLocalization.companionSettingsTitle(NativeCompanionSettings.language))
                    }.accessibilityIdentifier("profile.companion")
                }
                cardDivider()
                NavigationLink { NativeSpeechSettingsPage(store: store) } label: {
                    profileRow(title: NativeLocalization.compact("speech", fallback: L("朗读设置")))
                }.accessibilityLabel(L("朗读设置")).accessibilityIdentifier("profile.speech")
                cardDivider()
                NavigationLink { NativeDictionary(store: store, initialTerm: "") } label: {
                    profileRow(title: L("本地词典"))
                }.accessibilityIdentifier("profile.dictionary")
                cardDivider()
                NavigationLink { NativePrivacySettings(store: store) } label: {
                    profileRow(title: L("隐私授权"))
                }.accessibilityIdentifier("profile.privacy")
            }

            groupLabel(L("数据与存储"))
            profileCard {
                NavigationLink { NativeStoragePage(store: store) } label: {
                    profileRow(title: L("存储占用"), value: summary?.storage ?? "—")
                }.accessibilityIdentifier("profile.storage")
                cardDivider()
                NavigationLink { NativeBackupPage(store: store) } label: {
                    profileRow(title: L("备份与恢复"))
                }.accessibilityIdentifier("profile.backup")
                cardDivider()
                NavigationLink { NativeTrash(store: store) } label: {
                    profileRow(title: L("回收站"))
                }.accessibilityIdentifier("profile.trash")
            }

            groupLabel(L("支持与关于"))
            profileCard {
                NavigationLink { NativeFeedbackPage(store: store) } label: {
                    profileRow(title: L("问题反馈"))
                }.accessibilityIdentifier("profile.feedback")
                cardDivider()
                NavigationLink { NativeAboutPage(store: store, version: summary?.version ?? "") } label: {
                    profileRow(title: L("关于 Libzora"), value: summary?.version ?? "")
                }.accessibilityIdentifier("profile.about")
            }
        }
        .padding(.horizontal, cardOuterInset)
        .padding(.top, 8)
        .padding(.bottom, 28)
        .buttonStyle(NativeProfileCardRowButtonStyle())
    }

    private var showAccountEntry: Bool {
#if LIBZORA_ENABLE_ACCOUNT_UI
        true
#else
        false
#endif
    }

    /// Account identity and cloud sync share the lead card, mirroring iOS Settings'
    /// Apple Account + iCloud grouping.
    @ViewBuilder private var accountSection: some View {
        profileCard {
            if showAccountEntry, let current = account, store.isAccountAvailable(for: current.region) {
                let signedIn = account?.isLoggedIn == true
                let name = signedIn ? (account?.user?.username ?? L("已登录")) : L("登录 / 注册")
                NavigationLink { NativeAccountPage(store: store) } label: {
                    TimelineView(.explicit(profileRedrawDates)) { clock in
                        let now = max(.now, clock.date)
                        HStack(spacing: 14) {
                            avatar(signedIn: signedIn, name: name)
                            VStack(alignment: .leading, spacing: 5) {
                                HStack(alignment: .center, spacing: 8) {
                                    Text(name)
                                        .font(NativeTheme.font(20, relativeTo: .title3).weight(.semibold))
                                        .foregroundStyle(NativeTheme.ink)
                                        .lineLimit(1)
                                        .minimumScaleFactor(0.75)
                                        .truncationMode(.tail)
                                    if signedIn, let badge = profileBadge(at: now) {
                                        NativePlanBadge(text: badge.text, accent: badge.accent)
                                            .fixedSize()
                                    }
                                }
                                if let subtitle = accountSubtitle(at: now) {
                                    Text(subtitle)
                                        .font(NativeTheme.font(12, relativeTo: .caption))
                                        .foregroundStyle(detailColor).lineLimit(2)
                                        .accessibilityIdentifier("profile.account.type")
                                }
                            }
                            Spacer(minLength: 8)
                            Image(systemName: "chevron.right").font(.system(size: 12, weight: .medium))
                                .foregroundStyle(detailColor.opacity(0.85))
                        }
                        .padding(.horizontal, 16)
                        .padding(.vertical, 16)
                        .contentShape(Rectangle())
                    }
                }.accessibilityIdentifier("profile.account")
                    .accessibilityValue(store.accountAvatarName)
                cardDivider()
            } else if showAccountEntry, account != nil {
                Text(L("当前书库暂不支持账号服务，仍可在本地阅读。"))
                    .font(NativeTheme.font(14, relativeTo: .subheadline))
                    .foregroundStyle(secondaryColor)
                    .padding(16)
                    .accessibilityIdentifier("profile.account.localOnly")
                cardDivider()
            }
            NavigationLink { NativeSyncSettings(store: store) } label: {
                profileRow(title: L("云同步"), value: summary?.sync ?? "")
            }.accessibilityIdentifier("profile.sync")
        }
    }

    private var themeRow: some View {
        let isChinese = store.uiLanguage == "zh-CN" || store.uiLanguage == "zh-Hant"
        let follow = isChinese ? L("跟随系统") : L("系统")
        let options: [(id: Int, title: String)] = [(0, follow), (1, L("浅色")), (2, L("深色"))]
        let current = options.first { $0.id == store.preferences.themeMode }?.title ?? follow
        return NavigationLink {
            NativePreferenceOptionPage(
                store: store,
                title: { L("外观") },
                identifierPrefix: "profile.theme",
                current: { $0.themeMode },
                options: { currentStore in
                    let isZh = currentStore.uiLanguage == "zh-CN" || currentStore.uiLanguage == "zh-Hant"
                    let systemLabel = isZh ? L("跟随系统") : L("系统")
                    return [(0, systemLabel), (1, L("浅色")), (2, L("深色"))]
                },
                apply: { $0.themeMode = $1 },
                additionalSection: NativeColorfulModeSection(store: store)
            )
        } label: {
            profileRow(title: L("外观"), value: current)
        }
        .accessibilityLabel(L("外观"))
        .accessibilityValue(current)
        .accessibilityIdentifier("profile.theme")
    }

    private var uiFontRow: some View {
        let current = store.preferences.uiFont == 1 ? L("系统默认") : L("京华老宋体")
        return NavigationLink {
            NativePreferenceOptionPage(
                store: store,
                title: { L("界面字体") },
                identifierPrefix: "profile.uiFont",
                current: { $0.uiFont },
                options: { _ in [(0, L("京华老宋体（默认）")), (1, L("系统默认"))] },
                optionFont: { id in NativeTheme.font(useSystem: id == 1) },
                footer: { L("书库、导航栏与设置的显示字体；阅读正文可在阅读器排版设置中单独调整。") },
                apply: { $0.uiFont = $1 },
                additionalSection: EmptyView()
            )
        } label: {
            profileRow(title: NativeLocalization.compact("appFont", fallback: L("界面字体")), value: current)
        }
        .accessibilityLabel(L("界面字体"))
        .accessibilityValue(current)
        .accessibilityIdentifier("profile.uiFont")
    }

    private var languageRow: some View {
        let options: [(id: String, title: String)] = [("auto", L("跟随系统"))] + NativeLocalization.supportedLanguages
        let current = options.first { $0.id == store.preferences.uiLanguage }?.title ?? L("跟随系统")
        return NavigationLink {
            NativePreferenceOptionPage(
                store: store,
                title: { L("语言") },
                identifierPrefix: "profile.language",
                current: { $0.uiLanguage },
                options: { _ in [("auto", L("跟随系统"))] + NativeLocalization.supportedLanguages },
                apply: { $0.uiLanguage = $1 },
                additionalSection: EmptyView()
            )
        } label: {
            profileRow(title: L("语言"), value: current)
        }
        .accessibilityLabel(L("语言"))
        .accessibilityValue(current)
        .accessibilityIdentifier("profile.language")
    }

    private func groupLabel(_ title: String) -> some View {
        Text(title)
            .font(NativeTheme.font(13, relativeTo: .caption).weight(.medium))
            .foregroundStyle(secondaryColor)
            .padding(.leading, 16)
            .padding(.top, 22)
            .padding(.bottom, 7)
    }

    private func profileCard<Content: View>(@ViewBuilder _ content: () -> Content) -> some View {
        let shape = RoundedRectangle(cornerRadius: 24, style: .continuous)
        return VStack(alignment: .leading, spacing: 0) { content() }
            .frame(maxWidth: .infinity)
            .background {
                if store.isColorfulModeActive {
                    shape.fill(.regularMaterial)
                } else {
                    shape.fill(Color(uiColor: .secondarySystemGroupedBackground))
                }
            }
            .clipShape(shape)
            .overlay {
                shape.stroke(
                    store.isColorfulModeActive
                        ? Color.white.opacity(scheme == .dark ? 0.12 : 0.45)
                        : (scheme == .dark ? Color.white.opacity(0.06) : Color.black.opacity(0.03)),
                    lineWidth: 0.5
                )
                .allowsHitTesting(false)
            }
            .shadow(color: Color.black.opacity(scheme == .dark ? 0.14 : 0.025), radius: 6, y: 1.5)
    }

    private func cardDivider(leading: CGFloat = 16) -> some View {
        Rectangle()
            .fill(cardDividerColor)
            .frame(height: 0.5)
            .padding(.leading, leading)
            .accessibilityHidden(true)
    }

    private func profileRow(title: String, value: String = "", chevron: Bool = true) -> some View {
        NativeSettingsRow(title: title, value: value, chevron: chevron, detailColor: detailColor)
            .padding(.horizontal, 16)
    }

    private func avatar(signedIn: Bool, name: String) -> some View {
        ZStack {
            Circle()
                .fill(NativeTheme.strong)
            Circle()
                .stroke(Color.primary.opacity(scheme == .dark ? 0.12 : 0.06), lineWidth: 0.5)
            if signedIn, let artwork = store.accountAvatarArtwork {
                Image(uiImage: artwork).resizable().scaledToFit().clipShape(Circle())
            } else if signedIn {
                Text(String(name.prefix(1)))
                    .font(NativeTheme.font(18, relativeTo: .headline).weight(.semibold))
                    .foregroundStyle(NativeTheme.secondary)
            } else {
                Image(systemName: "person")
                    .font(.system(size: 18, weight: .regular))
                    .foregroundStyle(NativeTheme.secondary)
            }
        }.frame(width: 44, height: 44).accessibilityHidden(true)
    }

    private var profileRedrawDates: [Date] {
        Set((cloudMembership?.accountRedrawDates ?? [Date()]) + [membership?.featureExpiresAtDate].compactMap { $0 }).sorted()
    }

    private func activeProfileCloudPlan(at now: Date) -> NativeOfficialCloudStorage.PaidPlan? {
        cloudMembership.flatMap { $0.value.paidPlan(at: now, checkedAt: $0.receivedAt, fullBeta: fullBeta, accountPresentation: true) }
    }

    private func profileBadge(at now: Date) -> (text: String, accent: Color)? {
        if let paid = activeProfileCloudPlan(at: now) {
            let plan: NativeMembershipPlan = paid == .cloudPlus ? .cloudPlus : .cloud
            return (plan.title(locale: NativeLocalization.locale), NativeTheme.planAccent(plan.rawValue))
        }
        if let obs = cloudMembership,
           case .capacity = obs.value.display(at: now, checkedAt: obs.receivedAt, accountPresentation: true) {
            switch obs.value.plan {
            case "cloud":
                return (NativeMembershipPlan.cloud.title(locale: NativeLocalization.locale), NativeTheme.planAccent("cloud"))
            case "cloud_plus":
                return (NativeMembershipPlan.cloudPlus.title(locale: NativeLocalization.locale), NativeTheme.planAccent("cloud_plus"))
            default: break
            }
        }
        guard let membership else { return nil }
        switch membership.plan(at: now) {
        case "lifetime": return (L("永久会员"), NativeTheme.planAccent("lifetime"))
        case "trial": return (L("免费试用"), NativeTheme.planAccent("trial"))
        case "pro": return ("Pro", NativeTheme.planAccent("lifetime"))
        default: return nil
        }
    }

    private func accountSubtitle(at now: Date) -> String? {
        guard let account, account.supportsAccountUI, account.isLoggedIn,
              !account.requiresDataRestart else { return nil }
        let region = account.regionName
        if let obs = cloudMembership,
           case .capacity = obs.value.display(at: now, checkedAt: obs.receivedAt, accountPresentation: true),
           let plan = obs.value.plan, ["cloud", "cloud_plus"].contains(plan) {
            if obs.value.neverExpires == true { return region }
            if let ms = obs.value.expiresAtMs, ms > 0 {
                let date = Date(timeIntervalSince1970: TimeInterval(ms) / 1000)
                if date > now {
                    return region + " · " + L("有效至 {0}", NativeOfficialCloudStorage.formatExpiry(date, locale: NativeLocalization.locale))
                }
            }
            return region
        }
        guard let membership else { return region }
        let currentPlan = membership.plan(at: now)
        if currentPlan == "free" {
            if membershipKey.identity?.scope.region == NativeOfficialCloudStorage.internationalRegion {
                guard let cloud = cloudMembership,
                      cloud.value.knowsSubscriptionState(at: now, checkedAt: cloud.receivedAt, accountPresentation: true)
                else { return region }
            }
        }
        switch currentPlan {
        case "trial": return region + " · " + membership.planExpiryText
        case "lifetime": return region
        case "pro":
            return membership.featureExpiresAtDate != nil ? region + " · " + membership.planExpiryText : region
        default: return membership.isTrialExpired ? region + " · " + L("试用已到期") : region + " · " + L("免费版")
        }
    }


}

private struct NativeProfileCardRowButtonStyle: ButtonStyle {
    @Environment(\.colorScheme) private var scheme

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .background(
                Color.primary.opacity(configuration.isPressed ? (scheme == .dark ? 0.10 : 0.055) : 0)
            )
            .animation(.easeOut(duration: 0.12), value: configuration.isPressed)
    }
}

private struct NativePreferenceOptionPage<Selection: Hashable, AdditionalSection: View>: View {
    @ObservedObject var store: NativeStore
    let title: () -> String
    let identifierPrefix: String
    let current: (MobilePreferences) -> Selection
    let options: (NativeStore) -> [(id: Selection, title: String)]
    var optionFont: ((Selection) -> Font)? = nil
    var footer: (() -> String)? = nil
    let apply: (inout MobilePreferences, Selection) -> Void
    let additionalSection: AdditionalSection

    var body: some View {
        let selectedValue = current(store.preferences)
        NativeForm {
            Section {
                ForEach(options(store), id: \.id) { option in
                    let isSelected = option.id == selectedValue
                    Button {
                        guard !isSelected else { return }
                        UISelectionFeedbackGenerator().selectionChanged()
                        var value = store.preferences
                        apply(&value, option.id)
                        store.setPreferences(value)
                    } label: {
                        HStack(spacing: 12) {
                            Text(option.title)
                                .font(optionFont?(option.id) ?? NativeTheme.font())
                                .foregroundStyle(NativeTheme.ink)
                            Spacer(minLength: 12)
                            if isSelected {
                                Image(systemName: "checkmark")
                                    .font(.system(size: 14, weight: .semibold))
                                    .foregroundStyle(Color(uiColor: .systemBlue))
                            }
                        }
                        .frame(minHeight: 26)
                        .contentShape(Rectangle())
                    }
                    .accessibilityLabel(option.title)
                    .accessibilityAddTraits(isSelected ? .isSelected : [])
                    .accessibilityIdentifier("\(identifierPrefix).option.\(option.id)")
                }
            } footer: {
                if let footerText = footer?(), !footerText.isEmpty {
                    Text(footerText)
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.muted)
                }
            }
            additionalSection
        }
        .nativePageBar(title: title())
    }
}

private struct NativeColorfulModeSection: View {
    @ObservedObject var store: NativeStore

    var body: some View {
        Section {
            if store.memberPerksUnlocked {
                settingToggle(L("炫彩模式"), identifier: "profile.theme.colorful", isOn: Binding(
                    get: { store.isColorfulModeActive }, set: { store.setColorfulMode($0) }))
            } else {
                HStack(spacing: 8) {
                    Text(L("炫彩模式")).font(NativeTheme.font())
                    Spacer(minLength: 12)
                    Label(L("会员专享"), systemImage: "lock")
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.secondary)
                }
                .frame(minHeight: 28)
                .accessibilityElement(children: .combine)
                .accessibilityIdentifier("profile.theme.colorful.locked")
            }
        }
    }
}

@MainActor
private func settingToggle(_ title: String, identifier: String, isOn: Binding<Bool>) -> some View {
    HStack(spacing: 12) {
        Text(title).font(NativeTheme.font()).accessibilityHidden(true)
        Spacer(minLength: 12)
        NativeSwitch(title: title, isOn: isOn, identifier: identifier).fixedSize()
    }.frame(minHeight: 28).accessibilityElement(children: .contain)
}

/// Rare, consequential actions live one level down so the profile page stays a
/// directory of destinations instead of a list of buttons that act immediately.
struct NativeBackupPage: View {
    @ObservedObject var store: NativeStore
    @State private var busy = false

    @State private var showingCloudReset = false
    @State private var resetFeedback: (scope: NativeAccountScope, message: String)?
    @Environment(\.scenePhase) private var scenePhase
    @State private var keyFormID = UUID()

    private var cloudResetScope: NativeAccountScope? {
        guard let account = store.account,
              !account.requiresDataRestart,
              account.region == NativeOfficialCloudStorage.internationalRegion,
              store.isAccountAvailable(for: account.region),
              let scope = account.scope else { return nil }
        return scope
    }

    var body: some View {
        NativeForm {
            NativeOfflineBackupKey(store: store, busy: $busy, showingCloudReset: showingCloudReset)
                .id(keyFormID)
            Section {
                Button { run(false) } label: {
                    HStack {
                        Text(L("导出备份")).foregroundStyle(busy ? NativeTheme.muted : Color(uiColor: .systemBlue))
                        Spacer()
                    }.frame(minHeight: 26).contentShape(Rectangle())
                }.disabled(busy).accessibilityIdentifier("profile.backup.export")
                Button { run(true) } label: {
                    HStack {
                        Text(L("恢复备份")).foregroundStyle(busy ? NativeTheme.muted : Color(uiColor: .systemBlue))
                        Spacer()
                    }.frame(minHeight: 26).contentShape(Rectangle())
                }.disabled(busy).accessibilityIdentifier("profile.backup.restore")
            } footer: {
                VStack(alignment: .leading, spacing: 6) {
                    if busy {
                        HStack(spacing: 8) {
                            ProgressView().controlSize(.small)
                            Text(L("正在处理…"))
                        }
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                    }
                    Text(L("备份包含书库、阅读进度、书签与批注。导出与恢复都需要同步密钥；密钥不会写入备份。"))
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                }
            }
            if cloudResetScope != nil {
                Section {
                    Button(L("重置云端同步数据"), role: .destructive) { showingCloudReset = true }
                        .disabled(busy || store.syncRun?.running == true)
                        .accessibilityIdentifier("sync.reset.open")
                } header: {
                    Text(L("官方云同步"))
                } footer: {
                    Text(L("此操作无法撤回。本地书库不会删除，但云端独有的数据将无法恢复。"))
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                }
            }
        }
        .nativePageBar(title: L("备份与恢复"))
        .onChange(of: store.account?.scope) { _ in
            resetFeedback = nil
            keyFormID = UUID()
            showingCloudReset = false
        }
        .onChange(of: scenePhase) { if $0 == .active { showResetFeedback() } }
        .sheet(isPresented: $showingCloudReset, onDismiss: showResetFeedback) {
            if let scope = cloudResetScope {
                NativeCloudSyncResetSheet(store: store, isPresented: $showingCloudReset, scope: scope) { message in
                    resetFeedback = (scope, message)
                    // Recreate the local form only after a verified reset, clearing any key draft.
                    keyFormID = UUID()
                    store.syncSettingsCache = nil
                    store.syncAccessRevision += 1
                }
            }
        }
    }

    private func showResetFeedback() {
        guard !showingCloudReset, scenePhase == .active, let feedback = resetFeedback else { return }
        resetFeedback = nil
        guard feedback.scope == cloudResetScope else { return }
        store.showToast(feedback.message, success: true)
    }

    private func run(_ restore: Bool) {
        busy = true
        store.perform { defer { busy = false }; try await store.command(restore ? "backup.restore" : "backup.export") }
    }
}

struct NativeAboutPage: View {
    @ObservedObject var store: NativeStore
    let version: String

    var body: some View {
        NativeForm {
            Section {
                VStack(alignment: .leading, spacing: 6) {
                    Text("Libzora").font(NativeTheme.font(22, relativeTo: .title2).weight(.semibold))
                    Text(L("本地优先的电子书阅读器")).font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.secondary)
                }
            }
            Section {
                NavigationLink {
                    NativeLegalDocumentPage(store: store, kind: .terms)
                } label: {
                    NativeSettingsRow(title: L("用户协议"), chevron: false, verticalPadding: 2)
                }.accessibilityIdentifier("profile.about.terms")
                NavigationLink {
                    NativeLegalDocumentPage(store: store, kind: .privacy)
                } label: {
                    NativeSettingsRow(title: L("隐私政策"), chevron: false, verticalPadding: 2)
                }.accessibilityIdentifier("profile.about.privacy")
            }
            Section {
                NativeSettingsRow(title: L("版本"), value: version, chevron: false, verticalPadding: 2)
                    .accessibilityIdentifier("profile.about.version")
#if DEBUG
                Button(L("开发者模式")) {
                    store.perform { try await store.command("settings.developer.toggle") }
                }
#endif
                NativeSettingsRow(title: L("开发者"), value: "kingstacker", chevron: false, verticalPadding: 2)
            }
        }
        .nativePageBar(title: L("关于"))
    }
}

struct NativeLibrarySettings: View {
    @ObservedObject var store: NativeStore

    var body: some View {
        NativeForm {
            Section {
                settingToggle(L("画廊视图"), identifier: "library.settings.gallery", isOn: Binding(get: { store.preferences.galleryMode }, set: { enabled in
                    var value = store.preferences; value.galleryMode = enabled
                    store.setPreferences(value)
                }))
            }
            Section {
                settingToggle(L("按系列叠放"), identifier: "library.settings.stackBookSeries", isOn: Binding(get: { store.preferences.stackBookSeries }, set: { enabled in
                    var value = store.preferences; value.stackBookSeries = enabled
                    store.setPreferences(value)
                }))
            } footer: {
                Text(L("同一系列的多本书在书架中叠放显示；关闭后每本书单独显示。"))
                    .font(NativeTheme.font(12, relativeTo: .caption))
                    .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
            }
            Section {
                settingToggle(L("导入后预缓存"), identifier: "library.settings.precacheOnImport", isOn: Binding(
                    get: { store.preferences.precacheOnImport ?? true },
                    set: { enabled in
                        var value = store.preferences; value.precacheOnImport = enabled
                        store.setPreferences(value)
                    }))
                settingToggle(L("导入 TXT 时预览并调整规则"), identifier: "library.settings.txtPreview", isOn: Binding(
                    get: { store.preferences.previewTxtImport ?? false },
                    set: { enabled in
                        var value = store.preferences; value.previewTxtImport = enabled
                        store.setPreferences(value)
                    }))
                settingToggle(L("显示书籍评分"), identifier: "library.settings.rating", isOn: Binding(get: { store.preferences.showBookRating }, set: { enabled in
                    var value = store.preferences; value.showBookRating = enabled
                    store.setPreferences(value)
                }))
                settingToggle(L("显示书籍同步状态"), identifier: "library.settings.syncStatus", isOn: Binding(get: { store.preferences.showBookSyncStatus }, set: { enabled in
                    var value = store.preferences; value.showBookSyncStatus = enabled
                    store.setPreferences(value)
                }))
            }
        }
        .nativePageBar(title: L("书库设置"))
    }
}

struct NativeAiSettings: View {
    @ObservedObject var store: NativeStore
    @State private var form = AiForm()
    @State private var busy = false
    @State private var loading = true
    @State private var status = ""
    @AppStorage("libzora.privacy.assistant.v2") private var assistantConsent = false
    @State private var fetchedModels: [String] = []
    @State private var showModelPicker = false
    @State private var providerTask: Task<Void, Never>?
    @State private var actionTask: Task<Void, Never>?

    var body: some View {
        NativeForm {
            Section {
                Picker(L("服务"), selection: Binding(get: { form.provider }, set: selectProvider)) { Text("DeepSeek").tag("deepseek"); Text("OpenAI").tag("openai"); Text(L("自定义")).tag("custom") }
                    .pickerStyle(.segmented)
            }
            .listRowInsets(EdgeInsets(top: 4, leading: 0, bottom: 2, trailing: 0))
            .listRowBackground(Color.clear)

            Section {
                NativeInlineTextField(title: L("接口地址"), text: $form.baseUrl, identifier: "ai.baseUrl").textInputAutocapitalization(.never).disableAutocorrection(true)
                NativeInlineTextField(title: L("模型"), text: $form.model, identifier: "ai.model").textInputAutocapitalization(.never).disableAutocorrection(true)
                NativeInlineTextField(title: "API Key", text: $form.apiKey, secure: true, identifier: "ai.apiKey").textInputAutocapitalization(.never).disableAutocorrection(true)
            }
            Section {
                Button { fetchModels() } label: {
                    HStack {
                        Text(L("获取模型")).font(NativeTheme.font()).foregroundStyle(Color(uiColor: .systemBlue))
                        Spacer()
                    }.frame(minHeight: 26).contentShape(Rectangle())
                }.accessibilityIdentifier("ai.fetchModels")
                if !fetchedModels.isEmpty {
                    Button { showModelPicker = true } label: {
                        NativeSettingsRow(title: L("选择模型"),
                                          value: form.model.isEmpty ? L("{0} 个可用", fetchedModels.count) : form.model,
                                          verticalPadding: 2)
                    }.buttonStyle(.plain).accessibilityIdentifier("ai.selectModel")
                }
            }
            Section {
                Button { run(test: true) } label: {
                    HStack {
                        Spacer()
                        Text(L("测试连接")).foregroundStyle(Color(uiColor: .systemBlue))
                        Spacer()
                    }.frame(minHeight: 26).contentShape(Rectangle())
                }.accessibilityIdentifier("ai.test")
            } footer: {
                VStack(alignment: .leading, spacing: 6) {
                    if busy { ProgressView().controlSize(.small) }
                    if !status.isEmpty {
                        Text(status)
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                            .textSelection(.enabled)
                            .accessibilityIdentifier("ai.status")
                    }
                    if assistantConsent {
                        Text(L("已授权提问时将问题、对话上下文和相关片段发送给你指定的 AI 供应商。更改服务并保存后，后续请求会发给新供应商。"))
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                    }
                }
            }
        }.disabled(loading || busy)
            .nativePageBar(
                title: L("AI 接口"),
                trailing: .title(L("保存"), disabled: busy || loading) { run(test: false) }
            )
            .task {
                loading = true
                defer { loading = false }
                do { form = try await store.request("settings.ai.get") }
                catch { if !Task.isCancelled { status = error.localizedDescription } }
            }
            .onChange(of: form.baseUrl) { _ in
                if !loading { fetchedModels = [] }
            }
            .onDisappear { providerTask?.cancel(); actionTask?.cancel() }
            .sheet(isPresented: $showModelPicker) {
                NativeAiModelPickerSheet(models: fetchedModels, selectedModel: $form.model)
            }
    }
    private func selectProvider(_ provider: String) {
        guard !loading, !busy, provider != form.provider else { return }
        form.provider = provider
        fetchedModels = []
        providerTask?.cancel()
        let previousUrl = form.baseUrl
        let previousModel = form.model
        providerTask = Task {
            do {
                let defaults: AiDefaults = try await store.request("settings.ai.defaults", ["provider": provider])
                guard !Task.isCancelled, form.provider == provider else { return }
                if form.baseUrl == previousUrl { form.baseUrl = defaults.baseUrl }
                if form.model == previousModel { form.model = defaults.model }
            } catch { }
        }
    }
    private func fetchModels() {
        busy = true; status = L("正在获取模型列表…")
        actionTask?.cancel()
        actionTask = Task {
            defer { busy = false }
            await providerTask?.value
            do {
                let result: AiModelListResult = try await store.request("settings.ai.models", ["settings": try requestObject(form)])
                fetchedModels = result.models
                if result.models.isEmpty {
                    status = L("未获取到可用模型，请手动填写模型名称。")
                } else {
                    if form.model.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                        form.model = result.models[0]
                    }
                    status = L("已获取 {0} 个模型，请选择。", result.models.count)
                    showModelPicker = true
                }
            } catch { if !Task.isCancelled { status = error.localizedDescription } }
        }
    }
    private func run(test: Bool) {
        busy = true; status = test ? L("正在测试连接…") : ""
        actionTask?.cancel()
        actionTask = Task {
            defer { busy = false }
            await providerTask?.value
            do {
                let args = ["settings": try requestObject(form)]
                if test { let value: MessageResult = try await store.request("settings.ai.test", args); status = value.message }
                else { try await store.command("settings.ai.save", args); status = L("已保存") }
            } catch { if !Task.isCancelled { status = error.localizedDescription } }
        }
    }
}

private struct NativeAiModelPickerSheet: View {
    let models: [String]
    @Binding var selectedModel: String
    @Environment(\.dismiss) private var dismiss
    @State private var query = ""

    private var filtered: [String] {
        let trimmed = query.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return models }
        return models.filter { $0.localizedCaseInsensitiveContains(trimmed) }
    }

    var body: some View {
        NavigationView {
            List {
                if models.count > 8 {
                    TextField(L("搜索模型"), text: $query)
                        .font(NativeTheme.font(15))
                        .textInputAutocapitalization(.never)
                        .disableAutocorrection(true)
                        .accessibilityIdentifier("ai.models.search")
                }
                if filtered.isEmpty {
                    Text(L("没有匹配的模型")).foregroundStyle(NativeTheme.secondary).font(NativeTheme.font())
                } else {
                    ForEach(filtered, id: \.self) { model in
                        Button {
                            selectedModel = model
                            dismiss()
                        } label: {
                            HStack {
                                Text(model).font(NativeTheme.font()).foregroundStyle(NativeTheme.ink)
                                Spacer()
                                if model.caseInsensitiveCompare(selectedModel.trimmingCharacters(in: .whitespacesAndNewlines)) == .orderedSame {
                                    Image(systemName: "checkmark").foregroundStyle(NativeTheme.ink)
                                }
                            }
                        }
                    }
                }
            }
            .navigationTitle(L("选择模型"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("取消")) { dismiss() }.font(NativeTheme.font())
                }
            }
        }.navigationViewStyle(.stack)
    }
}

struct NativeEmailSettings: View {
    @ObservedObject var store: NativeStore
    @State private var form = EmailForm()
    @State private var busy = false
    @State private var loading = true
    @State private var status = ""
    var body: some View {
        NativeForm {
            Section(L("收件人")) {
                NativeInlineTextField(title: L("Kindle 邮箱"), text: $form.kindleEmailAddress).keyboardType(.emailAddress)
            }
            Section {
                NativeInlineTextField(title: L("发件人邮箱"), text: $form.senderEmailAddress).keyboardType(.emailAddress)
                NativeInlineTextField(title: L("SMTP 服务器"), text: $form.smtpHost)
                HStack {
                    Text(L("端口")).font(NativeTheme.font())
                    TextField("587", value: $form.smtpPort, formatter: NumberFormatter())
                        .font(NativeTheme.font())
                        .keyboardType(.numberPad)
                        .accessibilityIdentifier("kindle.smtpPort")
                        .multilineTextAlignment(.trailing)
                }
                .frame(minHeight: 26)
                NativeInlineTextField(title: L("SMTP 用户名"), text: $form.smtpUsername)
                NativeInlineTextField(title: L("密码或应用专用密码"), text: $form.smtpPassword, secure: true)
                Toggle(L("使用 SSL / TLS"), isOn: $form.enableSsl).tint(NativeTheme.systemSwitchTint)
            } header: {
                Text(L("发件邮箱"))
            } footer: {
                if !status.isEmpty {
                    Text(status)
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                }
            }
        }.textInputAutocapitalization(.never).disableAutocorrection(true).disabled(loading || busy)
            .modifier(NativeScrollDismissesKeyboard())
            .nativePageBar(
                title: L("发送到 Kindle"),
                trailing: .title(L("保存"), disabled: loading || busy) {
                    busy = true
                    store.perform { defer { busy = false }; try await store.command("settings.kindle.save", ["settings": try requestObject(form)]); status = L("已保存") }
                }
            )
            .task {
                defer { loading = false }
                do { form = try await store.request("settings.kindle.get") }
                catch { if !Task.isCancelled { status = error.localizedDescription } }
            }
    }
}
