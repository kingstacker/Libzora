import SwiftUI

struct NativeMembershipSections<MiddleSections: View>: View {
    @ObservedObject var store: NativeStore
    @ObservedObject var membershipReads: NativeAccountMembershipReads
    @ObservedObject var cloudPurchase: NativeCloudPurchase
    let membershipReadKey: NativeMembershipReadKey
    let paidCatalogAvailable: Bool
    var onSignOut: (() -> Void)?
    var signingOut = false
    var accountStatus = ""
    @ViewBuilder var middleSections: () -> MiddleSections
    @State private var details: DeviceFeatureStatus?
    @State private var detailsScope: NativeAccountScope?
    @State private var deviceLoadedRevision: Int?
    @State private var confirmTrialClaim = false
    @State private var trialQuote: (scope: NativeAccountScope, days: Int)?
    @State private var loadState: NativeMembershipLoadState = .idle
    @State private var status = ""
    @State private var busy = false
    @State private var loadGeneration = 0
    @State private var task: Task<Void, Never>?
    private enum ConfirmationAlert {
        case kick(AccountDevice)
        case exportCloud(scope: NativeAccountScope, end: Date, retained: Bool, startNew: Bool)

        var title: String {
            switch self {
            case .kick: return L("踢出设备？")
            case .exportCloud(_, _, let retained, let startNew):
                if startNew { return L("新建一次完整导出？") }
                return retained ? L("导出官方云备份？") : L("导出公测云端备份？")
            }
        }
    }

    @State private var confirmationAlert: ConfirmationAlert?
    @State private var selectedPlan: NativeMembershipPlan?
    @State private var trialError = ""
    @State private var exportingBeta = false
    @State private var cloudPresentationClock = Date.distantPast
    private var fullBeta: Bool {
        Bundle.main.object(forInfoDictionaryKey: "LibzoraAccountDeployment") as? String == "full-beta"
    }
    private var cloudScope: NativeAccountScope? { membershipReadKey.identity?.scope }
    private var cloudObservation: NativeOfficialCloudStorageObservation? {
        membershipReads.officialObservation(for: membershipReadKey)
    }
    private var officialCloudPlans: [NativeMembershipPlan] {
        NativeCloudStoreKitProduct.catalog(region: store.account?.region)
            .compactMap { NativeMembershipPlan(rawValue: $0.plan) }
    }

    private func activeCloudProduct(at now: Date) -> NativeCloudStoreKitProduct? {
        guard !signingOut, let cloudObservation,
              let paid = cloudObservation.value.paidPlan(at: now, checkedAt: cloudObservation.receivedAt, fullBeta: fullBeta, accountPresentation: true)
        else { return nil }
        return .forPlan(paid.rawValue)
    }

    private func upgradeDeadline(at now: Date) -> Date? {
        guard fullBeta, !signingOut, let scope = cloudScope, let cloudObservation else { return nil }
        return cloudPurchase.upgrade.deadline(expected: scope, activePlan: activeCloudProduct(at: now),
            serverDeadline: cloudObservation.value.pendingUpgradeDeadline(at: now, checkedAt: cloudObservation.receivedAt, fullBeta: fullBeta),
            observedAt: cloudObservation.receivedAt, now: now)
    }

    private var settledUpgradeRead: Date? {
        guard fullBeta, !signingOut, let snapshot = cloudObservation else { return nil }
        let now = Date()
        if activeCloudProduct(at: now) == .plus { return snapshot.receivedAt }
        // Old cached/offline/unavailable data cannot reject the transaction.
        switch snapshot.value.display(at: now, checkedAt: snapshot.receivedAt, accountPresentation: true) {
        case .expired, .notEnrolled:
            guard snapshot.value.state == .expired || snapshot.value.state == .notEnrolled else { return nil }
            return snapshot.receivedAt
        default: return nil
        }
    }

    private var cloudRedrawDates: [Date] {
        let dates = (cloudObservation?.accountRedrawDates ?? [Date()])
            + [membershipReads.betaDeadline(for: membershipReadKey), verifiedMember?.featureExpiresAtDate,
                upgradeDeadline(at: .now)].compactMap { $0 }
        return Set(dates).sorted()
    }

    private func requestMembershipRead() {
        if let scope = cloudScope { membershipReads.refresh(scope) }
    }

