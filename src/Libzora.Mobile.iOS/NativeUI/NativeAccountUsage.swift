import SwiftUI

enum NativeMembershipLoadState: Equatable {
    case idle
    case loading
    case loaded
    case unavailable
    case timedOut
}

/// Account identity and actions; plan information belongs to its own card.
struct NativeAccountHeader: View {
    @Environment(\.locale) private var uiLocale
    let account: AccountStatus?
    let busy: Bool
    let signingOut: Bool
    let accountStatus: String
    let refresh: () -> Void
    let signOut: (() -> Void)?
    var body: some View {
        let _ = uiLocale

        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .center, spacing: 14) {
                ZStack {
                    Circle().fill(NativeTheme.planFree.opacity(0.12))
                    Image(systemName: "person.crop.circle").font(.system(size: 21, weight: .medium))
                        .foregroundStyle(NativeTheme.planFree)
                }.frame(width: 44, height: 44).accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 5) {
                    Text(account?.user?.username ?? "").font(NativeTheme.font(20, relativeTo: .title3).weight(.semibold))
                        .lineLimit(1).minimumScaleFactor(0.75).truncationMode(.tail)
                        .accessibilityIdentifier("account.username")
                    HStack(spacing: 6) {
                        Circle().fill(NativeTheme.success).frame(width: 6, height: 6)
                        Text(L("已登录")).font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.success)
                        if account?.user?.emailVerified == true {
                            Text("·").foregroundStyle(NativeTheme.muted).accessibilityHidden(true)
                            Text(L("邮箱已验证")).foregroundStyle(NativeTheme.muted)
                                .accessibilityIdentifier("account.email.verified")
                        }
                    }
                    .font(NativeTheme.font(12, relativeTo: .caption))
                }
                Spacer(minLength: 0)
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
