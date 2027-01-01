using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Libzora;

public partial class AccountCenterView
{
    private void InitializePasswordVisibility()
    {
        WirePasswordVisibility(PasswordBox, PasswordVisibilityButton);
        WirePasswordVisibility(ConfirmPasswordBox, ConfirmPasswordVisibilityButton);
    }

    private static void WirePasswordVisibility(TextBox box, ToggleButton toggle)
    {
        // Password TextBox folds its selection on focus loss. Capture positions
        // before pointer/Tab navigation, without duplicating the password text.
        box.AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key == Key.Tab) RememberPasswordSelection(box, toggle);
        }, RoutingStrategies.Tunnel);
        toggle.AddHandler(PointerPressedEvent, (_, _) => RememberPasswordSelection(box, toggle), RoutingStrategies.Tunnel);
        box.GotFocus += (_, _) =>
        {
            if (box.IsFocused) toggle.Tag = null;
        };
        // TextBox normally re-masks on focus exit. An explicit show/hide
        // toggle owns that choice until the user hides it or the form clears.
        box.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.RevealPasswordProperty && box.RevealPassword != (toggle.IsChecked == true))
                box.RevealPassword = toggle.IsChecked == true;
        };
        toggle.IsCheckedChanged += (_, _) =>
        {
            var selection = toggle.Tag as PasswordSelection
                ?? new PasswordSelection(box.CaretIndex, box.SelectionStart, box.SelectionEnd);
            box.RevealPassword = toggle.IsChecked == true;
            box.CaretIndex = selection.Caret;
            box.SelectionStart = selection.Start;
            box.SelectionEnd = selection.End;
        };
    }

    private static void RememberPasswordSelection(TextBox box, ToggleButton toggle) =>
        toggle.Tag = new PasswordSelection(box.CaretIndex, box.SelectionStart, box.SelectionEnd);

    private void ResetPasswordVisibility()
    {
        PasswordVisibilityButton.IsChecked = false;
        ConfirmPasswordVisibilityButton.IsChecked = false;
        PasswordVisibilityButton.Tag = null;
        ConfirmPasswordVisibilityButton.Tag = null;
    }

    private sealed record PasswordSelection(int Caret, int Start, int End);
}