    private func cloudTrial(at now: Date = Date()) -> NativeOfficialCloudStorage.TrialPresentation {
        guard cloudScope != nil else { return .notOffered }
        let eligible = claimableTrialScope == cloudScope
        let activeMembership = currentPlan == .trial
        guard let cloudObservation else { return eligible || activeMembership ? .unavailable : .notOffered }
        return cloudObservation.value.trial(at: now, checkedAt: cloudObservation.receivedAt,
                                            eligible: eligible, activeMembership: activeMembership, accountPresentation: true)
    }

    private static var refreshTimeoutNanoseconds: UInt64 { 10_000_000_000 }

    // A display hint only. Entitlement enforcement remains in the account service.
    private var verifiedMember: AccountMembership? {
        guard let account = store.account, !account.requiresDataRestart,
              store.isAccountAvailable(for: account.region), let scope = account.scope else { return nil }
        let scopedMember = membershipReads.summaryObservation(for: membershipReadKey)
        guard let scopedMember, scopedMember.accountId == scope.accountId, scopedMember.region == scope.region else { return nil }
        return scopedMember
    }

    private var currentPlan: NativeMembershipPlan? { currentPlan(at: .now) }

    private func currentPlan(at now: Date) -> NativeMembershipPlan? {
        guard let member = verifiedMember else { return nil }
        switch member.plan(at: now) {
        case "lifetime": return .lifetime
        case "trial":
            // Present only an authenticated, actually claimed trial with its
            // real cutoff. This does not activate a device or authorize sync.
            guard let end = member.claimedTrialEnd, now < end else { return nil }
            return .trial
        default: return .free
        }
    }

    private func confirmedCurrentPlan(at now: Date) -> NativeMembershipPlan? {
        guard !signingOut else { return nil }
        let currentPlan = currentPlan(at: now)
        guard let currentPlan, currentPlan == .free,
              store.account?.region == NativeOfficialCloudStorage.internationalRegion else { return currentPlan }
        guard let cloudObservation,
              cloudObservation.value.knowsSubscriptionState(at: now, checkedAt: cloudObservation.receivedAt,
                                                             accountPresentation: true) else { return nil }
        return currentPlan
    }

    private var displayedDays: Int? {
        guard let member = verifiedMember else { return nil }
        return NativeOfficialCloudStorage.displayedTrialDays(member.trialDays, fullBeta: fullBeta,
                                                            access: cloudObservation?.value, at: Date())
    }

    private var claimableTrialScope: NativeAccountScope? {
        guard !signingOut, displayedDays != nil, activeCloudProduct(at: .now) == nil,
              currentPlan == .free, verifiedMember?.trialAvailable == true,
              verifiedMember?.trialClaimed != true, let scope = store.account?.scope, scope.region == 1
        else { return nil }
        return scope
    }

    private var trialStatus: String {
        guard let member = verifiedMember else { return L("当前暂未开放试用领取。") }
        if currentPlan == .trial { return member.planExpiryText }
        if let end = member.claimedTrialEnd, currentPlan != .lifetime {
            if end <= Date() { return L("试用已到期。") }
            if member.proExpiresAt == nil, member.plan == "trial" { return L("会员信息暂不可用") }
        }
        if member.plan == "trial" { return L("当前账号保留历史期限权益。") }
        return L("当前暂未开放试用领取。")
    }

    private func headerBadge(at now: Date) -> (text: String, accent: Color)? {
        if let activeCloud = activeCloudProduct(at: now) {
            return (activeCloud.displayName(locale: NativeLocalization.locale), NativeTheme.planAccent(activeCloud.plan))
        }
        guard let plan = confirmedCurrentPlan(at: now) else { return nil }
        switch plan {
        case .lifetime: return (L("永久会员"), NativeTheme.planAccent("lifetime"))
        case .trial: return (L("免费试用"), NativeTheme.planAccent("trial"))
        case .free: return (L("免费版"), NativeTheme.secondary)
        case .cloud, .cloudPlus: return (plan.title(locale: NativeLocalization.locale), NativeTheme.planAccent(plan.rawValue))
        }
    }

    private func headerExpiry(at now: Date) -> String? {
        if activeCloudProduct(at: now) != nil, let ms = cloudObservation?.value.expiresAtMs, ms > 0 {
            let date = Date(timeIntervalSince1970: TimeInterval(ms) / 1000)
            if date > now {
                return L("有效至 {0}", NativeOfficialCloudStorage.formatExpiry(date, locale: NativeLocalization.locale))
            }
        }
        if confirmedCurrentPlan(at: now) == .trial, let text = verifiedMember?.planExpiryText, !text.isEmpty {
            return text
        }
        return nil
    }

