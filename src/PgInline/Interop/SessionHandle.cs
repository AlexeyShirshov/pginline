using System.Runtime.InteropServices;

namespace PgInline.Interop;

/// <summary>Internal native session handle (#88 S2 plumbing). Zero is the
/// default session: the only session that exists until the backend
/// construction step. A nonzero handle is carried and validated here so a
/// future construction can route it, but it is rejected before any native
/// call instead of silently falling back to the default session.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct SessionHandle : IEquatable<SessionHandle>
{
    internal ulong Value { get; }

    private SessionHandle(ulong value) => Value = value;

    internal static SessionHandle Default => default;

    internal bool IsDefault => Value == 0;

    internal static SessionHandle FromRawValue(ulong value) => new(value);

    internal void ValidateSupported()
    {
        if (!IsDefault)
            throw new NotSupportedException(
                "Non-default PgInline session handles are not supported until the independent-session construction step (#88).");
    }

    public bool Equals(SessionHandle other) => Value == other.Value;

    public override bool Equals(object? obj) => obj is SessionHandle other && Equals(other);

    public override int GetHashCode() => Value.GetHashCode();

    public static bool operator ==(SessionHandle left, SessionHandle right) => left.Value == right.Value;

    public static bool operator !=(SessionHandle left, SessionHandle right) => left.Value != right.Value;
}
