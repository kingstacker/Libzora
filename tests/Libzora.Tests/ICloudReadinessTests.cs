using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora.Tests;

public sealed class ICloudReadinessTests
{
    [Theory]
    [InlineData(null, null, false, SyncProviderReadinessState.SignedOut)]
    [InlineData("current", null, false, SyncProviderReadinessState.Ready)]
    [InlineData("current", "current", false, SyncProviderReadinessState.Ready)]
    [InlineData("new", "old", false, SyncProviderReadinessState.AccountChanged)]
    [InlineData("current", null, true, SyncProviderReadinessState.Unavailable)]
    public async Task ProbeReportsSystemPrerequisitesWithoutSyncOrChangingBindings(string? current, string? saved,
        bool inaccessible, SyncProviderReadinessState expected)
    {
        var fileSystem = new ReadinessFileSystem { AccountIdentity = current, Inaccessible = inaccessible };
        var factory = new ICloudSyncProviderFactory(fileSystem);
        var settings = new S3SyncSettings { Provider = SyncProvider.ICloud, ICloudAccountIdentity = saved ?? "",
            Enabled = false, EncryptionKey = "" };
        var result = await factory.CheckReadinessAsync(settings, CancellationToken.None);
        Assert.Equal(expected, result.State);
        Assert.Equal(expected == SyncProviderReadinessState.Ready, result.CanSync);
        Assert.Equal(expected is SyncProviderReadinessState.Ready or SyncProviderReadinessState.AccountChanged, result.CanSaveEnabled);
        Assert.Equal(saved ?? "", settings.ICloudAccountIdentity);
        Assert.False(settings.Enabled);
        Assert.Empty(settings.EncryptionKey);
        Assert.Equal(current is null ? 0 : 1, fileSystem.ContainerChecks);
        Assert.DoesNotContain("private-container", result.Message ?? "");
        Assert.DoesNotContain("private-fingerprint", result.Message ?? "");
    }

    [Fact]
    public async Task AccountChangeDuringContainerResolutionDoesNotShowReady()
    {
        var fileSystem = new ReadinessFileSystem { AccountIdentity = "old" };
        fileSystem.OnContainer = () => fileSystem.AccountIdentity = "new";
        var result = await new ICloudSyncProviderFactory(fileSystem).CheckReadinessAsync(
            new S3SyncSettings { Provider = SyncProvider.ICloud }, CancellationToken.None);
        Assert.Equal(SyncProviderReadinessState.AccountChanged, result.State);
        Assert.False(result.CanSync);
    }

    [Fact]
    public async Task AccountChangeThrownByRealAdapterIsReportedAsAccountChanged()
    {
        var fileSystem = new ReadinessFileSystem { AccountIdentity = "old", Inaccessible = true };
        fileSystem.OnContainer = () => fileSystem.AccountIdentity = "new";
        var status = await new ICloudSyncProviderFactory(fileSystem).CheckReadinessAsync(new S3SyncSettings(), CancellationToken.None);
        Assert.Equal(SyncProviderReadinessState.AccountChanged, status.State);
        Assert.True(status.CanSaveEnabled);
        Assert.False(status.CanSync);
    }

    [Fact]
    public async Task CancelingWaitersDoesNotSpawnMoreUnderlyingNativeCalls()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileSystem = new ReadinessFileSystem { AccountIdentity = "current", PendingContainer = released.Task,
            OnContainer = () => started.TrySetResult() };
        var factory = new ICloudSyncProviderFactory(fileSystem);
        using var firstCancellation = new CancellationTokenSource();
        var first = factory.CheckReadinessAsync(new S3SyncSettings(), firstCancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        firstCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var waiters = Enumerable.Range(0, 12).Select(_ => factory.CheckReadinessAsync(new S3SyncSettings(), CancellationToken.None)).ToArray();
        Assert.Equal(1, fileSystem.ContainerChecks);
        released.TrySetResult();
        Assert.All(await Task.WhenAll(waiters), result => Assert.True(result.CanSync));
        Assert.Equal(1, fileSystem.ContainerChecks);
    }

    [Fact]
    public async Task EmptyContainerAndCanceledProbesNeverShowReady()
    {
        var fileSystem = new ReadinessFileSystem { AccountIdentity = "current", Directory = "" };
        var factory = new ICloudSyncProviderFactory(fileSystem);
        Assert.Equal(SyncProviderReadinessState.Unavailable,
            (await factory.CheckReadinessAsync(new S3SyncSettings(), CancellationToken.None)).State);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => factory.CheckReadinessAsync(new S3SyncSettings(), cancellation.Token));
    }

    [Fact]
    public async Task ServiceProbeDoesNotCreateSettingsOrContactAnAccountServer()
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-icloud-readiness-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var fileSystem = new ReadinessFileSystem { AccountIdentity = "current" };
            var providers = SyncProviderRegistry.CreateDefault().Register(new ICloudSyncProviderFactory(fileSystem));
            var service = new S3SyncService(paths, new Protector(), providers);
            var checkedStatus = await service.CheckProviderReadinessAsync(new S3SyncSettings { Provider = SyncProvider.ICloud });
            Assert.True(checkedStatus.CanSync);
            Assert.False(File.Exists(new S3SyncSettingsStore(paths, new Protector()).SettingsPath));
            Assert.True((await service.CheckProviderReadinessAsync(new S3SyncSettings { Provider = SyncProvider.S3 })).CanSync);
            Assert.Equal(1, fileSystem.ContainerChecks);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class ReadinessFileSystem : IICloudSyncFileSystem
    {
        public string ContainerIdentifier => ICloudSyncContainer.Identifier;
        public string? AccountIdentity { get; set; }
        public string Directory { get; set; } = "/private-container";
        public bool Inaccessible { get; set; }
        public int ContainerChecks { get; private set; }
        public Action? OnContainer { get; set; }
        public Task? PendingContainer { get; set; }
        public async Task<string> GetContainerDirectoryAsync(CancellationToken token)
        {
            ContainerChecks++;
            OnContainer?.Invoke();
            if (Inaccessible) throw new IOException("private-container/private-fingerprint must not appear in UI");
            if (PendingContainer is not null) await PendingContainer;
            return Directory;
        }
        public bool ItemExists(string path) => throw new InvalidOperationException("Readiness must not inspect cloud objects");
        public Task EnsureDownloadedAsync(string path, CancellationToken token) => throw new InvalidOperationException("No downloads");
        public Task EnsureUploadedAsync(string path, CancellationToken token) => throw new InvalidOperationException("No uploads");
        public T Coordinate<T>(string path, ICloudSyncFileAccess access, Func<string, T> accessor, CancellationToken token) =>
            throw new InvalidOperationException("No cloud content access");
        public void DeleteItem(string path) => throw new InvalidOperationException("No deletion");
    }

    private sealed class Protector : ISecretProtector
    {
        public byte[] Protect(byte[] data) => data;
        public byte[] Unprotect(byte[] data) => data;
    }
}
