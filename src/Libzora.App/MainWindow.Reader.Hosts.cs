using Libzora.Core;
using Libzora.Infrastructure;
using System.Diagnostics;
using System.Text.Json;

namespace Libzora;

/// <summary>
/// Host compatibility, warm-up, navigation and preloading.
/// </summary>
public partial class MainWindow
{
    private static ReaderProgressRow? ValidateReaderProgress(
        EpubReaderDocument document,
        ReaderProgressRow? progress)
        => ReaderResourcePolicy.RestoreProgress(document, progress);

    private IReaderHost CreateReaderHostForCurrentFormat()
    {
        var format = _readerIsPdf ? ReaderHostFormat.Pdf : ReaderHostFormat.Epub;
        var host = _readerHostFactory.Create(format)
            ?? throw new InvalidOperationException(T("阅读器宿主工厂必须返回有效实例。"));
        try
        {
            if (!_readerHostFactory.IsCompatible(host, format))
                throw new InvalidOperationException(T("阅读器宿主与当前书籍格式不兼容。"));
            (host as IReaderAppearanceHost)?.SetAppearance(CurrentReaderAppearance);
            (host as NativeReaderHost)?.SetPureBlackBackground(IsReaderMangaBlackCanvas);
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private bool IsReaderHostTypeCompatible(IReaderHost host) =>
        _readerHostFactory.IsCompatible(host,
            _readerIsPdf ? ReaderHostFormat.Pdf : ReaderHostFormat.Epub);

    private async Task EnsureReaderHostsAsync()
    {
        if (_readerActiveHost is not null && !IsReaderHostTypeCompatible(_readerActiveHost))
        {
            CancelReaderChapterPreload();
            // Each format owns its rendering and text geometry, so never reuse
            // an EPUB surface for PDF content or the reverse.
            ReleaseReaderHosts();
        }

        if (_readerActiveHost is null)
        {
            var activeHost = CreateReaderHostForCurrentFormat();
            IReaderHost? preloadHost = null;
            try
            {
                if (!_readerIsPdf)
                {
                    preloadHost = CreateReaderHostForCurrentFormat();
                    if (ReferenceEquals(activeHost, preloadHost))
                        throw new InvalidOperationException(T("阅读器宿主工厂必须返回两个不同实例。"));
                }
            }
            catch
            {
                if (!ReferenceEquals(activeHost, preloadHost)) preloadHost?.Dispose();
                activeHost.Dispose();
                throw;
            }

            // Publish only a complete pair; a failed adapter must not leave
            // a disposed or half-initialized surface attached to the shell.
            _readerActiveHost = activeHost;
            _readerPreloadHost = preloadHost;
            _readerActiveHost.NavigationStarting += ReaderHost_NavigationStarting;
            _readerActiveHost.NavigationCompleted += ReaderHost_NavigationCompleted;
            _readerActiveHost.WebMessageReceived += ReaderHost_WebMessageReceived;
            ReaderActiveHostSlot.Content = _readerActiveHost.View;

            if (_readerPreloadHost is not null)
            {
                _readerPreloadHost.NavigationStarting += ReaderHost_NavigationStarting;
                _readerPreloadHost.NavigationCompleted += ReaderHost_NavigationCompleted;
                _readerPreloadHost.WebMessageReceived += ReaderHost_WebMessageReceived;
                ReaderPreloadHostSlot.Content = _readerPreloadHost.View;
            }
            else
            {
                _readerPreloadHost = null;
                ReaderPreloadHostSlot.Content = null;
            }
        }

        if (_readerActiveHost is NativeReaderHost active)
        {
            active.SetCacheMode(_appSettings.ReaderCacheMode);
            active.SetHiddenPeer(false);
        }
        if (_readerPreloadHost is NativeReaderHost peer)
        {
            peer.SetCacheMode(_appSettings.ReaderCacheMode);
            peer.SetHiddenPeer(true);
        }
        ReaderActiveHostSlot.IsVisible = true;
        ReaderActiveHostSlot.Opacity = 1;
        ReaderActiveHostSlot.IsHitTestVisible = true;
        ReaderActiveHostSlot.ZIndex = 1;
        ReaderPreloadHostSlot.IsVisible = _readerPreloadHost is not null;
        ReaderPreloadHostSlot.Opacity = 0;
        ReaderPreloadHostSlot.IsHitTestVisible = false;
        ReaderPreloadHostSlot.ZIndex = 0;

        if (!await WaitForReaderHostReadyAsync(
                _readerActiveHost,
                TimeSpan.FromSeconds(10),
                _readerSession.GetTokenOr(_lifetimeCancellation.Token)))
        {
            throw new InvalidOperationException(
                T("阅读器 WebView 初始化超时。请确认 Linux 已安装 WPE WebKit 运行库后重试。"));
        }

        if (_readerPreloadHost is not null)
        {
            _ = WarmUpReaderPreloadHostAsync(
                _readerPreloadHost,
                _readerSession.GetTokenOr(_lifetimeCancellation.Token));
        }
    }

    private static async Task<bool> WaitForReaderHostReadyAsync(
        IReaderHost host,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (host.ReadyTask.IsCompletedSuccessfully) return true;

        try
        {
            await host.ReadyTask.WaitAsync(timeout, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static async Task WarmUpReaderPreloadHostAsync(
        IReaderHost host,
        CancellationToken cancellationToken)
    {
        try
        {
            await WaitForReaderHostReadyAsync(
                host,
                TimeSpan.FromSeconds(3),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
        }
    }

    private async Task<bool> NavigateReaderHostAndWaitAsync(
        IReaderHost host,
        Uri target,
        CancellationToken cancellationToken,
        bool isPreload = false)
    {
        var timing = Stopwatch.StartNew();
        if (!isPreload) CancelReaderChapterPreload(target);
        var gate = ReferenceEquals(host, _readerPreloadHost)
            ? _readerPreloadHostNavigationGate
            : _readerActiveHostNavigationGate;
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (IsLinuxReaderTextFallbackActive())
            {
                if (!ReaderLinuxTextFallbackOverlay.IsVisible)
                    SetReaderHostLayer(revealActiveHost: true);
            }

            if (!await WaitForReaderHostReadyAsync(
                    host,
                    TimeSpan.FromSeconds(10),
                    cancellationToken))
            {
                return false;
            }
            LogReaderChapterTiming("nav.ready", timing);

            // A TOC click can request a fragment in the chapter currently
            // prepared by the hidden host. Same-document WebView navigation
            // is not guaranteed to raise NavigationCompleted, so reuse the
            // loaded document and let ApplyReaderLocationAsync perform the
            // exact anchor/offset jump after the host swap.
            var reuse = host is not NativeReaderHost { IsContinuousScrollHandoffPending: true }
                && ReaderHostHasLoadedDocument(host, target);
            if (host is NativeReaderHost { PaginatedChapterPreloadEnabled: true } paged && target.IsFile)
            {
                // Move the pending window before navigation. A matching in-flight
                // layout stays adoptable until the destination is actually installed.
                paged.SetPaginatedChapterNeighbors(target.LocalPath, null, null, null, null);
                if (reuse && !ReferenceEquals(host, CurrentReaderHost) && IsNativeReaderPaginated && !IsReaderMangaMode)
                {
                    reuse = paged.CanReusePaginatedChapter(target.LocalPath, _readerLayout,
                        ShouldShowReaderVerticalDebugBoxes(), ReaderChapterFragments(target));
                    if (reuse && !isPreload && string.IsNullOrEmpty(target.Fragment))
                    {
                        // No settings or restore work on the hidden peer. Refresh
                        // annotations, but keep its already-rendered boundary page.
                        await ApplySavedAnnotationsAsync(host, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        return true;
                    }
                }
            }
            if (reuse)
            {
                await ConfigureReaderHostAsync(host, cancellationToken);
                return true;
            }

            if (_readerEpubPreparationSession is { IsComplete: false } prepSession
                && _readerDocument is { } doc
                && target.IsFile)
            {
                var targetIndex = FindDesktopEpubChapterIndex(doc, Path.GetFullPath(target.LocalPath));
                if (targetIndex >= 0)
                {
                    await prepSession.EnsureChapterReadyAsync(targetIndex, cancellationToken);
                    if (_readerLayout is { MangaMode: true, TwoPageMode: true, FlowMode: 1 })
                        await NativeReaderHost.PrepareSpreadNeighborsAsync(doc, targetIndex, prepSession, cancellationToken);
                    if (host is NativeReaderHost native && CanScrollDesktopWebtoon(native))
                    {
                        // A chapter file alone is insufficient until its referenced
                        // panels have been extracted by the progressive session.
                        foreach (var neighbor in DesktopWebtoonNeighbors(doc, targetIndex, 1))
                        {
                            try { await prepSession.EnsureChapterReadyAsync(neighbor, cancellationToken); }
                            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                            {
                                // A missing preview must not block the current chapter.
                                break;
                            }
                        }
                    }
                }
            }

            var completion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<ReaderNavigationCompletedEventArgs>? handler = null;
            handler = (_, args) =>
            {
                if (!ReaderNavigationLocationPolicy.TargetsSameDocument(args.Request, target)
                    && !UriEquals(args.Request, target)) return;
                completion.TrySetResult(args.IsSuccess);
            };
            host.NavigationCompleted += handler;
            try
            {
                _readerLoadedHostSources.Remove(host);
                if (!await NavigateReaderHostCoreAsync(host, target, cancellationToken))
                    return false;
                var loaded = await completion.Task.WaitAsync(TimeSpan.FromSeconds(12), cancellationToken);
                if (loaded)
                {
                    // The Linux WebView can finish navigation while Avalonia
                    // is still assigning the final reader width. Configuring
                    // and restoring against that transient narrow viewport
                    // maps a correct saved pixel to the wrong vertical page,
                    // then visibly jumps when the host expands. Keep the
                    // document hidden until the native and DOM viewports agree.
                    if (ReferenceEquals(host, CurrentReaderHost))
                        _ = await WaitForReaderViewportToMatchHostAsync(host, cancellationToken);
                    LogReaderChapterTiming("nav.viewportSettled", timing);
                    await ConfigureReaderHostAsync(host, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    _readerLoadedHostSources[host] = target;
                    LogReaderChapterTiming("nav.configured", timing);
                }
                return loaded;
            }
            finally
            {
                host.NavigationCompleted -= handler;
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            // Release the host for a foreground jump and stop the abandoned
            // load itself. Source is assigned before loading finishes, so it
            // must not make a cancelled document look ready for reuse.
            _readerLoadedHostSources.Remove(host);
            host.Stop();
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool ReaderHostHasLoadedDocument(IReaderHost host, Uri target) =>
        _readerLoadedHostSources.TryGetValue(host, out var loaded)
        && ReaderNavigationLocationPolicy.TargetsSameDocument(loaded, target)
        && ReaderNavigationLocationPolicy.TargetsSameDocument(host.Source, target);

    private async Task<bool> NavigateReaderHostCoreAsync(
        IReaderHost host,
        Uri target,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (host is IReaderLayoutNavigationHost nativeReader)
        {
            // Each host can hold a different spine document. Only its own
            // TOC anchors participate in reading-position tracking.
            nativeReader.SetNavigationFragments(ReaderChapterFragments(target));
            if (host is NativeReaderHost nativeHost)
            {
                ConfigureDesktopWebtoon(nativeHost, target);
                nativeHost.SetMangaSpreadDocument(_readerDocument);
            }
            nativeReader.Navigate(target, _readerLayout, ShouldShowReaderVerticalDebugBoxes());
            return true;
        }

        if (OperatingSystem.IsLinux()
            && Environment.GetEnvironmentVariable("LIBZORA_LINUX_HTML_STRING") == "1"
            && !_readerIsPdf
            && target.IsFile
            && host is IReaderHtmlHost htmlHost)
        {
            var path = target.LocalPath;
            if (!File.Exists(path)) return false;
            var html = await File.ReadAllTextAsync(path, cancellationToken);
            var baseUri = new UriBuilder(target)
            {
                Fragment = string.Empty
            }.Uri;
            htmlHost.NavigateToString(html, baseUri);
            return true;
        }

        host.Navigate(target);
        return true;
    }

    private IEnumerable<string> ReaderChapterFragments(Uri target) => _readerTocItems
        .Select(item => Uri.TryCreate(item.Target, UriKind.Absolute, out var uri) ? uri : null)
        .Where(uri => uri is not null && ReaderNavigationLocationPolicy.TargetsSameDocument(uri, target))
        .Select(uri => uri!.Fragment);

    private bool CanScrollDesktopWebtoon(NativeReaderHost host) =>
        IsReaderMangaVerticalScroll && _readerLayout is { MangaMode: true, FlowMode: 0, VerticalWriting: false }
        && !host.PowerSavingMode && !IsLinuxReaderTextFallbackActive();

    private static IEnumerable<int> DesktopWebtoonNeighbors(EpubReaderDocument document, int chapter, int step)
    {
        // Match the native host's bounded preview window, skipping the same
        // auxiliary documents as explicit desktop chapter navigation.
        var remaining = step > 0 ? 4 : 3;
        for (var i = chapter + step; i >= 0 && i < document.Chapters.Count && remaining > 0; i += step)
        {
            var path = document.Chapters[i];
            if (IsAuxiliaryReaderChapterPath(document, path)) continue;
            if (!IsPathInside(document.RootPath, path)) yield break;
            yield return i;
            remaining--;
        }
    }

    private void ConfigureDesktopWebtoon(NativeReaderHost host, Uri target)
    {
        var document = _readerDocument;
        var chapter = document is not null && target.IsFile && CanScrollDesktopWebtoon(host)
            ? FindDesktopEpubChapterIndex(document, Path.GetFullPath(target.LocalPath)) : -1;
        if (chapter < 0 || document is null)
        {
            if (!host.SeamlessWebtoonChapters) return;
            host.SeamlessWebtoonChapters = false;
            host.UseCachedScrollRendering = false;
            host.SetScrollNextChapterPaths([]);
            host.SetScrollPreviousChapterPaths([]);
            return;
        }

        host.SeamlessWebtoonChapters = true;
        host.UseCachedScrollRendering = true;
        string[] Paths(int step) => DesktopWebtoonNeighbors(document, chapter, step)
            .Select(index => document.Chapters[index]).ToArray();
        host.SetScrollNextChapterPaths(Paths(1));
        host.SetScrollPreviousChapterPaths(Paths(-1));
    }

    private async Task PreloadNextReaderChapterAsync(CancellationToken cancellationToken)
    {
        // The visible host already owns the adjacent layouts and decoded images.
        if (CurrentReaderHost is NativeReaderHost { SeamlessWebtoonChapters: true }) return;
        var document = _readerDocument;
        var sourceChapterIndex = _readerChapterIndex;
        if (document is null || HiddenReaderHost is not { } host || !IsReaderHostReady(host)
            || cancellationToken.IsCancellationRequested) return;

        var targetChapterIndex = CurrentReaderHost is NativeReaderHost active
            ? active.AdjacentReadingChapter(sourceChapterIndex, 1) : sourceChapterIndex + 1;
        Uri? alternate = null;
        var paged = host as NativeReaderHost;
        var bidirectional = IsNativeReaderPaginated && !IsReaderMangaMode
            && paged is { PaginatedChapterPreloadEnabled: true, PowerSavingMode: false };
        if (bidirectional)
        {
            // Keep the just-read neighbour installed for an immediate reversal.
            // Warm the other side on the same hidden host, not a third surface.
            var previous = ResolveReadingReaderChapter(sourceChapterIndex - 1, -1);
            var next = ResolveReadingReaderChapter(sourceChapterIndex + 1, 1);
            if (previous >= 0 && (next >= document.Chapters.Count
                || ReaderHostHasLoadedDocument(host, new Uri(document.Chapters[previous]))))
                (next, previous) = (previous, next);
            targetChapterIndex = next;
            if (previous >= 0 && previous < document.Chapters.Count)
                alternate = new Uri(document.Chapters[previous]);
        }
        if (targetChapterIndex >= document.Chapters.Count) return;
        var target = new Uri(document.Chapters[targetChapterIndex]);
        CancelReaderChapterPreload();
        using var preloadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _readerChapterPreloadCancellation = preloadCancellation;
        _readerChapterPreloadTarget = target;
        try
        {
            // Don't reconfigure a just-hidden neighbour (or clear its raster)
            // until the user actually returns; the foreground path revalidates it.
            var retained = bidirectional && ReaderHostHasLoadedDocument(host, target);
            var loaded = retained || await NavigateReaderHostAndWaitAsync(
                host, target, preloadCancellation.Token, isPreload: true);
            if (loaded
                && (!ReferenceEquals(document, _readerDocument)
                    || (_readerChapterIndex != sourceChapterIndex
                        && !ReferenceEquals(host, CurrentReaderHost))))
            {
                // A foreground jump took over while the speculative load was
                // finishing. Discard its hidden document so it cannot be
                // reused as stale chapter state on the next navigation.
                if (!ReferenceEquals(host, CurrentReaderHost))
                {
                    _readerLoadedHostSources.Remove(host);
                    host.Stop();
                }
            }
            else if (loaded && bidirectional && !preloadCancellation.IsCancellationRequested
                && ReferenceEquals(host, HiddenReaderHost) && paged is not null)
            {
                // Both first and last pages are legal destinations. Use the
                // complete-layout slot rather than a next-chapter prefix.
                paged.SetPaginatedChapterNeighbors(target.LocalPath, alternate?.LocalPath,
                    alternate is null ? null : ReaderChapterFragments(alternate), null, null);
            }
        }
        catch (OperationCanceledException) when (preloadCancellation.IsCancellationRequested)
        {
        }
        catch
        {
            // Preloading is an optimization. The visible host remains usable
            // and will load the chapter on demand if this fails.
        }
        finally
        {
            if (ReferenceEquals(_readerChapterPreloadCancellation, preloadCancellation))
            {
                _readerChapterPreloadCancellation = null;
                _readerChapterPreloadTarget = null;
            }
        }
    }

    private void CancelReaderChapterPreload(Uri? requestedTarget = null)
    {
        if (_readerChapterPreloadCancellation is not { } preload) return;
        // A click on the chapter already being prepared can use that work.
        // All other foreground destinations take priority over speculation.
        if (requestedTarget is not null
            && ReaderNavigationLocationPolicy.TargetsSameDocument(_readerChapterPreloadTarget, requestedTarget))
            return;
        _readerChapterPreloadCancellation = null;
        _readerChapterPreloadTarget = null;
        preload.Cancel();
    }

    /// <summary>
    /// DEBUG chapter-switch profiler: appends one line per stage to
    /// reader-timing.log so a slow vertical chapter turn can be attributed to
    /// navigation, font waiting, vertical cell preparation or the reveal.
    /// </summary>
    private void LogReaderChapterTiming(string stage, Stopwatch clock)
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("LIBZORA_READER_TIMING"),
                "1",
                StringComparison.Ordinal))
            return;
        try
        {
            var entry = JsonSerializer.Serialize(new
            {
                timestamp = DateTimeOffset.Now,
                stage,
                elapsedMs = clock.ElapsedMilliseconds,
                chapter = _readerChapterIndex,
                vertical = _readerLayout.VerticalWriting,
                flowMode = _readerLayout.FlowMode
            });
            Directory.CreateDirectory(_paths.Logs);
            File.AppendAllText(
                Path.Combine(_paths.Logs, "reader-timing.log"),
                entry + Environment.NewLine);
        }
        catch
        {
            // Timing is diagnostic only and must never break a chapter turn.
        }
    }
}
