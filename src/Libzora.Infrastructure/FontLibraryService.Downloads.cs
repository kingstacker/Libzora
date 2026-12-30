using System.Net;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed partial class FontLibraryService
{
    // Retry IDs are not credentials. The account server checks their scope, expiry and
    // retry count. Never persist the ticket, bearer or an account identifier with a part.
    private sealed record Attempt(Guid Id, long Generation, DateTimeOffset Started)
    {
        public bool IsCurrent(long generation, DateTimeOffset now) => Generation == generation
            && now >= Started && now - Started < TimeSpan.FromMinutes(10)
            && now.UtcDateTime.AddHours(8).Date == Started.UtcDateTime.AddHours(8).Date;
    }
    private readonly Dictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);

    public Task<ManagedFont> InstallCatalogAsync(ReaderFontCatalogEntry entry, CancellationToken cancellationToken = default) =>
        InstallCatalogAsync(entry, null, cancellationToken);

    public async Task<ManagedFont> InstallCatalogAsync(ReaderFontCatalogEntry entry, IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (entry is null || ReaderFontCatalog.Find(entry.Id) != entry)
            throw new InvalidOperationException("字体不存在或已下架。");
        await CatalogInstallGate.WaitAsync(cancellationToken);
        try
        {
            DataRootMigrationState.ThrowIfActive(_paths);
            var items = await ListAsync(cancellationToken);
            var existing = items.FirstOrDefault(font => font.Id == entry.Id);
            if (existing is not null && File.Exists(GetAbsolutePath(existing))) return existing;
            if (_accounts is null) throw new InvalidOperationException(AccountService.FontUnavailable);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _accounts.DisposalToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            return await InstallCatalogCoreAsync(_accounts, entry, progress, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("字体下载失败，请检查网络和存储空间后重试。");
        }
        finally { CatalogInstallGate.Release(); }
    }

    private async Task<ManagedFont> InstallCatalogCoreAsync(AccountService accounts, ReaderFontCatalogEntry entry,
        IProgress<double>? progress, CancellationToken token)
    {
        var generation = await accounts.GetFontScopeAsync(token);
        var now = accounts.Clock.GetUtcNow();
        var directory = Path.Combine(_paths.ReaderCache, AccountServerEndpoints.IsFullBetaBuild ? "fonts-beta" : "fonts-production");
        Directory.CreateDirectory(directory);
        var part = Path.Combine(directory, entry.Id + ".part");
        if (!_attempts.TryGetValue(entry.Id, out var attempt) || !attempt.IsCurrent(generation, now))
        {
            File.Delete(part);
            _attempts[entry.Id] = attempt = new(Guid.NewGuid(), generation, now);
        }

        var offset = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (offset > entry.Bytes) { File.Delete(part); offset = 0; }
        try
        {
            if (offset < entry.Bytes)
            {
                using var request = await accounts.AuthorizeReaderFontAsync(generation, new(entry.Id, attempt.Id), offset, token);
                // A Worker connection failure still counts as an issued grant. Do not use the account client here.
                using var client = _testWorker is null ? new HttpClient(OfficialCloudHttpPool.CreateHandler(accounts)) : null;
                using var response = await (_testWorker ?? client!).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                await CopyFontAsync(response, part, entry.Bytes, offset, progress, token);
            }
            await Task.Run(() => Validate(entry, part), token);
        }
        catch (ReaderFontRequestRejectedException)
        {
            _attempts.Remove(entry.Id);
            File.Delete(part);
            throw;
        }
        catch (InvalidDataException)
        {
            // No stale/corrupt prefix on retry. Keep the request ID for the same logical download.
            File.Delete(part);
            throw new InvalidOperationException("字体文件校验失败，请重新下载。");
        }

        await accounts.RequireFontScopeAsync(generation, token);
        await ManifestGate.WaitAsync(token);
        try
        {
            DataRootMigrationState.ThrowIfActive(_paths);
            var manifest = (await ListAsync(token)).ToList();
            var relative = "catalog-" + entry.Id + Path.GetExtension(entry.FileName);
            var item = new ManagedFont(entry.Id, entry.DisplayName, ReaderFontDefaults.CatalogFamilyPrefix + entry.Id,
                relative, accounts.Clock.GetUtcNow());
            manifest.RemoveAll(font => string.Equals(font.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
            manifest.Add(item);
            token.ThrowIfCancellationRequested();
            File.Move(part, GetAbsolutePath(item), true);
            // Once promoted, finish the small atomic manifest replacement even if the picker closes.
            await SaveAsync(manifest, CancellationToken.None);
            Publish(manifest);
            _attempts.Remove(entry.Id);
            progress?.Report(1);
            return item;
        }
        finally { ManifestGate.Release(); }
    }

    internal static async Task CopyFontAsync(HttpResponseMessage response, string part, long total, long offset,
        IProgress<double>? progress, CancellationToken token)
    {
        var headers = response.Content.Headers;
        if (response.StatusCode == HttpStatusCode.OK && headers.ContentRange is null)
            offset = 0; // A full response to Range must replace, never append to, the saved prefix.
        else if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = headers.ContentRange;
            if (offset <= 0 || range?.Unit != "bytes" || range.From != offset || range.To != total - 1 || range.Length != total)
                throw new InvalidDataException();
        }
        else throw new InvalidOperationException(response.StatusCode == HttpStatusCode.TooManyRequests
            ? AccountService.FontLimited : AccountService.FontUnavailable);
        if (headers.ContentEncoding.Count != 0 || headers.ContentLength is long length && length != total - offset)
            throw new InvalidDataException();

        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(part, offset == 0 ? FileMode.Create : FileMode.Append,
            FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        if (output.Length != offset) throw new InvalidDataException();
        var buffer = new byte[65536];
        var reported = -1;
        while (true)
        {
            var count = await input.ReadAsync(buffer, token);
            if (count == 0) break;
            if (count > total - offset) throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            offset += count;
            var percent = (int)(offset * 100 / total);
            if (percent != reported && percent < 100) progress?.Report(percent / 100d);
            reported = percent;
        }
        if (offset != total) throw new EndOfStreamException();
    }
}
