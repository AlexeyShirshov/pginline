namespace PgInline;

/// <summary>Cancellation covers queueing and execution. Timeout starts when
/// dispatched, not while waiting in the FIFO. Both are cooperative.</summary>
public readonly record struct PgCommandOptions(CancellationToken CancellationToken = default, TimeSpan? Timeout = null)
{
    internal void Validate()
    {
        if (Timeout is { } timeout && (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Specify a positive finite timeout within the timer range.");
    }
}

public enum PgTransactionState : byte
{
    Unavailable = 0,
    Idle = (byte)'I',
    Active = (byte)'T',
    Failed = (byte)'E'
}

public enum PgIsolationLevel
{
    ReadUncommitted,
    ReadCommitted,
    RepeatableRead,
    Serializable
}
