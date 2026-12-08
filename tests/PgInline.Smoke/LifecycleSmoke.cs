using System.Diagnostics;

namespace PgInline.Smoke;

internal static class LifecycleSmoke
{
    internal static async Task RunAsync(PgInline db, bool writing)
    {
        await TransactionsAsync(db, writing);
        await AsyncCommandsAsync(db);
        await StreamingAsync(db);
    }

    private static async Task TransactionsAsync(PgInline db, bool writing)
    {
        if (writing)
            db.Execute("CREATE TABLE tx_durable (id int PRIMARY KEY)");
        else
            Require(db.Scalar<long>("SELECT count(*) FROM tx_durable WHERE id=1") == 1, "Committed transaction was not persisted.");
        db.Execute("CREATE TEMP TABLE tx_probe (id int PRIMARY KEY)");
        Require(db.TransactionState == PgTransactionState.Idle, "Unexpected initial transaction state.");
        await using (var tx = await db.BeginTransactionAsync(PgIsolationLevel.Serializable))
        {
            Require(tx.State == PgTransactionState.Active &&
                tx.Query("SHOW transaction_isolation").Get<string>(0, 0) == "serializable", "Wrong isolation level.");
            await ExpectAsync<InvalidOperationException>(async () => { await db.BeginTransactionAsync(); });
            Require(await tx.ExecuteAsync("INSERT INTO tx_probe VALUES($1)", default, PgParameter.Int32(1)) == 1, "Typed transaction DML failed.");
            const string savepoint = "quoted \" savepoint";
            await tx.SavepointAsync(savepoint);
            tx.Execute("INSERT INTO tx_probe VALUES(2)");
            await SqlErrorAsync("23505", async () => { await tx.ExecuteAsync("INSERT INTO tx_probe VALUES(1)"); });
            Require(tx.State == PgTransactionState.Failed && db.TransactionState == PgTransactionState.Failed, "ReadyForQuery E was lost.");
            await SqlErrorAsync("25P02", async () => { await tx.QueryAsync("SELECT 1"); });
            await ExpectAsync<InvalidOperationException>(() => tx.CommitAsync());
            await tx.RollbackToAsync(savepoint);
            Require(tx.State == PgTransactionState.Active && tx.Query("SELECT count(*) FROM tx_probe").Get<long>(0, 0) == 1,
                "Rollback to savepoint did not recover the aborted transaction.");
            await tx.ReleaseAsync(savepoint);
            if (writing) tx.Execute("INSERT INTO tx_durable VALUES(1)");
            await tx.CommitAsync();
            Require(tx.IsCompleted && db.TransactionState == PgTransactionState.Idle, "Commit did not return to idle.");
            await ExpectAsync<InvalidOperationException>(async () => { await tx.QueryAsync("SELECT 1"); });
        }
        await using (var tx = await db.BeginTransactionAsync(PgIsolationLevel.RepeatableRead))
        {
            tx.Execute("INSERT INTO tx_probe VALUES(3)");
            // Dispose rolls back rather than committing.
        }
        Require(db.Scalar<long>("SELECT count(*) FROM tx_probe") == 1, "Transaction disposal failed to roll back.");
        using (var tx = db.BeginTransaction(readOnly: true))
        {
            Require(tx.Query("SHOW transaction_read_only").GetText(0, 0) == "on", "Read-only transaction not applied.");
            await SqlErrorAsync("25006", async () => { await tx.ExecuteAsync("INSERT INTO tx_durable VALUES(99)"); });
            tx.Rollback();
        }
        db.Execute("BEGIN");
        Require(db.TransactionState == PgTransactionState.Active, "Raw BEGIN state not tracked.");
        db.Execute("ROLLBACK");
        Require(db.TransactionState == PgTransactionState.Idle, "Raw rollback state not tracked.");
        Console.WriteLine("PASS: transaction-savepoints");
        Console.WriteLine("PASS: transaction-state");
    }

