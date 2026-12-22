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

    /// <summary>Managed mirror of the native spawn-child gate
    /// (`spawn_prototype_enabled` in postgres_bridge.c): the child
    /// transport exists only when PGINLINE_SPAWN_CHILD_PROTOTYPE is
    /// exactly "1". The native bridge re-checks the same gate per call.</summary>
    internal static bool SpawnChildPrototypeEnabled =>
        string.Equals(Environment.GetEnvironmentVariable("PGINLINE_SPAWN_CHILD_PROTOTYPE"), "1", StringComparison.Ordinal);

    /// <summary>Reject a non-default session operation before any native
    /// call when the child transport gate is off. Never falls back to
    /// the default session (#88 S5-C5 no-fake gating).</summary>
    internal static void ValidateChildTransportGate()
    {
        if (!SpawnChildPrototypeEnabled)
            throw new InvalidOperationException(
                "Independent sessions require the gated child transport (PGINLINE_SPAWN_CHILD_PROTOTYPE=1); the operation was rejected before any native call instead of falling back to the default session.");
    }

    public bool Equals(SessionHandle other) => Value == other.Value;

    public override bool Equals(object? obj) => obj is SessionHandle other && Equals(other);

    public override int GetHashCode() => Value.GetHashCode();

    public static bool operator ==(SessionHandle left, SessionHandle right) => left.Value == right.Value;

    public static bool operator !=(SessionHandle left, SessionHandle right) => left.Value != right.Value;
}
