using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Libzora.Core;
using Libzora.Infrastructure;
using Xunit;

namespace Libzora.Tests;

public sealed class OfficialCloudChangeListenerTests
{
    [Theory]
    [InlineData(false)] // Clean EOF after an ordinary first connection.
    [InlineData(true)]  // The first successful connection follows a failed open.
    public async Task ListenerCatchesUpOnlyOnRetryAndFiltersOwnEcho(bool failFirstOpen)
    {
        var root = Path.Combine(Path.GetTempPath(), $"libzora-sse-listener-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            using var accounts = new AccountService(paths, new PassthroughProtector(), dataRegion: AccountRegion.International,
                officialCloudProduct: true, officialCloudProductSandbox: true);

            var received = new ConcurrentQueue<OfficialCloudChangeSignal>();
            var remoteReceived = new TaskCompletionSource<OfficialCloudChangeSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
            var catchUpAttempts = new ConcurrentQueue<int>();
            var streamOpens = 0;

            using var listener = new OfficialCloudChangeListener(
                accounts,
                signal =>
                {
                    received.Enqueue(signal);
                    remoteReceived.TrySetResult(signal);
                },
                openStreamOverride: (_, _, _) =>
                {
                    var attempt = Interlocked.Increment(ref streamOpens);
                    if (attempt == 1)
                    {
                        if (failFirstOpen) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(": keepalive\n\n", Encoding.UTF8, "text/event-stream")
                        });
                    }
                    if (attempt == 2)
                    {
                        var sse = new StringBuilder()
                            .Append("event: ready\n")
                            .Append("data: {\"version\":1,\"syncGeneration\":0}\n\n")
                            .Append(": keepalive\n\n")
                            // Self-device echo must be ignored.
                            .Append("event: change\n")
                            .Append("data: {\"version\":1,\"seq\":1,\"syncGeneration\":0,\"sourceDeviceId\":\"11111111111111111111111111111111\",\"reason\":\"snapshot\"}\n\n")
                            // Remote device snapshot must trigger callback.
                            .Append("event: change\n")
                            .Append("data: {\"version\":1,\"seq\":2,\"syncGeneration\":0,\"sourceDeviceId\":\"22222222222222222222222222222222\",\"reason\":\"snapshot\"}\n\n")
                            .ToString();
                        var response = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                        };
                        return Task.FromResult(response);
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                }, onReconnected: () => catchUpAttempts.Enqueue(Volatile.Read(ref streamOpens)));

            var scope = new AccountChangeScope(Guid.NewGuid(), AccountRegion.International, "https://sandbox.example.invalid", 1);
            var localDevice = Guid.Parse("11111111-1111-1111-1111-111111111111").ToString("D");
            listener.Configure(active: true, scope: scope, localDeviceId: localDevice);

            var signal = await remoteReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2L, signal.Seq);
            Assert.Equal("snapshot", signal.Reason);
            Assert.Equal("22222222222222222222222222222222", signal.SourceDeviceId);
            Assert.Single(received);
            Assert.Equal(2, Assert.Single(catchUpAttempts));

            // Configure(false) stops listener immediately.
            listener.Configure(active: false, scope: null, localDeviceId: null);
            Assert.False(listener.IsActive);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ListenerDeliversRemoteAvatarChangesAndFiltersOwnAccountDeviceEcho()
    {
        var root = Path.Combine(Path.GetTempPath(), $"libzora-sse-avatar-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            using var accounts = new AccountService(paths, new PassthroughProtector(), dataRegion: AccountRegion.International,
                officialCloudProduct: true, officialCloudProductSandbox: true);
            var localAccountDevice = (await accounts.GetDeviceAsync()).DeviceId.ToString("N");
            var remoteAccountDevice = Guid.NewGuid().ToString("N");

            var received = new ConcurrentQueue<OfficialCloudChangeSignal>();
            var remoteReceived = new TaskCompletionSource<OfficialCloudChangeSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
            var streamOpens = 0;

            using var listener = new OfficialCloudChangeListener(
                accounts,
                signal =>
                {
                    received.Enqueue(signal);
                    remoteReceived.TrySetResult(signal);
                },
                openStreamOverride: (_, _, _) =>
                {
                    if (Interlocked.Increment(ref streamOpens) == 1)
                    {
                        var sse = new StringBuilder()
                            .Append("event: ready\n")
                            .Append("data: {\"version\":1,\"syncGeneration\":2}\n\n")
                            // Self account-device avatar echo must be ignored.
                            .Append("event: change\n")
                            .Append($"data: {{\"version\":1,\"seq\":1,\"syncGeneration\":0,\"sourceDeviceId\":\"{localAccountDevice}\",\"reason\":\"avatar\"}}\n\n")
                            // Remote account-device avatar update must trigger callback.
                            .Append("event: change\n")
                            .Append($"data: {{\"version\":1,\"seq\":2,\"syncGeneration\":0,\"sourceDeviceId\":\"{remoteAccountDevice}\",\"reason\":\"avatar\"}}\n\n")
                            .ToString();
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                        });
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
                });

            var scope = new AccountChangeScope(Guid.NewGuid(), AccountRegion.International, "https://sandbox.example.invalid", 1);
            listener.Configure(active: true, scope: scope, localDeviceId: Guid.NewGuid().ToString("D"));

            var signal = await remoteReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2L, signal.Seq);
            Assert.Equal("avatar", signal.Reason);
            Assert.Equal(remoteAccountDevice, signal.SourceDeviceId);
            Assert.Single(received);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class PassthroughProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plaintext) => plaintext.ToArray();
        public byte[] Unprotect(byte[] ciphertext) => ciphertext.ToArray();
    }
}
