import SwiftUI
import UIKit

/// A single focus owner for the signed-out form. A revealed password has a
/// different native editor; transfer focus only if its old editor was active.
enum NativeAccountInput: Hashable {
    case identifier, username, email, registrationCode, resetCode
    case password(shown: Bool), confirmation(shown: Bool)
}

/// Only the gaps behind the field are tappable. Keep native caret gestures
/// and the trailing eye / send-code buttons out of the background gesture.
struct NativeAccountFieldRow<Content: View>: View {
    let icon: String
    let focus: () -> Void
    @ViewBuilder var content: () -> Content

    var body: some View {
        HStack(spacing: 12) {
            Image(systemName: icon)
                .font(.system(size: 17, weight: .regular))
                .foregroundStyle(NativeTheme.muted)
                .frame(width: 22)
                .accessibilityHidden(true)
                .allowsHitTesting(false)
            content()
        }
        .padding(.leading, 18)
        .padding(.trailing, 14)
        .frame(minHeight: 54)
        .background {
            Color.clear.contentShape(Rectangle()).onTapGesture(perform: focus)
        }
    }
}

extension View {
    /// Let the system show the selected keyboard for ordinary account fields.
    /// A semantic AutoFill hint can still influence iOS input selection, even
    /// when the keyboard type is default. Never apply this to a password field.
    func nativeAccountPlainInput() -> some View {
        self.textContentType(nil).keyboardType(.default)
    }
}

struct NativeAccountTextField: View {
    let icon: String
    let title: String
    @Binding var text: String
    let identifier: String
    let focus: FocusState<NativeAccountInput?>.Binding
    let input: NativeAccountInput
    let next: NativeAccountInput?

    var body: some View {
        NativeAccountFieldRow(icon: icon, focus: { focus.wrappedValue = input }) {
            TextField("", text: $text, prompt: Text(title).foregroundColor(NativeTheme.secondary))
                .font(NativeTheme.font(15))
                .foregroundStyle(NativeTheme.ink)
                .nativeAccountPlainInput()
                .focused(focus, equals: input)
                .submitLabel(next == nil ? .done : .next)
                .onSubmit { focus.wrappedValue = next }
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
    let focus: FocusState<NativeAccountInput?>.Binding
    let confirmation: Bool
    let next: NativeAccountInput?
    let contentType: UITextContentType

    private var input: NativeAccountInput {
        confirmation ? .confirmation(shown: shown) : .password(shown: shown)
    }

    var body: some View {
        NativeAccountFieldRow(icon: icon, focus: { focus.wrappedValue = input }) {
            Group {
                if shown {
                    TextField("", text: $text, prompt: Text(title).foregroundColor(NativeTheme.secondary))
                } else {
                    SecureField("", text: $text, prompt: Text(title).foregroundColor(NativeTheme.secondary))
                }
            }
            .font(NativeTheme.font(15))
            .foregroundStyle(NativeTheme.ink)
            // Only the first field creates a password. Asking iOS to generate a
            // second one can expose typed confirmation text on refocus.
            .textContentType(confirmation ? nil : contentType)
            .focused(focus, equals: input)
            .submitLabel(next == nil ? .done : .next)
            .onSubmit { focus.wrappedValue = next }
            .accessibilityLabel(title)
            .accessibilityIdentifier(identifier)
            Button {
                let editing = focus.wrappedValue == input
                shown.toggle()
                if editing { focus.wrappedValue = input }
            } label: {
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
