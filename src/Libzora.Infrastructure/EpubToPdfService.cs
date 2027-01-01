using Libzora.Core;
using Libzora.Layout;
using SkiaSharp;

namespace Libzora.Infrastructure;

/// <summary>
/// Converts an EPUB directly into a vector/embedded-font PDF using Libzora's
/// own layout engine and SkiaSharp's PDF backend. Requires zero external
/// browser engines (no QtWebEngine / Chromium) and zero extra disk footprint.
/// </summary>
public static class EpubToPdfService
{
    private const float A4WidthPoints = 595f;
    private const float A4HeightPoints = 842f;
    private const float ProseHorizontalMargin = 54f;
    private const float ProseTopMargin = 56f;
    private const float ProseBottomMargin = 60f;
    private const float ProseBaseFontSize = 12f;
    private const float ProseLineHeight = 1.72f;
    private const int MaximumImageCacheEntriesPerChapter = 32;

    public static async Task ConvertAsync(
        string sourceEpubPath,
        string destinationPdfPath,
        IProgress<FormatConversionProgress>? progress = null,
        CancellationToken cancellationToken = default,
        FormatConversionMetadata? metadata = null)
    {
        var source = Path.GetFullPath(sourceEpubPath);
        var destination = Path.GetFullPath(destinationPdfPath);

        if (!File.Exists(source))
            throw new FileNotFoundException("源书籍文件不存在。", source);
        if (File.Exists(destination))
            throw new IOException("转换目标文件已经存在。 ");

        var destinationDirectory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(destinationDirectory))
            throw new InvalidOperationException("转换目标路径无效。 ");
        Directory.CreateDirectory(destinationDirectory);

        var workRoot = Path.Combine(
            Path.GetTempPath(),
            "Libzora",
            "epub-to-pdf",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);
        var temporaryOutput = Path.Combine(
            destinationDirectory,
            $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");

        try
        {
            progress?.Report(new FormatConversionProgress(2, "正在解析 EPUB 内容…"));
            var sha256 = await Hashing.Sha256Async(source, cancellationToken);
            var prepPaths = new AppPaths(workRoot);
            prepPaths.EnsureDirectories();
            var preparation = new EpubReaderPreparationService(prepPaths);
            var document = await preparation.PrepareAsync(source, sha256, cancellationToken);

            var bookMetadata = await ResolvePdfMetadataAsync(source, metadata, cancellationToken);
            var manga = EpubMangaDetector.Detect(document);
            var coverOverridePath = metadata?.CoverPath is { Length: > 0 } path && File.Exists(path)
                ? Path.GetFullPath(path)
                : null;

            await Task.Run(() => RenderPdf(
                document,
                temporaryOutput,
                bookMetadata,
                manga.IsManga,
                coverOverridePath,
                progress,
                cancellationToken), cancellationToken);

            var outputInfo = new FileInfo(temporaryOutput);
            if (!outputInfo.Exists || outputInfo.Length == 0)
                throw new InvalidDataException("PDF 生成失败：输出文件为空。");

            File.Move(temporaryOutput, destination, overwrite: false);
            progress?.Report(new FormatConversionProgress(100, "转换完成。"));
        }
        catch
        {
            TryDeleteFile(temporaryOutput);
            throw;
        }
        finally
        {
            TryDeleteDirectory(workRoot);
        }
    }

    private static async Task<SKDocumentPdfMetadata> ResolvePdfMetadataAsync(
        string sourcePath,
        FormatConversionMetadata? overrideMetadata,
        CancellationToken cancellationToken)
    {
        var title = overrideMetadata?.Title?.Trim() ?? string.Empty;
        var author = overrideMetadata?.Authors?.Trim() ?? string.Empty;

        if (title.Length == 0 || author.Length == 0)
        {
            try
            {
                var read = await new BookMetadataService().ReadMetadataAsync(sourcePath, cancellationToken);
                if (title.Length == 0 && !string.IsNullOrWhiteSpace(read.Title))
                    title = read.Title.Trim();
                if (author.Length == 0 && !string.IsNullOrWhiteSpace(read.Authors))
                    author = read.Authors.Trim();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to filename if metadata parsing fails.
            }
        }

        if (title.Length == 0)
            title = Path.GetFileNameWithoutExtension(sourcePath);

        return new SKDocumentPdfMetadata
        {
            Title = title,
            Author = author,
            Creator = "Libzora",
            Producer = "Libzora",
            Creation = DateTime.UtcNow,
            Modified = DateTime.UtcNow,
            RasterDpi = 150f,
            EncodingQuality = 90
        };
    }

