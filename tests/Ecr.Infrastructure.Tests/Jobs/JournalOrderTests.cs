// tests/Ecr.Infrastructure.Tests/Jobs/JournalOrderTests.cs
using System.Text.RegularExpressions;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-mark-order N-1: the moment of a change is taken before it is committed, and its number in the journal is given out at the insert. A run
/// that has not read the change must be followed by a mark, whatever the order of the commits was. A run that has read it is not marked when the
/// change was there before the run; a change that came while the run was waiting may leave one mark too many.
/// </summary>
/// <remarks>
/// The job, the journal and the locks are real; the methodology adds up the input column as other sessions see it at that moment. No test
/// waits for a time: each step begins when the server or the methodology says that the one before it is reached.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-mark-order")]
public sealed partial class JournalOrderTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly SystemClock Clock = new();
    private static readonly decimal[] FirstInputs = [10m, 1m];
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>What tells about a change of an input.</summary>
    public enum Change
    {
        /// <summary>An entry of the journal of the cells.</summary>
        Cell,

        /// <summary>An entry of the journal of the rows.</summary>
        Row,

        /// <summary>A mark for something that has no journal of its own (a setting).</summary>
        Mark,
    }

    private sealed record World(TestDocumentBuilder Builder, TestDocument Document, int VersionId, int UnitId)
    {
        public int Input => Document.ColumnDefIds[2];

        public int Month => Document.PeriodKey.Value;
    }

    /// <summary>Edit A has the smaller number and is committed last, edit B the larger one and is committed first; the run reads in between.</summary>
    [Fact]
    public async Task Smaller_number_committed_after_the_larger_is_in_the_result_or_marks_it()
    {
        var w = await WorldAsync();
        await using var a = await OpenEdit.BeginAsync(sql, w, row: 0, 30m, Clock.UtcNow);
        await using (var b = await OpenEdit.BeginAsync(sql, w, row: 1, 5m, Clock.UtcNow))
        {
            await b.CommitAsync();
            Assert.True(a.Id < b.Id, $"The numbers are not in the order of this test: {a.Id}, {b.Id}.");
        }

        LetTheClockPass();
        var gate = new Gate();
        var run = Task.Run(() => RunJobAsync(w, gate));
        try
        {
            await StandsAsync(run, gate);
        }
        finally
        {
            await a.CommitAsync();
            gate.Release();
        }

        await EndsAsync(run, w);
        var (number, marked) = await SeenAsync(w);
        Assert.True(
            marked || number == 35m,
            $"30 and 5 are entered, the result is {number:0.##} and nothing says that it is out of date: the edit with the smaller number "
            + "was committed after the one with the larger.");
        Assert.Equal(1, await JournalledAsync(w, a.Id));
    }

    /// <summary>The change has its moment before the start of the run and comes to the journal when the run has read its inputs.</summary>
    /// <param name="change">What tells about the change.</param>
    /// <param name="ended">The run has ended by then; otherwise it is still calculating.</param>
    [Theory]
    [InlineData(Change.Cell, false)]
    [InlineData(Change.Cell, true)]
    [InlineData(Change.Row, false)]
    [InlineData(Change.Row, true)]
    [InlineData(Change.Mark, false)]
    [InlineData(Change.Mark, true)]
    public async Task Change_journalled_after_the_reading_marks_the_month(Change change, bool ended)
    {
        var w = await WorldAsync();
        var taken = Clock.UtcNow;
        LetTheClockPass();
        var gate = new Gate();
        var run = Task.Run(() => RunJobAsync(w, gate));
        try
        {
            await ReadAsync(run, gate);
            if (ended)
            {
                gate.Release();
                await run.WaitAsync(Patience);
            }

            await WriteAsync(w, change, taken);
            Assert.Equal(ended, run.IsCompleted);
        }
        finally
        {
            gate.Release();
        }

        await run.WaitAsync(Patience);
        var started = await StartedAsync(w, w.Month);
        Assert.True(taken < started, $"The change was not begun before the run: {taken:O}, {started:O}.");
        Assert.True((await SeenAsync(w)).Marked, $"{change}: the run has not read the change, and nothing says that the result is out of date.");
    }

    /// <summary>
    /// A chain in one process gives every month the start of the chain and may read the cells of the year with its first month. A change of
    /// a later month comes to the journal between that reading and the run of its month, which has no row yet.
    /// </summary>
    [Fact]
    public async Task Change_of_a_later_month_of_a_chain_after_the_year_was_read_marks_that_month()
    {
        var w = await WorldAsync();
        var later = await w.Builder.AddPeriodInstanceAsync(w.Document, new PeriodKey(w.Month + 1));
        await using (var db = sql.CreateContext())
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(later.PeriodKey, later.RowIds[0], w.Input), w.Document.TableDefId, new CellValueData { ValueNumeric = 7m }));
            await db.SaveChangesAsync();
        }

        var taken = Clock.UtcNow;
        LetTheClockPass();
        var gate = new Gate();
        var run = Task.Run(() => RunJobAsync(w, gate, year: true));
        try
        {
            await ReadAsync(run, gate);
            Assert.False(await RunExistsAsync(w, later.PeriodKey.Value), "The later month has its run already: the case does not happen.");
            await using var edit = await OpenEdit.BeginAsync(sql, w, later.PeriodKey, later.RowIds[0], 70m, taken);
            await edit.CommitAsync();
        }
        finally
        {
            gate.Release();
        }

        await run.WaitAsync(Patience);
        Assert.True(taken < await StartedAsync(w, later.PeriodKey.Value), "The change was not begun before the chain.");
        await using var check = sql.CreateContext();
        Assert.True(
            await StaleResultsQuery.Documents(check, later.PeriodKey.Value).AnyAsync(r => r.DocumentId == w.Document.DocumentId),
            "The later month was calculated from cells read before the change, and nothing says that it is out of date.");
    }

    /// <summary>A save that stays open puts the run off: no run is left behind, and the month keeps its result until the next attempt.</summary>
    [Fact]
    public async Task Save_that_stays_open_puts_the_run_off_and_leaves_no_trace()
    {
        var w = await WorldAsync();
        var before = await RunsAsync(w);
        await using (var open = await OpenEdit.BeginAsync(sql, w, row: 0, 30m, Clock.UtcNow))
        {
            LetTheClockPass();
            var gate = new Gate();
            gate.Release();
            var deferred = await Assert.ThrowsAsync<JobDeferredException>(() => RunJobAsync(w, gate));

            Assert.Equal($"ecr:journal:{w.Document.DocumentId}", deferred.Resource);
            Assert.False(gate.Read.IsCompleted, "The run has read its inputs although a change of them was open.");
            Assert.Equal(before, await RunsAsync(w));
            await open.CommitAsync();
        }

        await RunJobAsync(w, null);
        Assert.Equal((31m, false), await SeenAsync(w));
    }

    /// <summary>A run that waits for one save lets the others through.</summary>
    [Fact]
    public async Task Another_save_is_not_held_by_a_run_that_waits()
    {
        var w = await WorldAsync();
        await using var open = await OpenEdit.BeginAsync(sql, w, row: 0, 30m, Clock.UtcNow);
        LetTheClockPass();
        var gate = new Gate();
        var run = Task.Run(() => RunJobAsync(w, gate));
        try
        {
            for (var deadline = DateTime.UtcNow + Patience; ; run = Task.Run(() => RunJobAsync(w, gate)))
            {
                await StandsAsync(run, gate);
                await using var other = await OpenEdit.BeginAsync(sql, w, row: 1, 5m, Clock.UtcNow).WaitAsync(Patience);
                await other.CommitAsync();
                if (!run.IsCompleted)
                {
                    break;
                }

                // Put off after its two seconds: a slow machine, or the other save had to wait for it. Only the second is so every time.
                await Assert.ThrowsAsync<JobDeferredException>(() => run);
                Assert.True(DateTime.UtcNow < deadline, "The other save never came through before the waiting run had ended.");
            }
        }
        finally
        {
            await open.CommitAsync();
            gate.Release();
        }

        await EndsAsync(run, w);
        var (number, marked) = await SeenAsync(w);
        Assert.True(marked || number == 35m, $"The result is {number:0.##}, and nothing says that it is out of date.");
    }

    /// <summary>
    /// Saves that overlap keep the run waiting as one long save does; the first moment without any lets it through, and it has all of them.
    /// </summary>
    [Fact]
    public async Task Run_goes_on_at_the_first_moment_without_an_open_save()
    {
        var w = await WorldAsync();
        var gate = new Gate();
        gate.Release();
        await using var first = await OpenEdit.BeginAsync(sql, w, row: 0, 30m, Clock.UtcNow);
        LetTheClockPass();
        var run = Task.Run(() => RunJobAsync(w, gate));
        await StandsAsync(run, gate);
        await using var second = await OpenEdit.BeginAsync(sql, w, row: 1, 5m, Clock.UtcNow);
        await first.CommitAsync();
        Assert.False(gate.Read.IsCompleted, "The run has read although a save is open.");
        await second.CommitAsync();
        await EndsAsync(run, w);

        // The second save came while the run was waiting: read, and possibly marked all the same.
        Assert.Equal(35m, (await SeenAsync(w)).Number);
    }

    /// <summary>
    /// A save open for minutes: how long one attempt of the run takes a place of the worker, and what stands in the queue meanwhile. How often
    /// it is tried again and when it is given up is the common limit of deferrals (<c>JobDeferralCapTests</c>).
    /// </summary>
    [Fact]
    public async Task One_attempt_behind_a_long_save_is_short_and_ends_with_the_pause_of_a_busy_document()
    {
        var w = await WorldAsync();
        await using var open = await OpenEdit.BeginAsync(sql, w, row: 0, 30m, Clock.UtcNow);
        var gate = new Gate();
        gate.Release();
        var took = System.Diagnostics.Stopwatch.StartNew();
        var deferred = await Assert.ThrowsAsync<JobDeferredException>(() => RunJobAsync(w, gate));
        took.Stop();

        output.WriteLine($"One attempt: {took.ElapsedMilliseconds} ms, then a pause of {deferred.Delay}.");
        Assert.Equal(RecalculationDocumentLock.DeferDelay, deferred.Delay);
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(30), $"One attempt took {took.Elapsed}.");

        // At the limit of the deferrals a person reads what stands in the way, why and what to do, not the name of a lock.
        var shown = JobDeferral.Envelope(deferred, TimeSpan.FromMinutes(31));
        Assert.True(JobProgressMessageCodec.TryDecode(shown, out var envelope), shown);
        Assert.Equal(JobDeferral.SaveStillOpenKey, envelope.Key);
        Assert.Equal(["waited"], envelope.Params!.Keys);
        Assert.DoesNotContain("ecr:", shown + JobDeferral.ErrorText(deferred, TimeSpan.FromMinutes(31)), StringComparison.Ordinal);
        var texts = CatalogueRow().Matches(await File.ReadAllTextAsync(SeedFile()))
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Replace("{waited}", envelope.Params["waited"], StringComparison.Ordinal));
        Assert.Equal(["en", "kz", "ru"], texts.Keys.Order(StringComparer.Ordinal));
        Assert.All(texts.Values, text => Assert.True(text.Contains("00:31:00", StringComparison.Ordinal) && !text.Contains('{', StringComparison.Ordinal), text));

        // Nothing of the open save is seen, so the month is as people know it: the old number, not out of date.
        Assert.Equal((11m, false), await SeenAsync(w));
        await open.CommitAsync();
        Assert.Equal((11m, true), await SeenAsync(w));
    }

    /// <summary>A run stored before the watermarks came, or with an old one, stays what it was: up to date until an input changes.</summary>
    /// <param name="watermark">What the run has stored; -1 - nothing.</param>
    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    public async Task Run_stored_before_the_update_is_not_out_of_date_until_an_input_changes(long watermark)
    {
        var w = await WorldAsync();
        await using (var edit = await OpenEdit.BeginAsync(sql, w, row: 0, 30m, Clock.UtcNow))
        {
            await edit.CommitAsync();
        }

        LetTheClockPass();
        await RunJobAsync(w, null);
        await using (var db = sql.CreateContext())
        {
            long? stored = watermark < 0 ? null : watermark;
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE calc.CalculationRun
                   SET InputsCellChangeWatermark = {stored}, CellChangeWatermark = {stored}, FullAsOfUtc = NULL
                 WHERE DocumentId = {w.Document.DocumentId} AND PeriodKey = {w.Month} AND Status = N'Current'
                """));
        }

        Assert.Equal((31m, false), await SeenAsync(w));

        await using (var edit = await OpenEdit.BeginAsync(sql, w, row: 1, 5m, Clock.UtcNow))
        {
            await edit.CommitAsync();
        }

        Assert.Equal((31m, true), await SeenAsync(w));
    }

    /// <summary>
    /// Entries of one document and year keep the last run in variables, others in a table; both put an entry right after the run. The entry of a
    /// year without a run keeps its moment.
    /// </summary>
    /// <param name="twoYears">The write has an entry of another year too.</param>
    /// <param name="open">Written in a transaction, as a save does.</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Entry_of_one_year_or_of_several_comes_after_the_run_of_its_year(bool twoYears, bool open)
    {
        var w = await WorldAsync();
        var started = await StartedAsync(w, w.Month);
        var given = started.AddMinutes(-1);
        var other = w.Month + 100;
        int[] months = twoYears ? [w.Month, other] : [w.Month];

        await using var db = sql.CreateContext();
        await using (var transaction = open ? await db.Database.BeginTransactionAsync() : null)
        {
            await new AuditWriter(db).WriteCellChangesAsync(
                [.. months.Select(month => new CellChangeRecord(
                    given, new CellAddress(new PeriodKey(month), w.Document.RowIds[0], w.Input), w.Document.DocumentId, "R", null, "1", 1,
                    CellChangeOrigins.UserEdit, false, null))],
                CancellationToken.None);
            if (transaction is not null)
            {
                Assert.Equal(1, (await db.Database.SqlQuery<int>($"""
                    SELECT COUNT(*) AS Value FROM sys.dm_tran_locks
                     WHERE request_session_id = @@SPID AND resource_type = N'APPLICATION' AND request_mode = N'S'
                       AND resource_description LIKE N'%ecr:journal:%'
                    """).ToListAsync()).Single());
                await transaction.CommitAsync();
            }
        }

        Assert.Equal(started.AddMilliseconds(1), await MomentAsync(w.Month));
        if (twoYears)
        {
            Assert.Equal(given, await MomentAsync(other));
        }

        async Task<DateTime> MomentAsync(int month) => (await db.Database.SqlQuery<DateTime>(
            $"SELECT ChangedAt AS Value FROM aud.CellChange WHERE DocumentId = {w.Document.DocumentId} AND PeriodKey = {month}").ToListAsync()).Single();
    }

    /// <summary>Moments are stored in milliseconds: the next one is certainly later than the last.</summary>
    private static void LetTheClockPass()
    {
        var from = DateTime.UtcNow;
        Assert.True(SpinWait.SpinUntil(() => DateTime.UtcNow - from > TimeSpan.FromMilliseconds(20), Patience));
    }

    /// <summary>The methodology has read its inputs.</summary>
    private static async Task ReadAsync(Task run, Gate gate)
    {
        await Task.WhenAny(gate.Read, run, Task.Delay(Patience));
        if (run.IsCompleted)
        {
            await run;
        }

        Assert.True(gate.Read.IsCompleted, "The run did not come to its inputs.");
    }

    /// <summary>The run ends. If the save was open longer than the two seconds a run waits (a slow machine), it was put off, and the queue tries again.</summary>
    private async Task EndsAsync(Task run, World w)
    {
        try
        {
            await run.WaitAsync(Patience);
        }
        catch (JobDeferredException)
        {
            await RunJobAsync(w, null);
        }
    }

    /// <summary>The run has read its inputs, or waits for the open save before it does, or has waited and was put off.</summary>
    private async Task StandsAsync(Task run, Gate gate)
    {
        await using var probe = new SqlConnection(sql.ConnectionString);
        await probe.OpenAsync();
        for (var deadline = DateTime.UtcNow + Patience; !gate.Read.IsCompleted; await Task.Delay(5))
        {
            await using var command = probe.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND wait_type = N'WAITFOR';";
            if ((int)(await command.ExecuteScalarAsync())! > 0)
            {
                return;
            }

            if (run.IsCompleted)
            {
                if (run.Exception?.InnerException is JobDeferredException)
                {
                    return;
                }

                await run;
                Assert.Fail("The run ended without reading.");
            }

            Assert.True(DateTime.UtcNow < deadline, "The run came neither to its inputs nor to a wait.");
        }
    }

    /// <summary>An open month with 10 and 1 in the input column, calculated, not marked.</summary>
    private async Task<World> WorldAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = sql.CreateContext();

        var methodology = new Methodology(EcrCode.Create($"JO_{tag}"), Name("Adds up"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Clock.UtcNow);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE calc.MethodologyVersion
               SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1, EffectiveFrom = '20260101', ChangeReason = N'test'
             WHERE Id = {version.Id};
            """);
        db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, document.ColumnDefIds[1], methodology.Id, "tons", "{}"));
        db.CellValues.AddRange(FirstInputs.Select((value, row) => new CellValue(
            new CellAddress(document.PeriodKey, document.RowIds[row], document.ColumnDefIds[2]),
            document.TableDefId, new CellValueData { ValueNumeric = value })));
        await db.SaveChangesAsync();

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var w = new World(builder, document, version.Id, unitId);
        await RunJobAsync(w, null);
        Assert.Equal((11m, false), await SeenAsync(w));
        return w;
    }

    private async Task RunJobAsync(World w, Gate? gate, bool year = false)
    {
        await using var db = sql.CreateContext();
        var runs = new RunCalculationHandler(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, Clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            Clock);
        var job = new RecalculationJob(db, new AddingRunner(sql, w, gate, year), runs, NoFormulas(), Clock);
        await job.ExecuteAsync(
            new RecalculationRequest(w.Document.ProjectId, w.Document.DocumentId, year ? null : w.Month, TriggeredByUserId: 1),
            new SilentProgress(),
            CancellationToken.None);
    }

    private async Task WriteAsync(World w, Change change, DateTime at)
    {
        await using var db = sql.CreateContext();
        switch (change)
        {
            case Change.Cell:
                await using (var edit = await OpenEdit.BeginAsync(sql, w, row: 0, 30m, at))
                {
                    await edit.CommitAsync();
                }

                break;
            case Change.Row:
                await using (var transaction = await db.Database.BeginTransactionAsync())
                {
                    await new RowChangeAudit(db).WriteRowChangesAsync(
                        [new RowChangeRecord(
                            at, w.Document.DocumentId, w.Month, w.Document.TableInstanceId, w.Document.TableDefId, w.Document.RowIds[1], "R2",
                            RowChangeAction.Deleted, 1, CellChangeOrigins.UserEdit, null)],
                        CancellationToken.None);
                    await transaction.CommitAsync();
                }

                break;
            default:
                await using (var transaction = await db.Database.BeginTransactionAsync())
                {
                    Assert.Equal(1, await OutOfDateMarks.MarkAsync(
                        db, new FixedClock(at), w.Document.ProjectId, [new(w.Document.DocumentId, w.Month, w.Document.SheetDefId)],
                        CellChangeOrigins.CalculationSettings, CancellationToken.None));
                    await transaction.CommitAsync();
                }

                break;
        }
    }

    /// <summary>The number of the current run and whether the month is out of date; the card, the list and the panel must agree.</summary>
    private async Task<(decimal Number, bool Marked)> SeenAsync(World w)
    {
        var documentId = w.Document.DocumentId;
        await using var db = sql.CreateContext();
        var runId = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == documentId && r.PeriodKey == w.Month && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.Id)
            .SingleAsync();
        var number = await db.CalculationResults.AsNoTracking()
            .Where(r => r.CalculationRunId == runId && r.DocumentId == documentId)
            .Select(r => r.Value)
            .SingleAsync();

        var card = await new DocumentStore(db).FindAsync(documentId, new PeriodKeyFilter(w.Month), CancellationToken.None);
        Assert.NotNull(card);
        var marked = card.ResultsStale == true;
        Assert.Equal(marked, await StaleResultsQuery.Documents(db, w.Month).AnyAsync(r => r.DocumentId == documentId));
        Assert.Equal(
            marked,
            (await new MethodologyStore(db).GetCalculationFreshnessAsync(documentId, w.Month, null, CancellationToken.None)).IsStale);
        return (number, marked);
    }

    private async Task<DateTime> StartedAsync(World w, int period)
    {
        await using var db = sql.CreateContext();
        return await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == w.Document.DocumentId && r.PeriodKey == period && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.StartedAt)
            .SingleAsync();
    }

    private async Task<bool> RunExistsAsync(World w, int period)
    {
        await using var db = sql.CreateContext();
        return await db.CalculationRuns.AsNoTracking().AnyAsync(r => r.DocumentId == w.Document.DocumentId && r.PeriodKey == period);
    }

    private async Task<List<string>> RunsAsync(World w)
    {
        await using var db = sql.CreateContext();
        return await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == w.Document.DocumentId).OrderBy(r => r.Id).Select(r => r.Id + " " + r.Status).ToListAsync();
    }

    private async Task<int> JournalledAsync(World w, long id)
    {
        await using var db = sql.CreateContext();
        return (await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS Value FROM aud.CellChange WHERE DocumentId = {w.Document.DocumentId} AND Id = {id}").ToListAsync()).Single();
    }

    /// <summary>The template has no formulas: only the methodology gives a number.</summary>
    private static RecalculationService NoFormulas()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new RecalculationService(
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            Clock,
            Substitute.For<IUnitOfWork>(),
            Substitute.For<ISheetEditGate>());
    }

    [GeneratedRegex(@"\(N'jobs\.saveStillOpen',\s*N'(\w\w)', N'([^']+)'")]
    private static partial Regex CatalogueRow();

    private static string SeedFile()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory!.FullName, "src", "Ecr.Infrastructure", "Persistence", "Sql", "seed", "features", "COLL-defer-cap.sql");
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class FixedClock(DateTime at) : IClock
    {
        public DateTime UtcNow => at;
    }

    private sealed class SilentProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Stands between the reading of the inputs and the end of the run.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Read => _read.Task;

        public void Release() => _released.TrySetResult();

        public async Task PassAsync(CancellationToken ct)
        {
            _read.TrySetResult();
            await _released.Task.WaitAsync(TimeSpan.FromMinutes(3), ct);
        }
    }

    /// <summary>The methodology: the sum of the input column of the month.</summary>
    private sealed class AddingRunner(SqlServerFixture sql, World w, Gate? gate, bool yearAtOnce) : ICalculationRunner
    {
        private Dictionary<int, decimal>? _year;

        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => RunAsync(calculationRunId, documentId, periodKey, bindings, progress, null, ct);

        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, DateTime? registryAsOfUtc, CancellationToken ct)
        {
            if (bindings.Count == 0)
            {
                return new ModuleProfile();
            }

            await using var db = sql.CreateContext();
            if (_year is null || !yearAtOnce)
            {
                var read = await (
                        from cell in db.CellValues.AsNoTracking()
                        join row in db.TableRows.AsNoTracking() on cell.TableRowId equals row.Id
                        join instance in db.TableInstances.AsNoTracking() on row.TableInstanceId equals instance.Id
                        where instance.DocumentId == documentId && cell.ColumnDefId == w.Input && cell.PeriodKeyValue == instance.PeriodKeyValue
                        select new { instance.PeriodKeyValue, cell.ValueNumeric })
                    .ToListAsync(ct);
                _year = read.GroupBy(c => c.PeriodKeyValue).ToDictionary(g => g.Key, g => g.Sum(c => c.ValueNumeric ?? 0m));
            }

            if (gate is not null)
            {
                await gate.PassAsync(ct);
            }

            await new CalculationResultStore(db, Clock).WriteResultsAsync(
                calculationRunId,
                [new CalculationOutput(
                    documentId, "R-1",
                    [new CalculationOutputValue(w.VersionId, null, "tons", _year.GetValueOrDefault(periodKey.Value), w.UnitId)], [])],
                ct);
            await db.SaveChangesAsync(ct);
            return new ModuleProfile();
        }
    }

    /// <summary>A save that has written its cell and its entry of the journal and is not committed.</summary>
    private sealed class OpenEdit : IAsyncDisposable
    {
        private readonly EcrDbContext _db;
        private readonly IDbContextTransaction _transaction;

        private OpenEdit(EcrDbContext db, IDbContextTransaction transaction, long id) => (_db, _transaction, Id) = (db, transaction, id);

        /// <summary>Its number in the journal.</summary>
        public long Id { get; }

        public static Task<OpenEdit> BeginAsync(SqlServerFixture sql, World w, int row, decimal value, DateTime at)
            => BeginAsync(sql, w, w.Document.PeriodKey, w.Document.RowIds[row], value, at);

        public static async Task<OpenEdit> BeginAsync(
            SqlServerFixture sql, World w, PeriodKey period, long rowId, decimal value, DateTime at)
        {
            var db = sql.CreateContext();
            var transaction = await db.Database.BeginTransactionAsync();
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.CellValue SET ValueNumeric = {value} WHERE PeriodKey = {period.Value} AND TableRowId = {rowId} AND ColumnDefId = {w.Input}"));
            await new AuditWriter(db).WriteCellChangesAsync(
                [new CellChangeRecord(
                    at, new CellAddress(period, rowId, w.Input), w.Document.DocumentId, "R", null, "1", 1, CellChangeOrigins.UserEdit, false, null)],
                CancellationToken.None);
            var id = (await db.Database.SqlQuery<long>(
                    $"SELECT MAX(Id) AS Value FROM aud.CellChange WHERE DocumentId = {w.Document.DocumentId} AND PeriodKey = {period.Value}")
                .ToListAsync()).Single();
            return new OpenEdit(db, transaction, id);
        }

        public Task CommitAsync() => _transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync();
            await _db.DisposeAsync();
        }
    }
}
