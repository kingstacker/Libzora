using Avalonia.Threading;
using Xunit;

namespace Libzora.Mobile.Tests;

[Collection("Mobile UI")]
public sealed class MobileUiDispatcherTests(MobileUiSession session)
{
    [Fact]
    public async Task ResultlessAsyncCallbackKeepsItsTaskPendingUntilTeardownCompletes()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        var dispatch = session.Session.Dispatch(async () =>
        {
            Assert.True(Dispatcher.UIThread.CheckAccess());
            using var operation = MobileDataCoordinator.TryBeginOperation();
            Assert.NotNull(operation);
            entered.TrySetResult();
            await release.Task;
            Assert.True(Dispatcher.UIThread.CheckAccess());
            finished = true;
        }, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(dispatch.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(finished);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var restore = await MobileDataCoordinator.BeginRestoreAsync(timeout.Token);
        Assert.NotNull(restore);
    }

    [Fact]
    public async Task ExceptionsAfterAwaitAreObservedByTheCallingTest()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.Session.Dispatch(async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("awaited callback failure");
        }, default));
        Assert.Equal("awaited callback failure", error.Message);
    }

    [Fact]
    public async Task CancellationAfterAwaitReachesTheCallerAndReleasesTheUiThread()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Session.Dispatch(async () =>
        {
            await Task.Yield();
            cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
        }));
        Assert.True(await session.Session.Dispatch(() => Dispatcher.UIThread.CheckAccess()));
    }

    [Fact]
    public async Task SyncAndAsyncResultsAreBothReturnedWithoutNestedTasks()
    {
        Assert.Equal(7, await session.Session.Dispatch(() => 7, default));
        Assert.Equal(9, await session.Session.Dispatch(async () => { await Task.Yield(); return 9; }, default));
    }
}
