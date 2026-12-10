using System.Buffers.Binary;
using System.Text;
using PgInline.Interop;
using Xunit;

namespace PgInline.Tests;

/// <summary>Frontend/backend wire framing against hand-built PostgreSQL messages.</summary>
public sealed class WireProtocolTests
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

    private static byte[] DataRow(params string?[] values)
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
                var bytes = Encoding.UTF8.GetBytes(value);
                BinaryPrimitives.WriteInt32BigEndian(u32, bytes.Length);
                stream.Write(u32);
                stream.Write(bytes);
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

    private static byte[] Ready(char state = 'I') => Frame('Z', [(byte)state]);

    private static byte[] Complete(string tag) => Frame('C', CString(tag));

    [Fact]
    public void Parse_QueryReplyWithRowsAndTag()
    {
        var reply = WireResult.Parse(Concat(
            Frame('T', RowDescription(("id", (uint)PgType.Int32), ("label", (uint)PgType.Text))),
            Frame('D', DataRow("7", "hello")),
            Frame('D', DataRow("8", null)),
            Complete("SELECT 2"),
            Ready('T')), ReplyKind.Query);

        Assert.Equal(PgTransactionState.Active, reply.State);
        Assert.Null(reply.Error);
        Assert.Equal("SELECT 2", reply.Result.CommandTag);
        Assert.Equal(2, reply.Result.Rows.Count);
        Assert.Equal("hello", reply.Result.Rows[0][1]);
        Assert.Null(reply.Result.Rows[1][1]);
        Assert.Equal((uint)PgType.Int32, reply.Result.Fields[0].TypeOid);
        Assert.Equal("label", reply.Result.Fields[1].Name);
    }

    [Fact]
    public void Parse_ErrorReplyCarriesFields()
    {
        var errorBody = Concat(
            [(byte)'S', .. CString("ERROR")],
            [(byte)'C', .. CString("42601")],
            [(byte)'M', .. CString("syntax error")],
            [0]);
        var reply = WireResult.Parse(Concat(Frame('E', errorBody), Ready()), ReplyKind.Query);
        Assert.NotNull(reply.Error);
        Assert.Equal("42601", reply.Error!.SqlState);
        Assert.Equal("syntax error", reply.Error.Message);
        Assert.Equal("ERROR", reply.Error.Severity);
    }

    [Fact]
    public void Parse_PrepareReplyExposesParameterOids()
    {
        using var parameters = new MemoryStream();
        Span<byte> u16 = stackalloc byte[2];
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(u16, 2);
        parameters.Write(u16);
        BinaryPrimitives.WriteUInt32BigEndian(u32, 23);
        parameters.Write(u32);
        BinaryPrimitives.WriteUInt32BigEndian(u32, 25);
        parameters.Write(u32);
        var reply = WireResult.Parse(Concat(
            Frame('t', parameters.ToArray()),
            Frame('1', []),
            Ready()), ReplyKind.Prepare);
        Assert.Equal(new uint[] { 23, 25 }, reply.ParameterOids);
    }

    [Fact]
    public void Parse_CloseAndBindCompleteFrames()
    {
        var closed = WireResult.Parse(Concat(Frame('3', []), Ready()), ReplyKind.Close);
        Assert.Null(closed.Error);
        var queried = WireResult.Parse(Concat(
            Frame('2', []),
            Frame('n', []),
            Frame('T', RowDescription(("x", (uint)PgType.Int32))),
            Frame('D', DataRow("1")),
            Complete("SELECT 1"),
            Ready()), ReplyKind.Query);
        Assert.Single(queried.Result.Rows);
    }

    [Theory]
    [InlineData("no-ready")]
    [InlineData("query-incomplete")]
    [InlineData("prepare-missing-t")]
    [InlineData("prepare-missing-1")]
    [InlineData("close-missing-3")]
    public void Parse_RejectsIncompleteReplies(string scenario)
    {
        byte[] reply = scenario switch
        {
            "no-ready" => Concat(Frame('T', RowDescription(("x", 23))), Complete("SELECT 1")),
            "query-incomplete" => Concat(Frame('T', RowDescription(("x", 23))), Ready()),
            "prepare-missing-t" => Concat(Frame('1', []), Ready()),
            "prepare-missing-1" => Concat(
                Frame('t', [0, 1, 0, 0, 0, 23]), Ready()),
            _ => Concat(Frame('2', []), Ready()),
        };
        var expected = scenario.StartsWith("prepare", StringComparison.Ordinal) ? ReplyKind.Prepare :
            scenario.StartsWith("close", StringComparison.Ordinal) ? ReplyKind.Close : ReplyKind.Query;
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(reply, expected));
    }

    [Fact]
    public void Parse_RejectsDuplicateRowDescriptionAndDatarowFirst()
    {
        var rowDescription = Frame('T', RowDescription(("x", 23)));
        Assert.Throws<NotSupportedException>(() => WireResult.Parse(
            Concat(rowDescription, rowDescription, Ready()), ReplyKind.Query));
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(Frame('D', DataRow("1")), Ready()), ReplyKind.Query));
    }

    [Fact]
    public void Parse_RejectsBinaryFormatField()
    {
        var body = RowDescription(("x", 23));
        body[^1] = 1;
        body[^2] = 0;
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(Frame('T', body), Complete("SELECT 1"), Ready()), ReplyKind.Query));
    }

    [Fact]
    public void Parse_RejectsBadLengthsAndTrailingBytes()
    {
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            [(byte)'T', 0, 0, 0, 2], ReplyKind.Query));
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            [(byte)'T', 0, 0, 0, 100, 0], ReplyKind.Query));
        var valid = Concat(Complete("SELECT 1"), Ready());
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            [.. valid, 0x41], ReplyKind.Query));
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(Complete("SELECT 1"), Frame('Z', [(byte)'X'])), ReplyKind.Query));
    }

    [Fact]
    public void Parse_RejectsRowShapeProblems()
    {
        var description = Frame('T', RowDescription(("x", (uint)PgType.Int32)));
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(description, Frame('D', DataRow("1", "2")), Ready()), ReplyKind.Query));
        // Declared field length beyond the body.
        byte[] badRow = [0, 1, 0, 0, 0, 100, (byte)'x'];
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(description, Frame('D', badRow), Ready()), ReplyKind.Query));
        // Negative length other than -1 (NULL).
        byte[] negativeRow = [0, 1, 0xFF, 0xFF, 0xFF, 0xFE];
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(description, Frame('D', negativeRow), Ready()), ReplyKind.Query));
    }

    [Fact]
    public void Parse_RejectsDuplicateParameterDescription()
    {
        byte[] parameters = [0, 1, 0, 0, 0, 23];
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(Frame('t', parameters), Frame('t', parameters), Frame('1', []), Ready()),
            ReplyKind.Prepare));
    }

    [Fact]
    public void Parse_RejectsMalformedErrorFields()
    {
        byte[] unterminated = [(byte)'C', .. CString("42601")];
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(Frame('E', unterminated), Ready()), ReplyKind.Query));
        byte[] trailing = [(byte)'C', .. CString("42601"), 0, (byte)'x'];
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(Frame('E', trailing), Ready()), ReplyKind.Query));
    }

    [Fact]
    public void Parse_RejectsTruncatedFieldIntegers()
    {
        var body = Concat(RowDescription(("x", 23)), [0xFF]);
        Assert.Throws<InvalidDataException>(() => WireResult.Parse(
            Concat(Frame('T', body), Ready()), ReplyKind.Query));
    }

    private static List<(char Kind, byte[] Body)> Frames(byte[] packet)
    {
        var frames = new List<(char, byte[])>();
        var offset = 0;
        while (offset < packet.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(offset + 1, 4));
            Assert.True(length >= 4 && offset + 1 + length <= packet.Length);
            frames.Add(((char)packet[offset], packet.AsSpan(offset + 5, length - 4).ToArray()));
            offset += 1 + length;
        }
        return frames;
    }

    [Fact]
    public void WireRequest_SimpleFrameCarriesSql()
    {
        var frames = Frames(WireRequest.Simple("SELECT 1"));
        var frame = Assert.Single(frames);
        Assert.Equal('Q', frame.Kind);
        Assert.Equal("SELECT 1\0", Encoding.UTF8.GetString(frame.Body));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\0b")]
    public void WireRequest_SimpleRejectsInvalidSql(string? sql)
    {
        Assert.ThrowsAny<ArgumentException>(() => WireRequest.Simple(sql!));
    }

    [Fact]
    public void WireRequest_QueryFramesParseBindDescribeExecuteSync()
    {
        var packet = WireRequest.Query("SELECT $1, $2", [
            PgParameter.Int32(5), PgParameter.Null(PgType.Text), PgParameter.Text("x")]);
        var kinds = Frames(packet).Select(f => f.Kind).ToArray();
        Assert.Equal(new[] { 'P', 'B', 'D', 'E', 'S' }, kinds);
        var bindBody = Frames(packet)[1].Body;
        Assert.Contains(new byte[] { 0, 0, 0, 5 }, bindBody);
        Assert.Contains(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, bindBody);
    }

    [Fact]
    public void WireRequest_QueryValidation()
    {
        Assert.Throws<ArgumentNullException>(() => WireRequest.Query("SELECT 1", null!));
        Assert.Throws<ArgumentNullException>(() =>
            WireRequest.Query("SELECT 1", [PgParameter.Int32(1), null!]));
        var many = new PgParameter[65536];
        Array.Fill(many, PgParameter.Int32(1));
        Assert.Throws<ArgumentException>(() => WireRequest.Query("SELECT 1", many));
        Assert.Throws<ArgumentException>(() =>
            WireRequest.Simple(new string('x', 17 * 1024 * 1024)));
    }

    [Fact]
    public void WireRequest_PrepareBindCloseFrames()
    {
        var prepare = Frames(WireRequest.Prepare("stmt", "SELECT 1", [23]));
        Assert.Equal(new[] { 'P', 'D', 'S' }, prepare.Select(f => f.Kind).ToArray());
        Assert.Equal((byte)'S', prepare[1].Body[0]);

        var bind = Frames(WireRequest.Bind("stmt", [PgParameter.Text("v")]));
        Assert.Equal(new[] { 'B', 'D', 'E', 'S' }, bind.Select(f => f.Kind).ToArray());

        var close = Frames(WireRequest.Close("stmt"));
        Assert.Equal(new[] { 'C', 'S' }, close.Select(f => f.Kind).ToArray());
        Assert.Equal((byte)'S', close[0].Body[0]);
        Assert.Throws<ArgumentNullException>(() => WireRequest.Prepare("s", "SELECT 1", null!));
    }

    [Fact]
    public void CommandControl_TranslateAndNoSignalPaths()
    {
        using var control = new CommandControl(1, new PgCommandOptions(TestContext.Current.CancellationToken));
        var other = new PgSqlException(new Dictionary<char, string> { ['C'] = "23505" });
        Assert.Same(other, control.Translate(other));
        var cancelled = new PgSqlException(new Dictionary<char, string> { ['C'] = "57014" });
        // No cancellation signal was raised, so the PG error surfaces unchanged.
        Assert.Same(cancelled, control.Translate(cancelled));
        Assert.Null(control.CancellationError());
        Assert.Null(control.CancellationError(other));

        using var timed = new CommandControl(2,
            new PgCommandOptions(TestContext.Current.CancellationToken, TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void CommandControl_ValidatesOptionsAndDoubleDisposeIsSafe()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CommandControl(3, new PgCommandOptions(TestContext.Current.CancellationToken, TimeSpan.Zero)));
        var control = new CommandControl(4, new PgCommandOptions(TestContext.Current.CancellationToken));
        control.Dispose();
        control.Dispose();
    }
}
