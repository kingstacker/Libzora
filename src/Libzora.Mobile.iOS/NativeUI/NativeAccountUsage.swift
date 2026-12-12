import SwiftUI

enum NativeMembershipLoadState: Equatable {
    case idle
    case loading
    case loaded
    case unavailable
    case timedOut
}

/// The account summary shares the same Free / Trial / Lifetime feature state.
struct NativeAccountHeader: View {
    @Environment(\.locale) private var uiLocale
    let account: AccountStatus?
    let membership: AccountMembership?
    let loadState: NativeMembershipLoadState
    let busy: Bool
    let signingOut: Bool
    let accountStatus: String
    let refresh: () -> Void
    let signOut: (() -> Void)?
    let syncUnlocked: Bool

    private var plan: String { membership?.plan ?? "free" }
    private var accent: Color { NativeTheme.planAccent(plan) }
    private var summary: String {
        if let membership, loadState == .loaded {
            return syncUnlocked ? membership.planSummary + " · " + L("Libzora 多端同步已解锁") : L("本地阅读和备份免费。7 天试用期内与永久买断享有相同的多端同步功能。")
        }
        switch loadState {
        case .timedOut: return L("会员信息读取超时")
        case .unavailable: return L("会员信息暂不可用")
        case .idle, .loading, .loaded: return L("正在读取会员信息…")
        }
    }
    private var symbol: String {
        switch plan {
        case "trial": return "clock"
        case "lifetime": return "person.crop.circle.badge.checkmark"
        default: return "person.crop.circle"
        }
    }

    var body: some View {
        let _ = uiLocale

        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .center, spacing: 14) {
                ZStack {
                    Circle().fill(accent.opacity(0.12))
                    Image(systemName: symbol).font(.system(size: 21, weight: .medium))
                        .foregroundStyle(accent)
                }.frame(width: 44, height: 44).accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 5) {
                    Text(account?.user?.username ?? "").font(NativeTheme.font(20, relativeTo: .title3).weight(.semibold))
                        .lineLimit(1).minimumScaleFactor(0.75).truncationMode(.tail)
                        .accessibilityIdentifier("account.username")
                    HStack(spacing: 6) {
                        Circle().fill(NativeTheme.success).frame(width: 6, height: 6)
                        Text(L("已登录")).font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.success)
                        Text("·").font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.muted)
                        Text(account?.regionName ?? "").font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(NativeTheme.muted)
                    }
                    Text(summary).font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.muted)
                        .lineLimit(2).accessibilityIdentifier("membership.sync")
                }
                Spacer(minLength: 8)
                VStack(alignment: .trailing, spacing: 6) {
                    if let membership {
                        Text(membership.planName)
                            .font(NativeTheme.font(12, relativeTo: .caption).weight(.semibold))
                            .foregroundStyle(accent)
                            .padding(.horizontal, 8).padding(.vertical, 3)
                            .background(accent.opacity(0.12), in: RoundedRectangle(cornerRadius: 6))
                            .accessibilityIdentifier("membership.tier")
                        Text(membership.planExpiryText).font(NativeTheme.font(11, relativeTo: .caption2))
                            .foregroundStyle(NativeTheme.muted).multilineTextAlignment(.trailing)
                    } else if loadState == .loading {
                        ProgressView().controlSize(.small)
                    } else {
                        Text(L("已登录"))
                            .font(NativeTheme.font(12, relativeTo: .caption).weight(.semibold))
                            .foregroundStyle(NativeTheme.secondary)
                            .padding(.horizontal, 8).padding(.vertical, 3)
                            .background(NativeTheme.strong, in: RoundedRectangle(cornerRadius: 6))
                    }
                }
            }
            NativeTheme.divider.frame(height: 1)
            HStack(spacing: 14) {
                Button {
                    refresh()
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "arrow.clockwise").font(.system(size: 12, weight: .medium))
                        Text(L("刷新"))
                    }.font(NativeTheme.font(13)).foregroundStyle(NativeTheme.secondary)
                }.buttonStyle(.plain).disabled(busy || signingOut)
                    .accessibilityIdentifier("membership.refresh")
                if busy || signingOut { ProgressView().controlSize(.small) }
                Spacer(minLength: 0)
                if let signOut {
                    Button(L("退出登录")) { signOut() }.buttonStyle(.plain)
                        .font(NativeTheme.font(13)).foregroundStyle(NativeTheme.secondary)
                        .disabled(signingOut)
                        .accessibilityIdentifier("account.logout")
                }
            }
            if !accountStatus.isEmpty {
                Text(accountStatus).font(NativeTheme.font(12)).foregroundStyle(NativeTheme.secondary)
                    .accessibilityIdentifier("account.status")
            }
        }.padding(.vertical, 4)
    }
}

