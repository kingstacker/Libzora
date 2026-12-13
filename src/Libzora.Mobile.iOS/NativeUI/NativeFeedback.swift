import SwiftUI

/// Displays support contact information. Opening this page never
/// requests account data, captures logs, reads photos or submits anything to
/// the account server.
struct NativeFeedbackPage: View {
    @ObservedObject var store: NativeStore
    private let supportEmail = "support@libzora.org"

    var body: some View {
        NativeForm {
            Section {
                Button {
                    UIPasteboard.general.string = supportEmail
                    store.showToast(L("已复制"), success: true)
                } label: {
                    HStack(spacing: 10) {
                        VStack(alignment: .leading, spacing: 4) {
                            Text(L("邮箱")).font(NativeTheme.font(15))
                                .foregroundStyle(NativeTheme.strong)
                            Text(verbatim: supportEmail)
                                .font(NativeTheme.font(14))
                                .foregroundStyle(NativeTheme.muted)
                        }
                        Spacer(minLength: 8)
                        Image(systemName: "doc.on.doc")
                            .font(.system(size: 15, weight: .medium))
                            .foregroundStyle(NativeTheme.muted)
                            .accessibilityHidden(true)
                    }
                    .frame(minHeight: 44)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel(Text(verbatim: supportEmail))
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
        }
        .navigationTitle(L("问题反馈"))
        .navigationBarTitleDisplayMode(.inline)
        .navigationBarHidden(false)
        .nativeBackButton()
    }
}
