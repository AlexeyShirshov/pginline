using System.Buffers.Binary;
using System.Text;

namespace PgInline.Interop;

internal static class WireResult
{
    internal static PgResult Parse(ReadOnlySpan<byte> response)
    {
        List<string>? columns = null;
        var rows = new List<string?[]>();
        PgSqlException? error = null;
        bool completed = false, ready = false;
        int offset = 0;
        while (offset < response.Length)
        {
            if (response.Length - offset < 5)
                throw new InvalidDataException("Truncated PostgreSQL message.");
            byte kind = response[offset];
            int length = BinaryPrimitives.ReadInt32BigEndian(response.Slice(offset + 1, 4));
            if (length < 4 || length > response.Length - offset - 1)
                throw new InvalidDataException("Invalid PostgreSQL message length.");
            var body = response.Slice(offset + 5, length - 4);
            offset += 1 + length;
            int pos = 0;
            switch ((char)kind)
            {
                case 'T':
                    if (columns is not null)
                        throw new NotSupportedException("Multiple row sets are not supported.");
                    columns = new List<string>();
                    int count = ReadUInt16(body, ref pos);
                    for (int i = 0; i < count; ++i)
                    {
                        columns.Add(ReadCString(body, ref pos));
                        // Remaining RowDescription metadata: table, attribute,
                        // type OID, size, modifier and format.
                        if (body.Length - pos < 18)
                            throw new InvalidDataException("Truncated column metadata.");
                        pos += 18;
                    }
                    break;
                case 'D':
                    int n = ReadUInt16(body, ref pos);
                    if (columns is null || columns.Count != n)
                        throw new InvalidDataException("DataRow does not match RowDescription.");
                    var values = new string?[n];
                    for (int i = 0; i < n; ++i)
                    {
                        int size = ReadInt32(body, ref pos);
                        if (size == -1)
                            continue;
                        if (size < 0 || size > body.Length - pos)
                            throw new InvalidDataException("Invalid field length.");
                        values[i] = Encoding.UTF8.GetString(body.Slice(pos, size));
                        pos += size;
                    }
                    rows.Add(values);
                    break;
                case 'E':
                    error = ReadError(body);
                    break;
                case 'C':
                case 'I':
                    completed = true;
                    break;
                case 'Z':
                    if (body.Length != 1 || (body[0] != (byte)'I' && body[0] != (byte)'T' && body[0] != (byte)'E'))
                        throw new InvalidDataException("Invalid ReadyForQuery message.");
                    ready = true;
                    break;
            }
        }

        if (!ready)
            throw new InvalidDataException("The PostgreSQL response did not reach ReadyForQuery.");
        if (error is not null)
            throw error;
        if (!completed)
            throw new InvalidDataException("The PostgreSQL response is incomplete.");
        return new PgResult(columns is null ? Array.Empty<string>() : columns, rows);
    }

    private static PgSqlException ReadError(ReadOnlySpan<byte> body)
    {
        var fields = new Dictionary<char, string>();
        int pos = 0;
        while (pos < body.Length && body[pos] != 0)
        {
            char field = (char)body[pos++];
            fields[field] = ReadCString(body, ref pos);
        }
        if (pos != body.Length - 1 || body[pos] != 0)
            throw new InvalidDataException("Malformed PostgreSQL error fields.");
        return new PgSqlException(fields);
    }

    private static string ReadCString(ReadOnlySpan<byte> body, ref int pos)
    {
        int end = body[pos..].IndexOf((byte)0);
        if (end < 0)
            throw new InvalidDataException("Unterminated PostgreSQL string.");
        var result = Encoding.UTF8.GetString(body.Slice(pos, end));
        pos += end + 1;
        return result;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> body, ref int pos)
    {
        if (body.Length - pos < 2)
            throw new InvalidDataException("Truncated PostgreSQL integer.");
        ushort result = BinaryPrimitives.ReadUInt16BigEndian(body[pos..]);
        pos += 2;
        return result;
    }

    private static int ReadInt32(ReadOnlySpan<byte> body, ref int pos)
    {
        if (body.Length - pos < 4)
            throw new InvalidDataException("Truncated PostgreSQL integer.");
        int result = BinaryPrimitives.ReadInt32BigEndian(body[pos..]);
        pos += 4;
        return result;
    }
}
