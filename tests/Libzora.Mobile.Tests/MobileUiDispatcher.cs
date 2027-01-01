using Avalonia.Headless;

namespace Libzora.Mobile.Tests;

/// <summary>
/// Await-safe overloads for every mobile UI test. Avalonia's dispatcher lacks
/// Func&lt;Task&gt;; a result-less async lambda can bind to Action or Func&lt;Task&gt;
/// as its synchronous generic result, completing the test before its callback.
/// Always hand asynchronous work to Avalonia's explicitly awaited generic API.
/// </summary>
public sealed class MobileUiDispatcher(HeadlessUnitTestSession session) : IDisposable
{
    public Task Dispatch(Action action, CancellationToken token = default) => session.Dispatch(action, token);

    public Task Dispatch(Func<Task> action, CancellationToken token = default) =>
        session.Dispatch(async () => { await action(); return true; }, token);

    public Task<T> Dispatch<T>(Func<T> action, CancellationToken token = default) => session.Dispatch(action, token);

    public Task<T> Dispatch<T>(Func<Task<T>> action, CancellationToken token = default) => session.Dispatch(action, token);

    public void Dispose() => session.Dispose();
}
