import SwiftUI

/// An app preference, not an imitation of a system permission alert.
struct NativeNetworkChoiceView: View {
    @ObservedObject var store: NativeStore

    var body: some View {
        GeometryReader { bounds in
            ScrollView {
                VStack(alignment: .leading, spacing: 22) {
                    Image(systemName: "book")
                        .font(.system(size: 42, weight: .light))
                        .accessibilityHidden(true)
                    Text(L("允许 Libzora 联网吗？"))
                        .font(.title.bold()).accessibilityAddTraits(.isHeader)
                    Text(L("联网后可使用账号、云同步和在线服务。已开启的自动同步会按设置运行。"))
                    Text(L("不联网也能导入和阅读本地书籍。稍后可在“我的”中更改。"))
                        .foregroundStyle(.secondary)
                    VStack(spacing: 14) {
                        Button { store.chooseNetwork(.allowed) } label: {
                            Text(L("允许联网")).frame(maxWidth: .infinity, minHeight: 38)
                        }
                        .buttonStyle(.borderedProminent)
                        .accessibilityIdentifier("network.allow")
                        Button { store.chooseNetwork(.offline) } label: {
                            Text(L("仅离线阅读")).frame(maxWidth: .infinity, minHeight: 38)
                        }
                        .buttonStyle(.bordered)
                        .accessibilityIdentifier("network.offline")
                    }
                    .disabled(store.savingNetworkChoice)
                }
                .frame(maxWidth: 420)
                .padding(28)
                .frame(maxWidth: .infinity, minHeight: bounds.size.height)
            }
        }
        .background(Color(uiColor: .systemBackground).ignoresSafeArea())
        .preferredColorScheme(store.preferences.colorScheme)
    }
}
