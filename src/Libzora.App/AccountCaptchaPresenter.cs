using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Libzora.Core;

namespace Libzora;

/// <summary>Account-only, ephemeral WebView overlay. Never reuses the reader or its navigation allowlist.</summary>
public static class AccountCaptchaPresenter
{
    public static async Task<string?> ShowAsync(Control owner, Uri page, CancellationToken token)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => ShowAsync(owner, page, token));
        if (page.Scheme != "https" || !page.AbsolutePath.TrimEnd('/').EndsWith("/account-challenge", StringComparison.Ordinal)
            || page.UserInfo.Length != 0 || page.Fragment.Length != 0) throw new InvalidOperationException(UiText.Get("账号服务返回了无效的响应。"));
        var layer = OverlayLayer.GetOverlayLayer(owner)
            ?? throw new InvalidOperationException(UiText.Get("账号服务暂时不可用，请检查地址或稍后重试。"));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(300));
        var view = new NativeWebView();
        view.EnvironmentRequested += (_, e) =>
        {
            e.EnableDevTools = false;
            if (e is AppleWKWebViewEnvironmentRequestedEventArgs apple) apple.NonPersistentDataStore = true;
            if (e is WindowsWebView2EnvironmentRequestedEventArgs windows) windows.IsInPrivateModeEnabled = true;
        };
        var loaded = false;
        var failed = false;
        view.NavigationStarted += (_, e) =>
        {
            if (e.Request is null || e.Request.AbsoluteUri == "about:blank") return;
            // This event represents top-level navigation; the Cloudflare widget runs in its frame.
            if (e.Request.AbsoluteUri != page.AbsoluteUri) { e.Cancel = true; return; }
            loaded = false; failed = false;
        };
        view.NavigationCompleted += (_, e) =>
        {
            if (e.Request is { } request && request.AbsoluteUri != page.AbsoluteUri) return;
            loaded = e.IsSuccess; failed = !e.IsSuccess;
        };
        view.NewWindowRequested += (_, e) => e.Handled = true;
        var cancel = new Button { Content = UiText.Get("取消"), HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetName(cancel, UiText.Get("取消"));
        cancel.Click += (_, _) => lifetime.Cancel();
        var panel = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(16) };
        panel.Children.Add(view); Grid.SetRow(cancel, 1); panel.Children.Add(cancel);
        var dark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        var border = new Border { Child = panel, Width = 384, Height = 240, MaxWidth = Math.Max(1, layer.Bounds.Width - 24),
            Background = dark ? Brushes.Black : Brushes.White, BorderBrush = dark ? Brushes.Gray : Brushes.LightGray,
            BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var overlay = new Grid { Background = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)) };
        void Resize(Size size)
        {
            overlay.Width = size.Width; overlay.Height = size.Height;
            border.MaxWidth = Math.Max(1, size.Width - 24);
        }
        void LayerResized(object? sender, SizeChangedEventArgs e) => Resize(e.NewSize);
        Resize(layer.Bounds.Size);
        layer.SizeChanged += LayerResized;
        overlay.Children.Add(border);
        void OwnerDetached(object? sender, VisualTreeAttachmentEventArgs e) => lifetime.Cancel();
        void OverlayKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
        {
            if (e.Key == Avalonia.Input.Key.Escape) { e.Handled = true; lifetime.Cancel(); }
        }
        owner.DetachedFromVisualTree += OwnerDetached;
        overlay.KeyDown += OverlayKeyDown;
        layer.Children.Add(overlay);
        cancel.Focus();
        try
        {
            view.Navigate(page);
            while (!lifetime.IsCancellationRequested)
            {
                await Task.Delay(300, lifetime.Token);
                if (failed) throw new InvalidOperationException(UiText.Get("人机验证页面无法打开，请稍后再试。"));
                if (!loaded) continue;
                var value = await view.InvokeScript("window.libzoraCaptchaToken || ''").WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
                if (value?.StartsWith('"') == true) { using var json = JsonDocument.Parse(value); value = json.RootElement.GetString(); }
                if (value is { Length: > 0 and <= 2048 }) return value;
            }
            return null;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is not OutOfMemoryException)
        { throw new InvalidOperationException(UiText.Get("人机验证页面无法打开，请稍后再试。")); }
        finally
        {
            try { view.Stop(); } catch { }
            owner.DetachedFromVisualTree -= OwnerDetached;
            layer.SizeChanged -= LayerResized;
            overlay.KeyDown -= OverlayKeyDown;
            layer.Children.Remove(overlay);
        }
    }
}

/// <summary>Displays server Retry-After on either existing mail button without changing its normal binding.</summary>
internal sealed class AccountMailCooldown
{
    private readonly Dictionary<Button, DateTimeOffset> _ends = new();
    private DispatcherTimer? _timer;
    internal void Track(Button button, int? seconds)
    {
        if (seconds is not { } retry) return;
        var until = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(retry, 1, 86400));
        if (!_ends.TryGetValue(button, out var previous) || until > previous) _ends[button] = until;
        _timer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh());
        _timer.Start();
        Refresh();
    }
    private void Refresh()
    {
        foreach (var (button, until) in _ends.ToArray())
        {
            var seconds = (int)Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds);
            if (seconds <= 0) { Restore(button); _ends.Remove(button); continue; }
            button.SetCurrentValue(ContentControl.ContentProperty, UiText.Get("{0} 秒后可重新发送", seconds));
            button.IsEnabled = false;
        }
        if (_ends.Count == 0) _timer?.Stop();
    }
    internal bool IsCoolingDown(Button button) =>
        _ends.TryGetValue(button, out var until) && until > DateTimeOffset.UtcNow;

    private static void Restore(Button button)
    {
        var label = button.Tag as string ?? (button.Name == "ForgotPasswordButton" ? "忘记密码？" : "发送验证码");
        button.SetCurrentValue(ContentControl.ContentProperty, UiText.Localize(label));
        button.IsEnabled = true;
    }
    internal void Clear()
    {
        _timer?.Stop();
        foreach (var button in _ends.Keys) Restore(button);
        _ends.Clear();
    }
}
