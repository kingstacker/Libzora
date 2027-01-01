using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Libzora;

public partial class AccountActionConfirmationWindow : Window
{
    public AccountActionConfirmationWindow() : this("", "") { }

    public AccountActionConfirmationWindow(string title, string message)
    {
        InitializeComponent();
        Title = title;
        ActionTitleText.Text = title;
        ActionMessageText.Text = message;
        ActionConfirmButton.Content = title;
        AutomationProperties.SetName(ActionConfirmButton, title);
        Opened += (_, _) => ActionCancelButton.Focus();
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close(false);
        };
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Close(true);
}
