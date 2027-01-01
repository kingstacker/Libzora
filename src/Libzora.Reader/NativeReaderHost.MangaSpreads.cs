using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora;

public sealed partial class NativeReaderHost
{
    private EpubReaderDocument? _spreadDocument;
    private MangaSpreadPlan? _spread;

    private Func<Uri, string[]>? _spreadFragments;
    private PaginatedNeighbors? _spreadNeighbors;

    public void SetMangaSpreadDocument(EpubReaderDocument? document, Func<Uri, string[]>? fragments = null)
    {
        _spreadDocument = document;
        _spreadFragments = fragments;
    }

    // Progressive extraction can replace the initial spine (including cover
    // normalization and auxiliary chapters) while the first spread is loading.
    public async Task RefreshMangaSpreadAsync(EpubReaderDocument document)
    {
        _spreadDocument = document;
        if (_disposed || !IsSpread || !_settings.MangaMode) return;
        var version = _navigationVersion;
        try
        {
            if (_composePending && !await _navigationTask) return;
            await RelayoutTask;
            if (_disposed || version != _navigationVersion || !ReferenceEquals(document, _spreadDocument)
                || !IsSpread || !_settings.MangaMode || _spread is null || ReferenceEquals(document, _spread.Document)) return;
            await Configure(_settings, 0, null, false, _showVerticalDebugBoxes);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // The installed spread remains usable if the optional refresh fails.
        }
    }

    // Change only the installed window. Until navigation succeeds the pending
    // chapter can still be adopted from the old window or rolled back.
    private void ApplyMangaSpreadNeighbors()
    {
        _spreadNeighbors = null;
        if (!PaginatedMangaPreloadEnabled || _paginatedNeighbors is not { } window
            || _spread is not { Chapter: >= 0, Document: { } doc } spread
            || window.Center != _content?.ChapterPath || !ReferenceEquals(doc, _spreadDocument)) return;
        _spreadNeighbors = new(window.Center, Target(spread.Previous, true), Target(spread.Next, false));

        PaginatedTarget? Target(int index, bool complete)
        {
            if ((uint)index >= (uint)doc.Chapters.Count) return null;
            var path = Path.GetFullPath(doc.Chapters[index]);
            return new(path, NormalizePreloadFragments(_spreadFragments?.Invoke(new Uri(path))), complete);
        }
    }

