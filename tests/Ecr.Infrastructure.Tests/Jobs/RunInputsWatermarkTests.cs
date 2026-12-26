// tests/Ecr.Infrastructure.Tests/Jobs/RunInputsWatermarkTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ W15z M7 (огляд b11 №3): межа входів прогону документа (<c>calc.CalculationRun.InputsCellChangeWatermark</c>) — закомічений
/// журнал комірок на старті прогону; прогін, що не перерахував затверджене (оригінал чи копію), межі не піднімає.
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально, scratchpad\m11): (1) знімок без табличного блокування (<c>IDENT_CURRENT</c> одразу) — червона «правка в
/// польоті»; (2) <c>EffectiveInputsWatermark</c> ігнорує <c>partial</c> — червоні «затверджений оригінал/копія»;
/// (3) <c>ApprovalsAsync</c> лише оригінали — червона «копія»; (4) межа попереднього не читається (<c>null</c>) — червоні
/// «затверджений …» (очікують W1).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Decision", "D-570")]
public sealed class RunInputsWatermarkTests(SqlServerFixture sql)
{
    private static readonly PeriodKey January = new(202601);
    private static readonly DateTime At = new(2061, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// (c): правка, вставлена, але ще не закомічена (мітка — початок її транзакції), до межі не входить: знімок чекає її коміту
    /// (або «невідомо» за таймаутом), а не бере <c>IDENT_CURRENT</c>, що вже її видав. 20/20 локально.
    /// </summary>
    [Fact]
    public async Task Межа_не_бачить_правки_в_польоті_і_чекає_її_коміту()
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: January.Value);
        await using var writer = new SqlConnection(sql.ConnectionString);
        await writer.OpenAsync();
        await using var tx = (SqlTransaction)await writer.BeginTransactionAsync();
        long inFlight;
        await using (var insert = writer.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                            ChangedByUserId, Origin)
                OUTPUT INSERTED.Id
                VALUES (@at, @period, @doc, @row, N'R1', @column, N'1', N'2', 1, N'UserEdit');
                """;
            insert.Parameters.AddWithValue("@at", At);
            insert.Parameters.AddWithValue("@period", January.Value);
            insert.Parameters.AddWithValue("@doc", document.DocumentId);
            insert.Parameters.AddWithValue("@row", document.RowIds[0]);
            insert.Parameters.AddWithValue("@column", document.ColumnDefIds[1]);
            inFlight = (long)(await insert.ExecuteScalarAsync())!;
        }

        await using (var db = sql.CreateContext())
        {
            Assert.Null(await CellChangeWatermarks.CommittedAsync(db, CancellationToken.None, lockTimeoutMs: 300));
        }

        await using var waiting = sql.CreateContext();
        var capture = CellChangeWatermarks.CommittedAsync(waiting, CancellationToken.None, lockTimeoutMs: 30_000);
        await Task.Delay(300);
        Assert.False(capture.IsCompleted);

        await tx.CommitAsync();
        var watermark = await capture;
        Assert.NotNull(watermark);
        Assert.True(watermark >= inFlight, $"межа {watermark} < закомічена правка {inFlight}");
    }

    /// <summary>
    /// While an import holds the journal, the boundary cannot be had; asking for it must not make the edits of other documents stand
    /// behind the request for as long as it is patient.
    /// </summary>
    /// <remarks>
    /// Many editors: on a server of 16 processors and more the lock of a table is divided, and only the edits that fall into the part
    /// where the request waits, or into those it has got already, stand behind it. On a smaller one every edit does.
    /// </remarks>
    [Fact]
    public async Task An_edit_of_another_document_does_not_wait_while_the_boundary_is_asked_for()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var imported = await builder.BuildAsync(periodKey: January.Value);
        var other = await builder.BuildAsync(periodKey: January.Value);
        await using var import = new SqlConnection(sql.ConnectionString);
        await import.OpenAsync();
        await using var tx = (SqlTransaction)await import.BeginTransactionAsync();
        await JournalAsync(import, tx, imported);

        await using var db = sql.CreateContext();
        var capture = CellChangeWatermarks.CommittedAsync(db, CancellationToken.None);
        var waits = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            await using var editor = new SqlConnection(sql.ConnectionString);
            await editor.OpenAsync();
            var slowest = 0L;
            while (!capture.IsCompleted)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await JournalAsync(editor, null, other);
                slowest = Math.Max(slowest, watch.ElapsedMilliseconds);
                await Task.Delay(5);
            }

            return slowest;
        })));

        Assert.Null(await capture);
        Assert.True(waits.Max() < 1_000, $"the slowest edits waited, ms: {string.Join(", ", waits.OrderDescending().Take(8))}");
    }

    /// <summary>Short edits that never leave the journal alone don't take the boundary away: it is had, and holds what was committed.</summary>
    [Theory]
    [InlineData(4, 10)]
    [InlineData(8, 40)]
    [InlineData(4, 300)] // longer than a short attempt: only the last, longer one can have it
    public async Task The_boundary_is_had_between_short_edits_that_follow_each_other(int editors, int heldMs)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: January.Value);
        using var stop = new CancellationTokenSource();
        var work = Enumerable.Range(0, editors).Select(_ => Task.Run(async () =>
        {
            await using var editor = new SqlConnection(sql.ConnectionString);
            await editor.OpenAsync();
            while (!stop.IsCancellationRequested)
            {
                await using var tx = (SqlTransaction)await editor.BeginTransactionAsync();
                await JournalAsync(editor, tx, document);
                await Task.Delay(heldMs);
                await tx.CommitAsync();
            }
        })).ToList();

        var missed = 0;
        for (var i = 0; i < 20; i++)
        {
            var committed = await CellChangeAsync(document);
            await using var db = sql.CreateContext();
            var boundary = await CellChangeWatermarks.CommittedAsync(db, CancellationToken.None);
            missed += boundary is null ? 1 : 0;
            Assert.True(boundary is null || boundary >= committed, $"boundary {boundary}, committed {committed}");
        }

        await stop.CancelAsync();
        await Task.WhenAll(work);
        Assert.Equal(0, missed);
    }

    /// <summary>
    /// A person stops the job while it stands behind an import. The connection goes back as it came: a transaction left open would hold
    /// everything the job writes next, and the short lock timeout would break its next wait.
    /// </summary>
    /// <param name="held">The caller keeps the connection open; otherwise it goes back to the pool.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancel_in_the_middle_of_an_attempt_leaves_nothing_on_the_connection(bool held)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: January.Value);
        await using var import = new SqlConnection(sql.ConnectionString);
        await import.OpenAsync();
        await using var tx = (SqlTransaction)await import.BeginTransactionAsync();
        await JournalAsync(import, tx, document);

        // A pool of its own with one connection: what is asked afterwards is asked of the same one.
        var pool = new SqlConnectionStringBuilder(sql.ConnectionString) { MaxPoolSize = 1, ApplicationName = $"cancel-{Guid.NewGuid():N}" };
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(pool.ConnectionString).Options);
        if (held)
        {
            await db.Database.OpenConnectionAsync();
        }

        for (var cancelAfterMs = 20; cancelAfterMs <= 90; cancelAfterMs += 10)
        {
            using var stop = new CancellationTokenSource(cancelAfterMs);
            await Assert.ThrowsAnyAsync<Exception>(() => CellChangeWatermarks.CommittedAsync(db, stop.Token));
            Assert.Equal(0, await OpenTransactionsOfAsync(pool.ApplicationName));

            var state = await db.Database.SqlQuery<int>($"SELECT @@TRANCOUNT * 1000000 + @@LOCK_TIMEOUT AS Value").SingleAsync();
            Assert.Equal(-1, state);
        }
    }

    /// <summary>When putting the connection in order fails too, the caller still sees the cancel, and the failure is in the log.</summary>
    [Fact]
    public async Task A_cleanup_that_fails_does_not_hide_the_cancel()
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: January.Value);
        await using var import = new SqlConnection(sql.ConnectionString);
        await import.OpenAsync();
        await using var tx = (SqlTransaction)await import.BeginTransactionAsync();
        await JournalAsync(import, tx, document);

        var pool = new SqlConnectionStringBuilder(sql.ConnectionString) { MaxPoolSize = 1, ApplicationName = $"cleanup-{Guid.NewGuid():N}" };
        var log = new Lines();
        var options = new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(pool.ConnectionString)
            .AddInterceptors(new CleanupFails()).Options;
        await using (var db = new EcrDbContext(options))
        {
            // Connected and compiled beforehand, so the cancel meets an attempt and not the connecting.
            Assert.Null(await CellChangeWatermarks.CommittedAsync(db, CancellationToken.None, lockTimeoutMs: 0));
            using var stop = new CancellationTokenSource(50);
            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => CellChangeWatermarks.CommittedAsync(db, stop.Token, logger: log));
            Assert.DoesNotContain(CleanupFails.Text, thrown.ToString(), StringComparison.Ordinal);
        }

        Assert.Contains(log.Failures, f => f.Message == CleanupFails.Text);

        // The connection is closed for good; the server ends the session, with its transaction, a moment later.
        // One that went back to the pool keeps the transaction the whole time.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var open = await OpenTransactionsOfAsync(pool.ApplicationName);
        while (open != 0 && waited.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(50);
            open = await OpenTransactionsOfAsync(pool.ApplicationName);
        }

        Assert.Equal(0, open);
    }

    private sealed class Lines : Microsoft.Extensions.Logging.ILogger
    {
        public List<Exception> Failures { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
            {
                Failures.Add(exception);
            }
        }
    }

    private sealed class CleanupFails : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public const string Text = "the cleanup failed";

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(Text);
    }

    private async Task<int> OpenTransactionsOfAsync(string application)
    {
        await using var db = sql.CreateContext();
        return await db.Database
            .SqlQuery<int>($"SELECT COALESCE(SUM(open_transaction_count), 0) AS Value FROM sys.dm_exec_sessions WHERE program_name = {application}")
            .SingleAsync();
    }

    private static async Task JournalAsync(SqlConnection connection, SqlTransaction? tx, TestDocument document)
    {
        await using var insert = connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin)
            VALUES (@at, @period, @doc, @row, N'R1', @column, N'1', N'2', 1, N'UserEdit');
            """;
        insert.Parameters.AddWithValue("@at", At);
        insert.Parameters.AddWithValue("@period", January.Value);
        insert.Parameters.AddWithValue("@doc", document.DocumentId);
        insert.Parameters.AddWithValue("@row", document.RowIds[0]);
        insert.Parameters.AddWithValue("@column", document.ColumnDefIds[1]);
        await insert.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Повний_прогін_документа_ставить_межу_не_нижчу_за_закомічену_правку()
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: January.Value);
        var edit = await CellChangeAsync(document);

        await RunAsync(document, At);

        var watermark = Assert.Single(await WatermarksAsync(document));
        Assert.NotNull(watermark);
        Assert.True(watermark >= edit, $"межа {watermark} < правка {edit}");
    }

    /// <summary>
    /// Прогін після затвердження оригіналу аркуша чи КОПІЇ (затверджені числа він не переписує) бере межу попереднього
    /// актуального прогону: правка між прогонами в межу не входить. Без попереднього прогону — межі немає.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Затверджений_оригінал_чи_копія_не_піднімає_межу(bool copy, bool previousRun)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: January.Value);
        if (previousRun)
        {
            await RunAsync(document, At);
        }

        var edit = await CellChangeAsync(document);
        await ApproveAsync(builder, document, copy);

        await RunAsync(document, At.AddHours(1));

        var watermarks = await WatermarksAsync(document);
        Assert.Equal(previousRun ? 2 : 1, watermarks.Count);
        if (previousRun)
        {
            Assert.NotNull(watermarks[0]);
            Assert.Equal(watermarks[0], watermarks[1]);
            Assert.True(watermarks[1] < edit, $"межа {watermarks[1]} ≥ правка {edit} після затвердження");
        }
        else
        {
            Assert.Null(watermarks[0]);
        }
    }

    /// <summary>
    /// ✎ Огляд b11 №4 (LOW): прогін «з затвердженими» (<c>-dependents-approved</c>, <c>IncludeApproved</c>) ПЕРЕПИСУЄ
    /// затверджені аркуші (оригінал чи копію) — бере ВЛАСНУ межу, тож правку джерела до нього враховано й позначка F5-R
    /// знімається. Контроль — той самий прогін без <c>IncludeApproved</c> (<see cref="Затверджений_оригінал_чи_копія_не_піднімає_межу"/>).
    /// </summary>
    /// <remarks>Мутація: <c>IncludeApproved</c> знову в <c>partialAll</c> — червоний.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Прогін_з_затвердженими_бере_власну_межу(bool copy)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: January.Value);
        await RunAsync(document, At);
        var edit = await CellChangeAsync(document);
        await ApproveAsync(builder, document, copy);

        await RunAsync(document, At.AddHours(1), includeApproved: true);

        var watermarks = await WatermarksAsync(document);
        Assert.Equal(2, watermarks.Count);
        Assert.NotNull(watermarks[1]);
        Assert.True(watermarks[1] >= edit, $"межа {watermarks[1]} < правка {edit} після прогону з затвердженими");
    }

    [Theory]
    [InlineData(10L, false, 3L, 10L)]
    [InlineData(10L, true, 3L, 3L)]
    [InlineData(2L, true, 3L, 2L)]
    public void Ефективна_межа_неповного_прогону_не_вища_за_попередню(long start, bool partial, long previous, long expected)
        => Assert.Equal(expected, RecalculationJob.EffectiveInputsWatermark(start, partial, previous));

    [Fact]
    public void Невідома_межа_дає_невідому()
    {
        Assert.Null(RecalculationJob.EffectiveInputsWatermark(null, partial: false, previous: 5));
        Assert.Null(RecalculationJob.EffectiveInputsWatermark(5, partial: true, previous: null));
        Assert.Equal(5, RecalculationJob.EffectiveInputsWatermark(5, partial: false, previous: null));
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private async Task RunAsync(TestDocument document, DateTime at, bool includeApproved = false)
    {
        await using var db = sql.CreateContext();
        await NightlyJobParts.Job(db, new NoopRunner(), Substitute.For<IBackgroundJobScheduler>(), at)
            .ExecuteAsync(
                new RecalculationRequest(
                    document.ProjectId, document.DocumentId, January.Value, TriggeredByUserId: null, IncludeApproved: includeApproved),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
    }

    private async Task<long> CellChangeAsync(TestDocument document)
    {
        await using var db = sql.CreateContext();
        await new AuditWriter(db).WriteCellChangesAsync(
            [new CellChangeRecord(At, new CellAddress(January, document.RowIds[0], document.ColumnDefIds[1]), document.DocumentId, "R1", "1", "2", 5, "UserEdit", false, null)],
            CancellationToken.None);
        return (await db.Database
            .SqlQuery<long>($"SELECT MAX(Id) AS Value FROM aud.CellChange WHERE DocumentId = {document.DocumentId}")
            .ToListAsync()).Single();
    }

    private static async Task ApproveAsync(TestDocumentBuilder builder, TestDocument document, bool copy)
    {
        // Оригінал: увесь затверджений період прогін відмовляє рахувати (ФВ-9.17), тож затверджено ІНШИЙ аркуш періоду (аркуш
        // іншого шаблону — будівник дає документ з одним аркушем); прогін далі рахує свій, а затверджений пропускає.
        var otherSheet = copy ? 0 : (await builder.BuildAsync(periodKey: January.Value)).SheetDefId;
        await using var db = builder.CreateContext();
        long? copyId = null;
        if (copy)
        {
            if (!await db.DocumentSheets.AnyAsync(s => s.DocumentId == document.DocumentId && s.CopyOfId == null))
            {
                db.DocumentSheets.Add(new DocumentSheet(document.DocumentId, document.SheetDefId));
                await db.SaveChangesAsync();
            }

            copyId = (await new DocumentSheetCopyStore(db).AddCopyAsync(document.DocumentId, document.SheetDefId, default)).SheetCopyId;
        }

        // Оригінал: увесь затверджений період прогін відмовляє рахувати (ФВ-9.17), тож затверджено ІНШИЙ аркуш періоду (аркуш
        // іншого шаблону — будівник дає документ з одним аркушем); прогін документа далі рахує свій, а затверджений пропускає.
        var state = new ApprovalState(document.DocumentId, copy ? document.SheetDefId : otherSheet, January.Value, copyId);
        state.Submit(userId: 5, At.AddMinutes(10));
        state.Approve(userId: 6, At.AddMinutes(20));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private async Task<List<long?>> WatermarksAsync(TestDocument document)
    {
        await using var db = sql.CreateContext();
        return await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == document.DocumentId && r.PeriodKey == January.Value)
            .OrderBy(r => r.Id)
            .Select(r => r.InputsCellChangeWatermark)
            .ToListAsync();
    }

    /// <summary>Фейк оркестратора: нічого не пише.</summary>
    private sealed class NoopRunner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }
}
