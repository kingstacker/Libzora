#if LIBZORA_SWIFT_UI
using Avalonia.Threading;
using Foundation;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views;
using MediaPlayer;
using UIKit;

namespace Libzora.iOSHead;

/// <summary>
/// Keeps iOS Lock Screen / Control Center Now Playing metadata and remote
/// transport commands synchronized with active TTS playback, and holds a
/// short background task bridge across sentence and chapter transitions.
/// </summary>
internal sealed class IOSNowPlayingController : IDisposable
{
    private readonly Func<ReaderPage?> _readerAccessor;
    private readonly List<(MPRemoteCommand Command, NSObject Token, TtsMediaCommand Kind)> _targets = [];
    private sealed record Publication(ReaderPage Reader, TtsMediaInfo Info, bool Timed);
    private volatile Publication? _published;
    private nint _backgroundTaskId = UIApplication.BackgroundTaskInvalid;
    private string? _cachedCoverPath;
    private MPMediaItemArtwork? _cachedArtwork;
    private bool _active;
    private bool _disposed;

    public IOSNowPlayingController(Func<ReaderPage?> readerAccessor)
    {
        _readerAccessor = readerAccessor;
    }

    public void Update(ReaderPage reader, NativeReaderState state, AppPaths paths)
    {
        if (_disposed) return;
        var active = state.SpeechState is TtsPlaybackState.Generating
            or TtsPlaybackState.Playing
            or TtsPlaybackState.Paused
            or TtsPlaybackState.AdvancingChapter;
        if (!active)
        {
            Clear();
            return;
        }

        _active = true;
        // Only hold an assertion during silent synthesis/chapter-turn gaps;
        // release it as soon as playback resumes. The OS decides the time budget.
        if (state.SpeechState is TtsPlaybackState.Generating or TtsPlaybackState.AdvancingChapter)
            EnsureBackgroundTask();
        else
            EndBackgroundTask();

        // Hiding lock screen metadata must not deactivate the audio session or
        // interrupt the background task spanning a chapter transition.
        if (reader.NativeSpeechMediaInfo(state.Chapter) is not { } media)
        {
            Unpublish();
            return;
        }
        var time = reader.NativeSpeechSegmentTime();
        // iOS advances a running clock itself. Republish on a new segment, pause,
        // resume or when the file player becomes ready, not on each reader update.
        var publication = new Publication(reader, media, time.HasValue);
        if (_published == publication) return;
        _published = publication;
        if (_targets.Count == 0) RegisterRemoteCommands();
        foreach (var (command, _, kind) in _targets) command.Enabled = media.Allows(kind);
        // AlbumTitle isn't visible in the compact lock-screen view. Keep the
        // segment counter ahead of the author so long names cannot hide it.
        var index = state.SpeechSegmentIndex;
        var count = state.SpeechSegmentCount;
        var hasSegment = index > 0 && index <= count;
        var subtitle = hasSegment ? $"{index}/{count}" : media.Author;
        if (hasSegment && !string.IsNullOrWhiteSpace(media.Author)) subtitle += $" · {media.Author}";
        // Generated audio already encodes the chosen voice speed. AVAudioPlayer
        // consumes one second of that file per real second, even at 1.5x TTS.
        var rate = time.HasValue ? 1.0 : media.Speed;
        var info = new MPNowPlayingInfo
        {
            Title = media.Title,
            Artist = subtitle,
            AlbumTitle = media.Album,
            PlaybackRate = media.Paused ? 0.0 : rate,
            DefaultPlaybackRate = rate,
            MediaType = MPNowPlayingInfoMediaType.Audio,
            Artwork = ResolveArtwork(media.CoverPath, paths)
        };
        if (time is { } segment)
        {
            info.PlaybackDuration = segment.Duration;
            info.ElapsedPlaybackTime = segment.Elapsed;
            info.PlaybackProgress = (float)(segment.Elapsed / segment.Duration);
        }
        else if (hasSegment)
        {
            // Live speech has no known total duration. Publish completed
            // segments as a fraction, never invented chapter timestamps.
            info.PlaybackProgress = (index - 1f) / count;
        }
        MPNowPlayingInfoCenter.DefaultCenter.NowPlaying = info;
    }

    private void Unpublish()
    {
        if (_published is null) return;
        _published = null;
        foreach (var (command, token, _) in _targets)
        {
            command.Enabled = false;
            command.RemoveTarget(token);
            token.Dispose();
        }
        _targets.Clear();
        MPNowPlayingInfoCenter.DefaultCenter.NowPlaying = null!;
        _cachedCoverPath = null;
        _cachedArtwork = null;
    }

    public void Clear()
    {
        if (!_active && _backgroundTaskId == UIApplication.BackgroundTaskInvalid) return;
        _active = false;
        Unpublish();
        EndBackgroundTask();
        IOSTtsAudioPlayer.DeactivateSessionIfIdle();
    }

    private MPMediaItemArtwork? ResolveArtwork(string? relativeOrAbsolutePath, AppPaths paths)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolutePath))
        {
            _cachedCoverPath = null;
            _cachedArtwork = null;
            return null;
        }
        var fullPath = Path.IsPathRooted(relativeOrAbsolutePath)
            ? relativeOrAbsolutePath
            : Path.Combine(paths.Data, relativeOrAbsolutePath);
        if (string.Equals(_cachedCoverPath, fullPath, StringComparison.Ordinal) && _cachedArtwork is not null)
            return _cachedArtwork;

        if (!File.Exists(fullPath)) return null;
        var image = UIImage.FromFile(fullPath);
        if (image is null) return null;
        _cachedCoverPath = fullPath;
        _cachedArtwork = new MPMediaItemArtwork(image.Size, _ => image);
        return _cachedArtwork;
    }

    private void RegisterRemoteCommands()
    {
        var center = MPRemoteCommandCenter.Shared;
        Register(center.PlayCommand, TtsMediaCommand.Play);
        Register(center.PauseCommand, TtsMediaCommand.Pause);
        Register(center.TogglePlayPauseCommand, TtsMediaCommand.Toggle);
        Register(center.NextTrackCommand, TtsMediaCommand.Next);
        Register(center.PreviousTrackCommand, TtsMediaCommand.Previous);
    }

    private void Register(MPRemoteCommand command, TtsMediaCommand kind)
    {
        var token = command.AddTarget(_ =>
        {
            var publication = _published;
            if (publication is null || !publication.Info.Allows(kind))
                return MPRemoteCommandHandlerStatus.CommandFailed;
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || _readerAccessor() != publication.Reader || _published is not { } current
                    || current.Reader != publication.Reader || current.Info.Generation != publication.Info.Generation) return;
                publication.Reader.NativeHandleMediaCommand(publication.Info.Generation, kind);
            });
            return MPRemoteCommandHandlerStatus.Success;
        });
        _targets.Add((command, token, kind));
    }

    private void EnsureBackgroundTask()
    {
        if (_backgroundTaskId != UIApplication.BackgroundTaskInvalid) return;
        _backgroundTaskId = UIApplication.SharedApplication.BeginBackgroundTask(
            "Libzora TTS Playback",
            EndBackgroundTask);
    }

    private void EndBackgroundTask()
    {
        var current = Interlocked.Exchange(ref _backgroundTaskId, UIApplication.BackgroundTaskInvalid);
        if (current != UIApplication.BackgroundTaskInvalid)
            UIApplication.SharedApplication.EndBackgroundTask(current);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
    }
}
#endif
