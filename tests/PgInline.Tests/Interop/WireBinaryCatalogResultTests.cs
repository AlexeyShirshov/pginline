using System.Buffers.Binary;
using System.Text;
using PgInline.Interop;
using Xunit;

namespace PgInline.Tests;

/// <summary>Step-4 (issue #90): custom decode counterparts, enum/domain binary
/// decode through a managed catalog mapping (fake seam locally; production
/// fetch is the buffered text pg_catalog path on PgInline), cache lifetime
/// boundary, and buffered/streaming parity. Managed boundary only — no live
/// engine, no native change.</summary>
public sealed partial class WireBinaryResultTests
{
    private enum Mood90 { Sad, Happy, Ok }

    // Fake catalog seam: mutable snapshot provider for tests. Production
    // uses PgBinaryTypeCatalogCache populated by text pg_catalog queries;
    // tests attach this fake (or a cache) directly to results/readers.
    private sealed class FakeBinaryCatalog : IPgBinaryTypeCatalog
    {
        public Dictionary<uint, IReadOnlyList<PgEnumLabelValue>> Enums { get; } = new();
        public Dictionary<uint, uint> Domains { get; } = new();
        public bool FailSource { get; set; }

        public bool TryGetEnumLabels(uint typeOid, out IReadOnlyList<PgEnumLabelValue> labels)
        {
            if (FailSource) throw new InvalidOperationException("fake catalog source failure");
            return Enums.TryGetValue(typeOid, out labels!);
        }

        public bool TryGetDomainBaseOid(uint typeOid, out uint baseOid)
        {
            if (FailSource) throw new InvalidOperationException("fake catalog source failure");
            return Domains.TryGetValue(typeOid, out baseOid);
        }
    }

    private static FakeBinaryCatalog FullFakeBinaryCatalog()
    {
        var fake = new FakeBinaryCatalog();
        fake.Enums[16400] = [new("sad"), new("happy"), new("ok")];
        fake.Domains[16401] = (uint)PgType.Int32;
        fake.Domains[16405] = (uint)PgType.Text;
        fake.Domains[16406] = (uint)PgType.Int32;
        fake.Domains[16430] = 16400;
        return fake;
    }

    private static PgResult BinaryResultWithCatalog(IPgBinaryTypeCatalog catalog,
        params (uint Oid, byte[]? Payload)[] columns)
    {
        var result = BinaryResult(columns);
        result.BinaryCatalog = catalog;
        return result;
    }

    private static PgTypeInfo MoodInfo() =>
        new(16400, "public", "mood", PgTypeKind.Enum, 0, 0, 0, ',', 0, 0, 0, 0);

    private static PgCodec<Mood90> MoodCodec() =>
        PgCodecs.Enum<Mood90>(MoodInfo(), m => m.ToString().ToLowerInvariant(),
            text => Enum.Parse<Mood90>(text, ignoreCase: true));

    // --- CUST-90-1..3: custom encode+decode counterparts ---------------------

    [Fact]
    public void BinaryCustomCodec_EncodeDecodeRoundTrip_CUST_90_1()
    {
        var codec = new PgCodec<int>(99990, v => v.ToString(), int.Parse,
            encodeBinary: v => BinaryInt32(v),
            decodeBinary: bytes => BinaryCustomDecodeInt(bytes));
        // Synthetic binary result encoded by the encode counterpart.
        var result = BinaryResult((99990u, PayloadOf(codec.Bind(42))));
        Assert.Equal(42, result.Get(0, 0, codec));
        Assert.Equal(42, codec.DecodeBinary(BinaryInt32(42)));
        // Text oracle for the same value.
        Assert.Equal(codec.Decode("42"), result.Get(0, 0, codec));
        // String custom counterpart round-trips the same way.
        var textCodec = new PgCodec<string>(99991, v => v, t => t,
            encodeBinary: v => Encoding.UTF8.GetBytes(v),
            decodeBinary: bytes => StrictCustomUtf8(bytes));
        var textResult = BinaryResult((99991u, PayloadOf(textCodec.Bind("héllo"))));
        Assert.Equal("héllo", textResult.Get(0, 0, textCodec));
    }

