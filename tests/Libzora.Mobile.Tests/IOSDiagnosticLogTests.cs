using System.Net;
using System.Text;
using Libzora.Core;
using Libzora.iOSHead;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class IOSDiagnosticLogTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Sheet : IMobileFileShare
    {
        public bool Complete;
        public List<string> Reports { get; } = [];
        public Task<bool> ShareAsync(string fileName, byte[] content)
        {
            Assert.Equal("Libzora-Diagnostics.txt", fileName);
            Reports.Add(Encoding.UTF8.GetString(content));
            return Task.FromResult(Complete);
        }

        public Task<bool> ShareFileAsync(string path) => throw new NotSupportedException();
    }

    private readonly DirectoryInfo _cache = Directory.CreateTempSubdirectory();
    private readonly Clock _clock = new();
    private IOSDiagnosticLog CreateLog() => new(_cache.FullName, 27, 26, _clock);
    public void Dispose() => _cache.Delete(recursive: true);

    [Fact]
    public async Task OnlyAllowlistedCodesReachStorageAndShare()
    {
        var log = CreateLog();
        const string privateText = "https://example.invalid/?key=private-sentinel\nAuthorization: Bearer sentinel "
            + "person@example.invalid /tmp/我的书.epub private-note";
        log.Record(privateText, TimeSpan.Zero, new IOException(privateText));
        log.Record("reader.turn", TimeSpan.FromMilliseconds(499), null);
        log.Record("settings.account.login", TimeSpan.Zero, null);
        log.Record("reader.ai", TimeSpan.Zero, null);
        log.Record("reader.open", TimeSpan.FromSeconds(15), null);
        log.Record("settings.sync.run", TimeSpan.FromSeconds(15), new OperationCanceledException(privateText));
        Assert.Empty(await log.PreviewAsync());
        Assert.Empty(_cache.GetFiles());

        log.Record("settings.account.login", TimeSpan.Zero, new AccountApiException(privateText, privateText));
        log.Record("reader.open", TimeSpan.FromMilliseconds(1950), new InvalidDataException(privateText));
        log.Record("settings.sync.run", TimeSpan.FromMinutes(37),
            new HttpRequestException(privateText, new Exception(privateText), HttpStatusCode.TooManyRequests));
        log.Record("reader.turn", TimeSpan.FromMilliseconds(500),
            new TaskCanceledException(privateText, new TimeoutException(privateText)));
        var report = await log.PreviewAsync();
        Assert.Equal("Libzora iOS | build 27 | iOS 26\nage(h)  stage  result  duration\n"
            + "0  SignIn  Network  Under100ms\n0  Open  Format  Under2s\n"
            + "0  Sync  Throttled  AtLeast10s\n0  Page  Timeout  Under2s\n", report);
        var bytes = await File.ReadAllBytesAsync(Assert.Single(_cache.GetFiles()).FullName);
        Assert.Equal(28, bytes.Length);
        foreach (var value in privateText.Split(' ', '\n'))
            Assert.DoesNotContain(value, Encoding.UTF8.GetString(bytes));
        Assert.Equal(report, await CreateLog().PreviewAsync());
        var sheet = new Sheet();
        await Assert.ThrowsAsync<InvalidOperationException>(() => log.ShareAsync(report + privateText, sheet));
        Assert.Empty(sheet.Reports);
        log.Record("library.get", TimeSpan.Zero, new IOException());
        Assert.False(await log.ShareAsync(report, sheet)); // native user cancellation
        sheet.Complete = true;
        Assert.True(await log.ShareAsync(report, sheet));
        Assert.Equal(new[] { report, report }, sheet.Reports);
        await log.ClearAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => log.ShareAsync(report, sheet));
        Assert.Empty(_cache.GetFiles());
    }

    [Fact]
    public async Task SizeAndRetentionAreBoundedAcrossRestartsAndClearWinsOverQueuedWrites()
    {
        var log = CreateLog();
        log.Record("reader.open", TimeSpan.Zero, new FormatException());
        for (var batch = 0; batch < 15; batch++)
        {
            for (var i = 0; i < 10; i++) log.Record("library.get", TimeSpan.FromSeconds(3), new IOException());
            await log.PreviewAsync();
        }
        Assert.Equal(128 * 7, Assert.Single(_cache.GetFiles()).Length);
        _clock.Now = _clock.Now.AddHours(71);
        var report = await log.PreviewAsync();
        Assert.DoesNotContain("Open", report);
        Assert.Equal(128, report.Split('\n').Count(line => line.StartsWith("71  Library ")));
        _clock.Now = _clock.Now.AddHours(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => log.ShareAsync(report, new Sheet()));
        var reopened = CreateLog();
        reopened.Prune();
        Assert.Empty(await reopened.PreviewAsync());
        Assert.Empty(_cache.GetFiles());
        for (var i = 0; i < 200; i++) reopened.Record("reader.open", TimeSpan.Zero, new FormatException());
        await reopened.ClearAsync();
        Assert.Empty(await reopened.PreviewAsync());
        Assert.Empty(_cache.GetFiles());
    }

    [Fact]
    public async Task RejectMalformedOversizedAndFutureRecords()
    {
        var log = CreateLog();
        log.Record("reader.open", TimeSpan.Zero, new FormatException());
        await log.PreviewAsync();
        var path = Assert.Single(_cache.GetFiles()).FullName;
        var bytes = File.ReadAllBytes(path);
        bytes[5] = byte.MaxValue;
        foreach (var bad in new[] { bytes, bytes[..6], new byte[7 * 129] })
        {
            File.WriteAllBytes(path, bad);
            Assert.Empty(await log.PreviewAsync());
            Assert.False(File.Exists(path));
        }
        log.Record("reader.open", TimeSpan.Zero, new FormatException());
        Assert.NotEmpty(await log.PreviewAsync());
        _clock.Now = _clock.Now.AddHours(-1);
        Assert.Empty(await log.PreviewAsync());
    }
}
