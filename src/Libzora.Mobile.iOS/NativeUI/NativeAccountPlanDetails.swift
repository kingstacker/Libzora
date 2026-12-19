import SwiftUI

/// Catalog entries describe the plan; they never grant or infer account entitlements.
enum NativeMembershipPlan: String, CaseIterable, Identifiable {
    case free, trial, lifetime, cloud
    case cloudPlus = "cloud_plus"

    static let basePlans: [Self] = [.lifetime, .free, .trial]

    // These are public product descriptions. The server response, never this
    // catalog, determines the actual quota and what can be purchased.
    var catalogCloudBytes: Int64? {
        switch self {
        case .cloud: return 5_000_000_000
        case .cloudPlus: return 20_000_000_000
        default: return nil
        }
    }

    var cloudProduct: NativeCloudStoreKitProduct? { .forPlan(rawValue) }

    func title(locale: Locale) -> String {
        switch self {
        case .free: return L("免费版")
        case .trial: return L("免费试用")
        case .lifetime: return L("永久会员")
        case .cloud, .cloudPlus:
            guard let cloudProduct, let bytes = catalogCloudBytes else { return "" }
            return "\(cloudProduct.name) \(NativeOfficialCloudStorage.formatBytes(bytes, locale: locale))"
        }
    }

    var id: String { rawValue }

    enum Presentation {
        case readingPass, compact
    }

    var presentation: Presentation {
        switch self {
        case .lifetime: return .readingPass
        case .free, .trial, .cloud, .cloudPlus: return .compact
        }
    }

    func cardTitle(locale: Locale) -> String {
        switch self {
        case .free: return L("免费")
        case .trial: return L("{0} 天试用", 7)
        case .lifetime, .cloud, .cloudPlus: return title(locale: locale)
        }
    }

    var cardSubtitle: String {
        switch self {
        case .free: return duration
        case .trial: return L("体验会员权益")
        case .lifetime: return L("一次买断")
        case .cloud: return L("官方云同步 · 含 Pro")
        case .cloudPlus: return L("大容量官方云 · 含 Pro")
        }
    }

    var symbol: String {
        switch self {
        case .free: return "book"
        case .trial: return "clock"
        case .lifetime: return "book.closed"
        case .cloud: return "cloud"
        case .cloudPlus: return "cloud.fill"
        }
    }

    var duration: String {
        switch self {
        case .free: return L("永久免费")
        case .trial: return L("领取后开始计时，每账号一次")
        case .lifetime: return L("永久有效 · 一次购买，无需续费")
        case .cloud, .cloudPlus: return L("按年订阅")
        }
    }
}

extension NativeCloudStoreKitProduct {
    func displayName(locale: Locale) -> String {
        "\(name) \(NativeOfficialCloudStorage.formatBytes(quotaBytes, locale: locale))"
    }
}

struct NativeMembershipPlanDetail<Actions: View>: View {
    @Environment(\.locale) private var uiLocale
    let plan: NativeMembershipPlan
    let actions: Actions
    let includesCloudTrial: Bool

    init(plan: NativeMembershipPlan, includesCloudTrial: Bool = false, @ViewBuilder actions: () -> Actions) {
        self.plan = plan
        self.includesCloudTrial = plan == .trial && includesCloudTrial
        self.actions = actions()
    }

