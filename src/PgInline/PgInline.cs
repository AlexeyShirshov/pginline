using System.Runtime.InteropServices;
using System.Text;
using PgInline.Interop;

namespace PgInline;

/// <summary>Experimental embedded PostgreSQL session. All synchronous operations
/// are serialized onto one private native worker, regardless of calling thread.</summary>
/// <remarks>Linux x64/glibc, one engine lifetime and one session per process.
/// A transaction belongs to this shared session, not a calling thread. Native
/// faults and unreviewed extensions remain unsafe. Do not use in production.</remarks>
public sealed class PgInline : IDisposable
{
    private static readonly object s_openGate = new();
    private static bool s_started;
    private readonly object _gate = new();
    private bool _disposed;
    private bool _failed;
    private long _nextStatement;

    private PgInline() { }

    public static unsafe PgInline Open(string dataDirectory, string? runtimeDirectory = null)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("PgInline currently targets Linux x64/glibc.");

        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        if (dataDirectory.Contains('\0'))
            throw new ArgumentException("Data directory contains a NUL character.", nameof(dataDirectory));
        var dataPath = Path.GetFullPath(dataDirectory);

        lock (s_openGate)
        {
            if (s_started)
                throw new InvalidOperationException("Only one engine lifetime per process is supported. Restart the host to reopen.");

            if (NativeMethods.AbiVersion() != RuntimePackage.Abi || NativeMethods.BufferSize() != sizeof(NativeBuffer))
                throw new InvalidOperationException($"Incompatible PgInline native ABI; version {RuntimePackage.Abi} is required.");

            var runtimePath = RuntimePackage.Resolve(runtimeDirectory);
            ClusterBootstrap.EnsureInitialized(dataPath, runtimePath);
            // Argument/preparation failures do not consume the native lifetime.
            // Once native startup is attempted, stale backend globals cannot be reused.
            s_started = true;
            var db = new PgInline();
            int rc = NativeMethods.Open(dataPath, runtimePath, out var output);
            try
            {
                CheckStatus(rc, output, "Native PostgreSQL startup failed");
            }
            finally
            {
                NativeMethods.Free(output.Data);
            }
            return db;
        }
    }

    public void Execute(string sql) => _ = Query(sql);

    public void Execute(string sql, params PgParameter[] parameters) => _ = Query(sql, parameters);

    /// <summary>One simple-query exchange; preserves the original text-row API.</summary>
    public PgResult Query(string sql)
    {
        lock (_gate)
        {
            EnsureUsable();
            return Exchange(WireRequest.Simple(sql), ReplyKind.Query).Result;
        }
    }

    /// <summary>Parse, bind, describe and execute one statement using native positional parameters.</summary>
    public PgResult Query(string sql, params PgParameter[] parameters)
    {
        lock (_gate)
        {
            EnsureUsable();
            return Exchange(WireRequest.Query(sql, parameters), ReplyKind.Query).Result;
        }
    }

    /// <summary>Return the affected-row count for a DML command, or null if not supplied.</summary>
    public long? ExecuteNonQuery(string sql, params PgParameter[] parameters) =>
        Query(sql, parameters).AffectedRows;

    public T Scalar<T>(string sql, params PgParameter[] parameters) =>
        Query(sql, parameters).Get<T>(0, 0);

    /// <summary>Prepare a named, session-owned PostgreSQL statement. Empty types
    /// let PostgreSQL infer all parameter types; Unknown (OID 0) allows individual inference.</summary>
    public PgPreparedStatement Prepare(string sql, params PgType[] parameterTypes)
    {
        ArgumentNullException.ThrowIfNull(parameterTypes);
        return PrepareWithOids(sql, Array.ConvertAll(parameterTypes, static t => (uint)t));
    }

    public PgPreparedStatement PrepareWithOids(string sql, params uint[] parameterTypeOids)
    {
        lock (_gate)
        {
            EnsureUsable();
            string name = "pginline_" + checked(++_nextStatement).ToString(System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                var reply = Exchange(WireRequest.Prepare(name, sql, parameterTypeOids), ReplyKind.Prepare);
                return new PgPreparedStatement(this, name, reply.ParameterOids!);
            }
            catch (PgSqlException)
            {
                // Parse might have registered a name before Describe failed.
                // PostgreSQL Close of a missing statement is also harmless.
                _ = Exchange(WireRequest.Close(name), ReplyKind.Close);
                throw;
            }
        }
    }

    internal PgResult ExecutePrepared(string name, uint[] types, PgParameter[] parameters)
    {
        lock (_gate)
        {
            EnsureUsable();
            ArgumentNullException.ThrowIfNull(parameters);
            if (types.Length != parameters.Length)
                throw new ArgumentException("Incorrect prepared parameter count.", nameof(parameters));
            for (int i = 0; i < parameters.Length; ++i)
            {
                ArgumentNullException.ThrowIfNull(parameters[i]);
                if (parameters[i].TypeOid != 0 && parameters[i].TypeOid != types[i])
                    throw new ArgumentException($"Parameter {i + 1} expects PostgreSQL OID {types[i]}.", nameof(parameters));
            }
            return Exchange(WireRequest.Bind(name, parameters), ReplyKind.Query).Result;
        }
    }

    internal void ClosePrepared(string name)
    {
        lock (_gate)
        {
            // Disposing a statement after its owning session is safe.
            if (!_disposed && !_failed)
                _ = Exchange(WireRequest.Close(name), ReplyKind.Close);
        }
    }

    private void EnsureUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed)
            throw new InvalidOperationException("PostgreSQL engine is poisoned. Restart the host process.");
    }

    private unsafe WireReply Exchange(byte[] packet, ReplyKind kind)
    {
        fixed (byte* input = packet)
        {
            int rc = NativeMethods.Exchange(input, (nuint)packet.Length, out var output);
            try
            {
                if (rc != 0 && rc != 1)
                    _failed = true;
                CheckStatus(rc, output, "Native PostgreSQL request failed");
                try
                {
                    return WireResult.Parse(new ReadOnlySpan<byte>(output.Data, checked((int)output.Length)), kind);
                }
                catch (InvalidDataException)
                {
                    _failed = true;
                    throw;
                }
            }
            finally
            {
                NativeMethods.Free(output.Data);
            }
        }
    }

    /// <summary>Wait for an executing request and close the one native lifetime.
    /// Queued callers that arrive after disposal receive ObjectDisposedException.</summary>
    public unsafe void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            int rc = NativeMethods.Close(out var output);
            try
            {
                CheckStatus(rc, output, "Native PostgreSQL shutdown failed");
            }
            finally
            {
                NativeMethods.Free(output.Data);
            }
        }
    }

    internal static unsafe void CheckStatus(int status, NativeBuffer output, string fallback)
    {
        if (status == 0)
            return;
        string diagnostic = output.Data == null || output.Length == 0
            ? fallback
            : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(output.Data, checked((int)output.Length)));
        throw new PgNativeException(status, $"{diagnostic} (native status {status}).");
    }
}