/// One device row: platform avatar, name, current-device badge and sign-out action.
struct NativeDeviceRow: View {
    @Environment(\.locale) private var uiLocale
    let device: AccountDevice
    let current: Bool
    let onKick: () -> Void

    private var symbol: String {
        switch device.platform.lowercased() {
        case "ios", "android": return "iphone"
        case "ipados", "ipad": return "ipad"
        default: return "desktopcomputer"
        }
    }
    private var activity: String {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        var seen = formatter.date(from: device.lastSeenAt)
        if seen == nil {
            formatter.formatOptions = [.withInternetDateTime]
            seen = formatter.date(from: device.lastSeenAt)
        }
        guard let seen else { return device.lastSeenAt }
        let elapsed = max(0, Date().timeIntervalSince(seen))
        if elapsed < 60 { return L("刚刚") }
        if elapsed < 3600 { return L("{0} 分钟前", Int(elapsed / 60)) }
        if elapsed < 86_400 { return L("{0} 小时前", Int(elapsed / 3600)) }
        if elapsed < 604_800 { return L("{0} 天前", Int(elapsed / 86_400)) }
        let display = DateFormatter()
        display.dateFormat = "MM/dd HH:mm"
        return display.string(from: seen)
    }

    var body: some View {
        let _ = uiLocale

        HStack(alignment: .center, spacing: 12) {
            Image(systemName: symbol).font(.system(size: 16, weight: .medium))
                .foregroundStyle(current ? NativeTheme.success : NativeTheme.secondary)
                .frame(width: 36, height: 36)
                .background(current ? NativeTheme.success.opacity(0.12) : NativeTheme.strong,
                            in: RoundedRectangle(cornerRadius: 10))
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text(device.name).font(NativeTheme.font(13, relativeTo: .subheadline)).lineLimit(1)
                    .truncationMode(.tail)
                    .accessibilityIdentifier("membership.device.\(device.deviceId)")
                    .accessibilityLabel(device.name + (current ? L("（当前设备）") : ""))
                Text(L("{0} · 最近活跃 {1}", device.platform, activity))
                    .font(NativeTheme.font(11, relativeTo: .caption2)).foregroundStyle(NativeTheme.secondary)
            }
            Spacer(minLength: 8)
            if current {
                Text(L("当前设备")).font(NativeTheme.font(10, relativeTo: .caption2)).foregroundStyle(NativeTheme.success)
                    .padding(.horizontal, 6).padding(.vertical, 2)
                    .background(NativeTheme.success.opacity(0.12), in: RoundedRectangle(cornerRadius: 4))
            }
            Button(current ? L("退出此设备") : L("退出设备")) { onKick() }.buttonStyle(.plain)
                .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
                .accessibilityIdentifier("membership.kick.\(device.deviceId)")
        }.padding(.vertical, 4)
    }
}

struct NativeSyncEntitlements: View {
    @Environment(\.locale) private var uiLocale
    let unlocked: Bool
    var body: some View {
        let _ = uiLocale

        Section {
            Text(unlocked ? L("Libzora 多端同步已解锁")
                 : L("本地阅读和备份免费。7 天试用期内与永久买断享有相同的多端同步功能。"))
                .font(NativeTheme.font(13)).accessibilityIdentifier("membership.sync.features")
        } header: {
            Text(L("同步功能"))
        } footer: {
            Text(L("所有方案均不提供官方云存储或官方云同步；存储与流量费用由用户承担。"))
                .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
                .accessibilityIdentifier("membership.no-official-cloud")
        }
    }
}
