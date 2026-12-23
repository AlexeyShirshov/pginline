using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PgInline.Interop;
using Xunit;

namespace PgInline.Tests;

/// <summary>Binary result format (issue #90 step-1): opt-in request codes, wire
/// acceptance, S_min binary round-trips through the existing PgParameter/vector
/// serialize definitions, honest refusal for remainder types, and the preserved
/// text default. Builder style mirrors WireProtocolTests.</summary>
public sealed partial class WireBinaryResultTests
{
    private static byte[] Frame(char kind, ReadOnlySpan<byte> body)
    {
        var frame = new byte[5 + body.Length];
        frame[0] = (byte)kind;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), body.Length + 4);
        body.CopyTo(frame.AsSpan(5));
        return frame;
    }

    private static byte[] CString(string value) => [.. Encoding.UTF8.GetBytes(value), 0];

    private static byte[] RowDescription(params (string Name, uint Oid, PgFormat Format)[] fields)
    {
        using var stream = new MemoryStream();
        Span<byte> u16 = stackalloc byte[2];
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)fields.Length);
        stream.Write(u16);
        foreach (var (name, oid, format) in fields)
        {
            stream.Write(CString(name));
            BinaryPrimitives.WriteInt32BigEndian(u32, 0);
            stream.Write(u32);
            BinaryPrimitives.WriteUInt16BigEndian(u16, 0);
            stream.Write(u16);
            BinaryPrimitives.WriteUInt32BigEndian(u32, oid);
            stream.Write(u32);
            BinaryPrimitives.WriteUInt16BigEndian(u16, 0xFFFF);
            stream.Write(u16);
            BinaryPrimitives.WriteInt32BigEndian(u32, -1);
            stream.Write(u32);
            BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)format);
            stream.Write(u16);
        }
        return stream.ToArray();
    }

    private static byte[] DataRowBytes(params byte[]?[] values)
    {
        using var stream = new MemoryStream();
        Span<byte> u16 = stackalloc byte[2];
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)values.Length);
        stream.Write(u16);
        foreach (var value in values)
        {
            if (value is null)
            {
                BinaryPrimitives.WriteInt32BigEndian(u32, -1);
                stream.Write(u32);
            }
            else
            {
                BinaryPrimitives.WriteInt32BigEndian(u32, value.Length);
                stream.Write(u32);
                stream.Write(value);
            }
        }
        return stream.ToArray();
    }

    private static byte[] Concat(params byte[][] parts)
    {
        using var stream = new MemoryStream();
        foreach (var part in parts)
            stream.Write(part);
        return stream.ToArray();
    }

    private static byte[] Ready() => Frame('Z', [(byte)'I']);

    private static byte[] Complete(string tag) => Frame('C', CString(tag));

    private static byte[] PayloadOf(PgParameter parameter) => parameter.Payload!;

    private static PgResult BinaryResult(params (uint Oid, byte[]? Payload)[] columns) =>
        WireResult.Parse(Concat(
            Frame('T', RowDescription(columns.Select(c => ($"c{c.Oid}", c.Oid, PgFormat.Binary)).ToArray())),
            Frame('D', DataRowBytes(columns.Select(c => c.Payload).ToArray())),
            Complete("SELECT 1"),
            Ready()), ReplyKind.Query, PgFormat.Binary).Result;

    private static List<(char Kind, byte[] Body)> Frames(byte[] packet)
    {
        var frames = new List<(char, byte[])>();
        var offset = 0;
        while (offset < packet.Length)
        {
            char kind = (char)packet[offset];
            int length = BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(offset + 1, 4));
            frames.Add((kind, packet.AsSpan(offset + 5, length - 4).ToArray()));
            offset += 1 + length;
        }
        return frames;
    }

    private static (int[] ParamCodes, int[] ResultCodes) BindCodes(byte[] packet)
    {
        static int U16(byte[] body, ref int pos)
        {
            int value = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(pos));
            pos += 2;
            return value;
        }
        static void SkipCString(byte[] body, ref int pos) => pos += body.AsSpan(pos).IndexOf((byte)0) + 1;

        var binds = Frames(packet).Where(f => f.Kind == 'B').ToList();
        Assert.Single(binds);
        var body = binds[0].Body;
        int pos = 0;
        SkipCString(body, ref pos); // portal
        SkipCString(body, ref pos); // statement
        int paramFormatCount = U16(body, ref pos);
        var paramCodes = new int[paramFormatCount];
        for (int i = 0; i < paramCodes.Length; i++) paramCodes[i] = U16(body, ref pos);
        int count = U16(body, ref pos);
        for (int i = 0; i < count; i++)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(pos));
            pos += 4;
            if (length >= 0) pos += length;
        }
        int resultCount = U16(body, ref pos);
        var resultCodes = new int[resultCount];
        for (int i = 0; i < resultCodes.Length; i++) resultCodes[i] = U16(body, ref pos);
        Assert.Equal(body.Length, pos);
        return (paramCodes, resultCodes);
    }

    // --- D-90-1: request codes -------------------------------------------------

    [Fact]
    public void BinaryRequest_QueryWire_AllColumnsBinaryCode_D90_1()
    {
        var packet = WireRequest.Query("SELECT $1", [PgParameter.Int32(1)], PgFormat.Binary);
        var (paramCodes, resultCodes) = BindCodes(packet);
        Assert.Equal([1], paramCodes);
        Assert.Equal([1], resultCodes);
    }

    [Fact]
    public void BinaryRequest_PreparedBindWire_AllColumnsBinaryCode_D90_1()
    {
        var packet = WireRequest.Bind("stmt", [PgParameter.Text("v")], PgFormat.Binary);
        var (_, resultCodes) = BindCodes(packet);
        Assert.Equal([1], resultCodes);
    }

    [Fact]
    public void TextRequest_DefaultQueryWire_ZeroResultCodes_R90_1()
    {
        var packet = WireRequest.Query("SELECT $1", [PgParameter.Int32(1)]);
        var (_, resultCodes) = BindCodes(packet);
        Assert.Empty(resultCodes);
    }

    [Fact]
    public void TextRequest_DefaultPreparedPacketWire_ZeroResultCodes_R90_1()
    {
        var packet = PgInline.PreparedPacket("stmt", [(uint)PgType.Int32], [PgParameter.Int32(1)]);
        var (_, resultCodes) = BindCodes(packet);
        Assert.Empty(resultCodes);
    }

    [Fact]
    public void BinaryOptions_DefaultIsTextAndWithSelectsBinary_R90_1()
    {
        Assert.Equal(PgFormat.Text, new PgCommandOptions().ResultFormat);
        Assert.Equal(PgFormat.Text, default(PgCommandOptions).ResultFormat);
        Assert.Equal(PgFormat.Binary, (new PgCommandOptions() with { ResultFormat = PgFormat.Binary }).ResultFormat);
    }

    // --- D-90-2: wire acceptance ----------------------------------------------

    [Fact]
    public void BinaryWire_BinaryFieldAcceptedBuffered_D90_2()
    {
        var result = BinaryResult(((uint)PgType.Int32, PayloadOf(PgParameter.Int32(7))));
        Assert.Equal(PgFormat.Binary, result.Fields[0].Format);
        Assert.Equal(7, result.Get<int>(0, 0));
    }

    [Fact]
    public void BinaryGetText_RefusesAndRowsEntryIsNull_D90_2()
    {
        var result = BinaryResult(((uint)PgType.Int32, PayloadOf(PgParameter.Int32(7))));
        Assert.False(result.IsNull(0, 0));
        Assert.Null(result.Rows[0][0]);
        Assert.Throws<InvalidOperationException>(() => result.GetText(0, 0));
    }

    [Fact]
    public void BinaryNull_IsNullAndGetValueNull_D90_2()
    {
        var result = BinaryResult(((uint)PgType.Int32, null));
        Assert.True(result.IsNull(0, 0));
        Assert.False(result.GetValue(0, 0, PgCodecs.Int32).HasValue);
        Assert.Null(result.GetNullable<int>(0, 0));
        Assert.Throws<InvalidOperationException>(() => result.Get<int>(0, 0));
    }

    // --- D-90-3: S_min round-trips, payloads from existing serialize definitions

    [Fact]
    public void BinaryDecode_Boolean_D90_3() =>
        Assert.True(BinaryResult(((uint)PgType.Boolean, PayloadOf(PgParameter.Boolean(true)))).Get<bool>(0, 0));

    [Fact]
    public void BinaryDecode_Int16_D90_3() =>
        Assert.Equal(-1234, BinaryResult(((uint)PgType.Int16, PayloadOf(PgParameter.Int16(-1234)))).Get<short>(0, 0));

    [Fact]
    public void BinaryDecode_Int32_D90_3() =>
        Assert.Equal(-123456, BinaryResult(((uint)PgType.Int32, PayloadOf(PgParameter.Int32(-123456)))).Get<int>(0, 0));

    [Fact]
    public void BinaryDecode_Int64_D90_3() =>
        Assert.Equal(1234567890123L, BinaryResult(((uint)PgType.Int64, PayloadOf(PgParameter.Int64(1234567890123L)))).Get<long>(0, 0));

    [Fact]
    public void BinaryDecode_Float32_D90_3() =>
        Assert.Equal(1.5f, BinaryResult(((uint)PgType.Float32, PayloadOf(PgParameter.Float32(1.5f)))).Get<float>(0, 0));

    [Fact]
    public void BinaryDecode_Float64_D90_3() =>
        Assert.Equal(-2.25, BinaryResult(((uint)PgType.Float64, PayloadOf(PgParameter.Float64(-2.25)))).Get<double>(0, 0));

    [Fact]
    public void BinaryDecode_Uuid_D90_3()
    {
        var expected = Guid.Parse("12345678-1234-5678-9abc-def012345678");
        Assert.Equal(expected, BinaryResult(((uint)PgType.Uuid, PayloadOf(PgParameter.Uuid(expected)))).Get<Guid>(0, 0));
    }

    [Fact]
    public void BinaryDecode_Oid_D90_3() =>
        Assert.Equal(16384u, BinaryResult(((uint)PgType.Oid, PayloadOf(PgParameter.Oid(16384u)))).Get<uint>(0, 0));

    [Fact]
    public void BinaryDecode_Xid_D90_3() =>
        Assert.Equal(42u, BinaryResult(((uint)PgType.Xid, PayloadOf(PgParameter.Xid(42u)))).Get<uint>(0, 0));

    [Fact]
    public void BinaryDecode_Xid8_D90_3() =>
        Assert.Equal(1234567890123456789UL, BinaryResult(((uint)PgType.Xid8, PayloadOf(PgParameter.Xid8(1234567890123456789UL)))).Get<ulong>(0, 0));

    [Fact]
    public void BinaryDecode_Bytea_D90_3() =>
        Assert.Equal(new byte[] { 0, 1, 2, 250, 255 },
            BinaryResult(((uint)PgType.Bytea, PayloadOf(PgParameter.Bytea([0, 1, 2, 250, 255])))).Get<byte[]>(0, 0));

    [Fact]
    public void BinaryDecode_Date_D90_3() =>
        Assert.Equal(new DateOnly(2026, 12, 22),
            BinaryResult(((uint)PgType.Date, PayloadOf(PgParameter.Date(new DateOnly(2026, 12, 22))))).Get<DateOnly>(0, 0));

    [Fact]
    public void BinaryDecode_Time_D90_3()
    {
        var expected = new TimeOnly(13, 14, 15, 123, 456);
        Assert.Equal(expected, BinaryResult(((uint)PgType.Time, PayloadOf(PgParameter.Time(expected)))).Get<TimeOnly>(0, 0));
    }

    [Fact]
    public void BinaryDecode_Timestamp_D90_3()
    {
        var expected = new DateTime(2026, 12, 22, 13, 14, 15, DateTimeKind.Unspecified).AddTicks(1_234_560);
        Assert.Equal(expected, BinaryResult(((uint)PgType.Timestamp, PayloadOf(PgParameter.Timestamp(expected)))).Get<DateTime>(0, 0));
    }

    [Fact]
    public void BinaryDecode_TimestampTz_D90_3()
    {
        var expected = new DateTimeOffset(2026, 12, 22, 13, 14, 15, TimeSpan.FromHours(-5));
        var actual = BinaryResult(((uint)PgType.TimestampTz, PayloadOf(PgParameter.TimestampTz(expected)))).Get<DateTimeOffset>(0, 0);
        Assert.Equal(expected.ToUniversalTime(), actual);
    }

    [Fact]
    public void BinaryDecode_TimeTz_D90_3()
    {
        var expected = new PgTimeTz(new TimeOnly(13, 14, 15), TimeSpan.FromMinutes(150));
        Assert.Equal(expected, BinaryResult(((uint)PgType.TimeTz, PayloadOf(PgParameter.TimeTz(expected)))).Get<PgTimeTz>(0, 0));
    }

    [Fact]
    public void BinaryDecode_Interval_D90_3()
    {
        var expected = new PgInterval(14, 3, 123_456_789);
        Assert.Equal(expected, BinaryResult(((uint)PgType.Interval, PayloadOf(PgParameter.Interval(expected)))).Get<PgInterval>(0, 0));
    }

    [Fact]
    public void BinaryDecode_Tid_D90_3()
    {
        var expected = new PgTid(42, 7);
        Assert.Equal(expected, BinaryResult(((uint)PgType.Tid, PayloadOf(PgParameter.Tid(expected)))).Get<PgTid>(0, 0));
    }

    [Fact]
    public void BinaryDecode_ScalarCodec_Int32_D90_3()
    {
        var result = BinaryResult(((uint)PgType.Int32, PayloadOf(PgParameter.Int32(99))));
        Assert.Equal(99, result.Get(0, 0, PgCodecs.Int32));
    }

    [Fact]
    public void BinaryDecode_TemporalCodec_Interval_D90_3()
    {
        var expected = new PgInterval(-2, 5, 999);
        var result = BinaryResult(((uint)PgType.Interval, PayloadOf(PgParameter.Interval(expected))));
        Assert.Equal(expected, result.Get(0, 0, PgCodecs.Interval));
    }

    private static PgTypeInfo Discovered(uint oid, string name) =>
        new(oid, "public", name, PgTypeKind.Base, 0, 0, 0, ',', 0, 0, 0, 0);

    [Fact]
    public void BinaryDecode_Vector_D90_3()
    {
        var codec = PgCodecs.Vector(Discovered(16384, "vector"));
        var expected = new[] { 1.5f, -2.25f, 3f };
        var result = BinaryResult((16384u, PayloadOf(codec.Bind(expected))));
        Assert.Equal(expected, result.Get(0, 0, codec));
    }

    [Fact]
    public void BinaryDecode_HalfVector_D90_3()
    {
        var codec = PgCodecs.HalfVector(Discovered(16385, "halfvec"));
        var expected = new[] { (Half)1.5f, (Half)(-0.25f) };
        var result = BinaryResult((16385u, PayloadOf(codec.Bind(expected))));
        Assert.Equal(expected, result.Get(0, 0, codec));
    }

    [Fact]
    public void BinaryDecode_SparseVector_D90_3()
    {
        var codec = PgCodecs.SparseVector(Discovered(16386, "sparsevec"));
        var expected = new PgSparseVector(10, [2, 5], [1.5f, -2.5f]);
        var actual = BinaryResult((16386u, PayloadOf(codec.Bind(expected)))).Get(0, 0, codec);
        Assert.Equal(expected.Dimension, actual.Dimension);
        Assert.Equal(expected.Indices, actual.Indices);
        Assert.Equal(expected.Values, actual.Values);
    }

    [Fact]
    public void BinaryDecode_BitVector_D90_3()
    {
        var codec = PgCodecs.BitVector(Discovered((uint)PgType.Bit, "bit"));
        var result = BinaryResult(((uint)PgType.Bit, PayloadOf(codec.Bind("101100011"))));
        Assert.Equal("101100011", result.Get(0, 0, codec));
    }

    // --- D-90-4: honest refusal for remainder types ---------------------------

    // Step-2 conversion (revised brief r2): the step-1 D-90-4 refusal cases for
    // R2 types are superseded — same payloads, now decode-positive plus explicit
    // malformed refusal. Deferred-family refusals below stay in D-90-4 force.

    [Fact]
    public void BinaryDecode_Numeric_E90_1()
    {
        // Original step-1 payload preserved: [1,2,3] is a truncated header
        // (ndigits would be 0x0102) — malformed refusal, never a silent value.
        var malformed = BinaryResult(((uint)PgType.Numeric, [1, 2, 3]));
        Assert.Throws<FormatException>(() => malformed.Get<decimal>(0, 0));

        // Hand-built from the spec: ndigits=2, weight=0, sign=+, dscale=2,
        // base-10000 digits 123 and 4500 -> 123.45, the text-oracle value.
        var result = BinaryResult(((uint)PgType.Numeric, [0, 2, 0, 0, 0, 0, 0, 2, 0, 123, 0x11, 0x94]));
        Assert.Equal(PgCodecs.Numeric.Decode("123.45"), result.Get<decimal>(0, 0));
        Assert.Equal(PgCodecs.Numeric.Decode("123.45"), result.Get(0, 0, PgCodecs.Numeric));
    }

    [Fact]
    public void BinaryDecode_Text_E90_2()
    {
        var result = BinaryResult(((uint)PgType.Text, Encoding.UTF8.GetBytes("hello")));
        Assert.Equal("hello", result.Get<string>(0, 0));
        Assert.Equal("hello", result.Get(0, 0, PgCodecs.Text));
        Assert.Throws<InvalidOperationException>(() => result.GetText(0, 0));

        var invalid = BinaryResult(((uint)PgType.Text, [0xFF, 0xFE]));
        Assert.Throws<FormatException>(() => invalid.Get<string>(0, 0));
        Assert.Throws<FormatException>(() => invalid.Get(0, 0, PgCodecs.Text));
    }

    [Fact]
    public void BinaryDecode_Json_E90_3()
    {
        var result = BinaryResult(((uint)PgType.Json, Encoding.UTF8.GetBytes("{}")));
        Assert.Equal(JsonValueKind.Object, result.Get<JsonElement>(0, 0).ValueKind);
        Assert.Equal("{}", result.Get<JsonElement>(0, 0).GetRawText());
        Assert.Equal("{}", result.Get(0, 0, PgCodecs.Json).GetRawText());

        var invalidUtf8 = BinaryResult(((uint)PgType.Json, [0xFF]));
        Assert.Throws<FormatException>(() => invalidUtf8.Get<JsonElement>(0, 0));

        var truncated = BinaryResult(((uint)PgType.Json, Encoding.UTF8.GetBytes("{")));
        Assert.ThrowsAny<JsonException>(() => truncated.Get<JsonElement>(0, 0));
    }

    // Step-3 S3-sup conversions (see .pdca/issue-90/rv3/s3-sup-step3.md):
    // the included complex families now decode; the original step-1 text
    // payloads are preserved as malformed-binary cases (never silent values).

    [Fact]
    public void BinaryDecode_Array_F90_1()
    {
        // Values {1,2} as a valid binary int4[] payload: ndim=1, flags=0,
        // element OID 23, dim=2 lower bound=1, elements 1 and 2.
        byte[] payload = [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 23, 0, 0, 0, 2, 0, 0, 0, 1,
            0, 0, 0, 4, 0, 0, 0, 1, 0, 0, 0, 4, 0, 0, 0, 2];
        var result = BinaryResult(((uint)PgType.Int32Array, payload));
        Assert.Equal([1, 2], result.Get<int[]>(0, 0));
        Assert.Equal([1, 2], result.Get(0, 0, PgCodecs.Int32Array));
        var richType = new PgTypeInfo((uint)PgType.Int32Array, "pg_catalog", "_int4", PgTypeKind.Array,
            (uint)PgType.Int32, (uint)PgType.Int32Array, 0, ',', 0, 0, 0, 0);
        var richCodec = PgCodecs.Array(richType, PgCodecs.Int32);
        var oracle = richCodec.Decode("{1,2}");
        var rich = result.Get(0, 0, richCodec);
        Assert.Equal(oracle.Dimensions, rich.Dimensions);
        Assert.Equal(1, rich.GetValue(1).Value);
        Assert.Equal(2, rich.GetValue(2).Value);
        Assert.Equal(oracle.GetValue(2).Value, result.Get<PgArray<int>>(0, 0).GetValue(2).Value);

        var malformed = BinaryResult(((uint)PgType.Int32Array, Encoding.UTF8.GetBytes("{1,2}")));
        Assert.Throws<FormatException>(() => malformed.Get<int[]>(0, 0));
        Assert.Throws<FormatException>(() => malformed.Get(0, 0, PgCodecs.Int32Array));
    }

    [Fact]
    public void BinaryDecode_Composite_F90_3()
    {
        var fields = new PgCompositeField[]
        {
            new(1, "id", (uint)PgType.Int32, -1, false),
            new(2, "label", (uint)PgType.Text, -1, false),
        };
        var codec = PgCodecs.Record(fields);
        // Values (1,"x") as a valid binary record: ncols=2; field OID 23
        // len 4 int 1; field OID 25 len 1 "x".
        byte[] payload = [0, 0, 0, 2, 0, 0, 0, 23, 0, 0, 0, 4, 0, 0, 0, 1,
            0, 0, 0, 25, 0, 0, 0, 1, (byte)'x'];
        var result = BinaryResult(((uint)PgType.Record, payload));
        var composite = result.Get(0, 0, codec);
        var oracle = codec.Decode("(1,x)");
        Assert.Equal(oracle.Get(0, PgCodecs.Int32), composite.Get(0, PgCodecs.Int32));
        Assert.Equal(oracle.Get(1, PgCodecs.Text), composite.Get(1, PgCodecs.Text));
        Assert.Equal("1", composite.GetText(0));
        Assert.Equal("x", composite.GetText(1));
        Assert.False(composite.IsNull(0));
        Assert.False(composite.IsNull(1));
        // Generic scalar dispatch has no composite shape (field names are not
        // in the payload): still an explicit refusal, by design.
        Assert.Throws<NotSupportedException>(() => result.Get<PgComposite>(0, 0));

        var malformed = BinaryResult(((uint)PgType.Record, Encoding.UTF8.GetBytes("(1,x)")));
        Assert.Throws<FormatException>(() => malformed.Get(0, 0, codec));
    }

    [Fact]
    public void BinaryRefusal_CustomEncodeOnlyCodec_D90_4()
    {
        var codec = new PgCodec<string>(99999, v => v, t => t,
            encodeBinary: v => Encoding.UTF8.GetBytes(v));
        var result = BinaryResult((99999u, PayloadOf(codec.Bind("abc"))));
        Assert.Throws<NotSupportedException>(() => result.Get(0, 0, codec));
        Assert.Throws<NotSupportedException>(() => codec.DecodeBinary(Encoding.UTF8.GetBytes("abc")));
    }

    [Fact]
    public void BinaryMixed_R2AndArrayDecodeSameRow_F90_1()
    {
        // Step-3 S3-sup conversion #3: both step-2 halves preserved (Int32 +
        // Numeric decode) and the int4[] column now decodes in the same row
        // with the same values {1,2} (valid binary payload, as in
        // BinaryDecode_Array_F90_1).
        byte[] arrayPayload = [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 23, 0, 0, 0, 2, 0, 0, 0, 1,
            0, 0, 0, 4, 0, 0, 0, 1, 0, 0, 0, 4, 0, 0, 0, 2];
        var result = BinaryResult(
            ((uint)PgType.Int32, PayloadOf(PgParameter.Int32(5))),
            ((uint)PgType.Numeric, [0, 2, 0, 0, 0, 0, 0, 2, 0, 123, 0x11, 0x94]),
            ((uint)PgType.Int32Array, arrayPayload),
            // Corrective ACT-S3-MIX-1 (additions only, F-90-S3-MIX-1): a
            // Enum column (OID 16400, label-text payload as enum_send sends)
            // in the same row; S4-sup conversion binds a fake mapping below.
            (16400u, Encoding.UTF8.GetBytes("happy")));
        Assert.Equal(5, result.Get<int>(0, 0));
        Assert.Equal(123.45m, result.Get<decimal>(0, 1));
        Assert.Equal(123.45m, result.Get(0, 1, PgCodecs.Numeric));
        Assert.Equal([1, 2], result.Get<int[]>(0, 2));
        Assert.Equal([1, 2], result.Get(0, 2, PgCodecs.Int32Array));
        // S4-sup conversion, both halves in the same row shape: with a
        // complete fake mapping the Enum column decodes (generic scalar
        // route and EnumLabel codec route) while the array column decodes;
        // without any catalog it refuses explicitly while the Int32 column
        // in the same row still decodes.
        var enumInfo = new PgTypeInfo(16400, "public", "mood", PgTypeKind.Enum, 0, 0, 0, ',', 0, 0, 0, 0);
        var mixedCatalog = new FakeBinaryCatalog();
        mixedCatalog.Enums[16400] = [new("happy")];
        result.BinaryCatalog = mixedCatalog;
        Assert.Equal("happy", result.Get<string>(0, 3));
        Assert.Equal("happy", result.Get(0, 3, PgCodecs.EnumLabel(enumInfo)));
        var refusalResult = BinaryResult(
            ((uint)PgType.Int32, PayloadOf(PgParameter.Int32(5))),
            (16400u, Encoding.UTF8.GetBytes("happy")));
        Assert.Equal(5, refusalResult.Get<int>(0, 0));
        Assert.Throws<NotSupportedException>(() => refusalResult.Get<string>(0, 1));
        Assert.Throws<NotSupportedException>(() => refusalResult.Get(0, 1, PgCodecs.EnumLabel(enumInfo)));

        // Original step-1 payloads preserved: [9,9] numeric is truncated ->
        // explicit malformed refusal; the S_min column still reads.
        var malformed = BinaryResult(
            ((uint)PgType.Int32, PayloadOf(PgParameter.Int32(5))),
            ((uint)PgType.Numeric, [9, 9]));
        Assert.Equal(5, malformed.Get<int>(0, 0));
        Assert.Throws<FormatException>(() => malformed.Get<decimal>(0, 1));
    }

    // --- D-90-5: buffered/streaming-core parity -------------------------------
    // PgRowReader consumes the same ReadFields/ReadRowValues core to materialize
    // rows (Execution/PgRowReader.cs); the channel plumbing above it is fed by
    // the engine and stays live-boundary scope.

    [Fact]
    public void BinaryParity_BufferedParseAndStreamingCore_SameTypedValues_D90_5()
    {
        var fields = new[]
        {
            ("i", (uint)PgType.Int32, PgFormat.Binary),
            ("t", (uint)PgType.Timestamp, PgFormat.Binary),
            ("f", (uint)PgType.Float64, PgFormat.Binary)
        };
        var description = RowDescription(fields);
        var expectedTimestamp = new DateTime(2026, 12, 22, 13, 14, 15, DateTimeKind.Unspecified);
        var row = DataRowBytes(
            PayloadOf(PgParameter.Int32(-77)),
            PayloadOf(PgParameter.Timestamp(expectedTimestamp)),
            PayloadOf(PgParameter.Float64(3.5)));
        var reply = Concat(Frame('T', description), Frame('D', row), Complete("SELECT 1"), Ready());

        var buffered = WireResult.Parse(reply, ReplyKind.Query, PgFormat.Binary).Result;
        Assert.Equal(-77, buffered.Get<int>(0, 0));
        Assert.Equal(expectedTimestamp, buffered.Get<DateTime>(0, 1));
        Assert.Equal(3.5, buffered.Get<double>(0, 2));

        var streamedFields = WireResult.ReadFields(description, allowBinary: true);
        var (_, binaries) = WireResult.ReadRowValues(Frame('D', row).AsSpan(5).ToArray(), streamedFields);
        Assert.Equal(buffered.Get<int>(0, 0), PgScalarCodec.DecodeBinary<int>(streamedFields[0].TypeOid, binaries[0]!));
        Assert.Equal(buffered.Get<DateTime>(0, 1), PgScalarCodec.DecodeBinary<DateTime>(streamedFields[1].TypeOid, binaries[1]!));
        Assert.Equal(buffered.Get<double>(0, 2), PgScalarCodec.DecodeBinary<double>(streamedFields[2].TypeOid, binaries[2]!));
    }

    // --- R-90-1: text default and old Parse contract preserved ---------------

    [Fact]
    public void TextDefault_TwoArgParseStillRejectsBinaryField_R90_1()
    {
        var reply = Concat(
            Frame('T', RowDescription(("x", (uint)PgType.Int32, PgFormat.Binary))),
            Frame('D', DataRowBytes(PayloadOf(PgParameter.Int32(1)))),
            Complete("SELECT 1"),
            Ready());
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(reply, ReplyKind.Query));
    }

    [Fact]
    public void TextDefault_TextFieldStillReadsAsText_R90_1()
    {
        var reply = Concat(
            Frame('T', RowDescription(("x", (uint)PgType.Int32, PgFormat.Text))),
            Frame('D', DataRowBytes(Encoding.UTF8.GetBytes("42"))),
            Complete("SELECT 1"),
            Ready());
        var result = WireResult.Parse(reply, ReplyKind.Query).Result;
        Assert.Equal(PgFormat.Text, result.Fields[0].Format);
        Assert.Equal("42", result.GetText(0, 0));
        Assert.Equal(42, result.Get<int>(0, 0));
    }

    // --- Corrective r2 / ACT-D90-1-PATHS: request bytes per managed path ------
    // Same capture level as the r1 receipts (WireRequest/Bind construction):
    // each case asserts the exact bytes the named path emits.

    [Fact]
    public void BinaryRequest_PreparedStreamingWire_AllColumnsBinaryCode_D90_1()
    {
        // The exact construction PgPreparedStatement.OpenReaderAsync emits.
        var packet = PgInline.PreparedPacket("stmt", [(uint)PgType.Int32], [PgParameter.Int32(1)], PgFormat.Binary);
        var (_, resultCodes) = BindCodes(packet);
        Assert.Equal([1], resultCodes);
    }

    [Fact]
    public void BinaryRequest_TransactionQueryWire_AllColumnsBinaryCode_D90_1()
    {
        // The construction TransactionQueryAsync emits for a binary request:
        // extended query even with zero parameters (never the simple path,
        // which cannot carry result format codes; a Bind frame must exist).
        var packet = WireRequest.Query("SELECT 1", [], PgFormat.Binary);
        var (_, resultCodes) = BindCodes(packet);
        Assert.Equal([1], resultCodes);
    }

    [Fact]
    public void BinaryRequest_BatchEncodeWire_AllColumnsBinaryCode_D90_1()
    {
        var packet = new PgBatchCommand("SELECT $1", PgParameter.Int32(1)).Encode(PgFormat.Binary);
        var (_, resultCodes) = BindCodes(packet);
        Assert.Equal([1], resultCodes);
    }

    [Fact]
    public void TextRequest_BatchEncodeWire_ZeroResultCodes_R90_1()
    {
        var packet = new PgBatchCommand("SELECT $1", PgParameter.Int32(1)).Encode(PgFormat.Text);
        var (_, resultCodes) = BindCodes(packet);
        Assert.Empty(resultCodes);
    }

    [Fact]
    public void BinaryRequest_StreamingReaderQueryWire_AllColumnsBinaryCode_D90_1()
    {
        // The construction OpenReaderAsync(sql, options, parameters) emits.
        var packet = WireRequest.Query("SELECT $1", [PgParameter.Int32(1)], PgFormat.Binary);
        var (_, resultCodes) = BindCodes(packet);
        Assert.Equal([1], resultCodes);
    }

    // --- Corrective r2 / ACT-D90-4-RGROUPS: refusal receipts for open R groups

    [Fact]
    public void BinaryRefusal_Enum_D90_4()
    {
        // S4-sup conversion (step-4): original payload and refusal asserts
        // kept as the incomplete-catalog half; mapping-positive half added.
        var info = new PgTypeInfo(16400, "public", "mood", PgTypeKind.Enum, 0, 0, 0, ',', 0, 0, 0, 0);
        var result = BinaryResult((16400u, Encoding.UTF8.GetBytes("happy")));
        Assert.Throws<NotSupportedException>(() => result.Get<string>(0, 0));
        Assert.Throws<NotSupportedException>(() => result.Get(0, 0, PgCodecs.EnumLabel(info)));
        // Same preserved payload with a complete fake mapping: enum_send
        // sends the label text, and the catalog validates it, so the payload
        // now decodes via both routes. A non-UTF-8 payload still refuses as
        // malformed.
        var catalog = FullFakeBinaryCatalog();
        var malformed = BinaryResultWithCatalog(catalog, (16400u, new byte[] { 0xFF, 0xFE }));
        Assert.Throws<FormatException>(() => malformed.Get<string>(0, 0));
        Assert.Throws<FormatException>(() => malformed.Get(0, 0, PgCodecs.EnumLabel(info)));
        // Mapping-positive: label payload validated via both routes.
        var positive = BinaryResultWithCatalog(catalog, (16400u, Encoding.UTF8.GetBytes("happy")));
        Assert.Equal("happy", positive.Get<string>(0, 0));
        Assert.Equal(PgCodecs.EnumLabel(info).Decode("happy"), positive.Get(0, 0, PgCodecs.EnumLabel(info)));
    }

    [Fact]
    public void BinaryRefusal_Domain_D90_4()
    {
        // S4-sup conversion (step-4): original payload/refusal asserts kept
        // as the incomplete-catalog half; full fake mapping decodes the
        // same payload through both routes.
        var info = new PgTypeInfo(16401, "public", "positive_int", PgTypeKind.Domain, 0, 0, (uint)PgType.Int32, ',', 0, 0, 0, 0);
        var codec = PgCodecs.Domain(info, PgCodecs.Int32);
        var result = BinaryResult((16401u, PayloadOf(PgParameter.Int32(3))));
        Assert.Throws<NotSupportedException>(() => result.Get<int>(0, 0));
        Assert.Throws<NotSupportedException>(() => result.Get(0, 0, codec));
        var positive = BinaryResultWithCatalog(FullFakeBinaryCatalog(), (16401u, PayloadOf(PgParameter.Int32(3))));
        Assert.Equal(codec.Decode("3"), positive.Get(0, 0, codec));
        Assert.Equal(3, positive.Get<int>(0, 0));
    }

    [Fact]
    public void BinaryDecode_Range_F90_2()
    {
        var info = new PgTypeInfo(16402, "public", "int4range", PgTypeKind.Range, 0, 0, 0, ',', 0, (uint)PgType.Int32, 0, 0);
        var codec = PgCodecs.Range(info, PgCodecs.Int32);
        // Value [1,5) as a valid binary range: flags=0x02 (lower inclusive),
        // lower len 4 int 1, upper len 4 int 5 (not inclusive).
        byte[] payload = [2, 0, 0, 0, 4, 0, 0, 0, 1, 0, 0, 0, 4, 0, 0, 0, 5];
        var result = BinaryResult((16402u, payload));
        var oracle = codec.Decode("[1,5)");
        var range = result.Get(0, 0, codec);
        Assert.Equal(oracle.Lower.Value, range.Lower.Value);
        Assert.Equal(oracle.Upper.Value, range.Upper.Value);
        Assert.True(range.LowerInclusive);
        Assert.False(range.UpperInclusive);
        Assert.False(range.IsEmpty);
        // Generic scalar dispatch has no range subtype registry (the subtype
        // OID is not in the payload): still an explicit refusal, by design.
        Assert.Throws<NotSupportedException>(() => result.Get<PgRange<int>>(0, 0));

        var malformed = BinaryResult((16402u, Encoding.UTF8.GetBytes("[1,5)")));
        Assert.Throws<FormatException>(() => malformed.Get(0, 0, codec));
    }

    [Fact]
    public void BinaryDecode_Multirange_F90_2()
    {
        var info = new PgTypeInfo(16403, "public", "int4multirange", PgTypeKind.Multirange, 0, 0, 0, ',', 0, (uint)PgType.Int32, 0, 0);
        var codec = PgCodecs.Multirange(info, PgCodecs.Int32);
        // Value {[1,5)} as a valid binary multirange: count=1, range length
        // 17, then the range_send bytes of [1,5).
        byte[] payload = [0, 0, 0, 1, 0, 0, 0, 17, 2, 0, 0, 0, 4, 0, 0, 0, 1, 0, 0, 0, 4, 0, 0, 0, 5];
        var result = BinaryResult((16403u, payload));
        var oracle = codec.Decode("{[1,5)}");
        var multirange = result.Get(0, 0, codec);
        Assert.Single(multirange.Ranges);
        Assert.Equal(oracle.Ranges[0].Lower.Value, multirange.Ranges[0].Lower.Value);
        Assert.Equal(oracle.Ranges[0].Upper.Value, multirange.Ranges[0].Upper.Value);
        Assert.True(multirange.Ranges[0].LowerInclusive);
        Assert.False(multirange.Ranges[0].UpperInclusive);
        Assert.Throws<NotSupportedException>(() => result.Get<PgMultirange<int>>(0, 0));

        var malformed = BinaryResult((16403u, Encoding.UTF8.GetBytes("{[1,5)}")));
        Assert.Throws<FormatException>(() => malformed.Get(0, 0, codec));
    }

    [Fact]
    public void BinaryDecode_Varchar_E90_2()
    {
        var result = BinaryResult(((uint)PgType.Varchar, Encoding.UTF8.GetBytes("hello")));
        Assert.Equal("hello", result.Get<string>(0, 0));
        Assert.Equal("hello", result.Get(0, 0, PgCodecs.Varchar));

        var invalid = BinaryResult(((uint)PgType.Varchar, [0xC3, 0x28]));
        Assert.Throws<FormatException>(() => invalid.Get<string>(0, 0));
        Assert.Throws<FormatException>(() => invalid.Get(0, 0, PgCodecs.Varchar));
    }

    [Fact]
    public void BinaryDecode_Char_E90_2()
    {
        var result = BinaryResult(((uint)PgType.Char, Encoding.UTF8.GetBytes("hello")));
        Assert.Equal("hello", result.Get<string>(0, 0));
        Assert.Equal("hello", result.Get(0, 0, PgCodecs.Char));

        var invalid = BinaryResult(((uint)PgType.Char, [0xC3, 0x28]));
        Assert.Throws<FormatException>(() => invalid.Get<string>(0, 0));
        Assert.Throws<FormatException>(() => invalid.Get(0, 0, PgCodecs.Char));
    }

    [Fact]
    public void BinaryDecode_Jsonb_E90_3()
    {
        var result = BinaryResult(((uint)PgType.Jsonb, [1, .. Encoding.UTF8.GetBytes("{}")]));
        Assert.Equal("{}", result.Get<JsonElement>(0, 0).GetRawText());
        Assert.Equal("{}", result.Get(0, 0, PgCodecs.Jsonb).GetRawText());

        var wrongVersion = BinaryResult(((uint)PgType.Jsonb, [2, .. Encoding.UTF8.GetBytes("{}")]));
        Assert.Throws<FormatException>(() => wrongVersion.Get<JsonElement>(0, 0));
        Assert.Throws<FormatException>(() => wrongVersion.Get(0, 0, PgCodecs.Jsonb));

        var empty = BinaryResult(((uint)PgType.Jsonb, []));
        Assert.Throws<FormatException>(() => empty.Get<JsonElement>(0, 0));

        var truncated = BinaryResult(((uint)PgType.Jsonb, [1]));
        Assert.ThrowsAny<JsonException>(() => truncated.Get<JsonElement>(0, 0));
    }

    [JsonSerializable(typeof(string))]
    private partial class StringJsonContext : JsonSerializerContext;

    [Fact]
    public void BinaryDecode_JsonObject_E90_3()
    {
        var codec = PgCodecs.JsonObject(StringJsonContext.Default.String);
        var result = BinaryResult(((uint)PgType.Jsonb, [1, .. Encoding.UTF8.GetBytes("\"abc\"")]));
        Assert.Equal("abc", result.Get(0, 0, codec));
        Assert.Equal("abc", codec.DecodeBinary([1, .. Encoding.UTF8.GetBytes("\"abc\"")]));

        var malformed = BinaryResult(((uint)PgType.Jsonb, [1, .. Encoding.UTF8.GetBytes("not json")]));
        Assert.Throws<JsonException>(() => malformed.Get(0, 0, codec));

        var wrongVersion = BinaryResult(((uint)PgType.Jsonb, [0, .. Encoding.UTF8.GetBytes("\"abc\"")]));
        Assert.Throws<FormatException>(() => wrongVersion.Get(0, 0, codec));
    }

    // --- Corrective r2 / ACT-D90-2-STREAM: reader consumer path ---------------
    // The reader is fed synthetic frames through its Receive callback seam.
    // The PgInline owner is only stored by the reader ctor and dereferenced on
    // release/finish paths; this happy-path drive never reaches them (the
    // stream is deliberately left unfinished), so an uninitialized instance
    // stands in for the engine-bound owner. No engine is involved.

    private static PgRowReader NewBinaryReaderForTest()
    {
        var owner = (PgInline)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(PgInline));
        return new PgRowReader(owner, CancellationToken.None, PgFormat.Binary);
    }

    private static unsafe void Feed(GCHandle handle, byte[] frame)
    {
        delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> receive = &PgRowReader.Receive;
        fixed (byte* bytes = frame)
        {
            receive(GCHandle.ToIntPtr(handle), bytes, (nuint)frame.Length);
        }
    }

    [Fact]
    public async Task BinaryStreamingReader_DeliversBinaryPayloadToDecoder_D90_2()
    {
        var reader = NewBinaryReaderForTest();
        var handle = GCHandle.Alloc(reader);
        try
        {
            var description = Frame('T', RowDescription(("x", (uint)PgType.Int32, PgFormat.Binary)));
            var valueRow = Frame('D', DataRowBytes(PayloadOf(PgParameter.Int32(42))));
            var nullRow = Frame('D', DataRowBytes((byte[]?)null));
            Feed(handle, description);
            Feed(handle, valueRow);
            Feed(handle, nullRow);

            Assert.Same(reader, await reader.InitializeAsync());
            Assert.Equal(PgFormat.Binary, reader.Fields[0].Format);

            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.False(reader.IsNull(0));
            Assert.Equal(42, reader.Get<int>(0));
            Assert.Equal(42, reader.Get(0, PgCodecs.Int32));
            Assert.Throws<InvalidOperationException>(() => reader.GetText(0));

            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.True(reader.IsNull(0));
            Assert.False(reader.GetValue(0, PgCodecs.Int32).HasValue);
        }
        finally { handle.Free(); }
    }
}
