using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using PgInline.Interop;

namespace PgInline;

/// <summary>Experimental single-engine, thread-affine embedded PostgreSQL session.</summary>
/// <remarks>Only a preinitialized Linux x64 database is supported by this proof of concept.
/// The engine runs on a private Linux native worker. Native faults and unreviewed extensions remain unsafe. Do not use in production.</remarks>
public sealed class PgInline : IDisposable
{
    private static int s_started;
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private bool _disposed;
    private bool _failed;

    private PgInline() { }

    public static unsafe PgInline Open(string dataDirectory, string? runtimeDirectory = null)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The initial engine experiment targets Linux x64.");

        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        if (dataDirectory.Contains('\0'))
            throw new ArgumentException("Data directory contains a NUL character.", nameof(dataDirectory));
        var dataPath = Path.GetFullPath(dataDirectory);
        var runtime = runtimeDirectory ?? Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH")
            ?? throw new InvalidOperationException("Set PGINLINE_RUNTIME_PATH to the extracted PostgreSQL runtime.");
        if (runtime.Contains('\0'))
            throw new ArgumentException("Runtime directory contains a NUL character.", nameof(runtimeDirectory));
        var runtimePath = Path.GetFullPath(runtime);

        if (NativeMethods.AbiVersion() != 2 || NativeMethods.BufferSize() != sizeof(NativeBuffer))
            throw new InvalidOperationException("Incompatible PgInline native ABI; version 2 is required.");

        if (!File.Exists(Path.Combine(dataPath, "PG_VERSION")))
            throw new InvalidOperationException("The proof of concept requires a database initialized with the matching initdb.");
        if (!File.Exists(Path.Combine(runtimePath, "bin", "postgres")))
            throw new InvalidOperationException("The PostgreSQL runtime is incomplete.");

        if (Interlocked.Exchange(ref s_started, 1) != 0)
            throw new InvalidOperationException("Only one engine lifetime per process is supported.");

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

    public void Execute(string sql) => _ = Query(sql);

    public unsafe PgResult Query(string sql)
    {
        CheckThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed)
            throw new InvalidOperationException("PostgreSQL engine is poisoned. Restart the host process.");
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        if (sql.Contains('\0'))
            throw new ArgumentException("SQL must not contain NUL characters.", nameof(sql));

        int byteCount = Encoding.UTF8.GetByteCount(sql);
        var packet = new byte[checked(byteCount + 6)];
        packet[0] = (byte)'Q';
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(1), packet.Length - 1);
        Encoding.UTF8.GetBytes(sql.AsSpan(), packet.AsSpan(5));

        fixed (byte* input = packet)
        {
            int rc = NativeMethods.Exchange(input, (nuint)packet.Length, out var output);
            try
            {
                if (rc != 0)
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

    public unsafe void Dispose()
    {
        if (_disposed)
            return;
        CheckThread();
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

    private static unsafe void CheckStatus(int status, NativeBuffer output, string fallback)
    {
        if (status == 0)
            return;
        string diagnostic = output.Data == null || output.Length == 0
            ? fallback
            : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(output.Data, checked((int)output.Length)));
        throw new PgNativeException(status, $"{diagnostic} (native status {status}).");
    }

    private void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("The experimental engine must be used on its opening thread.");
    }
}
