using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora;

/// <summary>
/// Figure and table tap targets plus the wide table snapshot shown by the
/// native reader viewer. The page itself keeps its normal text-sized layout;
/// the snapshot re-composes the same block on a wider canvas so phone readers
/// can inspect every column.
/// </summary>
public sealed partial class NativeReaderHost
{
    private readonly record struct TableTextRange(int Start, int End, int BlockIndex);

    private void BuildTableTextRanges(ChapterContent content)
    {
        _tableTextRanges.Clear();
        for (var index = 0; index < content.Blocks.Count; index++)
        {
            var block = content.Blocks[index];
            if (block.Kind != BlockKind.Table || block.Table is not { Rows.Count: > 0 })
            {
                continue;
            }

            var start = int.MaxValue;
            var end = -1;
            foreach (var item in block.Items)
            {
                if (item.TextStart < 0 || item.Text.Length == 0)
                {
                    continue;
                }

                start = Math.Min(start, item.TextStart);
                end = Math.Max(end, item.TextStart + item.Text.Length);
            }

            if (end > start)
            {
                _tableTextRanges.Add(new TableTextRange(start, end, index));
            }
        }
    }

    private bool IsBlockImageAt(int page, SKPoint point) =>
        _layout?.GetBlockImageAt(page, point) is { } image && File.Exists(image.Path);

    private bool TryEmitImageZoom(int page, SKPoint point)
    {
        if (_layout?.GetBlockImageAt(page, point) is { } image && File.Exists(image.Path))
        {
            Emit(new { type = "imageZoom", path = image.Path });
            return true;
        }

        return false;
    }

    /// <summary>
    /// Emits the tap target under a page point. Images win over tables, and a
    /// table's painted segment wins over its text range; the text range keeps
    /// fallback tables (very wide or vertical) reachable on phones.
    /// </summary>
    private bool TryEmitReaderObject(int page, SKPoint point, double surfaceX, double surfaceY)
    {
        if (!ReaderObjectsEnabled || _layout is null || _content is null)
        {
            return false;
        }

        if (_layout.GetBlockImageAt(page, point) is { } image && File.Exists(image.Path))
        {
            var now = DateTimeOffset.UtcNow;
            var isDoubleTap = _pointerClickCount >= 2
                || ((now - _lastImageTapAt).TotalMilliseconds <= 320
                    && Math.Abs(surfaceX - _lastImageTapPosition.X) <= 36
                    && Math.Abs(surfaceY - _lastImageTapPosition.Y) <= 36);
            if (isDoubleTap)
            {
                _lastImageTapAt = DateTimeOffset.MinValue;
                Emit(new { type = "readerObject", kind = "image", path = image.Path });
            }
            else
            {
                _lastImageTapAt = now;
                _lastImageTapPosition = new Point(surfaceX, surfaceY);
                var ratio = surfaceX / Math.Max(1, Bounds.Width);
                Emit(new { type = "readerObject", kind = "imageTap", ratio });
            }
            return true;
        }

        _lastImageTapAt = DateTimeOffset.MinValue;

        if (_layout.GetTableAt(page, point) is { } table
            && TryGetBlockIndex(table.Block, out var rectIndex))
        {
            Emit(new { type = "readerObject", kind = "table", blockIndex = rectIndex });
            return true;
        }

        var offset = _layout.HitTest(page, point);
        if (offset >= 0)
        {
            foreach (var range in _tableTextRanges)
            {
                if (offset < range.Start || offset >= range.End)
                {
                    continue;
                }

                Emit(new { type = "readerObject", kind = "table", blockIndex = range.BlockIndex });
                return true;
            }
        }

        return false;
    }

    private bool TryGetBlockIndex(ContentBlock block, out int index)
    {
        if (_content is { } content)
        {
            for (var i = 0; i < content.Blocks.Count; i++)
            {
                if (!ReferenceEquals(content.Blocks[i], block))
                {
                    continue;
                }

                index = i;
                return true;
            }
        }

        index = -1;
        return false;
    }

