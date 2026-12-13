import SwiftUI

/// Diagnostics stay local until the user shares the exact preview via iOS.
struct NativeFeedbackPage: View {
    @ObservedObject var store: NativeStore
    @State private var confirmClear = false
    @State private var clearing = false
    private let supportEmail = "support@libzora.org"

    var body: some View {
        NativeForm {
            Section {
                Button {
                    UIPasteboard.general.string = supportEmail
                    store.showToast(L("已复制"), success: true)
                } label: {
                    NativeSettingsRow(
                        title: L("问题反馈邮箱"), value: supportEmail, chevron: false,
                        verticalPadding: 2, preservesFullValue: true
                    )
                }
                .buttonStyle(.plain)
                .accessibilityLabel(L("问题反馈邮箱"))
                .accessibilityValue(Text(verbatim: supportEmail))
                .accessibilityHint(L("复制"))
                .accessibilityIdentifier("feedback.supportEmail")

                Link(destination: URL(string: "https://github.com/kingstacker/Libzora/issues")!) {
                    NativeSettingsRow(title: L("GitHub Issues"), chevron: true, verticalPadding: 2)
                }
                .accessibilityIdentifier("feedback.issues")
                Button {
                    UIPasteboard.general.string = "1109898894"
                    store.showToast(L("群号已复制到剪贴板"), success: true)
                } label: {
                    NativeSettingsRow(title: L("QQ 交流群"), value: "1109898894", chevron: false, verticalPadding: 2)
                }
                .buttonStyle(.plain)
                .accessibilityIdentifier("feedback.qqGroup")
            }
            Section {
                NavigationLink { NativeDiagnosticPreview(store: store) } label: {
                    NativeSettingsRow(title: L("查看并导出日志"), chevron: false, verticalPadding: 2)
                }
                .accessibilityIdentifier("feedback.diagnostics")
                Button(role: .destructive) { confirmClear = true } label: {
                    Text(L("清空日志")).padding(.vertical, 2)
                }
                .accessibilityIdentifier("feedback.clearDiagnostics")
            } header: {
                Text(L("诊断日志"))
            } footer: {
                Text(L("本机仅保留近 72 小时内最多 128 条错误记录，包含相对时间、出错环节、错误类别和耗时范围，不含账号、书名或正文。导出时附应用构建号和 iOS 主版本。可先查看再分享，不会自动上传。"))
            }
            .disabled(clearing)
        }
        .alert(L("清空本机诊断日志？"), isPresented: $confirmClear) {
            Button(L("取消"), role: .cancel) {}
            Button(L("清空日志"), role: .destructive) {
                clearing = true
                Task {
                    defer { clearing = false }
                    do { try await store.command("diagnostics.clear", message: L("日志已清空")) }
                    catch { store.showToast(L("操作失败")) }
                }
            }
        }
        .navigationTitle(L("问题反馈"))
        .navigationBarTitleDisplayMode(.inline)
        .navigationBarHidden(false)
        .nativeBackButton()
    }
}

private struct NativeDiagnosticPreview: View {
    @ObservedObject var store: NativeStore
    @State private var report: String?
    @State private var sharing = false
    @State private var failed = false

    var body: some View {
        ScrollView {
            if failed {
                Text(L("日志已过期或无法读取，请返回重试。")).padding()
            } else if let report {
                if report.isEmpty {
                    Text(L("暂无诊断日志")).padding().accessibilityIdentifier("diagnostics.empty")
                } else {
                    Text(verbatim: report)
                        .font(.system(.footnote, design: .monospaced))
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding()
                        .accessibilityIdentifier("diagnostics.preview")
                }
            } else {
                ProgressView().padding()
            }
        }
        .navigationTitle(L("诊断日志"))
        .navigationBarTitleDisplayMode(.inline)
        .nativeBackButton()
        .toolbar {
            ToolbarItem(placement: .navigationBarTrailing) {
                Button {
                    guard let report, !report.isEmpty, !sharing else { return }
                    sharing = true
                    Task {
                        defer { sharing = false }
                        do { let _: Bool = try await store.request("diagnostics.share", ["preview": report]) }
                        catch { failed = true }
                    }
                } label: {
                    Image(systemName: "square.and.arrow.up")
                }
                .accessibilityLabel(L("分享日志"))
                .accessibilityIdentifier("diagnostics.share")
                .disabled(failed || sharing || report?.isEmpty != false)
            }
        }
        .task {
            do { report = try await store.request("diagnostics.preview") }
            catch { if !Task.isCancelled { failed = true } }
        }
    }
}