    [Fact]
    public void BinaryCustomEncodeOnly_TextUnchangedAndBinaryRefuses_CUST_90_2()
    {
        // Existing encode-only registration pattern (named encodeBinary only)
        // still compiles source-compatibly and its text path is unchanged.
        var codec = new PgCodec<string>(99992, v => v, t => t,
            encodeBinary: v => Encoding.UTF8.GetBytes(v));
        var binary = BinaryResult((99992u, PayloadOf(codec.Bind("abc"))));
        Assert.Throws<NotSupportedException>(() => binary.Get(0, 0, codec));
        Assert.Throws<NotSupportedException>(() => codec.DecodeBinary(Encoding.UTF8.GetBytes("abc")));
        // Text result through the same codec reads as before.
        var textReply = Concat(
            Frame('T', RowDescription(("x", 99992u, PgFormat.Text))),
            Frame('D', DataRowBytes(Encoding.UTF8.GetBytes("abc"))),
            Complete("SELECT 1"),
            Ready());
        var text = WireResult.Parse(textReply, ReplyKind.Query).Result;
        Assert.Equal("abc", text.Get(0, 0, codec));
        Assert.Equal("abc", codec.Decode("abc"));
    }

    [Fact]
    public void BinaryCustomCodec_MalformedRefuses_CUST_90_3()
    {
        var codec = new PgCodec<int>(99990, v => v.ToString(), int.Parse,
            encodeBinary: v => BinaryInt32(v),
            decodeBinary: bytes => BinaryCustomDecodeInt(bytes));
        // Truncated (2 of 4 bytes) and trailing-byte payloads refuse through
        // the counterpart's own format rule — never a substituted value.
        var truncated = BinaryResult((99990u, new byte[] { 0, 42 }));
        Assert.Throws<FormatException>(() => truncated.Get(0, 0, codec));
        Assert.Throws<FormatException>(() => codec.DecodeBinary([0, 42]));
        var trailing = BinaryResult((99990u, [.. BinaryInt32(42), 0x7F]));
        Assert.Throws<FormatException>(() => trailing.Get(0, 0, codec));
        var textCodec = new PgCodec<string>(99991, v => v, t => t,
            encodeBinary: v => Encoding.UTF8.GetBytes(v),
            decodeBinary: bytes => StrictCustomUtf8(bytes));
        Assert.Throws<FormatException>(() => textCodec.DecodeBinary([0xFF, 0xFE]));
    }

    private static int BinaryCustomDecodeInt(byte[] bytes)
    {
        if (bytes.Length != 4) throw new FormatException("Custom int payload must be 4 bytes.");
        return BinaryPrimitives.ReadInt32BigEndian(bytes);
    }