    private static void RenderPdf(
        EpubReaderDocument document,
        string outputPath,
        SKDocumentPdfMetadata pdfMetadata,
        bool isManga,
        string? coverOverridePath,
        IProgress<FormatConversionProgress>? progress,
        CancellationToken cancellationToken)
    {
        var auxiliary = new HashSet<string>(
            document.AuxiliaryChapters.Select(Path.GetFullPath),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var chapters = document.Chapters
            .Where(chapter => !auxiliary.Contains(Path.GetFullPath(chapter)))
            .ToArray();

        if (chapters.Length == 0 && coverOverridePath is null)
            throw new InvalidDataException("EPUB 中没有可导出为 PDF 的章节。");

        var navigationByChapter = BuildNavigationFragmentsByChapter(document);
        var extractionRoot = Path.GetFullPath(document.RootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var isLatinBook = IsLatinLanguage(document.Language);

        using var fonts = CreateFontLibrary(isLatinBook);
        using var engine = new TypesetEngine(fonts, ownsFonts: false);
        using var stream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var pdf = SKDocument.CreatePdf(stream, pdfMetadata)
            ?? throw new InvalidOperationException("无法初始化 PDF 写入器。");

        var renderedPages = 0;

        if (coverOverridePath is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryPaintCoverPage(pdf, coverOverridePath))
                renderedPages++;
        }

        var loader = new XhtmlChapterLoader(paragraphIndent: !isLatinBook);
        var totalChapters = Math.Max(1, chapters.Length);

        for (var chapterIndex = 0; chapterIndex < chapters.Length; chapterIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chapterPath = chapters[chapterIndex];
            var chapterPercent = 10d + (chapterIndex * 85d / totalChapters);
            progress?.Report(new FormatConversionProgress(
                chapterPercent,
                $"正在排版第 {chapterIndex + 1}/{chapters.Length} 章…"));

            var content = loader.Load(chapterPath, cancellationToken);
            if (content.Blocks.Count == 0)
                continue;

            navigationByChapter.TryGetValue(Path.GetFullPath(chapterPath), out var navFragments);
            var chapterLatin = content.Language is not null ? IsLatinLanguage(content.Language) : isLatinBook;
            var options = new TypesetLayoutOptions
            {
                WritingMode = TypesetWritingMode.HorizontalTb,
                BaseFontSize = ProseBaseFontSize,
                LineHeight = ProseLineHeight,
                ParagraphIndent = !chapterLatin,
                NaturalLatinTypography = chapterLatin,
                HyphenateEnglish = chapterLatin,
                AvoidWidowsAndOrphans = true,
                CjkLatinSpacing = true,
                HangingPunctuation = true,
                MangaMode = isManga,
                ViewportWidth = A4WidthPoints,
                ViewportHeight = A4HeightPoints,
                InsetHorizontal = isManga ? 0f : ProseHorizontalMargin,
                InsetVertical = isManga ? 0f : ProseTopMargin,
                InsetBottom = isManga ? 0f : ProseBottomMargin,
                NavigationFragments = navFragments
            };

            var layout = engine.Compose(content, options, cancellationToken);
            if (layout.Pages.Count == 0)
                continue;

            using var imageCache = new BoundedImageCache(extractionRoot, MaximumImageCacheEntriesPerChapter);
            var painter = new TypesetPainter(fonts, TypesetPaintTheme.Paper, imageCache.Resolve);

            foreach (var page in layout.Pages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var canvas = pdf.BeginPage(page.Width, page.Height);
                painter.Paint(canvas, page, paintBackground: true);
                pdf.EndPage();
                renderedPages++;
            }
        }

        if (renderedPages == 0)
            throw new InvalidDataException("EPUB 中没有可导出为 PDF 的内容。");

        progress?.Report(new FormatConversionProgress(97, "正在写入 PDF 文件…"));
        pdf.Close();
    }

    private static bool TryPaintCoverPage(SKDocument pdf, string coverPath)
    {
        try
        {
            using var image = SKImage.FromEncodedData(coverPath);
            if (image is null || image.Width <= 0 || image.Height <= 0)
                return false;

            using var canvas = pdf.BeginPage(A4WidthPoints, A4HeightPoints);
            using var bg = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
            canvas.DrawRect(0, 0, A4WidthPoints, A4HeightPoints, bg);

            var scale = Math.Min(A4WidthPoints / image.Width, A4HeightPoints / image.Height);
            var drawWidth = image.Width * scale;
            var drawHeight = image.Height * scale;
            var left = (A4WidthPoints - drawWidth) / 2f;
            var top = (A4HeightPoints - drawHeight) / 2f;
            var dest = new SKRect(left, top, left + drawWidth, top + drawHeight);
            canvas.DrawImage(image, dest, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            pdf.EndPage();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, IReadOnlySet<string>> BuildNavigationFragmentsByChapter(EpubReaderDocument document)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var map = new Dictionary<string, HashSet<string>>(comparer);
        foreach (var item in document.Navigation)
        {
            if (item.ChapterIndex < 0 || item.ChapterIndex >= document.Chapters.Count)
                continue;
            var hash = item.Target.IndexOf('#');
            if (hash < 0 || hash + 1 >= item.Target.Length)
                continue;
            var fragment = item.Target[(hash + 1)..];
            if (string.IsNullOrWhiteSpace(fragment))
                continue;

            var chapterPath = Path.GetFullPath(document.Chapters[item.ChapterIndex]);
            if (!map.TryGetValue(chapterPath, out var fragments))
            {
                fragments = new HashSet<string>(StringComparer.Ordinal);
                map[chapterPath] = fragments;
            }
            fragments.Add(fragment);
        }

        return map.ToDictionary(pair => pair.Key, pair => (IReadOnlySet<string>)pair.Value, comparer);
    }

    private static bool IsLatinLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return false;
        var primary = language.Trim().Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(primary))
            return false;
        return !primary.Equals("zh", StringComparison.OrdinalIgnoreCase)
            && !primary.Equals("ja", StringComparison.OrdinalIgnoreCase)
            && !primary.Equals("ko", StringComparison.OrdinalIgnoreCase);
    }

    internal static TypesetFontLibrary CreateFontLibrary(bool isLatinBook = false)
    {
        var latinCandidates = GetLatinFontCandidates().Where(File.Exists).ToArray();
        var cjkCandidates = GetCjkFontCandidates().Where(File.Exists).ToArray();
        var candidates = (isLatinBook ? latinCandidates.Concat(cjkCandidates) : cjkCandidates.Concat(latinCandidates))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException("未找到可用的排版字体，无法导出 PDF。");

        var fonts = new TypesetFontLibrary(candidates[0], candidates.Skip(1));
        if (latinCandidates.FirstOrDefault() is { } latinPath && fonts.TryEnsureFont(latinPath))
            fonts.TrySetLatinFont(latinPath);
        return fonts;
    }

    private static IEnumerable<string> GetLatinFontCandidates()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return "/System/Library/Fonts/Supplemental/Times New Roman.ttf";
            yield return "/System/Library/Fonts/Supplemental/Georgia.ttf";
        }
        else if (OperatingSystem.IsWindows())
        {
            var directory = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                yield return Path.Combine(directory, "times.ttf");
                yield return Path.Combine(directory, "arial.ttf");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            yield return "/usr/share/fonts/truetype/dejavu/DejaVuSerif.ttf";
            yield return "/usr/share/fonts/truetype/liberation2/LiberationSerif-Regular.ttf";
            yield return "/usr/share/fonts/truetype/noto/NotoSerif-Regular.ttf";
            yield return "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf";
        }
    }

    private static IEnumerable<string> GetCjkFontCandidates()
    {
        // Skia's PDF backend subsets CFF faces such as Songti/Noto CJK, but
        // embeds the bundled KingHwa TrueType face almost in full (~21 MB).
        // Prefer existing system faces for export only; reader fonts are unchanged.
        if (OperatingSystem.IsMacOS())
        {
            yield return "/System/Library/Fonts/Supplemental/Songti.ttc";
            yield return "/System/Library/Fonts/Hiragino Sans GB.ttc";
            yield return "/System/Library/Fonts/PingFang.ttc";
        }
        else if (OperatingSystem.IsWindows())
        {
            var directory = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                yield return Path.Combine(directory, "simsun.ttc");
                yield return Path.Combine(directory, "msyh.ttc");
                yield return Path.Combine(directory, "malgun.ttf");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            yield return "/usr/share/fonts/opentype/noto/NotoSerifCJK-Regular.ttc";
            yield return "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc";
            yield return "/usr/share/fonts/truetype/noto/NotoSansCJK-Regular.ttc";
        }

        var directoryPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts");
        yield return Path.Combine(directoryPath, "KingHwaOldSong-v3.0.ttf");
        yield return Path.Combine(directoryPath, "NotoSansSymbols2-Regular.ttf");
        yield return Path.Combine(directoryPath, "NotoEmoji.ttf");
        if (OperatingSystem.IsMacOS())
        {
            yield return "/System/Library/Fonts/Apple Symbols.ttf";
            yield return "/System/Library/Fonts/AppleSDGothicNeo.ttc";
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private sealed class BoundedImageCache(string allowedRoot, int capacity) : IDisposable
    {
        private readonly Dictionary<string, SKImage?> _cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _order = new();
        private bool _disposed;

        public SKImage? Resolve(string path)
        {
            if (_disposed || string.IsNullOrWhiteSpace(path))
                return null;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch
            {
                return null;
            }

            if (!fullPath.StartsWith(allowedRoot, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
                return null;

            if (_cache.TryGetValue(fullPath, out var cached))
                return cached;

            SKImage? decoded = null;
            try
            {
                if (File.Exists(fullPath))
                    decoded = SKImage.FromEncodedData(fullPath);
            }
            catch
            {
                decoded = null;
            }

            if (_cache.Count >= capacity && _order.Count > 0)
            {
                var oldest = _order.Dequeue();
                if (_cache.Remove(oldest, out var evicted))
                    evicted?.Dispose();
            }

            _cache[fullPath] = decoded;
            _order.Enqueue(fullPath);
            return decoded;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var image in _cache.Values)
                image?.Dispose();
            _cache.Clear();
            _order.Clear();
        }
    }
}
