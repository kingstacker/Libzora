import SwiftUI

/// Re-create the confirmation dialog on any change of account, region, endpoint or session.
struct AppleRefundPrivacyScopeIdentity: Hashable {
    private let region: Int
    private let server: String
    private let account: String
    private let session: Int64

    init(_ scope: NativeAccountScope) {
        region = scope.region
        server = scope.serverUrl
        account = scope.accountId
        session = scope.sessionGeneration
    }
}

struct NativeAppleRefundPrivacy: View {
    @ObservedObject var store: NativeStore
    @ObservedObject var model: NativeAppleRefundPrivacyState
    let scope: NativeAccountScope
    @State private var grantPrompt = false

    private var disclosure: String {
        L("仅在 Apple 请求审核内购退款时，Libzora 才可能提交交易标识、服务交付情况、购买前有无试用或功能说明，以及退款建议。不发送书籍或阅读内容。")
    }

    private var recommendationDisclosure: String {
        L("启用自动退款建议时，每次符合条件的提交都会附上 Libzora 的不退款建议。是否退款由 Apple 决定。不同意或撤回不影响申请退款；撤回后停止新提交，已发送的信息无法收回。")
    }

    var body: some View {
        if model.displayedScope == scope {
            if let consent = model.consent, consent.available || consent.consented {
                Section {
                    NativeSettingsRow(title: L("Apple 退款消费信息"),
                                      value: consent.consented ? L("已授权") : L("未授权"),
                                      chevron: false, preservesFullValue: true)
                        .accessibilityIdentifier("privacy.appleRefundConsent.status")
                    if consent.consented {
                        Button(L("撤回 Apple 退款消费信息授权"), role: .destructive) {
                            model.change(false, version: consent.policyVersion, scope: scope, in: store)
                        }
                        .accessibilityIdentifier("privacy.appleRefundConsent.withdraw")
                    } else if consent.available {
                        Button(L("允许向 Apple 提交")) { grantPrompt = true }
                            .accessibilityIdentifier("privacy.appleRefundConsent.open")
                    }
                } footer: {
                    VStack(alignment: .leading, spacing: 8) {
                        Text(disclosure)
                        Text(recommendationDisclosure)
                    }
                }
                .disabled(model.busy)
                .confirmationDialog(L("允许向 Apple 提交退款消费信息？"), isPresented: $grantPrompt,
                                    titleVisibility: .visible) {
                    Button(L("允许向 Apple 提交")) {
                        model.change(true, version: consent.policyVersion, scope: scope, in: store)
                    }
                    .accessibilityIdentifier("privacy.appleRefundConsent.confirm")
                    Button(L("取消"), role: .cancel) {}
                } message: {
                    Text(disclosure + "\n\n" + recommendationDisclosure)
                }
            } else if model.cannotConfirm {
                Section {
                    NativeSettingsRow(title: L("Apple 退款消费信息"), chevron: false)
                    Button(L("重试")) { store.perform { await model.refresh(scope, in: store) } }
                        .disabled(model.busy)
                        .accessibilityIdentifier("privacy.appleRefundConsent.retry")
                } footer: {
                    Text(L("未能确认授权状态，请联网重试。"))
                }
            }
        }
    }
}

@MainActor final class NativeAppleRefundPrivacyState: ObservableObject {
    struct Consent: Decodable {
        let available: Bool
        let consented: Bool
        let policyVersion: Int
    }

    @Published private(set) var displayedScope: NativeAccountScope?
    @Published private(set) var consent: Consent?
    @Published private(set) var cannotConfirm = false
    @Published private(set) var busy = false
    private var requestId: UUID?

    private func isCurrent(_ scope: NativeAccountScope, in store: NativeStore) -> Bool {
        guard let account = store.account, !account.requiresDataRestart,
              account.scope == scope, store.isAccountAvailable(for: account.region) else { return false }
        return true
    }

    func refresh(_ scope: NativeAccountScope?, in store: NativeStore) async {
        // Never let a delayed retry bind a new screen to its previous account.
        if let scope, !isCurrent(scope, in: store) { return }
        if displayedScope != scope {
            requestId = nil
            busy = false
            consent = nil
            cannotConfirm = false
            displayedScope = scope
        }
        guard let scope, !busy else { return }
        await update(scope, in: store, choice: nil, version: nil)
    }

    func change(_ decision: Bool, version: Int, scope: NativeAccountScope, in store: NativeStore) {
        guard isCurrent(scope, in: store), displayedScope == scope, !busy,
              let consent, consent.policyVersion == version,
              decision ? consent.available && !consent.consented : consent.consented else { return }
        store.perform { await self.update(scope, in: store, choice: decision, version: version) }
    }

    private func update(_ scope: NativeAccountScope, in store: NativeStore, choice: Bool?, version: Int?) async {
        guard isCurrent(scope, in: store), displayedScope == scope, !busy else { return }
        if let choice {
            guard let consent, consent.policyVersion == version,
                  choice ? consent.available && !consent.consented : consent.consented else { return }
        }
        let id = UUID()
        requestId = id
        busy = true
        defer {
            if requestId == id {
                requestId = nil
                busy = false
            }
        }
        var args = scope.bridgeArguments
        if let choice, let version {
            args["consented"] = choice
            args["policyVersion"] = version
        }
        do {
            let result: Consent = try await store.request("settings.privacy.appleRefundConsumption", args)
            guard requestId == id, isCurrent(scope, in: store), !Task.isCancelled else { return }
            consent = result
            cannotConfirm = false
            if let choice {
                store.showToast(choice ? L("已保存 Apple 退款消费信息授权。")
                                       : L("已撤回 Apple 退款消费信息授权。"), success: true)
            }
        } catch {
            guard requestId == id, isCurrent(scope, in: store), !Task.isCancelled else { return }
            // A lost acknowledgement can mean the request was saved. Only a fresh read
            // may resolve that uncertainty; never show the requested choice as confirmed.
            consent = nil
            cannotConfirm = true
            if choice != nil { store.showToast(L("未能确认授权状态，请联网重试。")) }
        }
    }
}
