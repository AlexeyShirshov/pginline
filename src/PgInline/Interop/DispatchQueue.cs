using System.Collections.Concurrent;

namespace PgInline.Interop;

/// <summary>One blocking interop caller, not one ThreadPool work item per SQL
/// command. All public sync/async operations use the same FIFO.</summary>
internal sealed class DispatchQueue
{
    private readonly BlockingCollection<IJob> _jobs = new();
    private readonly Thread _thread;

    internal DispatchQueue()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "PgInline dispatch" };
        _thread.Start();
    }

    internal Task<T> Enqueue<T>(Func<T> action, CancellationToken token = default)
    {
        var job = new Job<T>(action, token);
        _jobs.Add(job);
        return job.Task;
    }

    internal bool IsDispatcherThread => Thread.CurrentThread == _thread;

    internal void Complete() => _jobs.CompleteAdding();

    private void Run()
    {
        foreach (var job in _jobs.GetConsumingEnumerable())
            job.Run();
        _jobs.Dispose();
    }

    private interface IJob { void Run(); }

    private sealed class Job<T> : IJob
    {
        private readonly Func<T> _action;
        private readonly CancellationToken _token;
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration _registration;
        private int _state; // 0 queued, 1 running, 2 cancelled before dispatch

        internal Job(Func<T> action, CancellationToken token)
        {
            _action = action;
            _token = token;
            _registration = token.UnsafeRegister(static value => ((Job<T>)value!).CancelQueued(), this);
        }

        internal Task<T> Task => _completion.Task;

        private void CancelQueued()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) == 0)
                _completion.TrySetCanceled(_token);
        }

        public void Run()
        {
            bool run = Interlocked.CompareExchange(ref _state, 1, 0) == 0;
            _registration.Dispose();
            if (!run) return;
            try
            {
                _token.ThrowIfCancellationRequested();
                _completion.TrySetResult(_action());
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
            {
                _completion.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex) { _completion.TrySetException(ex); }
        }
    }
}