    public static async Task PrepareSpreadNeighborsAsync(EpubReaderDocument document, int chapter,
        EpubProgressiveSession preparation, CancellationToken token)
    {
        // A jump can need either side, and a reverse turn may need the two
        // preceding chapters. Never require the rest of the archive to be ready.
        foreach (var neighbor in new[] { chapter + 1, chapter - 1, chapter - 2 })
        {
            if ((uint)neighbor >= (uint)document.Chapters.Count) continue;
            try { await preparation.EnsureChapterReadyAsync(neighbor, token).ConfigureAwait(false); }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException)) { }
        }
    }

    private bool MangaPrimaryOnRight => _settings.MangaMode
        && (_settings.MangaRightToLeft != (_spread?.CompanionFirst == true));

    private SKRect? MangaSpreadBounds(int pageIndex)
    {
        if (!IsSpread || !_settings.MangaMode || _layout is null || (uint)pageIndex >= (uint)_layout.Pages.Count
            || _layout.Pages[pageIndex].Images is not { Count: 1 } images) return null;
        var rect = images[0].Rect;
        var w = (float)Bounds.Width;
        var h = (float)Bounds.Height;
        if (w <= 0 || h <= 0 || rect.Width <= 0 || rect.Height <= 0) return null;
        var other = HasSecondPage(pageIndex) ? _layout.Pages[pageIndex + 1] : _spreadCompanionLayout?.Pages[0];
        if (other?.Images is { Count: 1 } pair)
        {
            var second = pair[0].Rect;
            if (MangaPrimaryOnRight) rect.Offset(w / 2, 0);
            else second.Offset(w / 2, 0);
            return new SKRect(Math.Min(rect.Left, second.Left), Math.Min(rect.Top, second.Top),
                Math.Max(rect.Right, second.Right), Math.Max(rect.Bottom, second.Bottom));
        }
        var scale = Math.Min(w / rect.Width, h / rect.Height);
        var x = rect.Width * scale / 2;
        var y = rect.Height * scale / 2;
        return new SKRect(w / 2 - x, h / 2 - y, w / 2 + x, h / 2 + y);
    }

    private (float X, float Y, float Scale)? SingleMangaTransform(int page)
    {
        if (HasSecondPage(page) || IsShowingCompanionSpread || MangaSpreadBounds(page) is not { } target) return null;
        var source = _layout!.Pages[page].Images[0].Rect;
        var scale = target.Width / source.Width;
        return (target.Left - source.Left * scale, target.Top - source.Top * scale, scale);
    }

    // A TOC jump may have opened the second chapter of a pair. Keep that exact
    // chapter as the progress anchor, but turn past the entire visible pair.
    public int AdjacentReadingChapter(int chapter, int direction) =>
        IsSpread && _settings.MangaMode && _spread is { Chapter: >= 0 } spread && spread.Chapter == chapter
            ? direction < 0 ? spread.Previous : spread.Next
            : chapter + direction;

    private int SpreadStart(int page) => !IsSpread || page < 0 ? page
        : _settings.MangaMode && _spread is { } spread ? spread.Start(page) : page - page % 2;

    private bool HasSecondPage(int page) => IsSpread && page + 1 < (_layout?.Pages.Count ?? 0)
        && SpreadStart(page + 1) == page;

    private int TurnTarget(int direction) => !IsSpread || !_settings.MangaMode ? _pageIndex + direction * PageStep
        : direction < 0 ? SpreadStart(_pageIndex - 1) : _pageIndex + (HasSecondPage(_pageIndex) ? 2 : 1);

    // The same lookup handles seeks, backwards turns and reversals of an
    // interactive drag. The index remains in physical chapter pages throughout.
    private sealed record MangaSpreadPlan(EpubReaderDocument? Document, int Chapter, int Previous, int Next,
        bool CompanionFirst, ChapterLayout? Companion, bool[] Second, string? CompanionPath)
    {
        public int Start(int page) => (uint)page < (uint)Second.Length && Second[page] ? page - 1 : page;

        public static MangaSpreadPlan? Create(EpubReaderDocument? document, string? fallbackPath,
            ReaderLayoutSettings settings, ChapterContent content, ChapterLayout layout,
            TypesetEngine engine, CancellationToken token)
        {
            if (!settings.MangaMode || DerivePresentation(settings) != ReaderPresentation.Spread) return null;
            var spine = document is null ? null : MangaSpine.For(document);
            var ordinal = spine?.Ordinal(content.ChapterPath) ?? -1;
            var chapter = ordinal < 0 ? -1 : spine!.Index(ordinal);
            var second = new bool[layout.Pages.Count];
            var cover = ordinal <= 0 && settings.MangaCoverAlone;
            var singles = (cover ? 1 : 0) + (settings.MangaSpreadOffset ? 1 : 0);
            for (var i = singles; i + 1 < second.Length; i++)
            {
                if (Wide(layout.Pages[i], settings) || Wide(layout.Pages[i + 1], settings)) continue;
                second[++i] = true;
            }

            var first = ordinal;
            var last = ordinal;
            var companionFirst = false;
            ChapterLayout? companion = null;
            string? companionPath = null;
            if (layout is { IsComplete: true, Pages.Count: 1 } && layout.Pages[0].Images.Count == 1
                && SingleImage(content) is not null && !Wide(layout.Pages[0], settings))
            {
                if (ordinal >= 0)
                {
                    // Reuse the primary page already composed for this request.
                    var run = spine!.Run(ordinal, settings, token, knownPortrait: true);
                    if (run > 0)
                    {
                        companionFirst = run % 2 == 0;
                        var other = ordinal + (companionFirst ? -1 : 1);
                        if (spine.PathAt(other) is { } path)
                        {
                            companionPath = path;
                            companion = ComposeOne(path);
                        }
                        if (companion is not null)
                        {
                            first = Math.Min(ordinal, other);
                            last = Math.Max(ordinal, other);
                        }
                    }
                }
                else if (singles == 0 && fallbackPath is not null)
                    companion = ComposeOne(fallbackPath);
            }
            var previous = first - 1;
            var preceding = previous >= 0 ? spine!.Run(previous, settings, token) : 0;
            if (preceding > 0 && preceding % 2 == 0) previous--;
            return new(document, chapter, spine?.Index(previous) ?? -1, spine?.Index(last + 1) ?? -1,
                companionFirst && companion is not null, companion, second, companionPath);

            ChapterLayout? ComposeOne(string path)
            {
                if (!File.Exists(path)) return null;
                try
                {
                    var other = NativeReaderChapterContentCache.Shared.Load(path, settings.ParagraphIndent, null, token);
                    if (SingleImage(other) is null) return null;
                    var result = engine.Compose(other, layout.Options, token);
                    return result is { IsComplete: true, Pages.Count: 1 } && result.Pages[0].Images.Count == 1
                        && !Wide(result.Pages[0], settings) ? result : null;
                }
                catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
                {
                    // A damaged optional neighbor must not hide the requested chapter.
                    return null;
                }
            }
        }

        private static bool Wide(LayoutPage page, ReaderLayoutSettings settings)
        {
            if (!settings.MangaSmartSpread || page.Images.Count != 1) return false;
            var image = page.Images[0];
            // Use the source aspect ratio even when border trimming is enabled.
            return image.Rect.Width * (image.SourceCrop?.Height ?? 1f)
                > image.Rect.Height * (image.SourceCrop?.Width ?? 1f) * 1.0001f;
        }
    }

    private static string? SingleImage(ChapterContent content)
    {
        string? path = null;
        foreach (var block in content.Blocks)
        {
            if (block.Kind is BlockKind.Table or BlockKind.Rule) return null;
            foreach (var item in block.Items)
            {
                if (item.Kind != InlineKind.Image)
                {
                    if (!string.IsNullOrWhiteSpace(item.Text)) return null;
                    continue;
                }
                if (path is not null || item.ImagePath is null) return null;
                path = item.ImagePath;
            }
        }
        return path;
    }

    // Share the reading spine across the two desktop hosts. Only integer run
    // lengths survive a turn, never chapter layouts, bitmaps or open codecs.
    private sealed class MangaSpine
    {
        private static readonly ConditionalWeakTable<EpubReaderDocument, MangaSpine> Spines = new();
        public static MangaSpine For(EpubReaderDocument document) => Spines.GetValue(document, static doc => new(doc));
        private readonly EpubReaderDocument _document;
        private readonly List<int> _indices = [];
        private readonly Dictionary<string, int> _ordinals = new(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(int Ordinal, bool Smart, int Singles), int> _runs = new();

        private MangaSpine(EpubReaderDocument document)
        {
            _document = document;
            var excluded = document.AuxiliaryChapters.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < document.Chapters.Count; i++)
            {
                var path = Path.GetFullPath(document.Chapters[i]);
                if (excluded.Contains(path)) continue;
                _ordinals.TryAdd(path, _indices.Count);
                _indices.Add(i);
            }
        }

        public int Ordinal(string path) => _ordinals.GetValueOrDefault(Path.GetFullPath(path), -1);
        public int Index(int ordinal) => ordinal < 0 ? -1 : ordinal < _indices.Count ? _indices[ordinal] : _document.Chapters.Count;
        public string? PathAt(int ordinal) => (uint)ordinal < (uint)_indices.Count ? _document.Chapters[_indices[ordinal]] : null;

        // A wide or multi-page chapter ends a run. On a direct jump, walk back
        // only to the last known boundary, inspecting headers off the UI thread.
        public int Run(int ordinal, ReaderLayoutSettings settings, CancellationToken token, bool knownPortrait = false)
        {
            var singles = (settings.MangaCoverAlone ? 1 : 0) + (settings.MangaSpreadOffset ? 1 : 0);
            if (ordinal < singles) return 0;
            var smart = settings.MangaSmartSpread;
            var cursor = ordinal;
            var length = 0;
            while (cursor >= singles)
            {
                token.ThrowIfCancellationRequested();
                if (_runs.TryGetValue((cursor, smart, singles), out length)) break;
                if (cursor == ordinal && knownPortrait)
                {
                    cursor--;
                    continue;
                }
                var path = PathAt(cursor);
                if (path is null || !File.Exists(path)) return ordinal - cursor;
                try
                {
                    var content = NativeReaderChapterContentCache.Shared.Load(path, settings.ParagraphIndent, null, token);
                    var image = SingleImage(content);
                    using var codec = image is null ? null : SKCodec.Create(image);
                    if (image is not null && codec is null) return ordinal - cursor;
                    if (codec is null || smart && codec.Info.Width > codec.Info.Height)
                    {
                        _runs.TryAdd((cursor, smart, singles), 0);
                        break;
                    }
                }
                catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
                {
                    return ordinal - cursor;
                }
                cursor--;
            }
            while (cursor < ordinal)
            {
                cursor++;
                length++;
                _runs.TryAdd((cursor, smart, singles), length);
            }
            return length;
        }
    }
}
