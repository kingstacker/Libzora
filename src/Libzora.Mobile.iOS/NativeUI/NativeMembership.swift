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

    private static let refreshTimeoutNanoseconds: UInt64 = 10_000_000_000

    // A display hint only. The engine obtains a fresh decision for every operation.
    private var syncUnlocked: Bool {
        guard loadState == .loaded, let status = details, let account = store.account,
              !account.requiresDataRestart, store.isAccountAvailable(for: account.region),
              account.scope?.accountId == status.membership.accountId, account.region == status.membership.region
        else { return false }
        guard let until = status.syncUntil else { return false }
        return status.isCurrentDeviceActive && status.canUseFeatures && NativeSyncAccess(syncUntil: until).active()
    }

    var body: some View {
        Group {
            Section {
                NativeAccountHeader(account: store.account, membership: details?.membership,
                                    loadState: loadState, busy: busy, signingOut: signingOut,
                                    accountStatus: accountStatus,
                                    refresh: { perform { await refresh() } }, signOut: onSignOut,
                                    syncUnlocked: syncUnlocked)
            }
            if details != nil && loadState == .loaded { NativeSyncEntitlements(unlocked: syncUnlocked) }
            if store.syncPurchaseEnabled, let scope = store.account?.scope, !signingOut {
                NativeStoreKitSection(purchase: store.syncPurchase, scope: scope,
                                      member: loadState == .loaded ? details?.membership : nil,
                                      username: store.account?.user?.username ?? "",
                                      region: store.account?.regionName ?? "") {
                    perform { await refresh() }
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

struct NativePlanBadge: View {
    let text: String
    let accent: Color
    var body: some View {
        Text(text).font(NativeTheme.font(11, relativeTo: .caption2)).foregroundStyle(accent)
            .padding(.horizontal, 8).padding(.vertical, 3).background(accent.opacity(0.12), in: Capsule())
    }
}