    var body: some View {
        let _ = uiLocale
        let accent = NativeTheme.planAccent(plan.rawValue)

        NativeForm {
            Section {
                VStack(alignment: .leading, spacing: 8) {
                    Image(systemName: plan.symbol)
                        .font(.system(size: 23, weight: .medium))
                        .foregroundStyle(accent)
                        .accessibilityHidden(true)
                    Text(plan.title(locale: uiLocale))
                        .font(NativeTheme.font(25, relativeTo: .title2).weight(.semibold))
                        .foregroundStyle(NativeTheme.ink)
                        .accessibilityAddTraits(.isHeader)
                        .accessibilityIdentifier("membership.detail.\(plan.rawValue)")
                    Text(plan.duration)
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .foregroundStyle(NativeTheme.secondary)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.vertical, 9)
            }

            if let catalogCloudBytes = plan.catalogCloudBytes {
                Section(L("方案权益")) {
                    benefit(L("{0} 官方云空间", NativeOfficialCloudStorage.formatBytes(catalogCloudBytes, locale: uiLocale)), id: "officialCloudStorage")
                    benefit(L("使用 Libzora 官方云进行多端同步"), id: "officialCloudSync")
                    benefit(L("订阅有效期内包含 Pro 功能"), id: "cloudIncludesPro")
                }
                Section {
                    Text(L("订阅到期后，结束该订阅提供的官方云同步和 Pro 权益。已单独买断的 Pro 不受影响。"))
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .foregroundStyle(NativeTheme.secondary)
                        .accessibilityIdentifier("membership.cloud.proPolicy")
                }
            } else if plan == .free {
                Section(L("方案权益")) {
                    benefit(L("完整本地阅读与书库管理"), id: "localReading")
                    benefit(L("本地备份"), id: "localBackup")
                    benefit(L("自配 AI 接口"), id: "byoAI")
                    benefit(L("系统语音听书"), id: "systemSpeech")
                    benefit(L("阅读伙伴：小树"), id: "freeCompanion")
                }
                // The site is cross-platform. Do not promise USB Kindle or plugin
                // support in the iOS app just because the desktop catalog lists it.
                Section(L("桌面版权益")) {
                    benefit(L("USB Kindle 书籍双向同步"), id: "kindleBooks")
                    benefit(L("USB Kindle 批注双向同步"), id: "kindleNotes")
                    benefit(L("插件扩展"), id: "plugins")
                }
            } else {
                Section {
                    benefit(L("包含全部免费版权益"), id: "free")
                    benefit(L("使用自备存储进行多端同步"), id: "provider")
                    benefit(L("同步跨端书籍与阅读进度"), id: "booksAndProgress")
                    benefit(L("同步跨端书签与批注"), id: "bookmarksAndAnnotations")
                    benefit(L("自定义朗读语音"), id: "customSpeech")
                    benefit(L("更多阅读伙伴：梅、兰、竹、菊、小猫、小狗、小狐狸"), id: "memberCompanions")
                    benefit(L("炫彩模式"), id: "colorful")
                } header: {
                    Text(L("方案权益"))
                } footer: {
                    Text(includesCloudTrial
                         ? L("也可使用自备 iCloud、S3 或 WebDAV 同步；自备存储及第三方语音服务费用不包含在试用中。")
                         : L("同步使用自己的 iCloud、S3 或 WebDAV。会员不包含存储空间或第三方语音服务费用。"))
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.secondary)
                }
                if plan == .lifetime {
                    Section {
                        Text(L("联网验证后，本地会员功能最多可离线使用 30 天。到期联网刷新权益，无需重新购买。本地书库和免费阅读不受影响。"))
                            .font(NativeTheme.font(13, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.secondary)
                            .accessibilityIdentifier("membership.lifetime.offlinePolicy")
                    }
                } else if plan == .trial {
                    Section {
                        Text(L("试用期内享有永久会员功能。到期后恢复免费版，不会自动收费；本地书库、自备存储的数据和设置不受影响。"))
                            .font(NativeTheme.font(13, relativeTo: .subheadline))
                            .foregroundStyle(NativeTheme.secondary)
                    }
                }
            }

            actions
        }
        .navigationTitle(L("会员权益"))
        .navigationBarTitleDisplayMode(.inline)
        .nativeBackButton()
        .modifier(NativeHideTabBar())
    }

    private func benefit(_ title: String, id: String) -> some View {
        Label {
            Text(title)
                .font(NativeTheme.font(15, relativeTo: .body))
                .foregroundStyle(NativeTheme.ink)
        } icon: {
            Image(systemName: "checkmark")
                .foregroundStyle(NativeTheme.planAccent(plan.rawValue))
                .accessibilityHidden(true)
        }
        .accessibilityIdentifier("membership.detail.benefit.\(id)")
    }
}

extension NativeMembershipPlanDetail where Actions == EmptyView {
    init(plan: NativeMembershipPlan) {
        self.init(plan: plan) { EmptyView() }
    }
}


/// Attach only to the full detail screen. Reusing or scrolling a Form row
/// never schedules a separate StoreKit/provider lookup.
struct NativeDetailCatalogEntry<Key: Equatable>: ViewModifier {
    let key: Key?
    let load: (Key) async -> Void

    func body(content: Content) -> some View {
        content.task(id: key) {
            if let key { await load(key) }
        }
    }
}
