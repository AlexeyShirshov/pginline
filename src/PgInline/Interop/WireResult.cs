using System.Buffers.Binary;
using System.Text;

namespace PgInline.Interop;

internal enum ReplyKind { Query, Prepare, Close }
internal sealed record WireReply(PgResult Result, uint[]? ParameterOids, PgTransactionState State, PgSqlException? Error);

internal static class WireResult
{
    internal static WireReply Parse(ReadOnlySpan<byte> response, ReplyKind expected) =>
        Parse(response, expected, PgFormat.Text);

    // The two-argument Parse above keeps the historical text-only contract: a
    // binary-format field is rejected there exactly as before. Callers that
    // requested binary results pass PgFormat.Binary and binary payloads are
    // carried through to the binary decoders instead of hitting the text gate.
    internal static WireReply Parse(ReadOnlySpan<byte> response, ReplyKind expected, PgFormat resultFormat)
    {
        if (resultFormat is not (PgFormat.Text or PgFormat.Binary))
            throw new ArgumentOutOfRangeException(nameof(resultFormat));
        bool binaryResults = resultFormat == PgFormat.Binary;
        List<PgField>? fields = null;
        var rows = new List<string?[]>();
        List<byte[]?[]>? binaryRows = null;
        PgSqlException? error = null;
        uint[]? parameterOids = null;
        string commandTag = "";
        bool completed = false, ready = false, parsed = false, closed = false;
        PgTransactionState state = PgTransactionState.Unavailable;
        int offset = 0;
        while (offset < response.Length)
        {
            if (ready || response.Length - offset < 5)
                throw new InvalidDataException("Unexpected or truncated PostgreSQL message.");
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
                    if (fields is not null)
                        throw new NotSupportedException("Multiple row sets are not supported.");
                    fields = new List<PgField>(ReadFields(body, binaryResults));
                    if (binaryResults && fields.Exists(static f => f.Format == PgFormat.Binary))
                        binaryRows = [];
                    break;
                case 'D':
                    if (fields is null)
                        throw new InvalidDataException("DataRow without RowDescription.");
                    if (binaryRows is not null)
                    {
                        var (values, binaries) = ReadRowValues(body, fields);
                        rows.Add(values);
                        binaryRows.Add(binaries);
                    }
                    else rows.Add(ReadRow(body, fields.Count));
                    break;
                case 't':
                    if (parameterOids is not null)
                        throw new InvalidDataException("Duplicate ParameterDescription.");
                    parameterOids = new uint[ReadUInt16(body, ref pos)];
                    for (int i = 0; i < parameterOids.Length; ++i)
                        parameterOids[i] = unchecked((uint)ReadInt32(body, ref pos));
                    End(body, pos);
                    break;
                case '1':
                    End(body, 0);
                    parsed = true;
                    break;
                case '3':
                    End(body, 0);
                    closed = true;
                    break;
                case '2':
                case 'n':
                    End(body, 0);
                    break;
                case 'E':
                    error = ReadError(body);
                    break;
                case 'C':
                    commandTag = ReadCString(body, ref pos);
                    End(body, pos);
                    completed = true;
                    break;
                case 'I':
                    End(body, 0);
                    completed = true;
                    break;
                case 'Z':
                    if (body.Length != 1 || (body[0] != (byte)'I' && body[0] != (byte)'T' && body[0] != (byte)'E'))
                        throw new InvalidDataException("Invalid ReadyForQuery message.");
                    ready = true;
                    state = (PgTransactionState)body[0];
                    break;
            }
        }

