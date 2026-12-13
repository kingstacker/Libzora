import SwiftUI

/// Displays support contact information. Opening this page never
/// requests account data, captures logs, reads photos or submits anything to
/// the account server.
struct NativeFeedbackPage: View {
    @ObservedObject var store: NativeStore

    var body: some View {
        NativeForm {
            Section {
                VStack(alignment: .leading, spacing: 4) {
                    Text(L("邮箱")).font(NativeTheme.font(15))
                    Text(verbatim: "support@libzora.org")
                        .font(NativeTheme.font(14))
                        .foregroundStyle(NativeTheme.muted)
                        .textSelection(.enabled)
                        .accessibilityIdentifier("feedback.supportEmail")
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.vertical, 2)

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