    private static string StrictCustomUtf8(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException ex) { throw new FormatException("Custom payload is not valid UTF-8.", ex); }
    }

    // --- ENUM-90-1/2: known/unknown fake catalog mapping ---------------------

    [Fact]
    public void BinaryEnum_KnownFakeMapping_TextOracle_ENUM_90_1()
    {
        var catalog = FullFakeBinaryCatalog();
        // PostgreSQL enum_send transmits the label text itself (live CI
        // evidence, run 51127184306: payload bytes were 'wild'), so the
        // binary payload is the UTF-8 label, validated against the mapping.
        byte[] payload = Encoding.UTF8.GetBytes("happy");
        var result = BinaryResultWithCatalog(catalog, (16400u, payload));
        var typed = MoodCodec();
        Assert.Equal(typed.Decode("happy"), result.Get(0, 0, typed));
        Assert.Equal(Mood90.Happy, result.Get(0, 0, typed));
        Assert.Equal("happy", result.Get(0, 0, PgCodecs.EnumLabel(MoodInfo())));
        Assert.Equal("happy", result.Get<string>(0, 0));
        Assert.Equal("happy", PgCodecs.EnumLabel(MoodInfo()).Decode("happy"));
        // Known mapping, non-UTF-8 payload refuses explicitly.
        var malformed = BinaryResultWithCatalog(catalog, (16400u, new byte[] { 0xFF, 0xFE }));
        Assert.Throws<FormatException>(() => malformed.Get(0, 0, typed));
        Assert.Throws<FormatException>(() => malformed.Get<string>(0, 0));
    }

    [Fact]
    public void BinaryEnum_UnknownAndIncompleteRefuse_ENUM_90_2()
    {
        var catalog = FullFakeBinaryCatalog();
        var typed = MoodCodec();
        // Unknown enum type OID (no mapping for 16999).
        var unknownTypeInfo = new PgTypeInfo(16999, "public", "other", PgTypeKind.Enum, 0, 0, 0, ',', 0, 0, 0, 0);
        var unknownType = BinaryResultWithCatalog(catalog, (16999u, Encoding.UTF8.GetBytes("happy")));
        Assert.Throws<NotSupportedException>(() => unknownType.Get<string>(0, 0));
        Assert.Throws<NotSupportedException>(() => unknownType.Get(0, 0, PgCodecs.EnumLabel(unknownTypeInfo)));
        // Unknown label for a known enum type.
        var unknownValue = BinaryResultWithCatalog(catalog, (16400u, Encoding.UTF8.GetBytes("ecstatic")));
        Assert.Throws<NotSupportedException>(() => unknownValue.Get<string>(0, 0));
        Assert.Throws<NotSupportedException>(() => unknownValue.Get(0, 0, typed));
        // Incomplete catalog (no mapping bound at all, and empty fake).
        var noCatalog = BinaryResult((16400u, Encoding.UTF8.GetBytes("happy")));
        Assert.Throws<NotSupportedException>(() => noCatalog.Get<string>(0, 0));
        Assert.Throws<NotSupportedException>(() => noCatalog.Get(0, 0, typed));
        var empty = BinaryResultWithCatalog(new FakeBinaryCatalog(), (16400u, Encoding.UTF8.GetBytes("happy")));
        Assert.Throws<NotSupportedException>(() => empty.Get(0, 0, PgCodecs.EnumLabel(MoodInfo())));
        // Catalog source failure refuses explicitly without a value.
        var failing = FullFakeBinaryCatalog();
        failing.FailSource = true;
        var failed = BinaryResultWithCatalog(failing, (16400u, Encoding.UTF8.GetBytes("happy")));
        Assert.Throws<NotSupportedException>(() => failed.Get<string>(0, 0));
        Assert.Throws<NotSupportedException>(() => failed.Get(0, 0, typed));
    }

    [Fact]
    public async Task BinaryEnum_BufferedEqualsStreaming_ENUM_90_1()
    {
        var catalog = FullFakeBinaryCatalog();
        byte[] payload = Encoding.UTF8.GetBytes("happy");
        var buffered = BinaryResultWithCatalog(catalog, (16400u, payload));
        Assert.Equal(Mood90.Happy, buffered.Get(0, 0, MoodCodec()));

        var reader = NewBinaryReaderForTest();
        reader.BinaryCatalog = catalog;
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(reader);
        try
        {
            Feed(handle, Frame('T', RowDescription(("m", 16400u, PgFormat.Binary))));
            Feed(handle, Frame('D', DataRowBytes(payload)));
            Feed(handle, Frame('D', DataRowBytes((byte[]?)null)));
            Assert.Same(reader, await reader.InitializeAsync());
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(buffered.Get(0, 0, MoodCodec()), reader.Get(0, MoodCodec()));
            Assert.Equal("happy", reader.Get<string>(0));
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.True(reader.IsNull(0));
            Assert.False(reader.GetValue(0, PgCodecs.EnumLabel(MoodInfo())).HasValue);
        }
        finally { handle.Free(); }
    }

    // --- DOM-90-1/2: known/unknown domain -> base mapping --------------------

    private static PgCodec<int> PositiveIntDomainCodec() =>
        PgCodecs.Domain(new PgTypeInfo(16401, "public", "positive_int", PgTypeKind.Domain, 0, 0,
            (uint)PgType.Int32, ',', 0, 0, 0, 0), PgCodecs.Int32);

    [Fact]
    public void BinaryDomain_KnownFakeMapping_TextOracle_DOM_90_1()
    {
        var catalog = FullFakeBinaryCatalog();
        var intDomain = PositiveIntDomainCodec();
        var intResult = BinaryResultWithCatalog(catalog, (16401u, PayloadOf(PgParameter.Int32(17))));
        Assert.Equal(intDomain.Decode("17"), intResult.Get(0, 0, intDomain));
        Assert.Equal(17, intResult.Get<int>(0, 0));
        var textInfo = new PgTypeInfo(16405, "public", "short_text", PgTypeKind.Domain, 0, 0,
            (uint)PgType.Text, ',', 0, 0, 0, 0);
        var textDomain = PgCodecs.Domain(textInfo, PgCodecs.Text);
        var textResult = BinaryResultWithCatalog(catalog, (16405u, Encoding.UTF8.GetBytes("hello")));
        Assert.Equal(textDomain.Decode("hello"), textResult.Get(0, 0, textDomain));
        Assert.Equal("hello", textResult.Get<string>(0, 0));
    }

    [Fact]
    public void DomainCodec_AcceptsBaseOidFromRowDescription_DOM_90_3()
    {
        // Live evidence (run 51127184306): PostgreSQL RowDescription exposes
        // the domain's base OID (int4/23), not the domain OID, so a Domain
        // codec must accept its declared base OID in both formats; an
        // unrelated OID still refuses.
        var codec = PositiveIntDomainCodec();
        var binary = BinaryResult(((uint)PgType.Int32, PayloadOf(PgParameter.Int32(17))));
        Assert.Equal(17, binary.Get(0, 0, codec));
        var textReply = Concat(
            Frame('T', RowDescription(("x", (uint)PgType.Int32, PgFormat.Text))),
            Frame('D', DataRowBytes(Encoding.UTF8.GetBytes("17"))),
            Complete("SELECT 1"),
            Ready());
        var text = WireResult.Parse(textReply, ReplyKind.Query).Result;
        Assert.Equal(17, text.Get(0, 0, codec));
        var wrong = BinaryResult(((uint)PgType.Int64, PayloadOf(PgParameter.Int32(17))));
        Assert.Throws<InvalidCastException>(() => wrong.Get(0, 0, codec));
    }

    [Fact]
    public void BinaryDomain_UnknownBaseAndNestedRefuse_DOM_90_2()
    {
        var intDomain = PositiveIntDomainCodec();
        // Unknown domain OID (no mapping).
        var unknownInfo = new PgTypeInfo(16998, "public", "other_dom", PgTypeKind.Domain, 0, 0,
            (uint)PgType.Int32, ',', 0, 0, 0, 0);
        var unknownDomain = PgCodecs.Domain(unknownInfo, PgCodecs.Int32);
        var unknown = BinaryResultWithCatalog(FullFakeBinaryCatalog(), (16998u, PayloadOf(PgParameter.Int32(3))));
        Assert.Throws<NotSupportedException>(() => unknown.Get<int>(0, 0));
        Assert.Throws<NotSupportedException>(() => unknown.Get(0, 0, unknownDomain));
        // Catalog maps the domain to an unknown/unsupported base OID that
        // does not match the retained base codec: refuse, never guess.
        var wrongBase = FullFakeBinaryCatalog();
        wrongBase.Domains[16401] = 9999;
        var wrong = BinaryResultWithCatalog(wrongBase, (16401u, PayloadOf(PgParameter.Int32(3))));
        Assert.Throws<NotSupportedException>(() => wrong.Get(0, 0, intDomain));
        // Incomplete catalog.
        var incomplete = BinaryResult((16401u, PayloadOf(PgParameter.Int32(3))));
        Assert.Throws<NotSupportedException>(() => incomplete.Get(0, 0, intDomain));
        // Nested deferred base: domain over enum, catalog knows the domain
        // mapping but has no enum mapping for the base -> refusal at the
        // nested (base) level. With the enum mapping added it decodes.
        var enumOverInfo = new PgTypeInfo(16430, "public", "mood_dom", PgTypeKind.Domain, 0, 0,
            16400, ',', 0, 0, 0, 0);
        var enumDomain = PgCodecs.Domain(enumOverInfo, PgCodecs.EnumLabel(MoodInfo()));
        var nestedFake = new FakeBinaryCatalog();
        nestedFake.Domains[16430] = 16400;
        var nested = BinaryResultWithCatalog(nestedFake, (16430u, Encoding.UTF8.GetBytes("happy")));
        Assert.Throws<NotSupportedException>(() => nested.Get(0, 0, enumDomain));
        nestedFake.Enums[16400] = [new("happy")];
        Assert.Equal("happy", nested.Get(0, 0, enumDomain));
    }

    [Fact]
    public async Task BinaryDomain_BufferedEqualsStreaming_DOM_90_1()
    {
        var catalog = FullFakeBinaryCatalog();
        byte[] payload = PayloadOf(PgParameter.Int32(17));
        var buffered = BinaryResultWithCatalog(catalog, (16401u, payload));
        Assert.Equal(17, buffered.Get(0, 0, PositiveIntDomainCodec()));

        var reader = NewBinaryReaderForTest();
        reader.BinaryCatalog = catalog;
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(reader);
        try
        {
            Feed(handle, Frame('T', RowDescription(("d", 16401u, PgFormat.Binary))));
            Feed(handle, Frame('D', DataRowBytes(payload)));
            Assert.Same(reader, await reader.InitializeAsync());
            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(buffered.Get(0, 0, PositiveIntDomainCodec()), reader.Get(0, PositiveIntDomainCodec()));
            Assert.Equal(17, reader.Get<int>(0));
        }
        finally { handle.Free(); }
    }

    // --- CAT-90-1: cache lifetime boundary -----------------------------------

    [Fact]
    public void BinaryCatalog_LifetimeBoundaryChange_CAT_90_1()
    {
        byte[] happy = Encoding.UTF8.GetBytes("happy");
        byte[] changed = Encoding.UTF8.GetBytes("changed");
        // Lifetime 1: cache snapshot validates "happy"; repeated reads are
        // consistent and a later set does not mutate the snapshot (first
        // positive mapping per OID wins for the lifetime).
        var lifetime1 = new PgBinaryTypeCatalogCache();
        lifetime1.SetEnumLabels(16400, [new("happy")]);
        var first = BinaryResultWithCatalog(lifetime1, (16400u, happy));
        Assert.Equal("happy", first.Get<string>(0, 0));
        lifetime1.SetEnumLabels(16400, [new("changed")]);
        Assert.Equal("happy", first.Get<string>(0, 0));
        Assert.Equal("happy", BinaryResultWithCatalog(lifetime1, (16400u, happy)).Get<string>(0, 0));
        // The overwritten label is not in lifetime 1's snapshot: refuse.
        Assert.Throws<NotSupportedException>(() =>
            BinaryResultWithCatalog(lifetime1, (16400u, changed)).Get<string>(0, 0));
        // New lifetime: a fresh cache (new PgInline instance lifetime) sees
        // its own mapping; the old cache is not reused.
        var lifetime2 = new PgBinaryTypeCatalogCache();
        lifetime2.SetEnumLabels(16400, [new("changed")]);
        Assert.Equal("changed", BinaryResultWithCatalog(lifetime2, (16400u, changed)).Get<string>(0, 0));
        Assert.Equal("happy", first.Get<string>(0, 0));
    }
}