        if (!ready) throw new InvalidDataException("The PostgreSQL response did not reach ReadyForQuery.");
        if (error is null && (expected == ReplyKind.Query && !completed ||
            expected == ReplyKind.Prepare && (!parsed || parameterOids is null) ||
            expected == ReplyKind.Close && !closed))
            throw new InvalidDataException("The PostgreSQL response is incomplete.");
        var metadata = fields?.ToArray() ?? Array.Empty<PgField>();
        return new WireReply(new PgResult(Array.ConvertAll(metadata, static f => f.Name), rows)
        {
            Fields = metadata,
            CommandTag = commandTag,
            BinaryRows = binaryRows?.ToArray()
        }, parameterOids, state, error);
    }

    internal static PgField[] ReadFields(ReadOnlySpan<byte> body) => ReadFields(body, allowBinary: false);

    internal static PgField[] ReadFields(ReadOnlySpan<byte> body, bool allowBinary)
    {
        int pos = 0;
        var fields = new PgField[ReadUInt16(body, ref pos)];
        for (int i = 0; i < fields.Length; ++i)
        {
            string name = ReadCString(body, ref pos);
            uint table = unchecked((uint)ReadInt32(body, ref pos));
            short attribute = unchecked((short)ReadUInt16(body, ref pos));
            uint oid = unchecked((uint)ReadInt32(body, ref pos));
            short size = unchecked((short)ReadUInt16(body, ref pos));
            int modifier = ReadInt32(body, ref pos);
            var format = (PgFormat)ReadUInt16(body, ref pos);
            if (!allowBinary && format != PgFormat.Text)
                throw new InvalidDataException("Unexpected binary result format.");
            if (allowBinary && format is not (PgFormat.Text or PgFormat.Binary))
                throw new InvalidDataException("Invalid result format code.");
            fields[i] = new PgField(name, oid, table, attribute, size, modifier, format);
        }
        End(body, pos);
        return fields;
    }

    internal static string?[] ReadRow(ReadOnlySpan<byte> body, int fieldCount)
    {
        int pos = 0;
        int n = ReadUInt16(body, ref pos);
        if (fieldCount != n)
            throw new InvalidDataException("DataRow does not match RowDescription.");
        var values = new string?[n];
        for (int i = 0; i < n; ++i)
        {
            int size = ReadInt32(body, ref pos);
            if (size == -1) continue;
            if (size < 0 || size > body.Length - pos)
                throw new InvalidDataException("Invalid field length.");
            values[i] = Encoding.UTF8.GetString(body.Slice(pos, size));
            pos += size;
        }
        End(body, pos);
        return values;
    }

    // Value-carrying row read for the binary-results path: text fields decode to
    // strings exactly as ReadRow, binary fields keep their raw payload bytes.
    // A null entry in either array is SQL NULL for that field (distinguish a
    // binary NULL from a text-field slot through PgField.Format).
    internal static (string?[] Values, byte[]?[] BinaryValues) ReadRowValues(ReadOnlySpan<byte> body, IReadOnlyList<PgField> fields)
    {
        int pos = 0;
        int n = ReadUInt16(body, ref pos);
        if (fields.Count != n)
            throw new InvalidDataException("DataRow does not match RowDescription.");
        var values = new string?[n];
        var binaries = new byte[]?[n];
        for (int i = 0; i < n; ++i)
        {
            int size = ReadInt32(body, ref pos);
            if (size == -1) continue;
            if (size < 0 || size > body.Length - pos)
                throw new InvalidDataException("Invalid field length.");
            var payload = body.Slice(pos, size);
            if (fields[i].Format == PgFormat.Binary)
                binaries[i] = payload.ToArray();
            else
                values[i] = Encoding.UTF8.GetString(payload);
            pos += size;
        }
        End(body, pos);
        return (values, binaries);
    }

    internal static string ReadCommandTag(ReadOnlySpan<byte> body)
    {
        int pos = 0;
        string tag = ReadCString(body, ref pos);
        End(body, pos);
        return tag;
    }

    private static void End(ReadOnlySpan<byte> body, int pos)
    {
        if (body.Length != pos) throw new InvalidDataException("Unexpected trailing PostgreSQL message bytes.");
    }

    internal static PgSqlException ReadError(ReadOnlySpan<byte> body)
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
        if (end < 0) throw new InvalidDataException("Unterminated PostgreSQL string.");
        var result = Encoding.UTF8.GetString(body.Slice(pos, end));
        pos += end + 1;
        return result;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> body, ref int pos)
    {
        if (body.Length - pos < 2) throw new InvalidDataException("Truncated PostgreSQL integer.");
        ushort result = BinaryPrimitives.ReadUInt16BigEndian(body[pos..]);
        pos += 2;
        return result;
    }

    private static int ReadInt32(ReadOnlySpan<byte> body, ref int pos)
    {
        if (body.Length - pos < 4) throw new InvalidDataException("Truncated PostgreSQL integer.");
        int result = BinaryPrimitives.ReadInt32BigEndian(body[pos..]);
        pos += 4;
        return result;
    }
}
