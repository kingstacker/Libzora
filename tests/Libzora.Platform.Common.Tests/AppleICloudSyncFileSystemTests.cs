using Libzora.Infrastructure;
using Libzora.Platform.Common;
using Xunit;

namespace Libzora.Platform.Common.Tests;

public sealed class AppleICloudSyncFileSystemTests
{
    [Fact]
    public async Task PendingMetadataHasABoundedRetryAndNeverCachesFailure()
    {
        var timeouts = new List<double>();
        var fileSystem = new AppleICloudSyncFileSystem(seconds =>
        {
            timeouts.Add(seconds);
            return (timeouts.Count <= 3 ? 3 : 0, null);
        });

        await Assert.ThrowsAsync<TimeoutException>(() => fileSystem.RefreshDirectoryAsync("fixture", CancellationToken.None));
        Assert.Equal(new[] { 2.0, 5.0 }, timeouts);
        await fileSystem.RefreshDirectoryAsync("fixture", CancellationToken.None);
        Assert.Equal(new[] { 2.0, 5.0, 2.0, 5.0 }, timeouts);
    }

    [Theory]
    [InlineData(2, "start failed")]
    [InlineData(0, "native error")]
    [InlineData(1, null)]
    public async Task MetadataFailureCannotBeMistakenForAnEmptyDirectory(int status, string? error)
    {
        var calls = 0;
        var fileSystem = new AppleICloudSyncFileSystem(_ => ++calls == 1 ? (status, error) : (0, null));
        await Assert.ThrowsAsync<IOException>(() => fileSystem.RefreshDirectoryAsync("fixture", CancellationToken.None));
        await fileSystem.RefreshDirectoryAsync("fixture", CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancelledGatherDoesNotRetryOrSatisfyAnotherListing()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var fileSystem = new AppleICloudSyncFileSystem(_ =>
        {
            if (Interlocked.Increment(ref calls) != 1) return (0, null);
            cancellation.Cancel();
            return (3, null);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fileSystem.RefreshDirectoryAsync("fixture", cancellation.Token));
        await fileSystem.RefreshDirectoryAsync("fixture", CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void NativeCoordinationPreservesManagedExceptionsAndSupportsReadWriteAndIdempotentDelete()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var directory = Path.Combine(Path.GetTempPath(), "libzora-icloud-native-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var fileSystem = new AppleICloudSyncFileSystem();
            var path = Path.Combine(directory, "fixture.bin");
            fileSystem.Coordinate(path, ICloudSyncFileAccess.Write, actual =>
            {
                File.WriteAllText(actual, "native coordinated fixture");
                return true;
            }, CancellationToken.None);
            Assert.True(fileSystem.ItemExists(path));
            Assert.Equal("native coordinated fixture", fileSystem.Coordinate(path, ICloudSyncFileAccess.Read,
                File.ReadAllText, CancellationToken.None));
            var expected = new InvalidOperationException("managed fixture failure");
            var thrown = Assert.Throws<InvalidOperationException>(() => fileSystem.Coordinate<int>(path,
                ICloudSyncFileAccess.Read, _ => throw expected, CancellationToken.None));
            Assert.Same(expected, thrown);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => fileSystem.Coordinate(path,
                ICloudSyncFileAccess.Read, _ => true, cancelled.Token));
            fileSystem.Coordinate(path, ICloudSyncFileAccess.Delete, actual =>
            {
                fileSystem.DeleteItem(actual);
                return true;
            }, CancellationToken.None);
            fileSystem.DeleteItem(path);
            Assert.False(fileSystem.ItemExists(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task OrdinaryLocalFilesAreNotAcknowledgedAsICloudUploadsAndWaitingCanBeCancelled()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var path = Path.Combine(Path.GetTempPath(), "libzora-icloud-unuploaded-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            await File.WriteAllTextAsync(path, "local fixture, not an iCloud item");
            var fileSystem = new AppleICloudSyncFileSystem();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fileSystem.EnsureUploadedAsync(path, cancellation.Token));
        }
        finally { File.Delete(path); }
    }
}
