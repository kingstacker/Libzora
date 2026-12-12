using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Libzora.Core;

namespace Libzora;

public partial class AccountClosureWindow : Window
{
    private bool _accepted;
    private readonly bool _requiresPassword;
    private readonly string _phrase;
    internal string CurrentPassword => ClosurePasswordBox.Text ?? "";

    public AccountClosureWindow() : this(requiresPassword: true) { }

    public AccountClosureWindow(bool requiresPassword, int reviewDays = 0, string? target = null, bool appleLinked = false)
    {
        _requiresPassword = requiresPassword;
        var copy = AccountRemovalText.For(reviewDays);
        var deleting = reviewDays > 0;
        _phrase = deleting ? copy.DeleteToken : copy.DisableToken;
        InitializeComponent();
        ClosureTargetText.Text = target;
        ClosureTargetText.IsVisible = !string.IsNullOrEmpty(target);
        Title = deleting ? copy.DeleteTitle : copy.DisableTitle;
        ClosureQuestionText.Text = Title;
        ClosureConfirmButton.Content = Title;
        ClosureSummaryText.IsVisible = !deleting;
        ClosureWarningText.Text = deleting ? copy.DeleteWarning : copy.DisableWarning;
        ClosureTypeHintText.Text = string.Format(copy.ConfirmHint, _phrase)
            + (!requiresPassword || (deleting && appleLinked) ? " " + copy.AppleRequired : "");
        if (!requiresPassword)
        {
            ClosurePasswordLabel.IsVisible = false;
            ClosurePasswordBox.IsVisible = false;
        }
        Closed += (_, _) => { if (!_accepted) ClearPassword(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(false); } };
    }

    private bool ConfirmationMatches
    {
        get
        {
            var trimmed = (ClosureConfirmationBox.Text ?? "").Trim();
            return string.Equals(trimmed, _phrase, StringComparison.OrdinalIgnoreCase);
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
