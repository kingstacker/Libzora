import SwiftUI

/// AI and speech consent are granted only through their own first-use disclosures.
struct NativePrivacySettings: View {
    @ObservedObject var store: NativeStore
    @AppStorage("libzora.privacy.assistant.v2") private var assistantConsent = false
    @AppStorage("libzora.privacy.speech.v2") private var speechConsent = false
    @State private var busy = false

    private struct CloudPermission: Decodable {
        let available: Bool
        let enabled: Bool
    }
    @State private var cloudPermission: CloudPermission?
    @State private var displayedScope: NativeAccountScope?
    private var cloudScope: NativeAccountScope? {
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
            if let scope = cloudScope, scope == displayedScope,
               let permission = cloudPermission, permission.available {
                Section {
                    Toggle(L("分享官方云性能数据"), isOn: Binding(get: { permission.enabled }, set: { value in
                        busy = true
                        store.perform {
                            defer { busy = false }
                            try await updateCloud(scope, enabled: value)
                        }
                    })).accessibilityIdentifier("privacy.officialCloudMetrics")
                } footer: {
                    Text(L("仅限本次使用。为改善服务，向 Libzora 随已登录请求发送操作类型、响应耗时区间和结果类别，不含书籍内容。关闭即清空待发数据。"))
                }
            }
        }
        .task(id: cloudScope) {
            cloudPermission = nil
            displayedScope = nil
            guard let scope = cloudScope else { return }
            try? await updateCloud(scope, enabled: nil)
        }
        .disabled(busy)
        .navigationTitle(L("隐私授权"))
        .navigationBarTitleDisplayMode(.inline).navigationBarHidden(false)
        .nativeBackButton()
    }

    @MainActor private func updateCloud(_ scope: NativeAccountScope, enabled: Bool?) async throws {
        var args = scope.bridgeArguments
        if let enabled { args["enabled"] = enabled }
        let result: CloudPermission = try await store.request("settings.privacy.cloudMetrics", args)
        guard scope == cloudScope, !Task.isCancelled else { return }
        displayedScope = scope
        cloudPermission = result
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
