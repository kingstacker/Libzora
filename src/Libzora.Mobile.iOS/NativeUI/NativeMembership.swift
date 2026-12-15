import SwiftUI

struct NativeMembershipSections: View {
    @ObservedObject var store: NativeStore
    var onSignOut: (() -> Void)?
    var signingOut = false
    var accountStatus = ""
    @State private var details: DeviceFeatureStatus?
    @State private var detailsScope: NativeAccountScope?
    @State private var loadState: NativeMembershipLoadState = .idle
    @State private var status = ""
    @State private var busy = false
    @State private var loadGeneration = 0
    @State private var task: Task<Void, Never>?
    @State private var kickTarget: AccountDevice?
    @State private var selectedPlan: NativeMembershipPlan = .free
    @State private var showingPlan = false
    @State private var trialError = ""
    @Environment(\.scenePhase) private var scenePhase
    @State private var cloudRead: CloudRead?
    @State private var cloudRefresh = 0
    @State private var consumedCloudRefresh = 0
    @State private var loadingCloud = false
    @State private var failedCloud = false
    @State private var exportingBeta = false
    private var fullBeta: Bool {
        Bundle.main.object(forInfoDictionaryKey: "LibzoraAccountDeployment") as? String == "full-beta"
    }

    private struct CloudRequest: Equatable {
        let scope: NativeAccountScope?
        let deviceRevision: Int
        let foreground: Bool
        let automatic: Bool
        let manualRevision: Int
    }

    private struct CloudRouteTask: Equatable {
        let request: CloudRequest
        let isShowingPlan: Bool
    }

    private struct CloudRead {
        let request: CloudRequest
        let observation: NativeOfficialCloudStorageObservation
    }

    private var cloudScope: NativeAccountScope? {
        guard !signingOut, let account = store.account, !account.requiresDataRestart,
              account.region == NativeOfficialCloudStorage.internationalRegion,
              store.isAccountAvailable(for: account.region) else { return nil }
        return account.scope
    }

    private var cloudRequest: CloudRequest {
        CloudRequest(scope: cloudScope, deviceRevision: store.accountDevicesRevision,
                     foreground: scenePhase == .active, automatic: store.canRefreshAutomatically,
                     manualRevision: cloudRefresh)
    }

    private var cloudObservation: NativeOfficialCloudStorageObservation? {
        guard scenePhase == .active, let cloudRead, cloudRead.request == cloudRequest else { return nil }
        return cloudRead.observation
    }

    private var cloudRedrawDates: [Date] { cloudObservation?.redrawDates ?? [Date()] }

    private func cloudTrial(at now: Date = Date()) -> NativeOfficialCloudStorage.TrialPresentation {
        guard cloudScope != nil else { return .notOffered }
        let eligible = claimableTrialScope == cloudScope
        let activeMembership = currentPlan == .trial
        guard let cloudObservation else { return eligible || activeMembership ? .unavailable : .notOffered }
        return cloudObservation.value.trial(at: now, checkedAt: cloudObservation.receivedAt,
                                            eligible: eligible, activeMembership: activeMembership)
    }

    private static let refreshTimeoutNanoseconds: UInt64 = 10_000_000_000

    // A display hint only. Entitlement enforcement remains in the account service.
    private var verifiedMember: AccountMembership? {
        guard loadState == .loaded, let member = details?.membership,
              let account = store.account, !account.requiresDataRestart,
              store.isAccountAvailable(for: account.region),
              let scope = account.scope, detailsScope == scope, scope.accountId == member.accountId, account.region == member.region
        else { return nil }
        return member
    }

    private var currentPlan: NativeMembershipPlan? {
        guard let member = verifiedMember else { return nil }
        switch member.plan {
        case "lifetime": return .lifetime
        case "trial":
            // Paid historical periods also use the trial tier. The bridge verifies
            // a normal trial or a separately authorized invitation before setting syncUntil.
            guard member.trialClaimed == true, member.trialExpiresAt != nil,
                  let until = details?.syncUntil, until > 0, NativeSyncAccess(syncUntil: until).active()
            else { return nil }
            return .trial
        default: return .free
        }
    }

    private var displayedDays: Int? {
        guard let member = verifiedMember else { return nil }
        return NativeOfficialCloudStorage.displayedTrialDays(member.trialDays, fullBeta: fullBeta,
                                                            access: cloudObservation?.value, at: Date())
    }

