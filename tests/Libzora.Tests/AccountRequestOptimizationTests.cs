using System.Net;
using System.Net.Http.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.TestFixtures;

namespace Libzora.Tests;

public sealed class AccountRequestOptimizationTests : IDisposable
{
    private readonly string _root = TestHelpers.CreateTempDirectory();

    [Fact]
    public async Task CloudReadsCoalesceOnlyWhileRunningAndCancelWaitersIndependently()
    {
        var calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AccountHttpHandler
        {
            OfficialCloudReply = async (_, token) =>
            {
                Interlocked.Increment(ref calls);
                await release.Task.WaitAsync(token);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { version = 1, plan = "cloud",
                    quotaBytes = 500_000_000, usedBytes = 0, pendingBytes = 0, hasHistory = true, expiresAt = DateTimeOffset.UtcNow.AddHours(1) }) };
            }
        };
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), http);
        await accounts.SignInAsync("https://reader.example.invalid", "offline_fixture_reader", AccountHttpHandler.TestPassword);
        using var cancelled = new CancellationTokenSource();
        var first = accounts.GetOfficialCloudStorageAsync(cancelled.Token);
        var others = Enumerable.Range(0, 8).Select(_ => accounts.GetOfficialCloudStorageAsync()).ToArray();
        Assert.Equal(1, calls);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.SetResult();
        Assert.All(await Task.WhenAll(others), result => Assert.Equal(OfficialCloudStorageState.Available, result.State));
        Assert.Equal(1, calls);
        await accounts.GetOfficialCloudStorageAsync();
        Assert.Equal(2, calls); // no TTL cache; a later authorization must re-read the server
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeviceReadsCoalesceAcrossServicesAndRejectLateRepliesAfterSessionChanges(bool changeSession)
    {
        using var inner = new MembershipHttpHandler();
        using var handler = new DeferredHandler(inner);
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), http);
        await accounts.SignInAsync(AccountService.DefaultServerUrl, inner.User.Username, MembershipHttpHandler.Password);
        handler.DeferDevices = true;
        var tasks = Enumerable.Range(0, 8).Select(_ => new DeviceMembershipService(accounts).RefreshAsync()).ToArray();
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, inner.DeviceStatusChecks);
        if (changeSession) await accounts.SignOutAsync(revokeRemote: false);
        handler.Release.SetResult();
        if (changeSession)
            foreach (var task in tasks) await Assert.ThrowsAnyAsync<InvalidOperationException>(() => task);
        else
        {
            Assert.All(await Task.WhenAll(tasks), result => Assert.True(result.IsCurrentDeviceActive));
            await new DeviceMembershipService(accounts).RefreshAsync();
            Assert.Equal(2, inner.DeviceStatusChecks);
        }
    }

    [Fact]
    public async Task LocalStatusReadDoesNotWaitForSlowLoginHoldingAccountGate()
    {
        using var inner = new MembershipHttpHandler();
        using var handler = new DeferredHandler(inner);
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), http);
        var initial = await accounts.GetStatusAsync();
        handler.DeferLogin = true;
        var login = accounts.SignInAsync(AccountService.DefaultServerUrl, inner.User.Username, MembershipHttpHandler.Password);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(initial, await accounts.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(1)));
        handler.Release.SetResult();
        Assert.True((await login).IsLoggedIn);
        Assert.True((await accounts.GetStatusAsync()).IsLoggedIn);
    }

    [Fact]
    public async Task CloudReplyFromPreviousSessionCannotBeReused()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AccountHttpHandler { OfficialCloudReply = async (_, token) =>
        {
            started.TrySetResult(); await release.Task.WaitAsync(token);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { version = 1, plan = "cloud", quotaBytes = 1,
                usedBytes = 0, pendingBytes = 0, hasHistory = true, expiresAt = DateTimeOffset.UtcNow.AddHours(1) }) };
        } };
        using var http = new HttpClient(handler);
        using var accounts = new AccountService(new(_root), new TestHelpers.PlaintextSecretProtector(), http);
        await accounts.SignInAsync("https://reader.example.invalid", "offline_fixture_reader", AccountHttpHandler.TestPassword);
        var reads = Enumerable.Range(0, 4).Select(_ => accounts.GetOfficialCloudStorageAsync()).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await accounts.SignOutAsync(revokeRemote: false);
        release.SetResult();
        Assert.All(await Task.WhenAll(reads), result => Assert.Equal(OfficialCloudStorageState.NotApplicable, result.State));
    }

    [Fact]
    public async Task CancellingAllReadersStopsSharedRequestAndAllowsFreshAttempt()
    {
        var query = new InFlightQuery<string, string>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<string> Read(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { stopped.TrySetResult(); }
            return "unreachable";
        }
        using var first = new CancellationTokenSource(); using var second = new CancellationTokenSource();
        var a = query.RunAsync("scope", Read, first.Token);
        var b = query.RunAsync("scope", Read, second.Token);
        Assert.Equal(1, calls);
        first.Cancel(); second.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("fresh", await query.RunAsync("scope", _ => Task.FromResult("fresh"), default));
    }

    [Fact]
    public async Task FaultedReadsAreRemovedAndDifferentScopesNeverCoalesce()
    {
        var query = new InFlightQuery<string, string>();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = query.RunAsync("old-session", _ => pending.Task, default);
        Assert.Equal("new", await query.RunAsync("new-session", _ => Task.FromResult("new"), default));
        pending.SetException(new IOException("Synthetic failure."));
        await Assert.ThrowsAsync<IOException>(() => old);
        Assert.Equal("retry", await query.RunAsync("old-session", _ => Task.FromResult("retry"), default));
    }

    private sealed class DeferredHandler(HttpMessageHandler inner) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner = new(inner, disposeHandler: false);
        public bool DeferDevices, DeferLogin;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await _inner.SendAsync(request, token);
            if (DeferDevices && request.RequestUri!.AbsolutePath.Contains("/devices/", StringComparison.Ordinal)
                || DeferLogin && request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
            {
                Started.TrySetResult();
                try { await Release.Task.WaitAsync(token); }
                catch { response.Dispose(); throw; }
            }
            return response;
        }
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
    public void Dispose() => TestHelpers.TryDelete(_root);
}