    /// <summary>
    /// Re-composes one table block on a canvas wide enough for its real
    /// columns and writes a PNG the native viewer can zoom. The reader page
    /// itself stays paginated at its normal width.
    /// </summary>
    public Task<string?> RenderTablePreviewAsync(
        int blockIndex,
        double minimumWidth,
        CancellationToken cancellationToken = default)
    {
        var content = _content;
        var layout = _layout;
        if (content is null || layout is null
            || blockIndex < 0 || blockIndex >= content.Blocks.Count)
        {
            return Task.FromResult<string?>(null);
        }

        var block = content.Blocks[blockIndex];
        if (block.Kind != BlockKind.Table || block.Table is not { Rows.Count: > 0 })
        {
            return Task.FromResult<string?>(null);
        }

        var settings = _settings;
        var theme = _paintTheme;
        var fonts = FontLibrary;
        var capacity = block.Table.Rows
            .Select(row => row.Cells.Sum(cell => Math.Max(1, cell.ColSpan)))
            .DefaultIfEmpty(2)
            .Max();
        var neededWidth = layout.Options.BaseFontSize
            * (2.2f * capacity + 0.4f * Math.Max(0, capacity - 1)) + 96f;
        var width = Math.Clamp(
            Math.Max(Math.Max(480f, (float)minimumWidth), neededWidth), 480f, 4096f);

        return Task.Run(
            () => ReaderTablePreviewRenderer.Render(
                block, settings, width, theme, fonts, ResolveImage, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Decodes a figure image off the UI thread for floating reference popovers,
    /// then converts the Skia bitmap to an Avalonia <see cref="WriteableBitmap"/>
    /// back on the caller's thread.
    /// </summary>
    public async Task<WriteableBitmap?> DecodeImagePreviewAsync(
        string path,
        int maxDimension = 1200,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        using var bitmap = await Task.Run(
            () => DecodeSkBitmap(path, maxDimension),
            cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        return CreateWriteableBitmap(bitmap);
    }

    /// <summary>
    /// Renders one table block into an in-memory <see cref="WriteableBitmap"/>
    /// for desktop hover popovers, using a compact layout width and theme colors.
    /// </summary>
    public async Task<(WriteableBitmap Bitmap, double RenderScale)?> RenderTablePreviewBitmapAsync(
        int blockIndex,
        double minimumWidth,
        CancellationToken cancellationToken = default)
    {
        var content = _content;
        var layout = _layout;
        if (content is null || layout is null
            || blockIndex < 0 || blockIndex >= content.Blocks.Count)
        {
            return null;
        }

        var block = content.Blocks[blockIndex];
        if (block.Kind != BlockKind.Table || block.Table is not { Rows.Count: > 0 })
        {
            return null;
        }

        var settings = _settings;
        var theme = _paintTheme;
        var fonts = FontLibrary;
        var capacity = block.Table.Rows
            .Select(row => row.Cells.Sum(cell => Math.Max(1, cell.ColSpan)))
            .DefaultIfEmpty(2)
            .Max();
        var neededWidth = layout.Options.BaseFontSize
            * (2.2f * capacity + 0.4f * Math.Max(0, capacity - 1)) + 48f;
        var width = Math.Clamp(
            Math.Max(Math.Max(360f, (float)minimumWidth), neededWidth), 360f, 1280f);

        var rendered = await Task.Run(
            () => ReaderTablePreviewRenderer.RenderBitmap(
                block, settings, width, theme, fonts, ResolveImage, cancellationToken,
                inset: 10f, maxTotalHeight: 2400f, maxPixels: 8_000_000f),
            cancellationToken);
        if (rendered is null)
        {
            return null;
        }

        using var skBitmap = rendered.Value.Bitmap;
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var writeable = CreateWriteableBitmap(skBitmap);
        return writeable is null ? null : (writeable, rendered.Value.RenderScale);
    }

    /// <summary>
    /// Resolves a fragment ID to its target page and any associated standalone
    /// figure image or table block, allowing the caller to jump when the target
    /// is on another page or open the media preview when already visible.
    /// </summary>
    public bool TryGetFragmentMediaTarget(
        string? fragmentId,
        out int targetPage,
        out bool isOnVisiblePage,
        out string? imagePath,
        out int tableBlockIndex) =>
        TryGetFragmentMediaTarget(
            fragmentId,
            out targetPage,
            out isOnVisiblePage,
            out imagePath,
            out tableBlockIndex,
            out _);

    /// <summary>
    /// Resolves a fragment ID to its target page, associated figure image or
    /// table block, and paired caption or alt-text description.
    /// </summary>
    public bool TryGetFragmentMediaTarget(
        string? fragmentId,
        out int targetPage,
        out bool isOnVisiblePage,
        out string? imagePath,
        out int tableBlockIndex,
        out string? captionText)
    {
        targetPage = -1;
        isOnVisiblePage = false;
        imagePath = null;
        tableBlockIndex = -1;
        captionText = null;

        if (string.IsNullOrWhiteSpace(fragmentId) || _layout is null || _content is null)
        {
            return false;
        }

        var normalized = NormalizeFragment(fragmentId);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        targetPage = _layout.GetPageIndexOfFragment(normalized);
        if (targetPage >= 0)
        {
            if (IsScroll)
            {
                var targetScroll = Math.Max(0, targetPage) * Math.Max(1, Bounds.Height);
                isOnVisiblePage = Math.Abs(targetScroll - _scrollOffset) < 4;
            }
            else if (IsSpread)
            {
                var spreadStart = _pageIndex - (_pageIndex % 2);
                isOnVisiblePage = targetPage == spreadStart || targetPage == spreadStart + 1;
            }
            else
            {
                isOnVisiblePage = targetPage == _pageIndex;
            }
        }

        for (var i = 0; i < _content.Blocks.Count; i++)
        {
            var block = _content.Blocks[i];
            if (!string.Equals(block.ElementId, normalized, StringComparison.Ordinal)
                && !block.FragmentIds.Contains(normalized, StringComparer.Ordinal))
            {
                continue;
            }

            if (TryExtractBlockMedia(i, out imagePath, out tableBlockIndex))
            {
                captionText = ResolveMediaCaptionText(i);
                return true;
            }
        }

        return false;
    }

    private bool TryExtractBlockMedia(int blockIndex, out string? imagePath, out int tableBlockIndex)
    {
        imagePath = null;
        tableBlockIndex = -1;
        if (_content is null || blockIndex < 0 || blockIndex >= _content.Blocks.Count)
        {
            return false;
        }

        if (TryExtractDirectBlockMedia(blockIndex, out imagePath, out tableBlockIndex))
        {
            return true;
        }

        var block = _content.Blocks[blockIndex];
        if (block.IsCaption)
        {
            if (blockIndex > 0 && TryExtractDirectBlockMedia(blockIndex - 1, out imagePath, out tableBlockIndex))
            {
                return true;
            }

            if (blockIndex + 1 < _content.Blocks.Count && TryExtractDirectBlockMedia(blockIndex + 1, out imagePath, out tableBlockIndex))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryExtractDirectBlockMedia(int blockIndex, out string? imagePath, out int tableBlockIndex)
    {
        imagePath = null;
        tableBlockIndex = -1;
        if (_content is null || blockIndex < 0 || blockIndex >= _content.Blocks.Count)
        {
            return false;
        }

        var block = _content.Blocks[blockIndex];
        if (block.Kind == BlockKind.Table && block.Table is { Rows.Count: > 0 })
        {
            tableBlockIndex = blockIndex;
            return true;
        }

        if (block.Kind == BlockKind.Image)
        {
            var path = block.Items.FirstOrDefault(item => item.Kind == InlineKind.Image && !item.Ghost)?.ImagePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                imagePath = path;
                return true;
            }
        }
        else if (block.Kind != BlockKind.Rule)
        {
            var path = block.Items
                .FirstOrDefault(item => item.Kind == InlineKind.Image && !item.Ghost && !item.DecorativeQuote)
                ?.ImagePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                imagePath = path;
                return true;
            }
        }

        return false;
    }

    private string? ResolveMediaCaptionText(int blockIndex)
    {
        if (_content is null || blockIndex < 0 || blockIndex >= _content.Blocks.Count)
        {
            return null;
        }

        var matched = _content.Blocks[blockIndex];
        if (matched.IsCaption)
        {
            var selfCaption = ReadVisibleBlockCaption(matched);
            if (!string.IsNullOrEmpty(selfCaption))
            {
                return selfCaption;
            }
        }

        if (blockIndex + 1 < _content.Blocks.Count && _content.Blocks[blockIndex + 1].IsCaption)
        {
            var nextCaption = ReadVisibleBlockCaption(_content.Blocks[blockIndex + 1]);
            if (!string.IsNullOrEmpty(nextCaption))
            {
                return nextCaption;
            }
        }

        if (blockIndex - 1 >= 0 && _content.Blocks[blockIndex - 1].IsCaption)
        {
            var prevCaption = ReadVisibleBlockCaption(_content.Blocks[blockIndex - 1]);
            if (!string.IsNullOrEmpty(prevCaption))
            {
                return prevCaption;
            }
        }

        var altText = matched.Items
            .FirstOrDefault(item => item.Kind == InlineKind.Image && !item.Ghost && !string.IsNullOrWhiteSpace(item.AltText))
            ?.AltText;
        if (!string.IsNullOrWhiteSpace(altText))
        {
            return CollapseCaptionWhitespace(altText);
        }

        return null;
    }

    private static string? ReadVisibleBlockCaption(ContentBlock block)
    {
        var builder = new StringBuilder();
        foreach (var item in block.Items)
        {
            if (!item.Ghost && item.Kind is InlineKind.Text or InlineKind.Ruby)
            {
                builder.Append(item.Text);
            }
        }

        var collapsed = CollapseCaptionWhitespace(builder.ToString());
        return collapsed.Length > 0 ? collapsed : null;
    }

    private static string CollapseCaptionWhitespace(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var previousSpace = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (builder.Length > 0 && !previousSpace)
                {
                    builder.Append(' ');
                    previousSpace = true;
                }
            }
            else
            {
                builder.Append(ch);
                previousSpace = false;
            }
        }

        if (builder.Length > 0 && builder[^1] == ' ')
        {
            builder.Length--;
        }

        return builder.ToString();
    }
}
