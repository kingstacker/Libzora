using Libzora.Platform.Windows;
using Microsoft.Win32;

namespace Libzora.Tests.Windows;

public sealed class WindowsSystemTrayThemeTests
{
    [Fact]
    public async Task UsesShellThemeAndNotifiesBothDirectionsWithMixedAppTheme()
    {
        // Never write the user's real theme key: the adapter accepts a private
        // disposable test key through its internal constructor.
        var path = @"Software\LibzoraTests\TrayTheme\" + Guid.NewGuid().ToString("N");
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue("SystemUsesLightTheme", 1, RegistryValueKind.DWord);
            key.SetValue("AppsUseLightTheme", 0, RegistryValueKind.DWord);
            using var theme = new WindowsSystemTrayTheme(path);
            Assert.False(theme.IsDarkBackground);

            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            theme.Changed += (_, _) => changed.TrySetResult();
            key.SetValue("SystemUsesLightTheme", 0, RegistryValueKind.DWord);
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(theme.IsDarkBackground);

            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            key.SetValue("AppsUseLightTheme", 1, RegistryValueKind.DWord);
            // Changing the app theme must not change the dark shell glyph.
            Assert.True(theme.IsDarkBackground);
            key.SetValue("SystemUsesLightTheme", 1, RegistryValueKind.DWord);
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(theme.IsDarkBackground);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void MissingThemeValueDefaultsToDarkAndDisposalIsIdempotent()
    {
        var path = @"Software\LibzoraTests\TrayTheme\" + Guid.NewGuid().ToString("N");
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(path);
            var theme = new WindowsSystemTrayTheme(path);
            Assert.True(theme.IsDarkBackground);
            theme.Dispose();
            theme.Dispose();
            key.SetValue("SystemUsesLightTheme", 1, RegistryValueKind.DWord);
            Assert.True(theme.IsDarkBackground);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }
}