    var body: some View {
        let presentationTime = max(.now, cloudPresentationClock)
        let nextCloudChange = ((cloudObservation?.redrawDates ?? []) + [upgradeDeadline(at: presentationTime)].compactMap { $0 })
            .filter { $0 > presentationTime }.min()
        let usage = signingOut ? nil : cloudObservation.flatMap {
            $0.value.paidUsage(at: presentationTime, checkedAt: $0.receivedAt, fullBeta: fullBeta,
                               accountPresentation: true)
        }
        return Group {
            Section {
                TimelineView(.explicit(cloudRedrawDates)) { context in
                    let headerNow = max(.now, context.date)
                    let headerUsage = signingOut ? nil : cloudObservation.flatMap {
                        $0.value.paidUsage(at: headerNow, checkedAt: $0.receivedAt, fullBeta: fullBeta,
                                           accountPresentation: true)
                    }
                    NativeAccountHeader(store: store, busy: busy, signingOut: signingOut,
                                        accountStatus: accountStatus, cloudUsage: headerUsage,
                                        membershipBadge: headerBadge(at: headerNow),
                                        membershipExpiry: headerExpiry(at: headerNow),
                                        refresh: { requestMembershipRead(); perform { await refresh() } }, signOut: onSignOut)
                }
            }
            Section {
                TimelineView(.explicit(cloudRedrawDates)) { context in
                    NativeMembershipCards(currentPlan: confirmedCurrentPlan(at: max(.now, context.date)), cloudPlans: officialCloudPlans,
                        activeCloudProduct: activeCloudProduct(at: max(.now, context.date)),
                        ownsLifetime: verifiedMember?.appleStoreKitLifetime == true
                            || verifiedMember?.manualLifetime == true || currentPlan == .lifetime,
                        trialPreviouslyUsed: verifiedMember?.claimedTrialEnd.map { $0 <= presentationTime } == true,
                        cloudUpgradePending: upgradeDeadline(at: max(.now, context.date)) != nil) { plan in
                        selectedPlan = plan
                    }
                }
                // A single typed selection activates a link whose destination
                // already belongs to that plan. A boolean plus a changing
                // destination can push the previous (initially Free) plan.
                // Hidden links also keep the Form from taking over card taps.
                .background {
                    ZStack {
                        planLink(.free)
                        planLink(.trial)
                        planLink(.lifetime)
                        ForEach(officialCloudPlans) { planLink($0) }
                    }
                }
                .listRowInsets(EdgeInsets(top: 0, leading: 0, bottom: 0, trailing: 0))
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            } header: {
                Text(L("会员方案"))
            }
            if fullBeta, !paidCatalogAvailable, let value = cloudObservation?.value, let scope = cloudScope,
               value.betaDisplay(at: presentationTime) != .internalAccount,
               value.betaDisplay(at: presentationTime) != .unavailable {
                Section(L("邀请公测")) {
                    if let retention = value.retention(at: presentationTime) {
                        retentionAccess(retention, scope: scope)
                    } else {
                        TimelineView(.explicit(cloudRedrawDates)) { _ in
                            betaAccess(value.betaDisplay(at: .now), scope: scope)
                        }
                    }
                }
            }
            if membershipReads.officialFailed(for: membershipReadKey) {
                Section {
                    HStack(alignment: .center, spacing: 12) {
                        Text(L("官方云状态暂不可用"))
                            .font(NativeTheme.font(13, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.warning)
                        Spacer(minLength: 8)
                        Button(L("重试")) {
                            requestMembershipRead()
                            perform { await refresh() }
                        }
                        .font(NativeTheme.font(12, relativeTo: .caption).weight(.medium))
                        .foregroundStyle(NativeTheme.ink)
                        .disabled(busy || membershipReads.officialLoading(for: membershipReadKey))
                        .accessibilityIdentifier("membership.status.retry")
                    }
                }
            }
            // A confirmed free account has neither use nor quota. Keep the
            // distinct retained-data export below visible when authorized.
            if cloudScope != nil, usage == nil, let observation = cloudObservation,
               case .capacity = observation.value.display(at: presentationTime, checkedAt: observation.receivedAt, accountPresentation: true) {
                NativeOfficialCloudStorageSection(observation: cloudObservation,
                    loading: membershipReads.officialLoading(for: membershipReadKey),
                    failed: membershipReads.officialFailed(for: membershipReadKey), refresh: requestMembershipRead, accountPresentation: true)
            }
            Section(devicesSectionHeader) {
                if let details {
                    HStack(alignment: .center, spacing: 12) {
                        Text(deviceCapacity).font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
                            .accessibilityIdentifier("membership.devices.capacity")
                        Spacer(minLength: 8)
                        VStack(alignment: .trailing, spacing: 5) {
                            Text(L("{0} / {1} 台", details.membership.loggedInDeviceCount, details.membership.deviceLimit))
                                .font(NativeTheme.font(15, relativeTo: .subheadline)).monospacedDigit()
                            HStack(spacing: 4) {
                                ForEach(0..<max(0, details.membership.deviceLimit), id: \.self) { index in
                                    RoundedRectangle(cornerRadius: 2)
                                        .fill(index < details.membership.loggedInDeviceCount ? NativeTheme.success : NativeTheme.strong)
                                        .frame(width: 16, height: 4)
                                }
                            }.accessibilityHidden(true)
                        }
                    }
                    if isMembershipFailed, !status.isEmpty {
                        membershipErrorRow(title: loadState == .timedOut ? L("设备信息读取超时") : L("设备信息暂不可用"),
                                           detail: status, includeIdentifier: false)
                    }
                    ForEach(activeDevices) { device in
                        NativeDeviceRow(device: device, current: device.deviceId == details.currentDeviceId) {
                            confirmationAlert = .kick(device)
                        }
                    }
                } else if isMembershipFailed {
                    membershipErrorRow(title: loadState == .timedOut ? L("设备信息读取超时") : L("设备信息暂不可用"),
                                       detail: status, includeIdentifier: false)
                } else {
                    HStack(spacing: 10) {
                        ProgressView().controlSize(.small)
                        Text(L("正在读取设备信息…"))
                            .font(NativeTheme.font(13))
                            .foregroundStyle(NativeTheme.secondary)
                    }
                }
            }
            middleSections()
            // A TimelineView produces a Form row even if its content is empty.
            // Place the retention section right before Delete Account when active.
            if let scope = cloudScope, let value = cloudObservation?.value,
               (!fullBeta || value.betaState == "internal"),
               let retention = value.retention(at: presentationTime) {
                Section(L("官方云保留期")) {
                    retentionAccess(retention, scope: scope)
                }
            }
        }
        .disabled(signingOut)
        .task(id: nextCloudChange) {
            guard let deadline = nextCloudChange else { return }
            let interval = max(0, deadline.timeIntervalSinceNow)
            do { try await Task.sleep(nanoseconds: UInt64(interval * 1_000_000_000)) }
            catch { return }
            if !Task.isCancelled { cloudPresentationClock = max(.now, deadline) }
        }
        .task(id: settledUpgradeRead) {
            if let at = settledUpgradeRead, let scope = cloudScope {
                cloudPurchase.observeOfficialUpgradeResolution(at, expected: scope)
            }
        }
        .onChange(of: membershipReadKey.identity?.scope) { _ in
            selectedPlan = nil
            confirmationAlert = nil
            trialQuote = nil
            confirmTrialClaim = false
        }
        .confirmationDialog(L("领取免费试用"), isPresented: $confirmTrialClaim, titleVisibility: .visible) {
            Button(L("领取免费试用")) {
                guard let quote = trialQuote else { return }
                trialQuote = nil
                claimTrial(quote.scope, days: quote.days)
            }
            Button(L("取消"), role: .cancel) { trialQuote = nil }
        } message: {
            if let quote = trialQuote { Text(L("本次实际试用期限：{0} 天", quote.days)) }
        }
        .alert(confirmationAlert?.title ?? "",
               isPresented: Binding(get: { confirmationAlert != nil }, set: { if !$0 { confirmationAlert = nil } }),
               presenting: confirmationAlert) { alert in
            switch alert {
            case .kick(let device):
                Button(L("退出登录"), role: .destructive) { kick(device) }
                    .accessibilityIdentifier("membership.kick.confirm")
                Button(L("取消"), role: .cancel) {}
            case .exportCloud(let scope, let end, let retained, let startNew):
                Button(startNew ? L("新建导出") : L("开始导出")) {
                    beginCloudExport(until: end, scope: scope, retained: retained, startNew: startNew)
                }
                .accessibilityIdentifier(startNew ? "membership.retained.newExport.confirm"
                                                  : (retained ? "membership.retained.export.confirm" : "membership.beta.export.confirm"))
                Button(L("取消"), role: .cancel) {}
            }
        } message: { alert in
            switch alert {
            case .kick(let device):
                Text(L("“{0}”会退出登录并释放设备名额。", device.name))
            case .exportCloud(_, _, _, let startNew):
                Text(startNew
                     ? L("新建任务会占用一次导出额度。失败或中断时，选现有导出继续，不会重复计次。")
                     : L("将从云端打包并导出加密备份文件，不会修改本机书库。"))
            }
        }
        .task(id: "\(store.account?.region ?? 1):\(store.account?.user?.id ?? ""):\(store.account?.sessionGeneration ?? 0):\(store.accountDevicesRevision)") {
            let scope = store.account?.scope
            guard scope != nil else {
                details = nil; detailsScope = nil; deviceLoadedRevision = nil
                return
            }
            guard detailsScope != scope || deviceLoadedRevision != store.accountDevicesRevision
                    || loadState == .idle || loadState == .loading else { return }
            if detailsScope != scope { details = nil; detailsScope = nil }
            status = ""
            loadState = .loading
            busy = true
            defer { busy = false }
            await refresh()
        }
        .onDisappear { task?.cancel() }
    }

    @ViewBuilder private func betaAccess(_ state: NativeOfficialCloudStorage.BetaDisplay, scope: NativeAccountScope) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            switch state {
            case .unclaimed:
                if let scope = claimableTrialScope, let days = displayedDays {
                    Text(L("领取后开始计时，每账号一次"))
                    if let quota = cloudTrial().capacity {
                        Text(L("含 {0} 官方云空间，到期后可只读导出 7 天。",
                               NativeOfficialCloudStorage.formatBytes(quota, locale: NativeLocalization.locale)))
                    }
                    claimButton(scope, days: days)
                } else {
                    Text(L("当前暂未开放试用领取。"))
                    Button(L("刷新")) { perform { await refresh(); requestMembershipRead() } }.disabled(busy)
                }
                if !trialError.isEmpty { Text(trialError).foregroundStyle(NativeTheme.warning) }
            case .active(let until, let end):
                Text(L("公测有效至 {0}", NativeOfficialCloudStorage.formatExpiry(until, locale: NativeLocalization.locale)))
                exportBetaButton(until: end, scope: scope)
            case .readOnly(let end):
                Text(L("公测云空间已只读，请及时导出备份。"))
                exportBetaButton(until: end, scope: scope, retentionOnly: true)
            case .expired:
                Text(L("公测已结束，本地书库仍可使用。"))
            case .unavailable, .internalAccount:
                Button(L("刷新")) { requestMembershipRead() }
            }
        }
    }

    @ViewBuilder private func retentionAccess(_ status: NativeOfficialCloudStorage.Retention, scope: NativeAccountScope) -> some View {
        // Keep actions as direct Section children so each gets its own row,
        // separator and full-width hit target rather than sharing a VStack row.
        switch status {
        case .readOnly(let end):
            VStack(alignment: .leading, spacing: 8) {
                Text(L("官方云同步已暂停。保留期内可下载书籍或导出备份，续订后恢复同步。"))
                Text(L("云端备份导出截止 {0}", NativeOfficialCloudStorage.formatExpiry(end, locale: NativeLocalization.locale)))
                    .font(NativeTheme.font(13)).foregroundStyle(NativeTheme.secondary)
            }
            exportBetaButton(until: end, scope: scope, retained: true, retentionOnly: true, showsDeadline: false)
        case .pending:
            Text(L("官方云保留期已结束，下载和导出已关闭。本地书库不受影响。"))
        case .deleted:
            Text(L("原官方云数据已删除，续订不能恢复。本地书库不受影响。"))
        }
        Button { requestMembershipRead() } label: {
            Text(L("刷新"))
                .frame(maxWidth: .infinity, minHeight: 28, alignment: .leading)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .foregroundStyle(NativeTheme.secondary)
        .disabled(membershipReads.officialLoading(for: membershipReadKey))
        .accessibilityIdentifier("membership.retained.refresh")
    }

    @ViewBuilder private func exportBetaButton(until end: Date, scope: NativeAccountScope,
                                               retained: Bool = false, retentionOnly: Bool = false,
                                               showsDeadline: Bool = true) -> some View {
        if showsDeadline {
            Text(L("云端备份导出截止 {0}", NativeOfficialCloudStorage.formatExpiry(end, locale: NativeLocalization.locale)))
                .font(NativeTheme.font(13)).foregroundStyle(NativeTheme.secondary)
        }
        Button {
            guard !exportingBeta, !signingOut, cloudScope == scope, Date() < end else { return }
            confirmationAlert = .exportCloud(scope: scope, end: end, retained: retained, startNew: false)
        } label: {
            Text(retained ? L("导出官方云备份") : L("导出公测云端备份"))
                .frame(maxWidth: .infinity, minHeight: 28, alignment: .leading)
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .foregroundStyle(exportingBeta || signingOut ? NativeTheme.muted : Color(uiColor: .systemBlue))
        .disabled(exportingBeta || signingOut)
        .accessibilityIdentifier(retained ? "membership.retained.export" : "membership.beta.export")
        if retentionOnly {
            Button {
                guard !exportingBeta, !signingOut, cloudScope == scope, Date() < end else { return }
                confirmationAlert = .exportCloud(scope: scope, end: end, retained: retained, startNew: true)
            } label: {
                Text(L("新建一次完整导出"))
                    .frame(maxWidth: .infinity, minHeight: 28, alignment: .leading)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .font(NativeTheme.font(13, relativeTo: .subheadline))
            .foregroundStyle(NativeTheme.secondary)
            .disabled(exportingBeta || signingOut)
            .accessibilityIdentifier("membership.retained.newExport")
        }
    }

    private func beginCloudExport(until end: Date, scope: NativeAccountScope, retained: Bool, startNew: Bool = false) {
        guard !exportingBeta, !signingOut, cloudScope == scope, Date() < end else { return }
        exportingBeta = true
        store.perform {
            defer { exportingBeta = false }
            var args = scope.bridgeArguments
            if startNew { args["startNewRetainedExport"] = true }
            try await store.command(retained ? "backup.cloudExport" : "backup.betaExport", args)
        }
    }

    private func planLink(_ plan: NativeMembershipPlan) -> some View {
        // NavigationView also supports the app's iOS 15 minimum. With a single
        // optional selection the link clears its own tag when the user goes back.
        NavigationLink(tag: plan, selection: $selectedPlan) {
            if plan == .trial {
                TimelineView(.explicit(cloudRedrawDates)) { _ in
                    planDetail(plan, cloudTrial: cloudTrial())
                }
            } else {
                planDetail(plan, cloudTrial: .notOffered)
            }
        } label: { EmptyView() }.hidden()
    }

    private struct CheckoutVisibility: Equatable {
        let selected: NativeMembershipPlan?
        let account: NativeMembershipReadKey
    }

    private func planDetail(_ plan: NativeMembershipPlan, cloudTrial: NativeOfficialCloudStorage.TrialPresentation) -> some View {
        let lifetimeScope = plan == .lifetime && store.syncPurchaseEnabled && !signingOut
            && (!fullBeta || membershipReads.allowsPaidCatalog(for: membershipReadKey)) ? store.account?.scope : nil
        return NativeMembershipPlanDetail(plan: plan, includesCloudTrial: cloudTrial.capacity != nil) {
            if let product = plan.cloudProduct, officialCloudPlans.contains(plan), let scope = cloudScope {
                let isInternalAccount = cloudObservation?.value.betaDisplay(at: .now) == .internalAccount
                let authorized = !signingOut && fullBeta && membershipReads.allowsPaidCatalog(for: membershipReadKey)
                    && isInternalAccount
                let showExistingRestore = !signingOut && fullBeta && store.cloudPurchase.restorePresentation(for: scope)
                let pending = upgradeDeadline(at: max(.now, cloudPresentationClock)) != nil
                let confirmedCloud = activeCloudProduct(at: .now)
                let renewalStatus = cloudObservation.flatMap {
                    $0.value.subscriptionRenewalStatus(at: .now, checkedAt: $0.receivedAt, fullBeta: fullBeta,
                                                       accountPresentation: true)
                }
                let overQuota = cloudObservation.flatMap {
                    $0.value.paidUsage(at: .now, checkedAt: $0.receivedAt, fullBeta: fullBeta,
                                       accountPresentation: true)?.isOverQuota
                } == true
                let awaitingBetaStatus = NativeCloudCatalogPresentation.awaitingBetaAccess(
                    fullBeta: fullBeta,
                    signingOut: signingOut,
                    selectedPlanMatches: selectedPlan == plan,
                    foreground: membershipReadKey.foreground,
                    automatic: membershipReadKey.automatic,
                    officialLoading: membershipReads.officialLoading(for: membershipReadKey),
                    isInternalAccount: isInternalAccount,
                    betaLoading: membershipReads.betaLoading(for: membershipReadKey),
                    betaObserved: membershipReads.betaObserved(for: membershipReadKey),
                    betaFailed: membershipReads.betaFailed(for: membershipReadKey)
                )
                if authorized || showExistingRestore || pending || (fullBeta && confirmedCloud != nil)
                    || renewalStatus == .billingRetry || cloudPurchase.isLocalBillingRetry(for: scope) {
                    NativeCloudStoreKitSection(purchase: cloudPurchase, scope: scope,
                        product: product, activePlan: confirmedCloud, checkoutAuthorized: authorized,
                        upgradePending: pending, renewalStatus: renewalStatus, isOverQuota: overQuota,
                        onRefresh: { requestMembershipRead() })
                } else if awaitingBetaStatus {
                    Section(L("官方云订阅")) {
                        HStack(spacing: 10) {
                            ProgressView().controlSize(.small)
                            Text(L("正在读取官方云订阅…"))
                                .font(.footnote).foregroundStyle(.secondary)
                        }
                        .accessibilityIdentifier("membership.cloud.loading")
                    }
                } else {
                    Section(L("官方云订阅")) {
                        Text(fullBeta ? L("暂时无法确认官方云订阅状态。") : L("官方云订阅尚未开放。"))
                            .font(.footnote).foregroundStyle(.secondary)
                            .accessibilityIdentifier("membership.cloud.unavailable")
                        if fullBeta, !signingOut, isInternalAccount {
                            Button(L("重试")) { requestMembershipRead() }
                                .disabled(membershipReads.betaLoading(for: membershipReadKey))
                                .accessibilityIdentifier("membership.cloud.retry")
                        }
                    }
                }
            }
            if plan == .trial {
                cloudTrialDetail(cloudTrial)
                Section {
                    if let scope = claimableTrialScope, let days = displayedDays {
                        Text(L("本次实际试用期限：{0} 天", days))
                            .accessibilityIdentifier("membership.trial.actualTerm")
                        claimButton(scope, days: days)
                    } else {
                        Text(trialStatus)
                            .font(NativeTheme.font(13, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.secondary)
                            .accessibilityIdentifier("membership.trial.status")
                    }
                    if !trialError.isEmpty {
                        Text(trialError)
                            .font(NativeTheme.font(13, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.warning)
                    }
                }
            }
            if let scope = lifetimeScope {
                NativeStoreKitSection(purchase: store.syncPurchase, scope: scope,
                                      member: verifiedMember,
                                      username: store.account?.user?.username ?? "",
                                      region: store.account?.regionName ?? "") {}
            } else if plan == .lifetime, currentPlan != .lifetime {
                Section {
                    Text(L("当前暂未开放购买。"))
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .foregroundStyle(NativeTheme.secondary)
                }
            }
        }
        .task(id: CheckoutVisibility(selected: selectedPlan, account: membershipReadKey)) {
            if fullBeta, selectedPlan == plan {
                if plan.cloudProduct != nil {
                    await membershipReads.readBetaWhileCheckoutVisible(membershipReadKey, store: store)
                } else if plan == .lifetime {
                    await membershipReads.readBetaForCheckout(membershipReadKey, store: store)
                }
            }
        }
        .modifier(NativeDetailCatalogEntry(key: lifetimeScope) { scope in
            await store.syncPurchase.load(expected: scope)
        })
    }

    @ViewBuilder private func cloudTrialDetail(_ trial: NativeOfficialCloudStorage.TrialPresentation) -> some View {
        if let quota = trial.capacity {
            let amount = NativeOfficialCloudStorage.formatBytes(quota, locale: NativeLocalization.locale)
            Section {
                Text(L("国际版试用含 {0} 官方云空间，无需付费。", amount))
                    .accessibilityIdentifier("membership.trial.officialCloud")
                if case .active(_, let expiresAt) = trial {
                    Text(L("官方云试用有效至 {0}",
                           NativeOfficialCloudStorage.formatExpiry(expiresAt, locale: NativeLocalization.locale)))
                        .accessibilityIdentifier("membership.trial.officialCloudExpiry")
                }
            } header: {
                Text(L("官方云同步试用"))
            } footer: {
                Text(L("试用到期不会自动收费。试用空间不与付费空间叠加；到期后须有有效的官方云权益才能上传或访问官方云文件。"))
            }
        } else if trial == .unavailable {
            Section(L("官方云同步试用")) {
                Text(L("当前无法确认官方云试用可用。"))
                    .font(NativeTheme.font(13, relativeTo: .subheadline))
                    .foregroundStyle(NativeTheme.secondary)
                    .accessibilityIdentifier("membership.trial.officialCloudUnavailable")
                Button(L("刷新")) { requestMembershipRead() }
            }
        }
    }

    private func claimButton(_ scope: NativeAccountScope, days: Int) -> some View {
        Button(L("领取免费试用")) {
            trialQuote = (scope, days)
            confirmTrialClaim = true
        }
            .disabled(busy)
            .accessibilityIdentifier("membership.trial.claim")
    }

    private func claimTrial(_ scope: NativeAccountScope, days: Int) {
        guard !busy, claimableTrialScope == scope, displayedDays == days else { return }
        trialError = ""
        perform {
            do {
                var arguments = scope.bridgeArguments
                arguments["trialDays"] = days
                let value: DeviceFeatureStatus = try await store.request(
                    "settings.membership.trialClaim", arguments)
                guard store.account?.scope == scope else { return }
                details = value
                detailsScope = scope
                    status = ""
                loadState = .loaded
                store.updateMembershipPresentation(scope)
            } catch {
                guard !Task.isCancelled, store.account?.scope == scope else { return }
                trialError = error.localizedDescription
                await refresh()
                requestMembershipRead()
            }
        }
    }

    private var isMembershipFailed: Bool {
        loadState == .unavailable || loadState == .timedOut
    }

    private var devicesSectionHeader: String {
        guard let details else { return L("已登录设备") }
        return L("已登录设备 · {0} 台", details.membership.loggedInDeviceCount)
    }

    @ViewBuilder
    private func membershipErrorRow(title: String, detail: String, includeIdentifier: Bool) -> some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 3) {
                Text(title)
                    .font(NativeTheme.font(13, relativeTo: .subheadline))
                    .foregroundStyle(NativeTheme.warning)
                if !detail.isEmpty {
                    let message = Text(detail)
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.secondary)
                    if includeIdentifier {
                        message.accessibilityIdentifier("membership.status")
                    } else {
                        message
                    }
                }
            }
            Spacer(minLength: 8)
            Button(L("重试")) {
                requestMembershipRead()
                perform { await refresh() }
            }
                .font(NativeTheme.font(12, relativeTo: .caption).weight(.medium))
                .foregroundStyle(NativeTheme.ink)
                .disabled(busy)
                .accessibilityIdentifier("membership.retry")
        }
    }

    private var deviceCapacity: String {
        guard let member = details?.membership else { return "" }
        let remaining = max(0, member.deviceLimit - member.loggedInDeviceCount)
        return remaining > 0 ? L("还可登录 {0} 台设备", remaining) : L("设备名额已满，可退出旧设备后登录新设备。")
    }

    /// The desktop lists the current device first, then the most recently seen.
    private var activeDevices: [AccountDevice] {
        (details?.devices ?? []).filter { $0.state == "active" }.sorted {
            let left = $0.deviceId == details?.currentDeviceId
            let right = $1.deviceId == details?.currentDeviceId
            if left != right { return left }
            return $0.lastSeenAt > $1.lastSeenAt
        }
    }

    private func refresh() async {
        loadGeneration += 1
        let generation = loadGeneration
        let scope = store.account?.scope
        if detailsScope != scope || details == nil { loadState = .loading }
        do {
            let value: DeviceFeatureStatus = try await store.request(
                "settings.membership.get", scope?.bridgeArguments ?? [:],
                timeoutNanoseconds: Self.refreshTimeoutNanoseconds
            )
            guard !Task.isCancelled, generation == loadGeneration, scope == store.account?.scope else { return }
            details = value
            detailsScope = scope
            deviceLoadedRevision = store.accountDevicesRevision
            status = ""
            loadState = .loaded
        } catch {
            guard !Task.isCancelled, generation == loadGeneration, scope == store.account?.scope else { return }
            if error.localizedDescription == L("书库加载超时，请重试。") {
                loadState = .timedOut
                status = L("读取设备信息超时，请重试。")
            } else {
                loadState = .unavailable
                status = error.localizedDescription
            }
        }
    }

    private func perform(_ operation: @escaping () async throws -> Void) {
        guard !busy else { return }
        busy = true
        task = Task {
            defer { busy = false }
            do { try await operation() }
            catch {
                if !Task.isCancelled {
                    loadState = .unavailable
                    status = error.localizedDescription
                }
            }
        }
    }

    private func kick(_ device: AccountDevice) {
        confirmationAlert = nil
        perform {
            let _: MessageResult = try await store.request("settings.membership.kick", ["deviceId": device.deviceId])
            try await store.reloadAccount()
            if store.account?.isLoggedIn == true { await refresh() }
        }
    }
}

struct NativePlanBadge: View {
    let text: String
    let accent: Color
    var body: some View {
        Text(text).font(NativeTheme.font(11, relativeTo: .caption2)).foregroundStyle(accent)
            .padding(.horizontal, 8).padding(.vertical, 3).background(accent.opacity(0.12), in: Capsule())
    }
}
