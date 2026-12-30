#if LIBZORA_SWIFT_UI
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Layout;
using Libzora.Mobile;
using SkiaSharp;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private async Task<object> GetReaderFontsAsync(CancellationToken token)
    {
        var library = _shell.Modules.Library.Fonts;
        var installed = await library.ListAsync(token);
        var catalogDownloads = _shell.Modules.DataRegion == AccountRegion.International;

        var catalogPostScriptNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in ReaderFontCatalog.Entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.PostScriptName))
            {
                catalogPostScriptNames.Add(entry.PostScriptName);
            }
        }

        var options = new List<ReaderFontOption>
        {
            new(
                ReaderFontDefaults.DefaultFamily,
                "京华老宋体",
                UiText.Get("内置 · 默认"),
                "builtin",
                true,
                0,
                null,
                ReaderFontDefaults.BundledFamily,
                null),
        };

        var systemFonts = await Task.Run(() => SystemFontCatalog.CjkFonts, token);
        foreach (var face in systemFonts)
        {
            if (catalogPostScriptNames.Contains(face.PostScriptName))
            {
                continue;
            }

            options.Add(new ReaderFontOption(
                ReaderFontDefaults.SystemFamilyPrefix + face.Family,
                face.DisplayName,
                UiText.Get("系统 · {0}", face.Family),
                "system",
                true,
                0,
                null,
                face.PostScriptName,
                null));
        }

        var latinFonts = await Task.Run(() => SystemFontCatalog.LatinFonts, token);
        foreach (var face in latinFonts)
        {
            options.Add(new ReaderFontOption(
                ReaderFontDefaults.SystemFamilyPrefix + face.Family,
                face.DisplayName,
                UiText.Get("西文 · {0}", face.Family),
                "latin",
                true,
                0,
                null,
                face.PostScriptName,
                null));
        }

        foreach (var entry in ReaderFontCatalog.Entries)
        {
            var installedFont = installed.FirstOrDefault(font =>
                string.Equals(font.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
            var isInstalled = installedFont is not null
                && ReaderFontRegistry.IsInstalled(ReaderFontDefaults.CatalogFamilyPrefix + entry.Id);
            if (!catalogDownloads && !isInstalled) continue;
            var installedPath = isInstalled && installedFont is not null
                ? library.GetAbsolutePath(installedFont)
                : null;
            var previewName = installedPath is not null
                ? await Task.Run(() => ReadPostScriptName(installedPath), token) ?? entry.PostScriptName
                : entry.PostScriptName;
            var size = FormatFontSize(entry.Bytes);
            var detail = isInstalled
                ? UiText.Get("{0} · 已下载 · {1} · {2}", UiText.Localize(entry.Description), size, entry.License)
                : $"{UiText.Localize(entry.Description)} · {size} · {entry.License}";
            options.Add(new ReaderFontOption(
                ReaderFontDefaults.CatalogFamilyPrefix + entry.Id,
                UiText.Localize(entry.DisplayName),
                detail,
                "download",
                isInstalled,
                entry.Bytes,
                entry.License,
                previewName,
                installedPath));
        }

        return new ReaderFontList(_shell.Preferences.Current.ReaderFontFamily, options.ToArray(), catalogDownloads);
    }

    private void RequireFontDownloadRegion()
    {
        if (_shell.Modules.DataRegion != AccountRegion.International)
            throw new InvalidOperationException(UiText.Get("字体下载暂不可用。"));
    }

    private async Task<object> InstallReaderFontAsync(string id, string channel, CancellationToken token)
    {
        RequireFontDownloadRegion();
        var entry = ReaderFontCatalog.Find(id)
            ?? throw new InvalidOperationException(UiText.Get("字体不存在或已下架。"));
        using var operation = BeginOperation();
        var library = _shell.Modules.Library.Fonts;
        // File validation and typeface inspection must stay off the reader's UI thread.
        return await Task.Run(async () =>
        {
            var font = await library.InstallCatalogAsync(entry, new FontDownloadProgress(channel), token);
            var path = library.GetAbsolutePath(font);
            return new ReaderFontInstall(ReaderFontDefaults.CatalogFamilyPrefix + entry.Id,
                path, ReadPostScriptName(path) ?? entry.PostScriptName);
        }, token);
    }

    private sealed class FontDownloadProgress(string channel) : IProgress<double>
    {
        public void Report(double value)
        {
            if (!double.IsFinite(value)) return;
            Publish(IOSNativeJson.Data(("type", "fontDownloadProgress"), ("channel", channel), ("progress", value)));
        }
    }

    private async Task<object> RemoveReaderFontAsync(string id, CancellationToken token)
    {
        var entry = ReaderFontCatalog.Find(id)
            ?? throw new InvalidOperationException(UiText.Get("字体不存在或已下架。"));
        using var operation = BeginOperation();
        await _shell.Modules.Library.Fonts.RemoveAsync(entry.Id, token);
        return IOSNativeJson.Data();
    }

    private static string? ReadPostScriptName(string path)
    {
        try
        {
            using var typeface = SKTypeface.FromFile(path, 0);
            return string.IsNullOrWhiteSpace(typeface?.PostScriptName) ? null : typeface.PostScriptName;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatFontSize(long bytes) => bytes <= 0
        ? UiText.Get("未知大小")
        : ByteSizeFormat.Format(bytes, fractionFormat: "0.#");
}
#endif
