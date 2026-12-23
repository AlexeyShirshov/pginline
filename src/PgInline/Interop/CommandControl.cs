namespace PgInline.Interop;

/// <summary>Only this operation's callbacks may publish its native request ID.
/// Dispose registrations before another request is dispatched.</summary>
internal sealed class CommandControl : IDisposable
{
    private readonly PgCommandOptions _options;
    private readonly ulong _id;
    private readonly SessionHandle _session;
    private readonly Action? _stopOutput;
    private readonly Action<ulong, ulong>? _cancelSink;
    private readonly CancellationTokenSource? _timer;
    private readonly CancellationTokenRegistration _userRegistration, _timerRegistration;
    private int _reason; // 0 none, 1 user, 2 timeout

    internal CommandControl(ulong id, PgCommandOptions options, Action? stopOutput = null,
        SessionHandle session = default)
        : this(id, options, stopOutput, session, sessionPrevalidated: false, cancelSink: null)
    {
    }

    /// <summary>Session path (#88 S5): the caller has already validated
    /// the handle (pool allocation + child-transport gate) before any
    /// registration can publish a cancel, so the default-only guard is
    /// skipped here; the cancel still routes strictly by this handle.
    /// <paramref name="cancelSink"/> is the internal managed seam for
    /// unit tests without a live engine (records the routed cancel
    /// instead of calling native); production passes null.</summary>
    internal CommandControl(ulong id, PgCommandOptions options, Action? stopOutput,
        SessionHandle session, bool sessionPrevalidated, Action<ulong, ulong>? cancelSink = null)
    {
        // Reject a non-default session before any registration can publish
        // a cancel: a foreign cancel must never reach the default session.
        // The prevalidated session path instead proves allocation+gate at
        // the session layer before constructing this control.
        if (!sessionPrevalidated)
            session.ValidateSupported();
        options.Validate();
        _session = session;
        _cancelSink = cancelSink;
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
        // Strictly this control's own session handle: a foreign session's
        // connection is never cancelled from here. The sink override is
        // the internal managed seam (unit tests without a live engine);
        // production always uses the native cancel with this handle.
        if (_cancelSink is not null)
            _cancelSink(_session.Value, _id);
        else
            NativeMethods.Cancel(_session.Value, _id);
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
