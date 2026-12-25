using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using PgInline.Interop;

namespace PgInline;

/// <summary>Native COPY completion. Bytes count transfer payload, not wire framing
/// or durable effects. Rows is PostgreSQL's actual COPY command count.</summary>
public sealed record PgCopyResult(long Rows, long BytesTransferred, PgFormat Format, int ColumnCount, string CommandTag);

public sealed partial class PgInline
{
    public PgCopyResult CopyFrom(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyFromAsync(sql, source, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyFromAsync(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        SubmitCopyFrom(sql, source, options, progress, null);

    public PgCopyResult CopyTo(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyToAsync(sql, destination, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyToAsync(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        SubmitCopyTo(sql, destination, options, progress, null);

    /// <summary>Typed binary COPY FROM. Supply exact target column OIDs in SQL
    /// order, and rows of immutable parameters. The engine validates column
    /// OIDs/format before consuming the enumerable. Enumeration is lazy.</summary>
    public PgCopyResult CopyBinary(string sql, IReadOnlyList<uint> columnTypeOids, IEnumerable<PgParameter[]> rows,
        PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyBinaryAsync(sql, columnTypeOids, rows, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyBinaryAsync(string sql, IReadOnlyList<uint> columnTypeOids, IEnumerable<PgParameter[]> rows,
        PgCommandOptions options = default, IProgress<long>? progress = null) =>
        SubmitBinaryCopy(sql, columnTypeOids, rows, options, progress, null);

    internal Task<PgCopyResult> SubmitCopyFrom(string sql, Stream source, PgCommandOptions options,
        IProgress<long>? progress, PgTransaction? transaction)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("COPY source must be readable.", nameof(source));
        options.Validate();
        byte[] packet = WireRequest.Simple(sql);
        return Enqueue(() =>
        {
            using var transfer = new CopyTransfer(true,
                (memory, token) => source.ReadAsync(memory, token).AsTask().GetAwaiter().GetResult(), null, progress);
            return RunCopy(packet, transfer, true, null, options, transaction);
        }, options.CancellationToken);
    }

    internal Task<PgCopyResult> SubmitCopyTo(string sql, Stream destination, PgCommandOptions options,
        IProgress<long>? progress, PgTransaction? transaction)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("COPY destination must be writable.", nameof(destination));
        options.Validate();
        byte[] packet = WireRequest.Simple(sql);
        return Enqueue(() =>
        {
            using var transfer = new CopyTransfer(false, null, destination, progress);
            return RunCopy(packet, transfer, false, null, options, transaction);
        }, options.CancellationToken);
    }

    internal Task<PgCopyResult> SubmitBinaryCopy(string sql, IReadOnlyList<uint> columnTypeOids,
        IEnumerable<PgParameter[]> rows, PgCommandOptions options, IProgress<long>? progress, PgTransaction? transaction)
    {
        ArgumentNullException.ThrowIfNull(columnTypeOids);
        ArgumentNullException.ThrowIfNull(rows);
        uint[] types = columnTypeOids.ToArray();
        if (types.Length == 0 || types.Length > short.MaxValue || types.Contains(0u))
            throw new ArgumentException("Specify nonzero OIDs for the binary COPY columns.", nameof(columnTypeOids));
        options.Validate();
        byte[] packet = WireRequest.Simple(sql);
        return Enqueue(() =>
        {
            var source = new BinaryCopyInput(types, rows);
            try
            {
                using var transfer = new CopyTransfer(true, source.Read, null, progress);
                var result = RunCopy(packet, transfer, true, types, options, transaction);
                source.Dispose();
                return result;
            }
            catch
            {
                // Preserve the actual SQL or source error if cleanup also fails.
                try { source.Dispose(); } catch (Exception) { }
                throw;
            }
        }, options.CancellationToken);
    }

    private unsafe PgCopyResult RunCopy(byte[] packet, CopyTransfer transfer, bool import, uint[]? types,
        PgCommandOptions options, PgTransaction? transaction)
        => RunCopy(packet, transfer, import, types, options, transaction, _session, stateSink: null);

    // #88 S5: session COPY variant. Default behavior unchanged for the
    // default session; a nonzero handle (pool+gate validated by the
    // session layer) routes COPY and its cancel strictly by that
    // handle and reports ReadyForQuery state to the session sink.
    private unsafe PgCopyResult RunCopy(byte[] packet, CopyTransfer transfer, bool import, uint[]? types,
        PgCommandOptions options, PgTransaction? transaction, SessionHandle handle,
        Action<PgTransactionState>? stateSink)
    {
        EnsureUsable();
        if (transaction is not null) EnsureTransaction(transaction);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken, _copyShutdown.Token);
        linked.Token.ThrowIfCancellationRequested();
        // #98 S2 attempt 3: gated COPY validation equivalence (below)
        // runs exchange work on this thread before the native call; in
        // a gated lifetime the embedded backend guard does not exist
        // in the child, so direction/uniqueness/format/OID checks run
        // here first with the guard's exact SQLSTATEs/messages.
        if (SessionHandle.SpawnChildPrototypeEnabled)
            ValidateGatedCopy(packet, import, types, options, handle, stateSink);
        ulong id = (ulong)Interlocked.Increment(ref _nextRequest);
        transfer.RequestId = id;
        transfer.Session = handle;
        transfer.SessionPrevalidated = !handle.IsDefault;
        using var control = new CommandControl(id, options with { CancellationToken = linked.Token }, transfer.StopIo, handle,
            sessionPrevalidated: !handle.IsDefault);
        var gh = GCHandle.Alloc(transfer);
        try
        {
            fixed (byte* input = packet)
            fixed (uint* expected = types)
            {
                delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> read = import ? &CopyTransfer.Read : null;
                if (handle.IsDefault)
                    handle.ValidateSupported();
                else
                    SessionHandle.ValidateChildTransportGate();
                int rc = NativeMethods.Copy(handle.Value, input, (nuint)packet.Length, id, import ? 1 : 2,
                    expected, types?.Length ?? -1, read, &CopyTransfer.Write,
                    GCHandle.ToIntPtr(gh), out byte ready, out var output);
                try
                {
                    if (rc != 0 && rc != 1) FailForFault(handle, rc);
                    CheckStatus(rc, output, "Native COPY failed");
                    ApplyState((PgTransactionState)ready, stateSink);
                    // Gated late-cancel barrier (issue #100, linux-arm64
                    // CI): a gated cancel is a real CancelRequestPacket
                    // (backend pid+secret, no request-id correlation in
                    // the spawn path). FailedIo and CommandControl send
                    // it synchronously during the COPY, but the
                    // postmaster processes it asynchronously on a separate
                    // connection with no ack; if the backend finishes the
                    // COPY first (CopyFail/drain to ReadyForQuery), the
                    // pending cancel can still land on the caller's next
                    // statement on this session (57014). Absorb it here,
                    // before the original outcome is thrown, with a
                    // bounded delayed barrier on the same handle (see
                    // DrainLateGatedCancel): probing across a ~250 ms
                    // window makes a late arrival land on a barrier
                    // statement instead. This is a bounded drain, not
                    // protocol proof — a cancel arriving after the window
                    // can still land late. Embedded exchanges need no
                    // barrier: their cancel delivery is request-id scoped
                    // in-process.
                    if (SessionHandle.SpawnChildPrototypeEnabled &&
                        (transfer.IoError is not null || control.CancellationError() is not null))
                        DrainLateGatedCancel(handle, stateSink);
                    if (transfer.SqlError is { } sqlError)
                    {
                        Exception translated = control.Translate(sqlError);
                        if (!ReferenceEquals(translated, sqlError)) throw translated;
                        if (transfer.IoError is { } ioError && sqlError.SqlState == "57014")
                            ExceptionDispatchInfo.Capture(ioError).Throw();
                        throw sqlError;
                    }
                    if (transfer.IoError is { } ioFailure)
                    {
                        if (control.CancellationError(ioFailure) is { } cancelled) throw cancelled;
                        ExceptionDispatchInfo.Capture(ioFailure).Throw();
                    }
                    return transfer.GetResult();
                }
                finally { NativeMethods.Free(output.Data); }
            }
        }
        finally { gh.Free(); }
    }

    // Absorbs a late gated cancel for the COPY that just ended on this
    // handle. Runs on the dispatch thread that ran the COPY, after the
    // native exchange has consumed ReadyForQuery, so no other operation
    // on this session can interleave. Bounded delayed barrier: attempts
    // at ~0/25/75/150/250 ms; a clean attempt does NOT exit early,
    // because the async CancelRequestPacket (separate connection, no
    // ack, no request-id correlation) may still be in flight when the
    // first barrier completes — probing across the window makes a late
    // arrival land on a barrier SELECT (57014, swallowed) instead of
    // the caller's next statement. This is a bounded drain, not
    // protocol proof: a cancel arriving after the window can still
    // land late (accepted residual). Worst-case added latency is the
    // ~250 ms of sleeps plus barrier durations, paid only on this
    // gated-cancel-abort path (the caller condition is unchanged, so
    // no-cancel COPYs never enter here). A non-57014 SQL error ends
    // the barrier quietly (it is cleanup — e.g. SELECT 1 inside an
    // aborted transaction — and the original COPY outcome below is
    // preserved). A native fault still propagates: a faulted session
    // must surface, not be papered over. Synchronous by design:
    // RunCopy executes on the dispatcher thread and the barrier uses
    // default options (no token), so Thread.Sleep bounded delays are
    // the correct primitive here (the COPY's own token is already
    // cancelled on this path and must not gate the barrier).
    private void DrainLateGatedCancel(SessionHandle handle, Action<PgTransactionState>? stateSink)
    {
        int[] delaysMs = { 25, 50, 75, 100 };
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                _ = Exchange(WireRequest.Simple("SELECT 1"), ReplyKind.Query,
                    default, batchMember: false, handle, stateSink);
            }
            catch (PgSqlException ex) when (ex.SqlState == "57014")
            {
                // The late cancel was absorbed by this barrier statement;
                // keep probing until the window closes.
            }
            catch (PgSqlException)
            {
                return;
            }
            if (attempt >= delaysMs.Length)
                return;
            Thread.Sleep(delaysMs[attempt]);
        }
    }

    // #98 S2 attempt 3: client-side COPY guard equivalence for the
    // gated child lifetime. The embedded backend guard
    // (native/patches/0005-copy-streaming-guard.patch) enforces, before
    // CopyInResponse and before any source read: exactly one COPY
    // statement, matching direction/STDIN|STDOUT (0A000), and for
    // typed binary FROM the FORMAT binary option, column count and
    // per-column OID match (42804). The spawned child backend has no
    // bridge-supplied guard parameters, so the same checks run here
    // before the native COPY call; target OIDs are fetched from the
    // child itself on this session's connection. Rejections throw
    // before the COPY is sent: no source read, no partial write, and
    // the session stays usable. Embedded (non-gated) behavior is
    // unchanged -- the backend guard still applies there.
    private static PgSqlException GatedCopyGuardError(string sqlState, string message) =>
        new(new Dictionary<char, string>
        {
            ['S'] = "ERROR",
            ['V'] = "ERROR",
            ['C'] = sqlState,
            ['M'] = message,
        });

    private void ValidateGatedCopy(byte[] packet, bool import, uint[]? types,
        PgCommandOptions options, SessionHandle handle, Action<PgTransactionState>? stateSink)
    {
        // Simple-query packet: 'Q' + int32 length + sql + NUL.
        int declared = BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(1));
        string sql = Encoding.UTF8.GetString(packet.AsSpan(5, declared - 5));
        var tokens = TokenizeCopySql(sql);
        int pos = 0;

        PgSqlException Matching() => GatedCopyGuardError("0A000",
            "use the matching PgInline COPY streaming API for one STDIN/STDOUT operation");
        PgSqlException ExactlyOne() => GatedCopyGuardError("0A000",
            "COPY API requires exactly one COPY statement");

        (string? Text, bool Quoted, char Sym) Peek() =>
            pos < tokens.Count ? tokens[pos] : (null, false, '\0');
        bool IsWord(string word) =>
            Peek().Text is { } t && !Peek().Quoted &&
            string.Equals(t, word, StringComparison.OrdinalIgnoreCase);
        string TakeIdent()
        {
            var tok = Peek();
            if (tok.Text is null) throw Matching();
            pos++;
            return tok.Text;
        }
        void SkipBalancedParens()
        {
            // Peek() == '(' on entry.
            int depth = 0;
            do
            {
                var tok = Peek();
                if (tok.Text is null && tok.Sym == '\0') throw ExactlyOne();
                pos++;
                if (tok.Sym == '(') depth++;
                else if (tok.Sym == ')') depth--;
            } while (depth > 0);
        }

        if (!IsWord("COPY")) throw Matching();
        pos++;
        var qualified = new List<string>();
        List<string>? columns = null;
        bool subquery = false;
        if (Peek().Sym == '(')
        {
            subquery = true;
            SkipBalancedParens();
        }
        else
        {
            qualified.Add(TakeIdent());
            while (Peek().Sym == '.')
            {
                pos++;
                qualified.Add(TakeIdent());
            }
            if (Peek().Sym == '(')
            {
                pos++;
                columns = new List<string>();
                if (Peek().Sym != ')')
                {
                    for (;;)
                    {
                        columns.Add(TakeIdent());
                        if (Peek().Sym != ',') break;
                        pos++;
                    }
                }
                if (Peek().Sym != ')') throw ExactlyOne();
                pos++;
            }
        }

        bool from = IsWord("FROM");
        if (!from && !IsWord("TO")) throw Matching();
        pos++;
        if (from != import) throw Matching();
        if (subquery && from) throw Matching();
        if (from)
        {
            if (!IsWord("STDIN")) throw Matching();
        }
        else if (!IsWord("STDOUT")) throw Matching();
        pos++;

        bool formatBinary = false;
        if (Peek().Sym == '(')
        {
            // Option list: scan for FORMAT <word> at any nesting depth 1.
            pos++;
            int depth = 1;
            string? previousWord = null;
            while (depth > 0)
            {
                var tok = Peek();
                if (tok.Text is null && tok.Sym == '\0') throw ExactlyOne();
                pos++;
                if (tok.Sym == '(') depth++;
                else if (tok.Sym == ')') depth--;
                else if (tok.Text is { } word && !tok.Quoted)
                {
                    if (previousWord is not null &&
                        string.Equals(previousWord, "FORMAT", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(word, "binary", StringComparison.OrdinalIgnoreCase))
                        formatBinary = true;
                    previousWord = word;
                }
                else if (tok.Sym != '\0') previousWord = null;
            }
        }
        if (Peek().Sym == ';') pos++;
        if (pos != tokens.Count) throw ExactlyOne();

        if (types is null)
            return;
        // Typed binary FROM: FORMAT binary + count + OID equivalence,
        // checked before the COPY packet is ever sent (hence before
        // the first source read and with no partial write).
        if (!formatBinary)
            throw GatedCopyGuardError("42804", "binary COPY format or column count mismatch");
        string qualifiedName = string.Join(".", qualified.Select(
            q => "\"" + q.Replace("\"", "\"\"") + "\""));
        string tableLiteral = "'" + qualifiedName.Replace("'", "''") + "'";
        string query;
        if (columns is { } cols)
        {
            string names = string.Join(",", cols.Select(
                c => "'" + c.Replace("'", "''") + "'"));
            query = "SELECT a.atttypid::text FROM pg_attribute a WHERE a.attrelid = "
                + tableLiteral + "::regclass AND a.attname IN (" + names
                + ") AND NOT a.attisdropped ORDER BY array_position(ARRAY["
                + names + "]::text[], a.attname)";
        }
        else
        {
            query = "SELECT a.atttypid::text FROM pg_attribute a WHERE a.attrelid = "
                + tableLiteral + "::regclass AND a.attnum > 0 AND NOT a.attisdropped "
                + "ORDER BY a.attnum";
        }
        var reply = Exchange(WireRequest.Simple(query), ReplyKind.Query, options,
            batchMember: false, handle, stateSink);
        var actual = new List<ulong>(reply.Result.Rows.Count);
        foreach (var row in reply.Result.Rows)
        {
            if (row.Length == 0 || !ulong.TryParse(row[0], out var oid))
                throw GatedCopyGuardError("42804", "binary COPY column OID mismatch");
            actual.Add(oid);
        }
        if (actual.Count != types.Length)
            throw GatedCopyGuardError("42804", "binary COPY format or column count mismatch");
        for (int i = 0; i < types.Length; i++)
        {
            if (actual[i] != types[i])
                throw GatedCopyGuardError("42804", "binary COPY column OID mismatch");
        }
    }

    // Minimal COPY-statement tokenizer: words, quoted identifiers,
    // string literals (single token, content discarded), and symbols.
    // Whitespace and -- / /* */ comments are skipped.
    private static List<(string? Text, bool Quoted, char Sym)> TokenizeCopySql(string sql)
    {
        var tokens = new List<(string?, bool, char)>();
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 2;
                continue;
            }
            if (c == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < sql.Length)
                {
                    if (sql[i] == '"')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '"') { sb.Append('"'); i += 2; continue; }
                        i++;
                        break;
                    }
                    sb.Append(sql[i++]);
                }
                tokens.Add((sb.ToString(), true, '\0'));
                continue;
            }
            if (c == '\'')
            {
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                tokens.Add((null, false, 'S'));
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '$'))
                    i++;
                tokens.Add((sql[start..i], false, '\0'));
                continue;
            }
            tokens.Add((null, false, c));
            i++;
        }
        return tokens;
    }
}

public sealed partial class PgTransaction
{
    public PgCopyResult CopyFrom(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyFromAsync(sql, source, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyFromAsync(string sql, Stream source, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        _owner.SubmitCopyFrom(sql, source, options, progress, this);
    public PgCopyResult CopyTo(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyToAsync(sql, destination, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyToAsync(string sql, Stream destination, PgCommandOptions options = default, IProgress<long>? progress = null) =>
        _owner.SubmitCopyTo(sql, destination, options, progress, this);
    public PgCopyResult CopyBinary(string sql, IReadOnlyList<uint> columnTypeOids, IEnumerable<PgParameter[]> rows,
        PgCommandOptions options = default, IProgress<long>? progress = null) =>
        CopyBinaryAsync(sql, columnTypeOids, rows, options, progress).GetAwaiter().GetResult();
    public Task<PgCopyResult> CopyBinaryAsync(string sql, IReadOnlyList<uint> columnTypeOids, IEnumerable<PgParameter[]> rows,
        PgCommandOptions options = default, IProgress<long>? progress = null) =>
        _owner.SubmitBinaryCopy(sql, columnTypeOids, rows, options, progress, this);
}
