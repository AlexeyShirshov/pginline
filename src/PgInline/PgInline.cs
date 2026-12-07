using System.Buffers.Binary;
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

    public unsafe PgResult Query(string sql)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed)
                throw new InvalidOperationException("PostgreSQL engine is poisoned. Restart the host process.");
            ArgumentException.ThrowIfNullOrWhiteSpace(sql);
            if (sql.Contains('\0'))
                throw new ArgumentException("SQL must not contain NUL characters.", nameof(sql));

            int byteCount = Encoding.UTF8.GetByteCount(sql);
            if (byteCount > 16 * 1024 * 1024 - 6)
                throw new ArgumentException("SQL request exceeds the native 16 MiB limit.", nameof(sql));
            var packet = new byte[checked(byteCount + 6)];
            packet[0] = (byte)'Q';
            BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(1), packet.Length - 1);
            Encoding.UTF8.GetBytes(sql.AsSpan(), packet.AsSpan(5));

            fixed (byte* input = packet)
            {
                int rc = NativeMethods.Exchange(input, (nuint)packet.Length, out var output);
                try
                {
                    if (rc != 0 && rc != 1)
                        _failed = true;
                    CheckStatus(rc, output, "Native PostgreSQL request failed");
                    return WireResult.Parse(new ReadOnlySpan<byte>(output.Data, checked((int)output.Length)));
                }
                finally
                {
                    NativeMethods.Free(output.Data);
                }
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
