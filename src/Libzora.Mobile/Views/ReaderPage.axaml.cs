using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Libzora.ApplicationServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile.Views.Sheets;

namespace Libzora.Mobile.Views;

/// <summary>
/// Immersive reader. EPUB uses the shared self-drawn surface in paginated mode
/// and PDF the shared PDFium surface; both retain progress in the existing
/// reader database so desktop and mobile resume the same place. Touch input is
/// classified here: side taps and swipes turn pages, a center tap toggles the
/// chrome. The hosts stay unfocusable because a focused host swallows Android's
/// back key as a reader shortcut, leaving the page impossible to leave.
/// </summary>

public partial class ReaderPage : UserControl
{
    private const double SwipeDistance = 44;
    private const double TapSlop = 12;
    private const double VerticalScrollSlop = 5;
    private const double SwipeDominance = 1.3;
    private const string PdfPageChapterPrefix = "pdf:page:";
    private static readonly TimeSpan LongPressDelay = TimeSpan.FromMilliseconds(450);

    private readonly Book _book;
    private readonly ApplicationModules _modules;
    private readonly MobileShell _shell;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<TocEntry> _tocEntries = [];
    private readonly List<ReaderBookmark> _bookmarks = [];
    private readonly List<ReaderAnnotation> _annotations = [];
    private readonly ReaderProgressRow? _jump;
    private readonly Guid? _preferredFileId;
    private readonly DispatcherTimer _longPress = new() { Interval = LongPressDelay };
    private IReaderHost? _readerHost;
    private EpubReaderDocument? _epubDocument;
    private EpubProgressiveSession? _epubPreparationSession;
    private BookFile? _bookFile;
    public Guid? CurrentBookFileId => _bookFile?.Id;
    private string? _epubPath;
    private int _chapterIndex;
    private int _pdfPage = 1;
    private int _pdfPageCount;
    private double _epubPosition;
    private double _overallProgress;
    private string _positionTitle = string.Empty;
    private string _positionPages = string.Empty;
    private ReaderLayoutSettings _layout;
    private DateTimeOffset _lastProgressSave = DateTimeOffset.MinValue;
    private readonly ReadingActivityClock _activityClock = new(DateTimeOffset.UtcNow);
    private readonly ListeningActivityClock _listeningClock = new();
    private bool _isReaderForeground = true;
    private long _unsavedSeconds;
    private long _unsavedListeningSeconds;

    public string BookTitle => _book.Title;
    public string BookAuthors => _book.Authors;
    public string? BookCoverPath => _book.CoverPath;
    private ReaderProgressRow? _lastSavedProgress;
    private ReaderSyncedPositionMarker? _activeSyncedMarker;
    private double _syncedMarkerScrollOrigin;

    private static ReaderResumeMarker? ToResumeMarker(ReaderSyncedPositionMarker? marker) =>
        marker is null
            ? null
            : new ReaderResumeMarker(
                marker.ChapterIndex,
                marker.ScrollPosition,
                marker.Fragment,
                ReaderContentPosition.Validate(marker.ContentPosition),
                UiText.Get("上次阅读位置"));

    private void ClearActiveSyncedMarker(bool clearPersisted = true)
    {
        var hadMarker = _activeSyncedMarker is not null;
        _activeSyncedMarker = null;
        (_readerHost as IReaderResumeMarkerHost)?.SetResumeMarker(null);
        if (hadMarker && clearPersisted && _bookFile is { } file)
        {
            _ = _modules.Reader.Data.ClearSyncedPositionMarkerAsync(file.Id, CancellationToken.None);
        }
    }
    private Point? _pressPoint;
    private Point _lastPanPoint;
    private bool _pressMoved;
    private bool _panning;
    private bool _mangaSettingsInitialized;
    private bool _selectionArmed;
    private bool _expectSelection;
    private ReaderSelection? _selection;
    private bool _tapConsumed;
    private bool _sliderActive;
    private bool _turning;
    private bool _started;
    private bool _disposed;
    // Set once the book is on screen. Before that (or after a failed open) the
    // position fields hold defaults, and saving them would overwrite the real
    // progress here and, through sync, on every other device.
    private bool _ready;
    private bool _isPdf;

    /// <summary>Design-time only.</summary>
    public ReaderPage()
    {
        _book = null!;
        _modules = null!;
        _shell = null!;
        _layout = null!;
        InitializeComponent();
    }

