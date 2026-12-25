using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Xunit;

namespace PgInline.Tests;

/// <summary>
/// S6 (#99) managed-seam receipts for the shared PgRowReader transport
/// boundary: the same Receive callback + bounded channel + reader state
/// machine serves the embedded producer and the gated child-transport
/// producer, so incremental first-row delivery, Receive backpressure and
/// cancel-discard are exercisable here with hand-built wire frames and
/// no engine. These tests do NOT exercise the native socket pump
/// (gated_stream_exchange / submit_gated_stream); that half is covered by
/// the S6 source trace (.pdca/s6-receipts/trace-gated-reader.md) and its
/// live confirmation remains pending CI on a glibc >= 2.39 host.
/// </summary>
public sealed class GatedReaderSeamTests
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

    private static byte[] SingleFieldRowDescription()
    {
        using var stream = new MemoryStream();
        Span<byte> u16 = stackalloc byte[2];
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(u16, 1);
        stream.Write(u16);
        stream.Write(CString("label"));
        BinaryPrimitives.WriteInt32BigEndian(u32, 0);
        stream.Write(u32);
        BinaryPrimitives.WriteUInt16BigEndian(u16, 0);
        stream.Write(u16);
        BinaryPrimitives.WriteUInt32BigEndian(u32, (uint)PgType.Text);
        stream.Write(u32);
        BinaryPrimitives.WriteUInt16BigEndian(u16, 0xFFFF);
        stream.Write(u16);
        BinaryPrimitives.WriteInt32BigEndian(u32, -1);
        stream.Write(u32);
        BinaryPrimitives.WriteUInt16BigEndian(u16, 0);
        stream.Write(u16);
        return stream.ToArray();
    }

    private static byte[] SingleFieldRow(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        using var stream = new MemoryStream();
        Span<byte> u16 = stackalloc byte[2];
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(u16, 1);
        stream.Write(u16);
        BinaryPrimitives.WriteInt32BigEndian(u32, bytes.Length);
        stream.Write(u32);
        stream.Write(bytes);
        return stream.ToArray();
    }

    private static byte[] Concat(params byte[][] parts)
    {
        using var stream = new MemoryStream();
        foreach (var part in parts)
            stream.Write(part);
        return stream.ToArray();
    }

    private static Channel<byte[]> BoundedTransport(int capacity) => Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });

    private static void Feed(Channel<byte[]> transport, byte[] chunk) =>
        transport.Writer.WriteAsync(chunk).AsTask().GetAwaiter().GetResult();

    // Receive is [UnmanagedCallersOnly]: invoke it through its unmanaged
    // function pointer exactly as the native producer does.
    private static unsafe int InvokeReceive(nint context, byte[] payload)
    {
        delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> receive = &PgRowReader.Receive;
        fixed (byte* p = payload)
            return receive(context, p, (nuint)payload.Length);
    }

    private static async Task AssertBlockedAsync(Task<int> receiveTask)
    {
        var winner = await Task.WhenAny(
            receiveTask,
            Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));
        Assert.NotSame(receiveTask, winner);
    }

    private static async Task CleanupAsync(PgRowReader reader)
    {
        reader.Abort();
        reader.CompleteProducer(null);
        await reader.DisposeAsync().AsTask().WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReadAsync_FirstRowDeliveredBeforeProducerCompletes()
    {
        var transport = BoundedTransport(8);
        var reader = new PgRowReader(null, transport, CancellationToken.None);
        try
        {
            Feed(transport, Frame('T', SingleFieldRowDescription()));
            await reader.InitializeAsync().WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
            Assert.Equal(1, reader.FieldCount);

            // Only the first row exists in the transport; the producer is
            // still open (no CommandComplete, no ReadyForQuery, no
            // CompleteProducer). A whole-response-buffering reader could
            // not return this row yet.
            Feed(transport, Frame('D', SingleFieldRow("alpha")));
            bool first = await reader.ReadAsync(TestContext.Current.CancellationToken)
                .WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
            Assert.True(first);
            Assert.Equal("alpha", reader.GetText(0));
            Assert.False(transport.Reader.Completion.IsCompleted);

            Feed(transport, Concat(
                Frame('D', SingleFieldRow("beta")),
                Frame('C', CString("SELECT 2")),
                Frame('Z', [(byte)'I'])));
            reader.CompleteProducer(null);

            Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken)
                .WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
            Assert.Equal("beta", reader.GetText(0));
            Assert.False(await reader.ReadAsync(TestContext.Current.CancellationToken)
                .WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
            Assert.Equal("SELECT 2", reader.CommandTag);
            Assert.False(await reader.NextResultAsync(TestContext.Current.CancellationToken)
                .WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken));
        }
        finally
        {
            await CleanupAsync(reader);
        }
    }

    [Fact]
    public async Task Receive_BlocksWhenBoundedChannelFull_ThenCompletesAfterDrain()
    {
        var transport = BoundedTransport(1);
        var reader = new PgRowReader(null, transport, CancellationToken.None);
        var handle = GCHandle.Alloc(reader);
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        Task<int>? receiveTask = null;
        try
        {
            Assert.True(transport.Writer.TryWrite([(byte)0xEE]));

            receiveTask = Task.Run(() => InvokeReceive(GCHandle.ToIntPtr(handle), payload));

            // Bounded in-flight contract: with the single channel slot
            // taken, the native producer callback must block (backpressure
            // reaches the producer) instead of buffering unboundedly.
            await AssertBlockedAsync(receiveTask);

            Assert.True(transport.Reader.TryRead(out byte[]? first));
            Assert.Equal([(byte)0xEE], first);

            int rc = await receiveTask.WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
            Assert.Equal(0, rc);

            Assert.True(transport.Reader.TryRead(out byte[]? second));
            Assert.Equal(payload, second);
        }
        finally
        {
            reader.Abort();
            if (receiveTask is not null && !receiveTask.IsCompleted)
            {
                await receiveTask.WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
            }
            handle.Free();
            await CleanupAsync(reader);
        }
    }

    [Fact]
    public async Task Receive_CancelUnblocksBlockedProducerAndDiscardsPayload()
    {
        var transport = BoundedTransport(1);
        var reader = new PgRowReader(null, transport, CancellationToken.None);
        var handle = GCHandle.Alloc(reader);
        byte[] payload = [9, 9, 9, 9];
        Task<int>? receiveTask = null;
        try
        {
            Assert.True(transport.Writer.TryWrite([(byte)0xEE]));

            receiveTask = Task.Run(() => InvokeReceive(GCHandle.ToIntPtr(handle), payload));

            await AssertBlockedAsync(receiveTask);

            // Cancel/dispose switches Receive to discard: the blocked
            // producer callback returns 0 promptly (native side keeps
            // draining to its boundary) and the payload is not enqueued.
            reader.Abort();

            int rc = await receiveTask.WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
            Assert.Equal(0, rc);

            Assert.True(transport.Reader.TryRead(out byte[]? buffered));
            Assert.Equal([(byte)0xEE], buffered);
            Assert.False(transport.Reader.TryRead(out _));
        }
        finally
        {
            if (receiveTask is not null && !receiveTask.IsCompleted)
            {
                await receiveTask.WaitAsync(AsyncTimeout, TestContext.Current.CancellationToken);
            }
            handle.Free();
            await CleanupAsync(reader);
        }
    }
}
