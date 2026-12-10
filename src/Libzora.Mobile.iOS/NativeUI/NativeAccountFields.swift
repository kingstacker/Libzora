import SwiftUI
import UIKit

/// Shared account-field treatment: readable prompts, quiet leading symbols,
/// and a soft focus fill without changing the native text-input behavior.
struct NativeAccountFieldRow<Content: View>: View {
    let icon: String
    var focused = false
    @ViewBuilder var content: () -> Content

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: icon)
                .font(.system(size: 17, weight: .regular))
                .foregroundStyle(NativeTheme.muted)
                .frame(width: 22)
                .accessibilityHidden(true)
            content()
        }
        .padding(.leading, 18)
        .padding(.trailing, 14)
        .frame(minHeight: 54)
        .background(focused ? NativeTheme.sunk.opacity(0.65) : Color.clear)
    }
}

struct NativeAccountTextField: View {
    let icon: String
    let title: String
    @Binding var text: String
    let identifier: String
    var contentType: UITextContentType?
    var keyboard: UIKeyboardType = .default
    @FocusState private var focused: Bool

    var body: some View {
        NativeAccountFieldRow(icon: icon, focused: focused) {
            TextField("", text: $text, prompt: Text(title).foregroundColor(NativeTheme.secondary))
                .font(NativeTheme.font(15))
                .foregroundStyle(NativeTheme.ink)
                .textContentType(contentType)
                .keyboardType(keyboard)
                .focused($focused)
                .accessibilityLabel(title)
                .accessibilityIdentifier(identifier)
        }
    }
}

struct NativeAccountPasswordField: View {
    let icon: String
    let title: String
    @Binding var text: String
    @Binding var shown: Bool
    let identifier: String
    var contentType: UITextContentType?
    @FocusState private var focused: Bool

    var body: some View {
        NativeAccountFieldRow(icon: icon, focused: focused) {
            Group {
                if shown {
                    TextField("", text: $text, prompt: Text(title).foregroundColor(NativeTheme.secondary))
                } else {
                    SecureField("", text: $text, prompt: Text(title).foregroundColor(NativeTheme.secondary))
                }
            }
            .font(NativeTheme.font(15))
            .foregroundStyle(NativeTheme.ink)
            .textContentType(contentType)
            .focused($focused)
            .accessibilityLabel(title)
            .accessibilityIdentifier(identifier)
            Button { shown.toggle() } label: {
                Image(systemName: shown ? "eye.slash" : "eye")
                    .font(.system(size: 16, weight: .regular))
                    .foregroundStyle(NativeTheme.secondary)
                    .frame(width: 32, height: 44)
                    .contentShape(Rectangle())
            }
            .buttonStyle(NativeAccountPressStyle())
            .accessibilityLabel(shown ? L("隐藏密码") : L("显示密码"))
        }
    }
}

/// One title font for password and Apple account actions.
enum NativeAccountActionTypography {
    static func font(useSystem: Bool = NativeTheme.useSystemFont) -> Font {
        NativeTheme.font(17, useSystem: useSystem).weight(.semibold)
    }
}

struct NativeAccountPressStyle: ButtonStyle {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .opacity(configuration.isPressed ? 0.78 : 1)
            .scaleEffect(configuration.isPressed && !reduceMotion ? 0.985 : 1)
            .animation(reduceMotion ? nil : .easeOut(duration: 0.12), value: configuration.isPressed)
    }
}
