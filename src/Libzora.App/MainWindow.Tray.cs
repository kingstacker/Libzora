using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Libzora.Core;

namespace Libzora;

public partial class MainWindow
{
    // Tray presence: the app is single-instance, so the tray icon doubles as
    // the recovery surface when the window is minimized into it.
    private TrayIcon? _trayIcon;
    private ISystemTrayTheme? _systemTrayTheme;
    private readonly Dictionary<bool, WindowIcon> _windowsTrayIcons = [];
    private NativeMenuItem? _trayOpenItem;
    private NativeMenuItem? _trayQuitItem;

    private void InitializeTrayIcon(Func<ISystemTrayTheme?>? createSystemTrayTheme = null)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                _systemTrayTheme = createSystemTrayTheme?.Invoke();
            // macOS menu bar icons are template images: only the alpha channel
            // is used and the system tints them for light/dark menu bars. The
            // full app icon is an opaque square, which would render as a solid
            // block, so the menu bar uses a transparent glyph instead.
            var icon = OperatingSystem.IsMacOS()
                ? CreateMacTrayIcon()
                : OperatingSystem.IsWindows()
                    ? CreateWindowsTrayIcon()
                    : new WindowIcon(AssetLoader.Open(new Uri("avares://Libzora.App/Assets/Icons/libzora.png")));

            var openItem = new NativeMenuItem(T("打开 Libzora"));
            openItem.Click += (_, _) => RestoreFromTray();
            var quitItem = new NativeMenuItem(T("退出"));
            quitItem.Click += (_, _) => RequestApplicationQuit();

            var menu = new NativeMenu();
            menu.Items.Add(openItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(quitItem);

            _trayIcon = new TrayIcon
            {
                Icon = icon,
                ToolTipText = T("Libzora"),
                Menu = menu,
                IsVisible = true
            };
            if (OperatingSystem.IsMacOS())
                MacOSProperties.SetIsTemplateIcon(_trayIcon, true);
            // A left click also brings the window back, matching common
            // Windows tray behaviour.
            _trayIcon.Clicked += (_, _) => RestoreFromTray();
            _trayOpenItem = openItem;
            _trayQuitItem = quitItem;
            UiText.LanguageChanged += TrayLanguageChanged;
            if (Application.Current is { } app)
            {
                TrayIcon.SetIcons(app, [_trayIcon]);
                if (_systemTrayTheme is not null)
                {
                    _systemTrayTheme.Changed += SystemTrayThemeChanged;
                    // Re-read after subscribing to cover a startup theme change.
                    _trayIcon.Icon = CreateWindowsTrayIcon();
                }
            }
            else
            {
                _trayIcon = null;
                DisposeSystemTrayTheme();
            }
        }
        catch
        {
            // A missing tray icon must not prevent startup either.
            _trayIcon = null;
            DisposeSystemTrayTheme();
        }
    }

    private WindowIcon CreateWindowsTrayIcon()
    {
        // Shell and app themes can differ: only the shell selects the glyph.
        var dark = _systemTrayTheme?.IsDarkBackground ?? IsSystemDarkAppearance();
        if (_windowsTrayIcons.TryGetValue(dark, out var cached)) return cached;
        var asset = dark ? "tray-windows-white.ico" : "tray-windows.ico";
        using var stream = AssetLoader.Open(
            new Uri($"avares://Libzora.App/Assets/Icons/{asset}"));
        return _windowsTrayIcons[dark] = new WindowIcon(stream);
    }

    private void SystemTrayThemeChanged(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_systemTrayTheme is null || _trayIcon is null) return;
            try { _trayIcon.Icon = CreateWindowsTrayIcon(); }
            catch { /* A shell theme change must not interrupt the app. */ }
        });

    private void DisposeSystemTrayTheme()
    {
        if (_systemTrayTheme is null) return;
        _systemTrayTheme.Changed -= SystemTrayThemeChanged;
        _systemTrayTheme.Dispose();
        _systemTrayTheme = null;
    }

    private static WindowIcon CreateMacTrayIcon()
    {
        var uri = new Uri("avares://Libzora.App/Assets/Icons/tray.png");
        try
        {
            using var source = new Bitmap(AssetLoader.Open(uri));
            using var enlarged = new RenderTargetBitmap(new PixelSize(128, 128));
            using (var drawing = enlarged.CreateDrawingContext())
            {
                // The source has generous transparent padding. Keep a small
                // margin while using more of the menu bar's available height.
                var sourceSize = source.Size;
                drawing.DrawImage(source,
                    new Rect(sourceSize.Width * 14 / 128, sourceSize.Height * 14 / 128,
                        sourceSize.Width * 100 / 128, sourceSize.Height * 100 / 128),
                    new Rect(0, 0, 128, 128));
            }
            using var stream = new MemoryStream();
            enlarged.Save(stream, PngBitmapEncoderOptions.Default);
            stream.Position = 0;
            return new WindowIcon(stream);
        }
        catch
        {
            // Retain a usable tray icon if the platform cannot render a bitmap.
            return new WindowIcon(AssetLoader.Open(uri));
        }
    }

    private void TrayLanguageChanged(object? sender, EventArgs e)
    {
        if (_trayOpenItem is not null) _trayOpenItem.Header = T("打开 Libzora");
        if (_trayQuitItem is not null) _trayQuitItem.Header = T("退出");
        if (_trayIcon is not null) _trayIcon.ToolTipText = T("Libzora");
    }

    private void RestoreFromTray()
    {
        var wasHidden = !IsVisible;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        else if (wasHidden)
            BeginWindowRestoreAnimation();
        Activate();
    }
}
