using System.Runtime.InteropServices;
using Libzora.Core;

namespace Libzora.Platform.MacOS;

public sealed class MacOSTtsMediaControls : ITtsMediaControls
{
    private const string Library = "libLibzoraNowPlaying.dylib";
    private sealed record Publication(long Id, TtsMediaInfo Info, Action<TtsMediaCommand> Dispatch);
    // MPRemoteCommandCenter is process-wide. Keep the unmanaged callback alive
    // even if a command is already in flight when the last reader closes.
    private static readonly CommandHandler Handler = HandleCommand;
    private static volatile Publication? _current;
    private static long _nextId;
    private long _id;
    private bool _unavailable;

    public void Update(TtsMediaInfo info, Action<TtsMediaCommand> dispatch)
    {
        if (_unavailable) return;
        var previous = _current;
        if (previous is null || previous.Id != _id || previous.Info.Generation != info.Generation)
            _id = Interlocked.Increment(ref _nextId);
        else if (previous.Info == info) return;
        _current = new(_id, info, dispatch);
        try
        {
            UpdateNative(_id, Handler, info.Commands, info.Title, info.Author, info.Album,
                info.CoverPath, info.Speed, info.Paused ? 1 : 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // Missing optional native integration must not interrupt local playback.
            _current = null;
            _id = 0;
            _unavailable = true;
            System.Diagnostics.Trace.TraceWarning("Now Playing unavailable: {0}", ex.GetType().Name);
        }
    }

    private static int HandleCommand(long id, TtsMediaCommand command)
    {
        var current = _current;
        if (current is null || current.Id != id || !current.Info.Allows(command)) return 0;
        try { current.Dispatch(command); return 1; }
        catch { return 0; } // Never unwind through a native handler.
    }

    public void Clear()
    {
        if (_id == 0) return;
        if (_current?.Id == _id) _current = null;
        ClearNative(_id);
        _id = 0;
    }

    public void Dispose()
    {
        Clear();
        _unavailable = true;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CommandHandler(long id, TtsMediaCommand command);

    [DllImport(Library, EntryPoint = "lz_media_update", CallingConvention = CallingConvention.Cdecl)]
    private static extern void UpdateNative(long id, CommandHandler callback, TtsMediaCommand commands,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title, [MarshalAs(UnmanagedType.LPUTF8Str)] string author,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string album, [MarshalAs(UnmanagedType.LPUTF8Str)] string? coverPath,
        double speed, int paused);

    [DllImport(Library, EntryPoint = "lz_media_clear", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ClearNative(long id);
}
