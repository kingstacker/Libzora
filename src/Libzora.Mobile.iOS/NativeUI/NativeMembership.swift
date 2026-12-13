import SwiftUI

struct NativeMembershipSections: View {
    @ObservedObject var store: NativeStore
    var onSignOut: (() -> Void)?
    var signingOut = false
    var accountStatus = ""
    @State private var details: DeviceFeatureStatus?
    @State private var loadState: NativeMembershipLoadState = .idle
    @State private var status = ""
    @State private var busy = false
    @State private var loadGeneration = 0
    @State private var task: Task<Void, Never>?
    @State private var kickTarget: AccountDevice?
    @State private var selectedPlan: NativeMembershipPlan = .free
    @State private var showingPlan = false
    @State private var trialError = ""

    private static let refreshTimeoutNanoseconds: UInt64 = 10_000_000_000

    // A display hint only. Entitlement enforcement remains in the account service.
    private var verifiedMember: AccountMembership? {
        guard loadState == .loaded, let member = details?.membership,
              let account = store.account, !account.requiresDataRestart,
              store.isAccountAvailable(for: account.region),
              account.scope?.accountId == member.accountId, account.region == member.region
        else { return nil }
        return member
    }

    private var currentPlan: NativeMembershipPlan? {
        guard let member = verifiedMember else { return nil }
        switch member.plan {
        case "lifetime": return .lifetime
        case "trial":
            // Legacy timed plans share the trial tier string. Positive syncUntil is
            // emitted only for a sanctioned seven-day trial, never a historical plan.
            guard member.trialClaimed == true, member.trialExpiresAt != nil,
                  let until = details?.syncUntil, until > 0, NativeSyncAccess(syncUntil: until).active()
            else { return nil }
            return .trial
        default: return .free
        }
    }

    private var claimableTrialScope: NativeAccountScope? {
        guard !signingOut, currentPlan == .free, verifiedMember?.trialAvailable == true,
              verifiedMember?.trialClaimed != true, let scope = store.account?.scope, scope.region == 1
        else { return nil }
        return scope
    }

    private var trialStatus: String {
        guard let member = verifiedMember else { return L("当前暂未开放试用领取。") }
        if currentPlan == .trial { return member.planExpiryText }
        if let end = member.sevenDayTrialEnd, currentPlan != .lifetime {
            if end <= Date() { return L("7 天试用已到期。") }
            if member.proExpiresAt == nil, member.plan == "trial" { return L("会员信息暂不可用") }
        }
        if member.plan == "trial" { return L("当前账号保留历史期限权益，不属于 7 天试用。") }
        return L("当前暂未开放试用领取。")
    }

