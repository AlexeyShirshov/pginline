namespace PgInline;

/// <summary>Cancellation covers queueing and execution. Timeout starts when
/// dispatched, not while waiting in the FIFO. Both are cooperative.</summary>
public readonly record struct PgCommandOptions(CancellationToken CancellationToken = default, TimeSpan? Timeout = null)
{
    /// <summary>Wire format requested for result columns. <see cref="PgFormat.Text"/>
    /// (the default) preserves the historical behavior. <see cref="PgFormat.Binary"/>
    /// asks the server for binary-format result fields; only the types with a binary
    /// decoder (the scalar, temporal and vector codecs) can then be read, other types
    /// refuse explicitly when read instead of silently returning text-decoded values.</summary>
    public PgFormat ResultFormat { get; init; } = PgFormat.Text;

    internal void Validate()
    {
        if (Timeout is { } timeout && (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Specify a positive finite timeout within the timer range.");
        if (ResultFormat is not (PgFormat.Text or PgFormat.Binary))
            throw new ArgumentOutOfRangeException(nameof(ResultFormat), "Specify a defined PostgreSQL result format.");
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
