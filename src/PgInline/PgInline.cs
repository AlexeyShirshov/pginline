using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using PgInline.Interop;

namespace PgInline;

/// <summary>Experimental single-engine, thread-affine embedded PostgreSQL session.</summary>
/// <remarks>Only a preinitialized Linux x64 database is supported by this proof of concept.
/// The PostgreSQL engine modifies process-global state. Do not use in production.</remarks>
public sealed class PgInline : IDisposable
{
    private static int s_started;
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private bool _disposed;

    private PgInline() { }

    public static PgInline Open(string dataDirectory, string? runtimeDirectory = null)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The initial engine experiment targets Linux x64.");

        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var dataPath = Path.GetFullPath(dataDirectory);
        var runtime = runtimeDirectory ?? Environment.GetEnvironmentVariable("PGINLINE_RUNTIME_PATH")
            ?? throw new InvalidOperationException("Set PGINLINE_RUNTIME_PATH to the extracted PostgreSQL runtime.");
        var runtimePath = Path.GetFullPath(runtime);

        if (!File.Exists(Path.Combine(dataPath, "PG_VERSION")))
            throw new InvalidOperationException("The proof of concept requires a database initialized with the matching initdb.");
        if (!File.Exists(Path.Combine(runtimePath, "bin", "postgres")))
            throw new InvalidOperationException("The PostgreSQL runtime is incomplete.");

        if (Interlocked.Exchange(ref s_started, 1) != 0)
            throw new InvalidOperationException("Only one engine lifetime per process is supported.");

        var db = new PgInline();
        int rc = NativeMethods.Open(dataPath, runtimePath);
        if (rc != 0)
            throw new InvalidOperationException($"Native PostgreSQL startup failed (status {rc}). Restart the host process.");
        return db;
    }

    public void Execute(string sql) => _ = Query(sql);

    public unsafe PgResult Query(string sql)
    {
        CheckThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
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
            int rc = NativeMethods.Exchange(input, (nuint)packet.Length, out byte* output, out nuint size);
            if (rc != 0)
                throw new InvalidOperationException($"Native PostgreSQL transport failed (status {rc}). Restart the host process.");
            return WireResult.Parse(new ReadOnlySpan<byte>(output, checked((int)size)));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        CheckThread();
        _disposed = true;
        int rc = NativeMethods.Close();
        if (rc != 0)
            throw new InvalidOperationException($"Native PostgreSQL shutdown failed (status {rc}).");
    }

    private void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("The experimental engine must be used on its opening thread.");
    }
}
