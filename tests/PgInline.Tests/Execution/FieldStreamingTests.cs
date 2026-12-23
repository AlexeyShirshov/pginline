using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using Xunit;

namespace PgInline.Tests;

/// <summary>Field-level streaming on the managed reader boundary: hand-built
/// wire frames are fed through the transport channel exactly as the native
/// producer's Receive callback would segment them (no engine involved).</summary>
public sealed class FieldStreamingTests
{
    private static readonly TimeSpan AsyncTimeout = TimeSpan.FromSeconds(15);

    private static byte[] Frame(char kind, ReadOnlySpan<byte> body)
    {
        var frame = new byte[5 + body.Length];
        frame[0] = (byte)kind;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), body.Length + 4);
        body.CopyTo(frame.AsSpan(5));
        return frame;
    }

    private static byte[] CString(string value) => [.. Encoding.UTF8.GetBytes(value), 0];

    private static byte[] RowDescription(params (string Name, uint Oid)[] fields)
    {
        using var stream = new MemoryStream();
        Span<byte> u16 = stackalloc byte[2];
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)fields.Length);
        stream.Write(u16);
        foreach (var (name, oid) in fields)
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
            BinaryPrimitives.WriteUInt16BigEndian(u16, 0);
            stream.Write(u16);
        }
        return stream.ToArray();
    }

    private static byte[] DataRow(params byte[]?[] values)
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

    private static byte[] Complete(string tag) => Frame('C', CString(tag));

    private static byte[] Ready() => Frame('Z', [(byte)'I']);

    private static PgRowReader CreateReader(out Channel<byte[]> transport)
    {
        transport = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        return new PgRowReader(null, transport, CancellationToken.None);
    }

    private static void Feed(Channel<byte[]> transport, byte[] chunk) =>
        transport.Writer.WriteAsync(chunk).AsTask().GetAwaiter().GetResult();

    private static async Task<PgRowReader> InitializedAsync(
        PgRowReader reader, Channel<byte[]> transport, byte[] wire, bool completeTransport = true)
    {
        Feed(transport, wire);
        if (completeTransport) reader.CompleteProducer(null);
        return await reader.InitializeAsync().WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
    }

    private static async Task<byte[]> ReadWholeFieldAsync(PgRowReader reader, int ordinal)
    {
        using var stream = new MemoryStream();
        while (await reader.ReadFieldChunkAsync(ordinal, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken) is { Length: > 0 } chunk)
        {
            Assert.True(chunk.Length <= 64 * 1024);
            stream.Write(chunk);
        }
        return stream.ToArray();
    }

    [Fact]
    public async Task ReadFieldChunk_TextFieldLargerThanTransportSlice_ReassemblesToGetterValue()
    {
        string value = new('x', 200_000);
        byte[] wire = Concat(
            Frame('T', RowDescription(("label", (uint)PgType.Text))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes(value))),
            Complete("SELECT 1"),
            Ready());

        var reader = CreateReader(out var transport);
        await InitializedAsync(reader, transport, wire);

        var portions = new List<byte[]>();
        while (await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken) is { Length: > 0 } chunk)
            portions.Add(chunk);

        Assert.True(portions.Count >= 4);
        Assert.Equal(64 * 1024, portions[0].Length);
        Assert.All(portions, portion => Assert.True(portion.Length is > 0 and <= 64 * 1024));
        byte[] reassembled = Concat([.. portions]);
        Assert.Equal(Encoding.UTF8.GetBytes(value), reassembled);

        // Same wire through the materialized path: streamed bytes are the getter's bytes.
        var materialized = CreateReader(out var materializedTransport);
        await InitializedAsync(materialized, materializedTransport, wire);
        Assert.True(await materialized.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.Equal(value, materialized.GetText(0));
        Assert.Equal(Encoding.UTF8.GetBytes(materialized.GetText(0)!), reassembled);
    }

    [Fact]
    public async Task ReadFieldChunk_FirstPortionArrivesBeforeTransportCompletes()
    {
        string value = new('y', 150_000);
        byte[] valueBytes = Encoding.UTF8.GetBytes(value);
        byte[] rowFrame = Frame('D', DataRow(valueBytes));
        const int partialValueBytes = 989;
        int partialLength = 5 + 2 + 4 + partialValueBytes;

        var reader = CreateReader(out var transport);
        await InitializedAsync(reader, transport,
            Frame('T', RowDescription(("big", (uint)PgType.Text))), completeTransport: false);

        var events = new List<string>();
        bool producerCompleted = false;
        Feed(transport, rowFrame.AsSpan(0, partialLength).ToArray());
        events.Add("transport-partial-fed");

        byte[]? first = await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
        events.Add("first-chunk-received");

        Assert.False(producerCompleted);
        Assert.NotNull(first);
        Assert.Equal(partialValueBytes, first!.Length);
        Assert.True(first.Length < valueBytes.Length);
        Assert.Equal(valueBytes.AsSpan(0, partialValueBytes).ToArray(), first!);

        Feed(transport, rowFrame.AsSpan(partialLength).ToArray());
        Feed(transport, Concat(Complete("SELECT 1"), Ready()));
        reader.CompleteProducer(null);
        producerCompleted = true;
        events.Add("transport-completed");

        using var reassembled = new MemoryStream();
        reassembled.Write(first!);
        while (await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken) is { Length: > 0 } chunk)
            reassembled.Write(chunk);
        Assert.Equal(valueBytes, reassembled.ToArray());

        Assert.True(events.IndexOf("transport-partial-fed") < events.IndexOf("first-chunk-received"));
        Assert.True(events.IndexOf("first-chunk-received") < events.IndexOf("transport-completed"));
    }

    [Fact]
    public async Task ReadFieldChunk_ByteaValue_ReassemblesToGetterBytes()
    {
        byte[] raw = new byte[100_000];
        for (int i = 0; i < raw.Length; ++i) raw[i] = (byte)(i % 251);
        string wireText = "\\x" + Convert.ToHexString(raw).ToLowerInvariant();
        byte[] wire = Concat(
            Frame('T', RowDescription(("data", (uint)PgType.Bytea))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes(wireText))),
            Complete("SELECT 1"),
            Ready());

        var reader = CreateReader(out var transport);
        await InitializedAsync(reader, transport, wire);
        byte[] reassembled = await ReadWholeFieldAsync(reader, 0);
        Assert.Equal(Encoding.UTF8.GetBytes(wireText), reassembled);

        var materialized = CreateReader(out var materializedTransport);
        await InitializedAsync(materialized, materializedTransport, wire);
        Assert.True(await materialized.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.Equal(wireText, materialized.GetText(0));
        Assert.Equal(raw, materialized.Get<byte[]>(0));
    }

    [Fact]
    public async Task ReadFieldChunk_NullAndEmptyFields_MatchGetterSemantics()
    {
        byte[] wire = Concat(
            Frame('T', RowDescription(("a", (uint)PgType.Text), ("b", (uint)PgType.Text), ("c", (uint)PgType.Text))),
            Frame('D', DataRow(null, [], Encoding.UTF8.GetBytes("abc"))),
            Frame('D', DataRow(
                Encoding.UTF8.GetBytes("n1"), Encoding.UTF8.GetBytes("n2"), Encoding.UTF8.GetBytes("n3"))),
            Complete("SELECT 2"),
            Ready());

        var reader = CreateReader(out var transport);
        await InitializedAsync(reader, transport, wire);

        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadFieldChunk(3));

        Assert.Null(await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));

        byte[]? empty = await reader.ReadFieldChunkAsync(1, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(empty);
        Assert.Empty(empty!);

        Assert.Equal(Encoding.UTF8.GetBytes("abc"),
            await reader.ReadFieldChunkAsync(2, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        byte[]? marker = await reader.ReadFieldChunkAsync(2, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(marker);
        Assert.Empty(marker!);
        Assert.Equal(Encoding.UTF8.GetBytes("n3"),
            await reader.ReadFieldChunkAsync(2, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));

        await reader.DisposeAsync().AsTask().WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReadFieldChunk_AbandonMidField_NextResultSkipsRemainderCleanly()
    {
        byte[] wire = Concat(
            Frame('T', RowDescription(("big", (uint)PgType.Text))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes(new string('a', 120_000)))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes("second-row"))),
            Complete("SELECT 2"),
            Frame('T', RowDescription(("x", (uint)PgType.Text))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes("next-result"))),
            Complete("SELECT 1"),
            Ready());

        var reader = CreateReader(out var transport);
        await InitializedAsync(reader, transport, wire);

        byte[]? first = await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.Equal(64 * 1024, first!.Length);

        Assert.True(await reader.NextResultAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.Equal("x", reader.Fields[0].Name);
        Assert.Equal(Encoding.UTF8.GetBytes("next-result"),
            await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        byte[]? marker = await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(marker);
        Assert.Empty(marker!);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));

        Assert.False(await reader.NextResultAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadFieldChunk_AbandonMidField_ReadAsyncMaterializesNextRowCleanly()
    {
        byte[] wire = Concat(
            Frame('T', RowDescription(("v", (uint)PgType.Text))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes(new string('a', 120_000)))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes("row2-value"))),
            Complete("SELECT 2"),
            Ready());

        var reader = CreateReader(out var transport);
        await InitializedAsync(reader, transport, wire);

        byte[]? first = await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.Equal(64 * 1024, first!.Length);

        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.Equal("row2-value", reader.GetText(0));
        Assert.False(reader.IsNull(0));
        Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadFieldChunk_CancelMidField_ReaderEndsWithoutMixing()
    {
        byte[] rowFrame = Frame('D', DataRow(Encoding.UTF8.GetBytes(new string('a', 120_000))));
        const int partialLength = 5 + 2 + 4 + 989;

        var reader = CreateReader(out var transport);
        await InitializedAsync(reader, transport,
            Frame('T', RowDescription(("v", (uint)PgType.Text))), completeTransport: false);
        Feed(transport, rowFrame.AsSpan(0, partialLength).ToArray());

        byte[]? first = await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.Equal(989, first!.Length);

        Task<byte[]?> pending = reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken);
        reader.Cancel();
        reader.CompleteProducer(null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await pending.WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        await reader.DisposeAsync().AsTask().WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReadFieldChunk_DisposeMidField_DrainsCleanly()
    {
        byte[] wire = Concat(
            Frame('T', RowDescription(("v", (uint)PgType.Text))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes(new string('a', 120_000)))),
            Complete("SELECT 1"),
            Ready());

        var reader = CreateReader(out var transport);
        await InitializedAsync(reader, transport, wire);

        byte[]? first = await reader.ReadFieldChunkAsync(0, TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.Equal(64 * 1024, first!.Length);

        await reader.DisposeAsync().AsTask().WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<ObjectDisposedException>(
            () => reader.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task MaterializedRead_AndNextResult_UnchangedOnSameWire()
    {
        byte[] wire = Concat(
            Frame('T', RowDescription(("id", (uint)PgType.Int32), ("label", (uint)PgType.Text))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes("7"), Encoding.UTF8.GetBytes("hello"))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes("8"), null)),
            Complete("SELECT 2"),
            Frame('T', RowDescription(("n", (uint)PgType.Int32))),
            Frame('D', DataRow(Encoding.UTF8.GetBytes("42"))),
            Complete("SELECT 1"),
            Ready());

        var reader = CreateReader(out var transport);
        await InitializedAsync(reader, transport, wire);

        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.Equal(7, reader.Get<int>(0));
        Assert.Equal("hello", reader.GetText(1));
        Assert.False(reader.IsNull(1));

        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.Equal(8, reader.Get<int>(0));
        Assert.Null(reader.GetText(1));
        Assert.True(reader.IsNull(1));

        Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.True(await reader.NextResultAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.Equal("n", reader.Fields[0].Name);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        Assert.Equal(42, reader.Get<int>(0));
        Assert.False(await reader.NextResultAsync(TestContext.Current.CancellationToken).WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
    }
}
