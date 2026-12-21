using Libzora.Mobile;
using UIKit;

namespace Libzora.iOSHead;

/// <summary>Lets a pending reader save finish when iOS backgrounds the app.</summary>
internal sealed class IOSBackgroundWork : IMobileBackgroundWork
{
    public void Run(Func<Task> work)
    {
        var application = UIApplication.SharedApplication;
        nint taskId = UIApplication.BackgroundTaskInvalid;
        void End()
        {
            var current = Interlocked.Exchange(ref taskId, UIApplication.BackgroundTaskInvalid);
            if (current != UIApplication.BackgroundTaskInvalid)
                application.EndBackgroundTask(current);
        }

        taskId = application.BeginBackgroundTask("Save reading progress", End);
        _ = RunAsync();

        async Task RunAsync()
        {
            try { await work(); }
            finally { End(); }
        }
    }

    /// <summary>Keep a user-initiated transfer alive while the app moves to the background.</summary>
    internal sealed class SyncLease : IDisposable
    {
        private readonly CancellationTokenSource _lifetime;
        private nint _task = UIApplication.BackgroundTaskInvalid;

        internal SyncLease(CancellationToken token)
        {
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            _task = UIApplication.SharedApplication.BeginBackgroundTask("Sync library", Expire);
        }

        internal CancellationToken Token => _lifetime.Token;
        internal bool Expired { get; private set; }

        private void Expire()
        {
            Expired = true;
            try { _lifetime.Cancel(); }
            finally { End(); }
        }

        private void End()
        {
            var task = Interlocked.Exchange(ref _task, UIApplication.BackgroundTaskInvalid);
            if (task != UIApplication.BackgroundTaskInvalid)
                UIApplication.SharedApplication.EndBackgroundTask(task);
        }

        public void Dispose()
        {
            End();
            _lifetime.Dispose();
        }
    }
}