    private static async Task AsyncCommandsAsync(PgInline db)
    {
        db.Execute("CREATE TEMP TABLE async_probe (id int)");
        using var runningCancellation = new CancellationTokenSource();
        Task<PgResult> running = db.QueryAsync("SELECT pg_sleep(12)", runningCancellation.Token);
        await Task.Delay(250);
        Require(!running.IsCompleted, "Async query unexpectedly completed or blocked its caller.");
        using var queuedCancellation = new CancellationTokenSource();
        Task<PgResult> queued = db.QueryAsync("INSERT INTO async_probe VALUES(1)", queuedCancellation.Token);
        Task<PgResult> after = db.QueryAsync("SELECT 42", CancellationToken.None);
        queuedCancellation.Cancel();
        await ExpectAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(3)));
        Require(!running.IsCompleted && !after.IsCompleted, "Queued cancellation must not affect executing or later commands.");
        runningCancellation.Cancel();
        await ExpectAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(8)));
        Require((await after.WaitAsync(TimeSpan.FromSeconds(8))).Get<int>(0, 0) == 42, "Queue did not recover after cancellation.");
        Require(db.Scalar<long>("SELECT count(*) FROM async_probe") == 0, "Cancelled queued command executed.");
        Console.WriteLine("PASS: async-fifo-queued-cancel");

        var timer = Stopwatch.StartNew();
        await SqlTimeoutAsync(() => db.QueryAsync("SELECT pg_sleep(12)",
            new PgCommandOptions(Timeout: TimeSpan.FromMilliseconds(150))).WaitAsync(TimeSpan.FromSeconds(8)));
        Require(timer.Elapsed < TimeSpan.FromSeconds(8) && db.TransactionState == PgTransactionState.Idle,
            "Timeout did not interrupt a native latch wait.");
        await using (var tx = await db.BeginTransactionAsync())
        {
            await SqlTimeoutAsync(() => tx.QueryAsync("SELECT pg_sleep(12)",
                new PgCommandOptions(Timeout: TimeSpan.FromMilliseconds(150))).WaitAsync(TimeSpan.FromSeconds(8)));
            Require(tx.State == PgTransactionState.Failed, "Cancelled transaction did not become aborted.");
            await tx.RollbackAsync();
        }
        await SqlTimeoutAsync(() => db.QueryAsync(
            "DO 'BEGIN FOR i IN 1..10000000 LOOP PERFORM i; END LOOP; END;'",
            new PgCommandOptions(Timeout: TimeSpan.FromMilliseconds(150))).WaitAsync(TimeSpan.FromSeconds(10)));
        Require(await db.ScalarAsync<int>("SELECT 42") == 42, "CPU-bound cancellation did not recover.");
        using (var late = new CancellationTokenSource())
        {
            Require((await db.QueryAsync("SELECT 43", late.Token)).Get<int>(0, 0) == 43, "Async result failed.");
            late.Cancel();
            Require(await db.ScalarAsync<int>("SELECT 44") == 44, "Late cancellation affected the next request.");
        }
        // One queue for prepared and ordinary calls, including callers not
        // using Task.Run or a pool of threads blocked on native interop.
        await using (var prepared = await db.PrepareAsync("SELECT $1::int"))
        {
            var jobs = Enumerable.Range(0, 48).Select(i => prepared.QueryAsync(default, PgParameter.Int32(i))).ToArray();
            var results = await Task.WhenAll(jobs);
            for (int i = 0; i < results.Length; ++i)
                Require(results[i].Get<int>(0, 0) == i, "Concurrent prepared async result was corrupted.");
        }
        Require(await db.ScalarAsync<int>("SELECT 45") == 45, "Async recovery failed.");
        Console.WriteLine("PASS: active-cancel-timeout");
    }

    private static async Task StreamingAsync(PgInline db)
    {
        await using (var reader = await db.OpenReaderAsync("SELECT i, repeat('x', 1024) AS label FROM generate_series(1, 20000) AS i"))
        {
            Require(reader.FieldCount == 2 && reader.GetOrdinal("label") == 1 &&
                reader.Fields[0].TypeOid == (uint)PgType.Int32, "Streaming metadata missing.");
            await ExpectAsync<InvalidOperationException>(async () => { await db.QueryAsync("SELECT 1", CancellationToken.None); });
            int count = 0;
            while (await reader.ReadAsync())
            {
                count++;
                Require(reader.Get<int>(0) == count && reader.Get<string>(1).Length == 1024, "Streaming row corrupted.");
            }
            Require(count == 20000 && reader.CommandTag == "SELECT 20000" && !await reader.NextResultAsync(),
                "Streaming result larger than 16 MiB was truncated.");
        }
        await using (var reader = await db.OpenReaderAsync("SELECT repeat('x', 17 * 1024 * 1024), decode(repeat('ab', 9 * 1024 * 1024), 'hex')"))
        {
            Require(await reader.ReadAsync(), "Large field row missing.");
            string text = reader.Get<string>(0);
            byte[] binary = reader.Get<byte[]>(1);
            Require(text.Length == 17 * 1024 * 1024 && text[0] == 'x' && text[^1] == 'x' &&
                binary.Length == 9 * 1024 * 1024 && binary[0] == 0xab && binary[^1] == 0xab,
                "Large text/bytea fields lost data.");
            Require(!await reader.ReadAsync() && !await reader.NextResultAsync(), "Large row was not fully drained.");
        }
        Console.WriteLine("PASS: streaming-large-results");

        await using (var reader = await db.OpenReaderAsync("SELECT 1 AS a; SELECT NULL::text AS b; INSERT INTO async_probe VALUES(3); SELECT 4 AS d"))
        {
            Require(await reader.ReadAsync() && reader.Get<int>(0) == 1 && !await reader.ReadAsync(), "First result failed.");
            Require(await reader.NextResultAsync() && reader.Fields[0].Name == "b" &&
                await reader.ReadAsync() && reader.IsNull(0) && !await reader.ReadAsync(), "NULL result failed.");
            Require(await reader.NextResultAsync() && reader.FieldCount == 0 &&
                reader.AffectedRows == 1 && !await reader.ReadAsync(), "Non-row command result failed.");
            Require(await reader.NextResultAsync() && await reader.ReadAsync() && reader.Get<int>(0) == 4 &&
                !await reader.ReadAsync() && !await reader.NextResultAsync(), "Last result failed.");
        }
        await using (var reader = await db.OpenReaderAsync("SELECT generate_series(1, 100000); SELECT 7"))
        {
            Require(await reader.ReadAsync() && reader.Get<int>(0) == 1, "Early-drain result missing.");
            Require(await reader.NextResultAsync() && await reader.ReadAsync() && reader.Get<int>(0) == 7, "NextResult did not drain previous rows.");
        }
        await using (var prepared = await db.PrepareAsync("SELECT generate_series(1,$1::int)"))
        await using (var reader = await prepared.OpenReaderAsync(default, PgParameter.Int32(3)))
        {
            Require(await reader.ReadAsync() && reader.Get<int>(0) == 1, "Prepared streaming failed.");
            // Early disposal drains; statement remains reusable.
        }
        var errorReader = await db.OpenReaderAsync("SELECT 1; SELECT 1/0");
        Require(await errorReader.ReadAsync() && errorReader.Get<int>(0) == 1, "First result preceding an error missing.");
        await SqlErrorAsync("22012", () => errorReader.DisposeAsync().AsTask());
        Require(db.Scalar<int>("SELECT 46") == 46, "Streaming error did not recover the session.");
        Console.WriteLine("PASS: streaming-multiple-drain");

        await using (var reader = await db.OpenReaderAsync("SELECT i, repeat('x', 1024) FROM generate_series(1, 200000) AS i"))
        {
            Require(await reader.ReadAsync(), "Cancelable stream did not start.");
            reader.Cancel();
            await ExpectAsync<OperationCanceledException>(() => reader.ReadAsync().WaitAsync(TimeSpan.FromSeconds(8)));
        }
        Require(db.TransactionState == PgTransactionState.Idle && db.Scalar<int>("SELECT 47") == 47,
            "Cancelled stream did not recover the session.");
        Console.WriteLine("PASS: streaming-cancel");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task SqlTimeoutAsync(Func<Task> action)
    {
        try { await action(); }
        catch (TimeoutException ex) when (ex.InnerException is PgSqlException { SqlState: "57014" })
        {
            return;
        }
        throw new InvalidOperationException("Expected a PostgreSQL 57014 translated into a command timeout.");
    }

    private static async Task SqlErrorAsync(string state, Func<Task> action)
    {
        try { await action(); }
        catch (PgSqlException ex)
        {
            Require(ex.SqlState == state, $"Expected SQLSTATE {state}, got {ex.SqlState}: {ex.Message}");
            return;
        }
        throw new InvalidOperationException($"Expected SQLSTATE {state}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
