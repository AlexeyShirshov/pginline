namespace PgInline;

/// <summary>Native ABI, startup, transport or engine error.
/// A failed native engine lifetime cannot be restarted in the same process.</summary>
public sealed class PgNativeException : Exception
{
    internal PgNativeException(int status, string message) : base(message) => Status = status;

    public int Status { get; }
}
