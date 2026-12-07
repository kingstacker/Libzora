namespace Libzora.Core;

/// <summary>The shell's tray background, independent of the application's theme.</summary>
public interface ISystemTrayTheme : IDisposable
{
    bool IsDarkBackground { get; }
    event EventHandler? Changed;
}