    private var claimableTrialScope: NativeAccountScope? {
        guard !signingOut, displayedDays != nil, currentPlan == .free, verifiedMember?.trialAvailable == true,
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

    var body: some View {
        let cloudRequest = cloudRequest
        Group {
            Section {
                NativeAccountHeader(store: store, busy: busy, signingOut: signingOut,
                                    accountStatus: accountStatus,
                                    refresh: { perform { await refresh() } }, signOut: onSignOut)
            }
            if fullBeta && cloudObservation?.value.betaDisplay(at: Date()) != .internalAccount {
                if let value = cloudObservation?.value, let scope = cloudScope {
                    Section(L("邀请公测")) {
                        TimelineView(.explicit(cloudRedrawDates)) { _ in
                            if value.retention(at: Date()) == nil {
                                betaAccess(value.betaDisplay(at: Date()), scope: scope)
                            } else { retentionAccess(value, scope: scope) }
                        }
                    }
                }
            } else {
                Section {
                    TimelineView(.explicit(cloudRedrawDates)) { _ in
                        NativeMembershipCards(currentPlan: currentPlan, trialCloudBytes: cloudTrial().capacity, trialDays: displayedDays) { plan in
                            selectedPlan = plan
                            showingPlan = true
                        }
                    }
                    // One hidden push link keeps Form from taking over the card taps
                    // and drawing a second disclosure chevron on every card.
                    .background {
                        NavigationLink(isActive: $showingPlan) {
                            TimelineView(.explicit(cloudRedrawDates)) { _ in
                                planDetail(selectedPlan, cloudTrial: cloudTrial())
                            }
                            .task(id: cloudRequest) {
                                if selectedPlan == .trial { await refreshCloud(cloudRequest) }
                            }
                        } label: { EmptyView() }.hidden()
                    }
                    .listRowInsets(EdgeInsets(top: 0, leading: 0, bottom: 0, trailing: 0))
                    .listRowBackground(Color.clear)
                    .listRowSeparator(.hidden)
                } header: {
                    Text(L("会员方案"))
                        .font(NativeTheme.font(20, relativeTo: .title3).weight(.semibold))
                        .foregroundStyle(NativeTheme.ink)
                        .accessibilityAddTraits(.isHeader)
                }
            }
            if let scope = cloudScope, let value = cloudObservation?.value,
               !fullBeta || value.betaState == "internal" {
                TimelineView(.explicit(cloudRedrawDates)) { _ in
                    retentionAccess(value, scope: scope)
                }
            }
            if cloudScope != nil {
                NativeOfficialCloudStorageSection(observation: cloudObservation, loading: loadingCloud, failed: failedCloud) {
                    cloudRefresh += 1
                }
            }
            if let scope = cloudScope {
                if fullBeta {
                    if cloudObservation?.value.betaState == "internal" {
                        NativeCloudStoreKitSection(purchase: store.cloudPurchase, scope: scope,
                                                   activePlan: cloudObservation?.value.plan)
                    }
                } else {
                    Section(L("官方云订阅")) {
                        Text(L("官方云订阅尚未开放。"))
                            .font(.footnote).foregroundStyle(.secondary)
                    }
                }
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
                            kickTarget = device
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
        }
        .task(id: "\(store.account?.region ?? 1):\(store.account?.user?.id ?? ""):\(store.account?.sessionGeneration ?? 0):\(store.accountDevicesRevision)") {
            details = nil
            detailsScope = nil
            status = ""
            loadState = .loading
            busy = true
            defer { busy = false }
            await refresh()
        }
        .task(id: CloudRouteTask(request: cloudRequest, isShowingPlan: showingPlan)) {
            if !showingPlan { await refreshCloud(cloudRequest) }
        }
        .task(id: details?.syncUntil) {
            guard let until = details?.syncUntil,
                  await NativeSyncAccess(syncUntil: until).reachedDeadline(),
                  !Task.isCancelled, details?.syncUntil == until else { return }
            await refresh()
        }
        .confirmationDialog(L("踢出设备？"), isPresented: Binding(get: { kickTarget != nil }, set: { if !$0 { kickTarget = nil } }), titleVisibility: .visible) {
            if let device = kickTarget {
                Button(L("踢出 {0}", device.name), role: .destructive) { kick(device) }
            }
            Button(L("取消"), role: .cancel) { kickTarget = nil }
        } message: { Text(L("此设备会退出登录并释放名额。")) }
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
                    Button(L("刷新")) { perform { await refresh(); cloudRefresh += 1 } }.disabled(busy)
                }
                if !trialError.isEmpty { Text(trialError).foregroundStyle(NativeTheme.warning) }
            case .active(let until, let end):
                Text(L("公测有效至 {0}", NativeOfficialCloudStorage.formatExpiry(until, locale: NativeLocalization.locale)))
                exportBetaButton(until: end, scope: scope)
            case .readOnly(let end):
                Text(L("公测云空间已只读，请及时导出备份。"))
                exportBetaButton(until: end, scope: scope)
            case .expired:
                Text(L("公测已结束，本地书库仍可使用。"))
            case .unavailable, .internalAccount:
                Button(L("刷新")) { cloudRefresh += 1 }
            }
        }
    }

    @ViewBuilder private func retentionAccess(_ value: NativeOfficialCloudStorage, scope: NativeAccountScope) -> some View {
        if let status = value.retention(at: Date()) {
            VStack(alignment: .leading, spacing: 8) {
                switch status {
                case .readOnly(let end):
                    Text(L("官方云同步已暂停。保留期内可下载书籍或导出备份，续订后恢复同步。"))
                    exportBetaButton(until: end, scope: scope, retained: true)
                case .pending:
                    Text(L("官方云保留期已结束，下载和导出已关闭。本地书库不受影响。"))
                case .deleted:
                    Text(L("原官方云数据已删除，续订不能恢复。本地书库不受影响。"))
                }
                Button(L("刷新")) { cloudRefresh += 1 }.disabled(loadingCloud)
            }
        }
    }

    @ViewBuilder private func exportBetaButton(until end: Date, scope: NativeAccountScope, retained: Bool = false) -> some View {
        Text(L("云端备份导出截止 {0}", NativeOfficialCloudStorage.formatExpiry(end, locale: NativeLocalization.locale)))
            .font(NativeTheme.font(13)).foregroundStyle(NativeTheme.secondary)
        Button(retained ? L("导出官方云备份") : L("导出公测云端备份")) {
            guard !exportingBeta, cloudScope == scope, Date() < end else { return }
            exportingBeta = true
            store.perform {
                defer { exportingBeta = false }
                try await store.command(retained ? "backup.cloudExport" : "backup.betaExport", scope.bridgeArguments)
            }
        }.disabled(exportingBeta || signingOut)
         .accessibilityIdentifier(retained ? "membership.retained.export" : "membership.beta.export")
    }

    @MainActor private func refreshCloud(_ request: CloudRequest) async {
        guard !Task.isCancelled, cloudRequest == request else { return }
        if let cloudRead, cloudRead.request == request,
           cloudRead.observation.value.display(at: Date(), checkedAt: cloudRead.observation.receivedAt) != .stale {
            return
        }
        cloudRead = nil
        failedCloud = false
        loadingCloud = false
        guard let expected = request.scope, request.foreground else { return }
        // Manual refresh is a one-shot action and does not override offline mode for later foregrounds.
        let explicit = request.manualRevision > consumedCloudRefresh
        if explicit { consumedCloudRefresh = request.manualRevision }
        guard request.automatic || explicit else { return }
        loadingCloud = true
        defer {
            if !Task.isCancelled, cloudRequest == request { loadingCloud = false }
        }
        do {
            let value: NativeOfficialCloudStorage = try await store.request(
                "settings.membership.officialCloudStatus", expected.bridgeArguments,
                timeoutNanoseconds: Self.refreshTimeoutNanoseconds)
            guard !Task.isCancelled, cloudRequest == request else { return }
            cloudRead = CloudRead(request: request, observation: .init(value: value, receivedAt: Date()))
        } catch {
            guard !Task.isCancelled, cloudRequest == request else { return }
            failedCloud = true
        }
    }

    private func planDetail(_ plan: NativeMembershipPlan, cloudTrial: NativeOfficialCloudStorage.TrialPresentation) -> some View {
        NativeMembershipPlanDetail(plan: plan, includesCloudTrial: cloudTrial.capacity != nil) {
            if plan == .trial {
                cloudTrialDetail(cloudTrial)
                Section {
                    if let scope = claimableTrialScope, let days = displayedDays {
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
            if plan == .lifetime, store.syncPurchaseEnabled,
               let scope = store.account?.scope, !signingOut {
                NativeStoreKitSection(purchase: store.syncPurchase, scope: scope,
                                      member: verifiedMember,
                                      username: store.account?.user?.username ?? "",
                                      region: store.account?.regionName ?? "") {
                    perform { await refresh() }
                }
            } else if plan == .lifetime, currentPlan != .lifetime {
                Section {
                    Text(L("当前暂未开放购买。"))
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .foregroundStyle(NativeTheme.secondary)
                }
            }
        }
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
                Button(L("刷新")) { cloudRefresh += 1 }
            }
        }
    }

    private func claimButton(_ scope: NativeAccountScope, days: Int) -> some View {
        Button(L("领取 {0} 天免费试用", days)) { claimTrial(scope, days: days) }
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
                cloudRefresh += 1
            } catch {
                guard !Task.isCancelled, store.account?.scope == scope else { return }
                trialError = error.localizedDescription
                await refresh()
                cloudRefresh += 1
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
            Button(L("重试")) { perform { await refresh() } }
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
        loadState = .loading
        do {
            let value: DeviceFeatureStatus = try await store.request(
                "settings.membership.get",
                timeoutNanoseconds: Self.refreshTimeoutNanoseconds
            )
            guard !Task.isCancelled, generation == loadGeneration, scope == store.account?.scope else { return }
            details = value
            detailsScope = scope
            status = ""
            loadState = .loaded
        } catch {
            guard !Task.isCancelled, generation == loadGeneration, scope == store.account?.scope else { return }
            if error.localizedDescription == L("书库加载超时，请重试。") {
                loadState = .timedOut
                status = L("读取会员信息超时，请重试。")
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
        kickTarget = nil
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
