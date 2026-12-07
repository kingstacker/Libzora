using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Libzora.Core;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

[assembly: InternalsVisibleTo("Libzora.Tests.Windows")]

namespace Libzora.Platform.Windows;

/// <summary>Watches the Windows shell theme, not AppsUseLightTheme.</summary>
public sealed class WindowsSystemTrayTheme : ISystemTrayTheme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private readonly object _gate = new();
    private RegistryKey? _key;
    private AutoResetEvent? _notification;
    private RegisteredWaitHandle? _wait;
    private bool _disposed;
    private bool _isDark = true; // Windows defaults to a dark taskbar.

    public WindowsSystemTrayTheme() : this(PersonalizeKey) { }

    internal WindowsSystemTrayTheme(string personalizeKey)
    {
        try
        {
            _key = Registry.CurrentUser.OpenSubKey(personalizeKey);
            if (_key is null) return;
            _notification = new AutoResetEvent(false);
            // THREAD_AGNOSTIC permits rearming from different thread-pool threads.
            var watching = RegisterNotification();
            _isDark = ReadIsDark();
            if (!watching) return;
            _wait = ThreadPool.RegisterWaitForSingleObject(
                _notification, OnRegistryChanged, null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch
        {
            // Theme detection is optional and must never prevent startup.
            _key?.Dispose();
            _key = null;
            _notification?.Dispose();
            _notification = null;
        }
    }

    public bool IsDarkBackground { get { lock (_gate) return _isDark; } }
    public event EventHandler? Changed;

    private bool ReadIsDark() => _key?.GetValue("SystemUsesLightTheme") is not int value || value == 0;

    private bool RegisterNotification() => _key is not null && _notification is not null
        && RegNotifyChangeKeyValue(_key.Handle, false, 0x10000004,
            _notification.SafeWaitHandle, true) == 0;

    private void OnRegistryChanged(object? state, bool timedOut)
    {
        bool changed;
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                // Arm before reading so a second change cannot be lost.
                RegisterNotification();
                var dark = ReadIsDark();
                changed = dark != _isDark;
                _isDark = dark;
            }
            catch { return; }
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _wait?.Unregister(null);
            _key?.Dispose();
            _notification?.Dispose();
        }
    }

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key,
        [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint filter,
        SafeWaitHandle notification, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
}
