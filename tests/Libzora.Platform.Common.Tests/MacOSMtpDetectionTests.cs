using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.MacOS;
using Xunit;

namespace Libzora.Platform.Common.Tests;

public sealed class MacOSMtpDetectionTests
{
    [Fact]
    public async Task EarlyEmptyResultExpiresBeforeTheNextIdlePoll()
    {
        using var scope = new DetectionScope();
        var clock = new DetectionClock();
        var reader = Reader("READY");
        var requests = 0;
        var service = new MtpKindleDeviceService(scope.Paths, new BookMetadataService(),
            _ => ++requests == 1 ? [] : [reader], clock);

        Assert.Empty(await service.DetectDevicesAsync());
        clock.Advance(TimeSpan.FromMilliseconds(150));
        Assert.Empty(await service.DetectDevicesAsync());
        Assert.Equal(1, requests);
        clock.Advance(TimeSpan.FromMilliseconds(150));
        Assert.Same(reader, Assert.Single(await service.DetectDevicesAsync()));
        Assert.Equal(2, requests);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Same(reader, Assert.Single(await service.DetectDevicesAsync()));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task UsbChangeDuringDetectionDiscardsTheOldTopology()
    {
        using var scope = new DetectionScope();
        var oldReader = Reader("OLD");
        var newReader = Reader("NEW");
        var requests = 0;
        MtpKindleDeviceService service = null!;
        service = new MtpKindleDeviceService(scope.Paths, new BookMetadataService(), _ =>
        {
            if (++requests != 1) return [newReader];
            service.InvalidateDetectionCache();
            return [oldReader];
        }, new DetectionClock());

        Assert.Same(newReader, Assert.Single(await service.DetectDevicesAsync()));
        Assert.Same(newReader, Assert.Single(await service.DetectDevicesAsync()));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task UsbChangeImmediatelyInvalidatesSuccessfulDetection()
    {
        using var scope = new DetectionScope();
        var requests = 0;
        var reader = Reader("REMOVED");
        var service = new MtpKindleDeviceService(scope.Paths, new BookMetadataService(),
            _ => ++requests == 1 ? [reader] : [], new DetectionClock());

        Assert.Single(await service.DetectDevicesAsync());
        service.InvalidateDetectionCache();
        Assert.Empty(await service.DetectDevicesAsync());
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task ConcurrentFirstDetectionsShareOneNativeProbe()
    {
        using var scope = new DetectionScope();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var reader = Reader("SERIALIZED");
        var service = new MtpKindleDeviceService(scope.Paths, new BookMetadataService(), _ =>
        {
            Interlocked.Increment(ref requests);
            entered.SetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            return [reader];
        }, new DetectionClock());

        var first = service.DetectDevicesAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var pending = Enumerable.Range(0, 8).Select(_ => service.DetectDevicesAsync()).ToArray();
        release.Set();
        foreach (var result in await Task.WhenAll(pending.Append(first)))
            Assert.Same(reader, Assert.Single(result));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FailedProbeIsVisibleAndBacksOffUntilRetryDeadline()
    {
        using var scope = new DetectionScope();
        var clock = new DetectionClock();
        var failure = new IOException("MTP dependency or device access unavailable");
        var reader = Reader("RECOVERED");
        var requests = 0;
        var service = new MtpKindleDeviceService(scope.Paths, new BookMetadataService(), _ =>
            ++requests == 1 ? throw failure : [reader], clock);

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => service.DetectDevicesAsync()));
        clock.Advance(TimeSpan.FromSeconds(2.9));
        for (var i = 0; i < 8; i++)
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => service.DetectDevicesAsync()));
        Assert.Equal(1, requests);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Same(reader, Assert.Single(await service.DetectDevicesAsync()));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task UsbChangeClearsFailureBackoffImmediately()
    {
        using var scope = new DetectionScope();
        var reader = Reader("REPLUGGED");
        var requests = 0;
        var service = new MtpKindleDeviceService(scope.Paths, new BookMetadataService(), _ =>
            ++requests == 1 ? throw new IOException("busy") : [reader], new DetectionClock());

        await Assert.ThrowsAsync<IOException>(() => service.DetectDevicesAsync());
        service.InvalidateDetectionCache();
        Assert.Same(reader, Assert.Single(await service.DetectDevicesAsync()));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task FailureFromOldUsbTopologyIsDiscarded()
    {
        using var scope = new DetectionScope();
        var reader = Reader("CURRENT");
        var requests = 0;
        MtpKindleDeviceService service = null!;
        service = new MtpKindleDeviceService(scope.Paths, new BookMetadataService(), _ =>
        {
            if (++requests != 1) return [reader];
            service.InvalidateDetectionCache();
            throw new IOException("removed during open");
        }, new DetectionClock());

        Assert.Same(reader, Assert.Single(await service.DetectDevicesAsync()));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task CancellationDoesNotBecomeCachedDeviceFailure()
    {
        using var scope = new DetectionScope();
        var reader = Reader("AFTER-CANCEL");
        var requests = 0;
        var service = new MtpKindleDeviceService(scope.Paths, new BookMetadataService(), _ =>
            ++requests == 1 ? throw new OperationCanceledException() : [reader], new DetectionClock());

        await Assert.ThrowsAsync<OperationCanceledException>(() => service.DetectDevicesAsync());
        Assert.Same(reader, Assert.Single(await service.DetectDevicesAsync()));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task MtpFailureDoesNotHideMountedReader()
    {
        var mounted = new KindleDevice { RootPath = "/Volumes/test-kindle", IsReady = true };
        var result = await MacOSKindleDeviceService.MergeDetectionsAsync(
            Task.FromResult<IReadOnlyList<KindleDevice>>([mounted]),
            Task.FromException<IReadOnlyList<KindleDevice>>(new IOException("missing native dependency")));
        Assert.Same(mounted, Assert.Single(result));
    }

    [Fact]
    public async Task MtpFailureWithNoMountedReaderReachesUiCaller()
    {
        await Assert.ThrowsAsync<IOException>(() => MacOSKindleDeviceService.MergeDetectionsAsync(
            Task.FromResult<IReadOnlyList<KindleDevice>>([]),
            Task.FromException<IReadOnlyList<KindleDevice>>(new IOException("missing native dependency"))));
    }

    [Theory]
    [InlineData(System.Runtime.InteropServices.Architecture.Arm64, "osx-arm64")]
    [InlineData(System.Runtime.InteropServices.Architecture.X64, "osx-x64")]
    public void NativeLibraryPathsUseProcessArchitectureAndIncludeMcpParent(
        System.Runtime.InteropServices.Architecture architecture, string rid)
    {
        var root = Path.Combine(Path.GetTempPath(), "mtp-bundle", "mcp");
        var paths = Libzora.Platform.MacOS.Mtp.LibMtp.LibraryCandidates(root, architecture);
        Assert.Contains(Path.Combine(root, "runtimes", rid, "native", "libmtp.9.dylib"), paths);
        Assert.Contains(Path.Combine(Path.GetDirectoryName(root)!, "libmtp.9.dylib"), paths);
        Assert.DoesNotContain(paths, path => path.Contains(architecture == System.Runtime.InteropServices.Architecture.Arm64
            ? "osx-x64" : "osx-arm64", StringComparison.Ordinal));
    }

    private static KindleDevice Reader(string serial) => new()
    {
        RootPath = "mtp://1/1", VolumeSerial = "mtp:" + serial,
        Transport = KindleTransport.Mtp, IsReady = true
    };

    private sealed class DetectionClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class DetectionScope : IDisposable
    {
        public AppPaths Paths { get; } = new(Path.Combine(Path.GetTempPath(), "libzora-mtp-tests", Guid.NewGuid().ToString("N")));
        public void Dispose() => Directory.Delete(Paths.Root, recursive: true);
    }
}