    /// <param name="jump">Opens at this location instead of the saved progress.</param>
    public ReaderPage(Book book, ApplicationModules modules, MobileShell shell, ReaderProgressRow? jump = null,
        Guid? preferredFileId = null)
    {
        _book = book;
        _activityClock.Pause(DateTimeOffset.UtcNow);
        _jump = jump;
        _preferredFileId = preferredFileId;
        _modules = modules;
        _shell = shell;
        _layout = BuildLayout(shell.Preferences.Current);
        InitializeComponent();
        ReaderFooter.IsVisible = shell.Preferences.Current.ReaderProgressDisplay != MobileReaderProgressDisplay.Off;
        TitleText.Text = book.Title;
        LoadingTitleText.Text = book.Title;
        if (shell.Services.CreateTtsEngine is null || shell.Services.CreateTtsPlayer is null)
        {
            ListenButton.IsVisible = false;
            ReaderActions.ColumnDefinitions = ColumnDefinitions.Parse("*,*,*");
            Grid.SetColumn(AiButton, 1);
            Grid.SetColumn(TypographyButton, 2);
        }

        const RoutingStrategies tunnel = RoutingStrategies.Tunnel;
        ReaderHostSlot.AddHandler(PointerPressedEvent, OnSurfacePressed, tunnel, handledEventsToo: true);
        ReaderHostSlot.AddHandler(PointerMovedEvent, OnSurfaceMoved, tunnel, handledEventsToo: true);
        ReaderHostSlot.AddHandler(PointerReleasedEvent, OnSurfaceReleased, tunnel, handledEventsToo: true);
        ReaderHostSlot.AddHandler(PointerCaptureLostEvent, OnSurfaceCaptureLost, RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
        // PointerCaptureLostEvent is Direct, so capture owned by the child
        // reader host does not bubble to ReaderHostSlot when iOS cancels a touch.
        Control? capturedHostControl = null;
        ReaderHostSlot.PropertyChanged += (_, args) =>
        {
            if (args.Property != ContentControl.ContentProperty) return;
            if (capturedHostControl is not null)
            {
                capturedHostControl.PointerCaptureLost -= OnSurfaceCaptureLost;
                capturedHostControl = null;
            }
            if (args.NewValue is Control nextHost)
            {
                capturedHostControl = nextHost;
                nextHost.PointerCaptureLost += OnSurfaceCaptureLost;
            }
        };
        _longPress.Tick += OnLongPress;
        ProgressSlider.AddHandler(PointerPressedEvent, OnSliderPressed, tunnel, handledEventsToo: true);
        ProgressSlider.AddHandler(PointerReleasedEvent, OnSliderReleased, tunnel, handledEventsToo: true);
        ProgressSliderGroup.SetHostVisible(false);
        ProgressSliderGroup.DragStarted += () => _sliderActive = true;
        ProgressSliderGroup.DragCompleted += canceled =>
        {
            _sliderActive = false;
            if (!canceled) _ = SeekAsync(ProgressSlider.Value);
        };
        ReaderHostSlot.SizeChanged += OnReaderSurfaceSizeChanged;
        Loaded += OnLoaded;
    }

    public bool IsChromeVisible => _usesNativeFrontend ? _nativeChromeVisible : TopChrome.Classes.Contains("visible");

    public string? PositionText => FooterPosition.Text;

    private bool ResolveViewportLandscape()
    {
        // Plus-sized phones also exceed 760pt in landscape. Only iPads offer manga spreads.
        if (_usesNativeFrontend && !_nativeTablet && (IsMangaMode || OperatingSystem.IsIOS())) return false;
        if (_usesNativeFrontend && _nativeViewportHint is { Width: > 0, Height: > 0 } hint)
            return hint.Width > hint.Height && hint.Width >= 760;
        var slot = ReaderHostSlot.Bounds;
        if (slot.Width > 0 && slot.Height > 0) return slot.Width > slot.Height;
        var page = Bounds;
        if (page.Width > 0 && page.Height > 0) return page.Width > page.Height;
        return false;
    }

    private void OnReaderSurfaceSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_disposed || !_started || !_ready || _isPdf) return;
        _ = ReconcileViewportLayoutAsync();
    }

    private Task ReconcileViewportLayoutAsync()
    {
        var desired = ViewportLayout();
        return desired.FlowMode != _layout.FlowMode || desired.TwoPageMode != _layout.TwoPageMode
            ? ApplyReaderSettingsAsync() : Task.CompletedTask;
    }

    private bool _publisherVertical;
    private ReaderLayoutSettings ViewportLayout()
    {
        var prefs = _shell.Preferences.Current;
        if (OperatingSystem.IsIOS())
        {
            var language = _epubDocument?.Language;
            var indent = language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true
                || language?.StartsWith("ja", StringComparison.OrdinalIgnoreCase) == true;
            prefs = prefs with
            {
                ReaderVerticalWriting = prefs.ReaderVerticalWriting || (prefs.ReaderAutomaticDirection && _publisherVertical && prefs.ReaderFlowMode == 1),
                ReaderTwoPageInLandscape = prefs.ReaderTwoPageInLandscape && prefs.ReaderFlowMode == 1,
                ReaderParagraphIndent = !prefs.MangaMode && (prefs.ReaderParagraphIndent || (prefs.ReaderAutomaticIndent && indent))
            };
        }
        var layout = BuildLayoutForViewport(prefs, ResolveViewportLandscape());
        // Swift reserves the home indicator and any footer height not already
        // covered by the page margin. A wide side margin need not add a second gap.
        if (OperatingSystem.IsIOS() && !layout.MangaMode && !layout.VerticalWriting && layout.FlowMode == 1
            && prefs.ReaderProgressDisplay != MobileReaderProgressDisplay.Off && layout.BodyPadding > 24)
            return layout with { BodyBottomPadding = 24 };
        return layout;
    }

    private static ReaderLayoutSettings BuildLayout(MobilePreferences preferences) =>
        BuildLayoutForViewport(preferences, isLandscape: false);

    private static ReaderLayoutSettings BuildLayoutForViewport(MobilePreferences preferences, bool isLandscape)
    {
        var mangaMode = preferences.MangaMode;
        var typography = mangaMode ? ReaderTypographyMode.Smart : MobilePreferences.NormalizeTypographyMode(preferences.ReaderTypographyMode);
        var original = typography == ReaderTypographyMode.Original;
        var verticalScrollManga = mangaMode && preferences.MangaDirection == (int)MobileMangaDirection.VerticalScroll;
        var verticalWriting = !mangaMode && preferences.ReaderVerticalWriting;
        var twoPageMode = isLandscape && (mangaMode
            ? !verticalScrollManga && preferences.MangaTwoPageInLandscape
            : !verticalWriting && preferences.ReaderTwoPageInLandscape);
        var flowMode = mangaMode
            ? (verticalScrollManga ? 0 : 1)
            : (twoPageMode ? 1 : (preferences.ReaderFlowMode == 0 ? 0 : 1));
        var normalized = ReaderLayoutDefaults.Normalize(new ReaderLayoutSettings(
            FontScale: preferences.ReaderFontScale,
            LineHeight: preferences.ReaderLineHeight,
            MaxWidth: 900,
            BodyPadding: ReaderLayoutDefaults.DefaultBodyPadding,
            FontFamily: preferences.ReaderFontFamily,
            FlowMode: flowMode,
            VerticalWriting: verticalWriting,
            TwoPageMode: twoPageMode)
        {
            TypographyMode = typography,
            ParagraphSpacing = original ? 0 : preferences.ReaderParagraphSpacing,
            MangaMode = mangaMode,
            MangaAutoCrop = mangaMode && preferences.MangaAutoCrop,
            MangaRightToLeft = mangaMode && preferences.MangaDirection == (int)MobileMangaDirection.RightToLeft,
            MangaCoverAlone = mangaMode && preferences.MangaCoverAlone,
            MangaSmartSpread = !mangaMode || preferences.MangaSmartSpread,
            MangaSpreadOffset = mangaMode && preferences.MangaSpreadOffset,
            MangaFitMode = mangaMode && !verticalScrollManga ? preferences.MangaFitMode : 0,
            MangaImageGap = verticalScrollManga ? preferences.MangaImageGap : 0,
            MangaContrast = mangaMode ? preferences.MangaContrast : 100,
            MangaSharpness = mangaMode ? preferences.MangaSharpness : 0,
            MangaAutoScrollSpeed = verticalScrollManga ? preferences.MangaAutoScrollSpeed : 40,
            AutoScrollSpeed = preferences.ReaderAutoScrollSpeed,
            MangaZoom = mangaMode ? preferences.MangaZoom : 1
        });
        // Applied after Normalize: a phone reads better with a narrower column
        // than the desktop's 24-point floor allows, and manga fills edge to edge.
        return normalized with
        {
            // Compact spacing makes paragraph lines follow the normal line pitch.
            ParagraphSpacingMatchesLineHeight = !original && normalized.ParagraphSpacing <= 0,
            OverridePublisherLineHeight = !original,
            OverridePublisherParagraphSpacing = !original,
            NaturalLatinTypography = !original,
            HyphenateEnglish = preferences.ReaderHyphenation,
            AvoidWidowsAndOrphans = preferences.ReaderAvoidWidowsAndOrphans,
            AlignLeft = !original && preferences.ReaderAlignLeft,
            CjkLatinSpacing = preferences.ReaderCjkLatinSpacing,
            LatinFontFamily = string.IsNullOrWhiteSpace(preferences.ReaderLatinFontFamily)
                || string.Equals(preferences.ReaderLatinFontFamily, "auto", StringComparison.OrdinalIgnoreCase)
                ? null
                : preferences.ReaderLatinFontFamily,
            ParagraphIndent = preferences.LoadParagraphIndent,
            BodyPadding = mangaMode ? 0 : Math.Clamp(preferences.ReaderBodyPadding, 16, 64),
            // The footer shares the normal bottom paper margin. When hidden,
            // let text use that strip, retaining a small inset inside the safe area.
            BodyBottomPadding = mangaMode ? 0 : (preferences.ReaderProgressDisplay == MobileReaderProgressDisplay.Off ? 8 : null)
        };
    }

    /// <summary>
    /// Starts opening the book immediately instead of waiting for Avalonia's
    /// visual-tree <c>Loaded</c> callback to fire on a later layout frame.
    /// Idempotent with <see cref="OnLoaded"/>.
    /// </summary>
    public void BeginOpen()
    {
        if (_started || _disposed) return;
        _started = true;
        _shell.ActualThemeVariantChanged += OnAppThemeVariantChanged;
        ApplyTheme();
        _shell.Services.SystemBars?.SetEdgeGesturesCaptured(true);
        _ = OpenAsync();
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (_started) return;
        _started = true;
        _shell.ActualThemeVariantChanged += OnAppThemeVariantChanged;
        ApplyTheme();
        _shell.Services.SystemBars?.SetEdgeGesturesCaptured(true);
        await OpenAsync();
    }

    private async Task OpenAsync()
    {
        using var operation = MobileDataCoordinator.TryBeginOperation();
        if (operation is null) return;
        try
        {
            LoadingPanel.IsVisible = !_usesNativeFrontend;
            ErrorPanel.IsVisible = false;
            LoadingDetailText.Text = UiText.Get("正在读取书籍信息");

            if (_jump is { } jump && jump.BookId != _book.Id)
            {
                ShowError(() => UiText.Get("这条阅读位置不属于当前书籍。"));
                return;
            }
            _bookFile = ChooseReadableFile(_book, _jump?.BookFileId ?? _preferredFileId);
            if (_bookFile is null)
            {
                ShowError(() => UiText.Get("这本书没有可读取的 EPUB 或 PDF 文件。"));
                return;
            }

            var path = _modules.Library.Books.GetAbsoluteFilePath(_bookFile);
            // Rebuild the absolute-path index for downloaded/imported fonts in
            // parallel with reader data initialization. A damaged font manifest
            // must not block opening a book.
            var fontsTask = WarmFontIndexAsync(_lifetime.Token);
            await _shell.EnsureReaderDataAsync();
            if (!File.Exists(path) && await TryDownloadAsync(_bookFile) is { } downloaded) path = downloaded;
            if (!File.Exists(path))
            {
                ShowError(() => UiText.Get("书籍文件不在本机，请重新导入，或在“我的”里开启同步后重试。"));
                return;
            }

            var bookmarksTask = _modules.Reader.Data.GetBookmarksAsync(_bookFile.Id, _lifetime.Token);
            var format = _bookFile.Format.Trim().TrimStart('.').ToLowerInvariant();
            if (format == "pdf")
            {
                await fontsTask;
                await OpenPdfAsync(path, bookmarksTask, _lifetime.Token);
                return;
            }

            if (format is "epub" or "azw3" or "mobi" or "txt")
            {
                await OpenEpubAsync(path, format, bookmarksTask, fontsTask, _lifetime.Token);
                return;
            }

            ShowError(() => UiText.Get("暂不支持在安卓阅读 {0} 格式。", format.ToUpperInvariant()));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ShowError(() => UiText.Localize(exception.Message));
        }
    }

    private async Task WarmFontIndexAsync(CancellationToken cancellationToken)
    {
        try { await _modules.Library.Fonts.ListAsync(cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch { /* A damaged font manifest must not block opening a book. */ }
    }

    /// <summary>One explicit open, not a change to the automatic sync preference.</summary>
    public bool UserRequestedDownload { get; init; }

    /// <summary>Synced books arrive as metadata; their files download when first opened.</summary>
    private async Task<string?> TryDownloadAsync(BookFile file)
    {
        // Only unattended restores honor a legacy pause. Explicit downloads
        // remain bound to this reader and the sync service's account checks.
        var permit = UserRequestedDownload ? CancellationToken.None : _shell.Services.NetworkPermit;
        if (permit.IsCancellationRequested) return null;
        using var download = permit.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, permit) : null;
        var token = download?.Token ?? _lifetime.Token;
        var stored = await _modules.Sync.Service.LoadSettingsAsync(token);
        if (!stored.Settings.Enabled || !stored.Settings.IsConfigured || !stored.Settings.HasChosenCustomProvider) return null;
        LoadingDetailText.Text = UiText.Get("正在加载书籍…");
        _nativeIsDownloading = true;
        _nativeLoadingMessage = UiText.Get("正在加载书籍…");
        _nativeDownloadProgress = 0d;
        _nativeDownloadCompletedBytes = 0;
        _nativeDownloadTotalBytes = file.Size > 0 ? file.Size : null;
        _lastNativeDownloadNotifyTickMs = 0;
        _lastNativeDownloadNotifyRatio = -1;
        NotifyNativeState();
        var progress = new BookDownloadProgress(
            message => Dispatcher.UIThread.Post(() =>
            {
                var localized = UiText.Localize(message);
                LoadingDetailText.Text = localized;
                if (!string.IsNullOrWhiteSpace(localized))
                {
                    _nativeLoadingMessage = localized;
                    NotifyNativeState();
                }
            }),
            fileProgress =>
            {
                var ratio = fileProgress.TotalBytes > 0
                    ? Math.Clamp((double)fileProgress.CompletedBytes / fileProgress.TotalBytes, 0d, 1d)
                    : 0d;
                _shell.NativeBookTransferProgress?.Invoke(file.BookId, "download", ratio);
                var now = Environment.TickCount64;
                if (ratio < 1d && now - _lastNativeDownloadNotifyTickMs < 80
                    && Math.Abs(ratio - _lastNativeDownloadNotifyRatio) < 0.01)
                    return;
                _lastNativeDownloadNotifyTickMs = now;
                _lastNativeDownloadNotifyRatio = ratio;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || _ready) return;
                    _nativeDownloadProgress = ratio;
                    _nativeDownloadCompletedBytes = Math.Min(fileProgress.CompletedBytes, fileProgress.TotalBytes);
                    _nativeDownloadTotalBytes = fileProgress.TotalBytes;
                    if (string.IsNullOrWhiteSpace(_nativeLoadingMessage))
                        _nativeLoadingMessage = UiText.Get("正在加载书籍…");
                    NotifyNativeState();
                });
            });
        var succeeded = false;
        try
        {
            var downloaded = await _modules.Sync.Service.EnsureBookFileDownloadedAsync(
                stored.DeviceId, stored.Settings, file, progress, token);
            if (!string.IsNullOrWhiteSpace(downloaded))
            {
                succeeded = true;
                _shell.NativeLibraryChanged?.Invoke();
            }
            return downloaded;
        }
        finally
        {
            _shell.NativeBookTransferProgress?.Invoke(file.BookId, "download", null);
            _nativeIsDownloading = false;
            if (succeeded)
            {
                _nativeLoadingMessage = UiText.Get("正在打开书籍…");
                _nativeDownloadProgress = 1d;
            }
            else
            {
                _nativeLoadingMessage = null;
                _nativeDownloadProgress = null;
                _nativeDownloadCompletedBytes = null;
                _nativeDownloadTotalBytes = null;
            }
            NotifyNativeState();
        }
    }

    private sealed class BookDownloadProgress(Action<string> onMessage, Action<S3SyncFileProgress> onProgress)
        : IProgress<string>, IProgress<S3SyncFileProgress>
    {
        public void Report(string value) => onMessage(value);

        public void Report(S3SyncFileProgress value)
        {
            if (value.TotalBytes <= 0) return;
            onProgress(value);
        }
    }
}
