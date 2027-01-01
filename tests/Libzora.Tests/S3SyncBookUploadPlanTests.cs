using System.Collections.Concurrent;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed partial class S3SyncIntegrationTests
{
    [Fact]
    public void BookUploadPlanDeduplicatesHashesAndWaitsForRemoteHitsEvenWithIdenticalNames()
    {
        var first = new S3SyncBookFile { FileName = "book", Sha256 = new string('a', 64), Size = 100 };
        var second = new S3SyncBookFile { FileName = "book", Sha256 = new string('b', 64), Size = 300 };
        var plan = new S3SyncService.BookUploadPlan();
        plan.Register(first);
        plan.Register(new S3SyncBookFile { FileName = "duplicate", Sha256 = first.Sha256.ToUpperInvariant(), Size = 100 });
        plan.Register(second);

        Assert.Equal(0.125, plan.Update(first.Sha256, 100, 200, false));
        Assert.Equal(0.25, plan.Update(first.Sha256, 200, 200, true));
        Assert.Null(plan.Update(first.Sha256, 200, 200, true));
        Assert.Equal(1d, plan.Update(second.Sha256, 0, 0, true));
        Assert.Null(plan.Update(first.Sha256, 100, 200, false));

        var cached = new S3SyncService.BookUploadPlan();
        cached.Register(first);
        cached.Register(second);
        Assert.Null(cached.Update(first.Sha256, 0, 0, true));
        Assert.Null(cached.Update(second.Sha256, 0, 0, true));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task BookProgressRequiresEveryFormatAndOnlyCompletesTheAffectedBook(int concurrency)
    {
        var bucket = new MemoryBucket();
        await using var device = await Device.CreateAsync(bucket);
        device.Settings = device.Settings with { ConcurrentRequests = concurrency };
        var first = await device.AddBookAsync();
        await AddLifecycleSecondFormatAsync(device, first.BookId);
        var other = await device.AddBookAsync();
        var progress = new BookProgressCapture();
        var result = await device.Service.SyncAsync(device.Id, device.Settings, progress);
        Assert.False(result.IsPartial, result.Warning);

        var events = progress.Events.Where(e => e.BookId == first.BookId).ToArray();
        var receipts = events.Where(e => e.Stage == S3SyncFileStage.Checked).ToArray();
        Assert.Equal(2, receipts.Length);
        Assert.InRange(receipts[0].BookUploadRatio!.Value, 0.01, 0.99);
        Assert.Equal(1d, receipts[1].BookUploadRatio);
        Assert.Single(events, e => e.BookUploadRatio == 1d);
        Assert.Single(progress.Events, e => e.BookId == other.BookId && e.BookUploadRatio == 1d);
        Assert.DoesNotContain(progress.Events, e => e.Stage == S3SyncFileStage.Uploading && e.BookUploadRatio == 1d);

        var cached = new BookProgressCapture();
        Assert.False((await device.Service.SyncAsync(device.Id, device.Settings, cached)).IsPartial);
        Assert.Empty(cached.Events);
    }

    [Fact]
    public async Task CancelAfterFirstFormatDoesNotCompleteBookAndRetryRecognizesExistingBody()
    {
        var bucket = new MemoryBucket();
        await using var device = await Device.CreateAsync(bucket);
        device.Settings = device.Settings with { ConcurrentRequests = 1 };
        var book = await device.AddBookAsync();
        await AddLifecycleSecondFormatAsync(device, book.BookId);
        using var cancellation = new CancellationTokenSource();
        var first = new BookProgressCapture(e =>
        {
            if (e.Stage == S3SyncFileStage.Checked) cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            device.Service.SyncAsync(device.Id, device.Settings, first, cancellation.Token));
        Assert.Single(first.Events, e => e.Stage == S3SyncFileStage.Checked);
        Assert.DoesNotContain(first.Events, e => e.BookUploadRatio == 1d);

        var retry = new BookProgressCapture();
        var result = await device.Service.SyncAsync(device.Id, device.Settings, retry);
        Assert.False(result.IsPartial, result.Warning);
        Assert.Single(retry.Events, e => e.BookId == book.BookId && e.BookUploadRatio == 1d);
        Assert.Single(retry.Events, e => e.Stage == S3SyncFileStage.Checked && e.Bytes > 0);
    }

    [Fact]
    public async Task FailedVerificationDoesNotCompleteBookWhenItsOtherFormatSucceeds()
    {
        var bucket = new MemoryBucket();
        await using var device = await Device.CreateAsync(bucket);
        var book = await device.AddBookAsync();
        await AddLifecycleSecondFormatAsync(device, book.BookId);
        await File.WriteAllTextAsync(Path.Combine(device.Paths.Library, book.BookId.ToString("N"), "book.epub"), "changed");
        var progress = new BookProgressCapture();
        var result = await device.Service.SyncAsync(device.Id, device.Settings, progress);
        Assert.True(result.IsPartial);
        Assert.Contains(progress.Events, e => e.Stage == S3SyncFileStage.Checked);
        Assert.DoesNotContain(progress.Events, e => e.BookUploadRatio == 1d);
    }

    private sealed class BookProgressCapture(Action<S3SyncFileProgress>? observe = null)
        : IProgress<string>, IProgress<S3SyncFileProgress>
    {
        public ConcurrentQueue<S3SyncFileProgress> Events { get; } = new();
        public void Report(string message) { }
        public void Report(S3SyncFileProgress value)
        {
            if (value.BookUploadRatio is null) return;
            Events.Enqueue(value);
            observe?.Invoke(value);
        }
    }
}
