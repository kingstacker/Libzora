using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Libzora.Core;

namespace Libzora;

public partial class AccountClosureWindow : Window
{
    private bool _accepted;
    private readonly bool _requiresPassword;
    internal string CurrentPassword => ClosurePasswordBox.Text ?? "";

    public AccountClosureWindow() : this(requiresPassword: true) { }

    public AccountClosureWindow(bool requiresPassword)
    {
        _requiresPassword = requiresPassword;
        InitializeComponent();
        if (!requiresPassword)
        {
            ClosurePasswordLabel.IsVisible = false;
            ClosurePasswordBox.IsVisible = false;
            ClosureTypeHintText.Text = UiText.Get("请输入“注销账号”确认文字，提交后将通过 Apple ID 验证身份。");
        }
        Closed += (_, _) => { if (!_accepted) ClearPassword(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(false); } };
    }

    private bool ConfirmationMatches
    {
        get
        {
            var trimmed = (ClosureConfirmationBox.Text ?? "").Trim();
            if (trimmed == "注销账号") return true;
            return UiText.CurrentLanguage != "zh-CN"
                && string.Equals(trimmed, "DELETE", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal void ClearPassword() => ClosurePasswordBox.Text = "";
    private void OnConfirmationChanged(object? sender, TextChangedEventArgs e)
    {
        if (ClosureConfirmButton is not null)
            ClosureConfirmButton.IsEnabled = ConfirmationMatches && (!_requiresPassword || AccountValidation.IsPassword(CurrentPassword));
    }
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        if (!ClosureConfirmButton.IsEnabled || !ConfirmationMatches || (_requiresPassword && !AccountValidation.IsPassword(CurrentPassword))) return;
        _accepted = true;
        Close(true);
    }
}
