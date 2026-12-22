using System.Buffers.Binary;
using System.Text;

namespace PgInline.Interop;

/// <summary>Build complete frontend frames. No SQL rewriting or substitution.</summary>
internal sealed class WireRequest
{
    private const int Limit = 16 * 1024 * 1024;
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private readonly MemoryStream _stream = new();

    internal static byte[] Simple(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        var w = new WireRequest();
        int start = w.Begin('Q');
        w.CString(sql);
        w.End(start);
        return w.Finish();
    }

    internal static byte[] Query(string sql, PgParameter[] parameters, PgFormat resultFormat = PgFormat.Text)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (parameters.Length > ushort.MaxValue) throw new ArgumentException("Too many PostgreSQL parameters.", nameof(parameters));
        var types = new uint[parameters.Length];
        for (int i = 0; i < parameters.Length; ++i)
        {
            ArgumentNullException.ThrowIfNull(parameters[i]);
            types[i] = parameters[i].TypeOid;
        }
        var w = new WireRequest();
        w.Parse("", sql, types);
        w.BindValues("", parameters, resultFormat);
        w.ExecutePortal();
        return w.Sync();
    }

    internal static byte[] Prepare(string name, string sql, uint[] types)
    {
        ArgumentNullException.ThrowIfNull(types);
        var w = new WireRequest();
        w.Parse(name, sql, types);
        w.Describe('S', name);
        return w.Sync();
    }

    internal static byte[] Bind(string name, PgParameter[] parameters, PgFormat resultFormat = PgFormat.Text)
    {
        var w = new WireRequest();
        w.BindValues(name, parameters, resultFormat);
        w.ExecutePortal();
        return w.Sync();
    }

    internal static byte[] Close(string name)
    {
        var w = new WireRequest();
        int start = w.Begin('C');
        w.Byte((byte)'S');
        w.CString(name);
        w.End(start);
        return w.Sync();
    }

    private void Parse(string name, string sql, uint[] types)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        int start = Begin('P');
        CString(name);
        CString(sql);
        Count(types.Length);
        foreach (uint oid in types) UInt32(oid);
        End(start);
    }

    private void BindValues(string name, PgParameter[] parameters, PgFormat resultFormat)
    {
        if (resultFormat is not (PgFormat.Text or PgFormat.Binary))
            throw new ArgumentOutOfRangeException(nameof(resultFormat));
        int start = Begin('B');
        CString(""); // unnamed portal; a complete Execute consumes it
        CString(name);
        Count(parameters.Length);
        foreach (var parameter in parameters)
        {
            ArgumentNullException.ThrowIfNull(parameter);
            Count((int)parameter.Format);
        }
        Count(parameters.Length);
        foreach (var parameter in parameters)
        {
            var bytes = parameter.Payload;
            if (bytes is null)
                UInt32(uint.MaxValue);
            else
            {
                UInt32((uint)bytes.Length);
                Write(bytes);
            }
        }
        // Result format codes: zero codes mean text for every column (the default,
        // including unknown OIDs). One code applies to every column, which is the
        // only binary request this layer can express before execution: the column
        // list and types are not known until the server describes the portal.
        // A mixed query therefore delivers binary fields for every column; columns
        // without a binary decoder refuse explicitly when read.
        if (resultFormat == PgFormat.Binary)
        {
            Count(1);
            Count((int)PgFormat.Binary);
        }
        else Count(0);
        End(start);
    }

    private void Describe(char kind, string name)
    {
        int start = Begin('D');
        Byte((byte)kind);
        CString(name);
        End(start);
    }

    private void ExecutePortal()
    {
        Describe('P', "");
        int start = Begin('E');
        CString("");
        UInt32(0); // all rows, bounded by the native response cap
        End(start);
    }

    private byte[] Sync()
    {
        int start = Begin('S');
        End(start);
        return Finish();
    }

    private byte[] Finish() => _stream.ToArray();

    private int Begin(char type)
    {
        Byte((byte)type);
        int start = checked((int)_stream.Position);
        UInt32(0);
        return start;
    }

    private void End(int start) =>
        BinaryPrimitives.WriteInt32BigEndian(_stream.GetBuffer().AsSpan(start, 4), checked((int)_stream.Position - start));

    private void Ensure(int count)
    {
        if (count < 0 || count > Limit - _stream.Position)
            throw new ArgumentException("PostgreSQL request exceeds the native 16 MiB limit.");
    }

    private void Byte(byte value)
    {
        Ensure(1);
        _stream.WriteByte(value);
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        Ensure(bytes.Length);
        _stream.Write(bytes);
    }

    private void Count(int count)
    {
        if ((uint)count > ushort.MaxValue) throw new ArgumentException("Too many PostgreSQL parameters.");
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)count);
        Write(bytes);
    }

    private void UInt32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        Write(bytes);
    }

    private void CString(string value)
    {
        if (value.Contains('\0')) throw new ArgumentException("PostgreSQL strings cannot contain NUL.", nameof(value));
        int size = s_utf8.GetByteCount(value);
        Ensure(checked(size + 1));
        Write(s_utf8.GetBytes(value));
        Byte(0);
    }
}
