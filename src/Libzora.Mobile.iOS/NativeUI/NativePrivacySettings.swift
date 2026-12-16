import SwiftUI

/// AI and speech consent are granted only through their own first-use disclosures.
struct NativePrivacySettings: View {
    @ObservedObject var store: NativeStore
    @AppStorage("libzora.privacy.assistant.v2") private var assistantConsent = false
    @AppStorage("libzora.privacy.speech.v2") private var speechConsent = false
    @State private var busy = false
    @StateObject private var appleRefund = NativeAppleRefundPrivacyState()

    private var refundScope: NativeAccountScope? {
        guard let account = store.account, !account.requiresDataRestart,
              account.region == NativeOfficialCloudStorage.internationalRegion,
              store.isAccountAvailable(for: account.region) else { return nil }
        return account.scope
    }

    var body: some View {
        NativeForm {
            Section {
                permission(L("AI 助手"), granted: assistantConsent)
                if assistantConsent {
                    Button(L("撤销 AI 授权"), role: .destructive) {
                        revoke("settings.ai.revoke", message: L("已撤销 AI 授权，下次使用 AI 功能时会重新确认。"))
                    }.accessibilityIdentifier("ai.revokeConsent")
                }
            }
            Section {
                permission(L("听书和试听"), granted: speechConsent)
                if speechConsent {
                    Button(L("撤销听书和试听授权"), role: .destructive) {
                        revoke("settings.speech.revoke", message: L("下次听书或试听时会重新确认。"))
                    }.accessibilityIdentifier("speech.revokeConsent")
                }
            } footer: {
                Text(L("本机会记住你的授权。撤销后，下次使用对应功能时会再次询问。"))
                    .font(NativeTheme.font(12, relativeTo: .caption))
                    .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
            }
            if let scope = refundScope {
                NativeAppleRefundPrivacy(store: store, model: appleRefund, scope: scope)
                    .id(AppleRefundPrivacyScopeIdentity(scope))
            }
        }
        .task(id: refundScope) {
            await appleRefund.refresh(refundScope, in: store)
        }
        .disabled(busy)
        .navigationTitle(L("隐私授权"))
        .navigationBarTitleDisplayMode(.inline).navigationBarHidden(false)
        .nativeBackButton()
    }

    private func permission(_ title: String, granted: Bool) -> some View {
        NativeSettingsRow(title: title, value: granted ? L("已授权") : L("未授权"),
                          chevron: false, verticalPadding: 2)
            .accessibilityElement(children: .combine)
    }

    private func revoke(_ command: String, message: String) {
        busy = true
        store.perform {
            defer { busy = false }
            try await store.command(command)
            store.showToast(message)
        }
    }
}
