import SwiftUI

enum NativeMembershipLoadState: Equatable {
    case idle
    case loading
    case loaded
    case unavailable
    case timedOut
}

/// Account identity and actions. Cloud usage belongs in its own section.
struct NativeAccountHeader: View {
    @Environment(\.locale) private var uiLocale
    @Environment(\.dynamicTypeSize) private var textSize
    @ObservedObject var store: NativeStore
    private var account: AccountStatus? { store.account }
    let busy: Bool
    let signingOut: Bool
    let accountStatus: String
    var membershipBadge: (text: String, accent: Color)? = nil
    var membershipExpiry: String? = nil
    let refresh: () -> Void
    let signOut: (() -> Void)?
    var body: some View {
        let _ = uiLocale

        VStack(alignment: .leading, spacing: 12) {
            identityRow.frame(maxWidth: .infinity, alignment: .leading)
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

    private var identityRow: some View {
        HStack(alignment: .center, spacing: 14) {
            NativeAccountAvatarButton(store: store)
                .disabled(signingOut)
            VStack(alignment: .leading, spacing: 5) {
                if textSize.isAccessibilitySize {
                    VStack(alignment: .leading, spacing: 4) {
                        username
                        if let badge = membershipBadge {
                            NativePlanBadge(text: badge.text, accent: badge.accent)
                                .fixedSize(horizontal: false, vertical: true)
                                .accessibilityIdentifier("account.membership.badge")
                        }
                    }
                } else {
                    HStack(alignment: .center, spacing: 8) {
                        username
                        if let badge = membershipBadge {
                            NativePlanBadge(text: badge.text, accent: badge.accent)
                                .fixedSize()
                                .accessibilityIdentifier("account.membership.badge")
                        }
                    }
                }
                HStack(spacing: 6) {
                    Circle().fill(NativeTheme.success).frame(width: 6, height: 6)
                    Text(L("已登录")).font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.success)
                    if let region = account?.regionName, !region.isEmpty {
                        Text("·").foregroundStyle(NativeTheme.muted).accessibilityHidden(true)
                        Text(region).foregroundStyle(NativeTheme.muted)
                            .accessibilityIdentifier("account.region.label")
                    }
                    if account?.user?.emailVerified == true {
                        Text("·").foregroundStyle(NativeTheme.muted).accessibilityHidden(true)
                        Text(L("邮箱已验证")).foregroundStyle(NativeTheme.muted)
                            .accessibilityIdentifier("account.email.verified")
                    }
                }
                .font(NativeTheme.font(12, relativeTo: .caption))
                .lineLimit(textSize.isAccessibilitySize ? nil : 1)
                .minimumScaleFactor(0.85)
                if let expiry = membershipExpiry, !expiry.isEmpty {
                    Text(expiry)
                        .font(NativeTheme.font(11.5, relativeTo: .caption2))
                        .foregroundStyle(NativeTheme.secondary)
                        .lineLimit(textSize.isAccessibilitySize ? nil : 1)
                        .minimumScaleFactor(0.85)
                        .accessibilityIdentifier("account.membership.expiry")
                }
            }
        }
    }

    private var username: some View {
        Text(account?.user?.username ?? "")
            .font(NativeTheme.font(20, relativeTo: .title3).weight(.semibold))
            .lineLimit(textSize.isAccessibilitySize ? nil : 1)
            .minimumScaleFactor(textSize.isAccessibilitySize ? 1 : 0.75)
            .truncationMode(.tail)
            .accessibilityIdentifier("account.username")
    }
}

/// One device row: platform avatar, name, current-device badge and sign-out action.
struct NativeDeviceRow: View {
    @Environment(\.locale) private var uiLocale
    @Environment(\.dynamicTypeSize) private var textSize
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

        Group {
            if textSize.isAccessibilitySize {
                VStack(alignment: .leading, spacing: 8) {
                    deviceIdentity
                    kickButton
                }
            } else {
                HStack(alignment: .center, spacing: 12) {
                    deviceIdentity.layoutPriority(1)
                    Spacer(minLength: 8)
                    kickButton.fixedSize()
                }
            }
        }
        .padding(.vertical, 4)
    }

    private var deviceIdentity: some View {
        HStack(alignment: .center, spacing: 12) {
            Image(systemName: symbol).font(.system(size: 16, weight: .medium))
                .foregroundStyle(current ? NativeTheme.success : NativeTheme.secondary)
                .frame(width: 36, height: 36)
                .background(current ? NativeTheme.success.opacity(0.12) : NativeTheme.strong,
                            in: RoundedRectangle(cornerRadius: 10))
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text(device.name).font(NativeTheme.font(13, relativeTo: .subheadline))
                    .lineLimit(textSize.isAccessibilitySize ? 2 : 1)
                    .truncationMode(.tail)
                    .accessibilityIdentifier("membership.device.\(device.deviceId)")
                    .accessibilityLabel(device.name + (current ? L("（当前设备）") : ""))
                HStack(spacing: 6) {
                    if current {
                        Text(L("当前设备")).font(NativeTheme.font(10, relativeTo: .caption2)).foregroundStyle(NativeTheme.success)
                            .padding(.horizontal, 6).padding(.vertical, 1.5)
                            .background(NativeTheme.success.opacity(0.12), in: RoundedRectangle(cornerRadius: 4))
                    }
                    Text(L("{0} · 最近活跃 {1}", device.platform, activity))
                        .font(NativeTheme.font(11, relativeTo: .caption2)).foregroundStyle(NativeTheme.secondary)
                        .lineLimit(textSize.isAccessibilitySize ? 2 : 1)
                }
            }
        }
    }

    private var kickButton: some View {
        Button(current ? L("退出此设备") : L("退出设备")) { onKick() }.buttonStyle(.plain)
            .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
            .accessibilityIdentifier("membership.kick.\(device.deviceId)")
    }
}
