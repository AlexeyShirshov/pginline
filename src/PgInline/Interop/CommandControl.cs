namespace PgInline.Interop;

/// <summary>Only this operation's callbacks may publish its native request ID.
/// Dispose registrations before another request is dispatched.</summary>
internal sealed class CommandControl : IDisposable
{
    private readonly PgCommandOptions _options;
    private readonly ulong _id;
    private readonly Action? _stopOutput;
    private readonly CancellationTokenSource? _timer;
    private readonly CancellationTokenRegistration _userRegistration, _timerRegistration;
    private int _reason; // 0 none, 1 user, 2 timeout

    internal CommandControl(ulong id, PgCommandOptions options, Action? stopOutput = null)
    {
        options.Validate();
        _options = options;
        _id = id;
        _stopOutput = stopOutput;
        _userRegistration = options.CancellationToken.UnsafeRegister(static value => ((CommandControl)value!).Signal(1), this);
        if (options.Timeout is { } timeout)
        {
            _timer = new CancellationTokenSource();
            _timerRegistration = _timer.Token.UnsafeRegister(static value => ((CommandControl)value!).Signal(2), this);
            _timer.CancelAfter(timeout);
        }
    }

    private void Signal(int reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, 0) != 0) return;
        NativeMethods.Cancel(_id);
        _stopOutput?.Invoke();
    }

    internal Exception Translate(PgSqlException error) =>
        error.SqlState == "57014" ? CancellationError(error) ?? error : error;

    internal Exception? CancellationError(Exception? inner = null) => Volatile.Read(ref _reason) switch
    {
        1 => new OperationCanceledException("PostgreSQL request cancelled.", inner, _options.CancellationToken),
        2 => new TimeoutException("PostgreSQL command timeout expired.", inner),
        _ => null
    };

    public void Dispose()
    {
        _timerRegistration.Dispose();
        _userRegistration.Dispose();
        _timer?.Dispose();
    }
}
