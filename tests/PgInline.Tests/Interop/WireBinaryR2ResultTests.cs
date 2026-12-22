using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Xunit;

namespace PgInline.Tests;

/// <summary>Binary result format for the R2 scalar cohort (issue #90 step-2):
/// Numeric, Text/Varchar/Char, JSON/JSONB/JsonObject decode through binary
/// codecs to the same values as the existing text decoders (the oracle).
/// Payloads are built here from the wire definitions in BinaryCopyInput
/// (numeric base-10000 layout; raw UTF-8 text/JSON; jsonb 0x01 version byte),
/// independently of the decoders under test. Deferred-family refusals
/// (arrays/ranges/multiranges/composites/Enum/Domain/custom encode-only)
/// remain covered by the D-90-4 cases in WireBinaryResultTests.cs.</summary>
public sealed partial class WireBinaryResultTests
{
    // Independent numeric payload builder following the spec layout:
    // int16 ndigits | int16 weight | uint16 sign (0x4000 = negative) |
    // int16 dscale | base-10000 digits, most significant first.
    private static byte[] NumericPayload(string text)
    {
        bool negative = text.StartsWith('-');
        if (negative) text = text[1..];
        int point = text.IndexOf('.');
        string whole = point < 0 ? text : text[..point];
        string fraction = point < 0 ? "" : text[(point + 1)..];
        int leftPad = (4 - whole.Length % 4) % 4;
        int rightPad = (4 - fraction.Length % 4) % 4;
        string all = new string('0', leftPad) + whole + fraction + new string('0', rightPad);
        var digits = new List<short>();
        for (int i = 0; i < all.Length; i += 4)
            digits.Add(short.Parse(all.AsSpan(i, 4)));
        int weight = (whole.Length + leftPad) / 4 - 1;
        while (digits.Count != 0 && digits[0] == 0) { digits.RemoveAt(0); weight--; }
        while (digits.Count != 0 && digits[^1] == 0) digits.RemoveAt(digits.Count - 1);
        byte[] payload = new byte[8 + 2 * digits.Count];
        BinaryPrimitives.WriteInt16BigEndian(payload, (short)digits.Count);
        BinaryPrimitives.WriteInt16BigEndian(payload.AsSpan(2), (short)(digits.Count == 0 ? 0 : weight));
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4), (ushort)(negative && digits.Count != 0 ? 0x4000 : 0));
        BinaryPrimitives.WriteInt16BigEndian(payload.AsSpan(6), (short)fraction.Length);
        for (int i = 0; i < digits.Count; ++i)
            BinaryPrimitives.WriteInt16BigEndian(payload.AsSpan(8 + 2 * i), digits[i]);
        return payload;
    }

    private static byte[] NumericSpecialPayload(ushort sign) =>
        [0, 0, 0, 0, (byte)(sign >> 8), (byte)sign, 0, 0];

    // --- E-90-1: Numeric binary == text-oracle, sign/scale branches -----------

    [Theory]
    [InlineData("0")]
    [InlineData("0.00")]
    [InlineData("1")]
    [InlineData("-1")]
    [InlineData("123.45")]
    [InlineData("-12345.006700")]
    [InlineData("0.0001")]
    [InlineData("-0.5")]
    [InlineData("10000")]
    [InlineData("79228162514264337593543950335")]
    [InlineData("0.0000000000000000000000000001")]
    public void BinaryDecode_NumericEqualsTextOracle_E90_1(string text)
    {
        var result = BinaryResult(((uint)PgType.Numeric, NumericPayload(text)));
        decimal oracle = PgCodecs.Numeric.Decode(text);
        Assert.Equal(oracle, result.Get<decimal>(0, 0));
        Assert.Equal(oracle, result.Get(0, 0, PgCodecs.Numeric));
        Assert.Equal(oracle, PgCodecs.Numeric.DecodeBinary(NumericPayload(text)));
    }

    [Fact]
    public void BinaryDecode_NumericBeyondDecimalPrecisionRefused_E90_1()
    {
        // 30 significant digits: the text oracle refuses (no silent rounding),
        // and the binary decoder must refuse identically.
        const string text = "123456789012345678901234567890.5";
        Assert.Throws<OverflowException>(() => PgCodecs.Numeric.Decode(text));
        var result = BinaryResult(((uint)PgType.Numeric, NumericPayload(text)));
        Assert.Throws<OverflowException>(() => result.Get<decimal>(0, 0));
        Assert.Throws<OverflowException>(() => result.Get(0, 0, PgCodecs.Numeric));
    }

    [Fact]
    public void BinaryRefusal_NumericSpecialValues_E90_1()
    {
        // NaN / +Infinity / -Infinity sign classes: the text decoder cannot
        // express them as System.Decimal, so binary refuses with OverflowException.
        foreach (ushort sign in new ushort[] { 0xC000, 0xD000, 0xF000 })
        {
            var result = BinaryResult(((uint)PgType.Numeric, NumericSpecialPayload(sign)));
            Assert.Throws<OverflowException>(() => result.Get<decimal>(0, 0));
            Assert.Throws<OverflowException>(() => PgCodecs.Numeric.DecodeBinary(NumericSpecialPayload(sign)));
        }
    }

    [Fact]
    public void BinaryRefusal_NumericMalformed_E90_1()
    {
        // Truncated header (7 of 8 bytes).
        Assert.Throws<FormatException>(() => PgCodecs.Numeric.DecodeBinary([0, 1, 0, 0, 0, 0, 0]));
        // ndigits=2 announced, only one digit present.
        Assert.Throws<FormatException>(() => PgCodecs.Numeric.DecodeBinary(
            [0, 2, 0, 0, 0, 0, 0, 0, 0, 1]));
        // Digit 10000 is out of the base-10000 range.
        Assert.Throws<FormatException>(() => PgCodecs.Numeric.DecodeBinary(
            [0, 1, 0, 0, 0, 0, 0, 0, 0x27, 0x10]));
        // Negative digit.
        Assert.Throws<FormatException>(() => PgCodecs.Numeric.DecodeBinary(
            [0, 1, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF]));
        // Unknown sign class 0x8000.
        Assert.Throws<FormatException>(() => PgCodecs.Numeric.DecodeBinary(
            [0, 1, 0, 0, 0x80, 0x00, 0, 0, 0, 1]));
        // Negative dscale.
        Assert.Throws<FormatException>(() => PgCodecs.Numeric.DecodeBinary(
            [0, 1, 0, 0, 0, 0, 0xFF, 0xFF, 0, 1]));
        // Negative ndigits.
        Assert.Throws<FormatException>(() => PgCodecs.Numeric.DecodeBinary(
            [0xFF, 0xFF, 0, 0, 0, 0, 0, 0]));
    }

    // --- E-90-2: Text/Varchar/Char binary == text-oracle string ---------------

    [Theory]
    [InlineData(25, "")]
    [InlineData(25, "hello")]
    [InlineData(25, "Привет 🌍")]
    [InlineData(1043, "")]
    [InlineData(1043, "héllo wörld")]
    [InlineData(1042, "ab  ")]
    [InlineData(1042, "x")]
    public void BinaryDecode_TextFamilyEqualsOracle_E90_2(int oid, string text)
    {
        var codec = (PgType)oid switch
        {
            PgType.Text => PgCodecs.Text,
            PgType.Varchar => PgCodecs.Varchar,
            PgType.Char => PgCodecs.Char,
            _ => throw new ArgumentOutOfRangeException(nameof(oid))
        };
        var result = BinaryResult(((uint)oid, Encoding.UTF8.GetBytes(text)));
        Assert.Equal(text, codec.Decode(text));
        Assert.Equal(text, result.Get<string>(0, 0));
        Assert.Equal(text, result.Get(0, 0, codec));
    }

    // --- E-90-3: JSON/JSONB/JsonObject binary == text-oracle ------------------

    [Theory]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"a\":[1,2]}")]
    [InlineData("\"Привет\"")]
    public void BinaryDecode_JsonEqualsOracle_E90_3(string text)
    {
        var result = BinaryResult(((uint)PgType.Json, Encoding.UTF8.GetBytes(text)));
        JsonElement oracle = PgCodecs.Json.Decode(text);
        Assert.Equal(oracle.ValueKind, result.Get<JsonElement>(0, 0).ValueKind);
        Assert.Equal(oracle.GetRawText(), result.Get<JsonElement>(0, 0).GetRawText());
        Assert.Equal(oracle.GetRawText(), result.Get(0, 0, PgCodecs.Json).GetRawText());
    }

    [Theory]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"a\":[1,2]}")]
    [InlineData("\"Привет\"")]
    public void BinaryDecode_JsonbEqualsOracle_E90_3(string text)
    {
        byte[] payload = [1, .. Encoding.UTF8.GetBytes(text)];
        var result = BinaryResult(((uint)PgType.Jsonb, payload));
        JsonElement oracle = PgCodecs.Jsonb.Decode(text);
        Assert.Equal(oracle.ValueKind, result.Get<JsonElement>(0, 0).ValueKind);
        Assert.Equal(oracle.GetRawText(), result.Get<JsonElement>(0, 0).GetRawText());
        Assert.Equal(oracle.GetRawText(), result.Get(0, 0, PgCodecs.Jsonb).GetRawText());
        Assert.Equal(oracle.GetRawText(), PgCodecs.Jsonb.DecodeBinary(payload).GetRawText());
    }

    [Fact]
    public void BinaryRefusal_JsonbVersionAndTruncation_E90_3()
    {
        foreach (byte version in new byte[] { 0, 2, 0xFF })
        {
            byte[] payload = [version, .. Encoding.UTF8.GetBytes("{}")];
            Assert.Throws<FormatException>(() => PgCodecs.Jsonb.DecodeBinary(payload));
        }
        Assert.Throws<FormatException>(() => PgCodecs.Jsonb.DecodeBinary([]));
        Assert.Throws<FormatException>(() => PgCodecs.Jsonb.DecodeBinary([1, 0xFF]));
        Assert.ThrowsAny<JsonException>(() => PgCodecs.Jsonb.DecodeBinary(
            [1, .. Encoding.UTF8.GetBytes("{")]));
    }

    [Fact]
    public void BinaryDecode_JsonObjectBothFlavors_E90_3()
    {
        var jsonbCodec = PgCodecs.JsonObject(StringJsonContext.Default.String);
        var jsonbResult = BinaryResult(((uint)PgType.Jsonb, [1, .. Encoding.UTF8.GetBytes("\"abc\"")]));
        Assert.Equal("abc", jsonbResult.Get(0, 0, jsonbCodec));

        var jsonCodec = PgCodecs.JsonObject(StringJsonContext.Default.String, jsonb: false);
        var jsonResult = BinaryResult(((uint)PgType.Json, Encoding.UTF8.GetBytes("\"abc\"")));
        Assert.Equal("abc", jsonResult.Get(0, 0, jsonCodec));
        Assert.Equal("abc", jsonCodec.DecodeBinary(Encoding.UTF8.GetBytes("\"abc\"")));

        // JSON null deserializes to a CLR null: same refusal as the text path.
        Assert.Throws<FormatException>(() => jsonbCodec.DecodeBinary(
            [1, .. Encoding.UTF8.GetBytes("null")]));
    }

    // --- E-90-4: deferred families still refuse (representative new guard) ----
    // S4-sup conversion (step-4): a domain over a decoding base refuses
    // without a catalog mapping (original asserts below) and decodes the
    // same payload with a complete fake domain->base mapping. The rest of
    // the D-90-4 refusal set is converted in its own S4-sup methods;
    // custom encode-only refusals are not superseded.

    [Fact]
    public void BinaryRefusal_DomainOverText_E90_4()
    {
        var info = new PgTypeInfo(16405, "public", "short_text", PgTypeKind.Domain, 0, 0, (uint)PgType.Text, ',', 0, 0, 0, 0);
        var codec = PgCodecs.Domain(info, PgCodecs.Text);
        var result = BinaryResult((16405u, Encoding.UTF8.GetBytes("hello")));
        Assert.Throws<NotSupportedException>(() => result.Get<string>(0, 0));
        Assert.Throws<NotSupportedException>(() => result.Get(0, 0, codec));
        var positive = BinaryResultWithCatalog(FullFakeBinaryCatalog(), (16405u, Encoding.UTF8.GetBytes("hello")));
        Assert.Equal(codec.Decode("hello"), positive.Get(0, 0, codec));
        Assert.Equal("hello", positive.Get<string>(0, 0));
    }

    // --- E-90-5: R2 buffered == streaming reader values -----------------------

    [Fact]
    public async Task BinaryParity_R2BufferedAndStreamingReader_E90_5()
    {
        byte[] numericPayload = [0, 2, 0, 0, 0, 0, 0, 2, 0, 123, 0x11, 0x94];
        byte[] textPayload = Encoding.UTF8.GetBytes("Привет");
        byte[] jsonbPayload = [1, .. Encoding.UTF8.GetBytes("{\"a\":1}")];

        var buffered = BinaryResult(
            ((uint)PgType.Numeric, numericPayload),
            ((uint)PgType.Text, textPayload),
            ((uint)PgType.Jsonb, jsonbPayload));
        Assert.Equal(123.45m, buffered.Get<decimal>(0, 0));
        Assert.Equal("Привет", buffered.Get<string>(0, 1));
        Assert.Equal("{\"a\":1}", buffered.Get<JsonElement>(0, 2).GetRawText());

        var reader = NewBinaryReaderForTest();
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(reader);
        try
        {
            Feed(handle, Frame('T', RowDescription(
                ("n", (uint)PgType.Numeric, PgFormat.Binary),
                ("t", (uint)PgType.Text, PgFormat.Binary),
                ("j", (uint)PgType.Jsonb, PgFormat.Binary))));
            Feed(handle, Frame('D', DataRowBytes(numericPayload, textPayload, jsonbPayload)));

            Assert.Same(reader, await reader.InitializeAsync());
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(buffered.Get<decimal>(0, 0), reader.Get<decimal>(0));
            Assert.Equal(buffered.Get<string>(0, 1), reader.Get<string>(1));
            Assert.Equal(buffered.Get<JsonElement>(0, 2).GetRawText(), reader.Get<JsonElement>(2).GetRawText());
            Assert.Equal(123.45m, reader.Get(0, PgCodecs.Numeric));
            Assert.Equal("Привет", reader.Get(1, PgCodecs.Text));
            Assert.Equal("{\"a\":1}", reader.Get(2, PgCodecs.Jsonb).GetRawText());
        }
        finally { handle.Free(); }
    }
}