    var body: some View {
        Group {
            Section {
                NativeAccountHeader(account: store.account, busy: busy, signingOut: signingOut,
                                    accountStatus: accountStatus,
                                    refresh: { perform { await refresh() } }, signOut: onSignOut)
            }
            Section {
                VStack(spacing: 8) {
                    ForEach(NativeMembershipPlan.allCases) { plan in
                        Button {
                            selectedPlan = plan
                            showingPlan = true
                        } label: {
                            NativeMembershipPlanCard(plan: plan, current: currentPlan == plan)
                        }
                        .buttonStyle(.plain)
                        .accessibilityLabel(plan.title)
                        .accessibilityValue(currentPlan == plan ? L("当前方案") : "")
                        .accessibilityIdentifier("membership.plan.\(plan.rawValue)")
                    }
                }
                // One hidden push link keeps Form from taking over the card taps
                // and drawing a second disclosure chevron on every card.
                .background {
                    NavigationLink(isActive: $showingPlan) {
                        planDetail(selectedPlan)
                    } label: { EmptyView() }.hidden()
                }
                .listRowInsets(EdgeInsets(top: 0, leading: 0, bottom: 0, trailing: 0))
                .listRowBackground(Color.clear)
                .listRowSeparator(.hidden)
            } header: {
                Text(L("会员方案"))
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
            status = ""
            loadState = .loading
            busy = true
            defer { busy = false }
            await refresh()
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

    private func planDetail(_ plan: NativeMembershipPlan) -> some View {
        NativeMembershipPlanDetail(plan: plan) {
            if plan == .trial {
                Section {
                    if let scope = claimableTrialScope {
                        Button(L("开启 7 天免费试用")) { claimTrial(scope) }
                            .disabled(busy)
                            .accessibilityIdentifier("membership.trial.claim")
                        Text(L("试用结束后自动恢复免费版，不会收费。"))
                            .font(NativeTheme.font(13, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.secondary)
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

    private func claimTrial(_ scope: NativeAccountScope) {
        guard !busy, claimableTrialScope == scope else { return }
        trialError = ""
        perform {
            do {
                let value: DeviceFeatureStatus = try await store.request(
                    "settings.membership.trialClaim", scope.bridgeArguments)
                guard store.account?.scope == scope else { return }
                details = value
                status = ""
                loadState = .loaded
            } catch {
                guard !Task.isCancelled, store.account?.scope == scope else { return }
                trialError = error.localizedDescription
                await refresh()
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

private struct NativeMembershipPlanCard: View {
    @Environment(\.colorScheme) private var scheme
    @Environment(\.dynamicTypeSize) private var textSize
    let plan: NativeMembershipPlan
    let current: Bool

    private var ink: Color { plan == .lifetime ? .white : NativeTheme.ink }

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 20, style: .continuous)
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 4) {
                title
                if current && textSize.isAccessibilitySize { badge }
            }
            Spacer(minLength: 0)
            if current && !textSize.isAccessibilitySize { badge }
            Image(systemName: "chevron.right")
                .font(.system(size: 12, weight: .semibold))
                .foregroundStyle(ink.opacity(0.78))
                .accessibilityHidden(true)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 11)
        .frame(minHeight: 55)
        .background {
            switch plan {
            case .free:
                shape.fill(Color(uiColor: .secondarySystemGroupedBackground))
            case .trial:
                shape.fill(Color(uiColor: .secondarySystemGroupedBackground))
                    .overlay { shape.strokeBorder(NativeTheme.planTrial.opacity(0.11), lineWidth: 1) }
            case .lifetime:
                shape.fill(LinearGradient(
                    colors: scheme == .dark
                        ? [Color(red: 0.31, green: 0.27, blue: 0.44), Color(red: 0.36, green: 0.32, blue: 0.48)]
                        : [Color(red: 0.36, green: 0.35, blue: 0.48), Color(red: 0.39, green: 0.39, blue: 0.52)],
                    startPoint: .topLeading, endPoint: .bottomTrailing
                ))
                .overlay(alignment: .trailing) {
                    NativeMembershipBookPages()
                        .stroke(.white.opacity(0.14), lineWidth: 1)
                        .frame(width: 104)
                        .padding(.trailing, 18)
                        .accessibilityHidden(true)
                }
                .clipShape(shape)
            }
        }
        .contentShape(Rectangle())
    }

    private var title: some View {
        Text(plan.title)
            .font(NativeTheme.font(18, relativeTo: .headline))
            .foregroundStyle(ink)
            .fixedSize(horizontal: false, vertical: true)
    }

    private var badge: some View {
        NativePlanBadge(text: L("当前方案"), accent: plan == .lifetime ? .white : NativeTheme.success)
    }
}

/// Small decorative page edges echo the desktop plan and leave the label legible.
private struct NativeMembershipBookPages: Shape {
    func path(in rect: CGRect) -> Path {
        let fold = CGPoint(x: rect.width * 0.38, y: rect.height * 1.06)
        return Path { path in
            for index in 0..<6 {
                let layer = CGFloat(index)
                path.move(to: CGPoint(x: 0, y: rect.height * (0.70 + layer * 0.055)))
                path.addQuadCurve(to: fold,
                                  control: CGPoint(x: rect.width * 0.25, y: rect.height * (0.70 + layer * 0.04)))
                path.addQuadCurve(to: CGPoint(x: rect.width, y: rect.height * (0.05 + layer * 0.13)),
                                  control: CGPoint(x: rect.width * (0.64 + layer * 0.035),
                                                   y: rect.height * (0.11 + layer * 0.10)))
            }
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
