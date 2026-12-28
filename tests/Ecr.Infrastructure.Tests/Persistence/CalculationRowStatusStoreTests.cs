// tests/Ecr.Infrastructure.Tests/Persistence/CalculationRowStatusStoreTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ R3 row-active-condition F2 (AC-8, AC-9): <c>calc.CalculationRowStatus</c> — one source for the inspector, the export and
/// <c>rpt.v_CalculationRowStatus</c>. Written in bulk in the switch transaction; a run that did not evaluate a table (approved
/// sheet, B79) carries the previous rows; rows go with their run (same cleanup as <c>calc.CalculationIssue</c>).
/// </summary>
/// <remarks>
/// Mutations (build OK): drop the carry-over UPDATE in <c>CalculationRowStatusStore.WriteAsync</c> — the carry test is red;
/// drop the row status DELETE from <c>CalculationIssueRunCleanup.DeleteForRunsAsync</c> — the cleanup test is red (FK 547);
/// change the inactive branch of <c>rpt.v_CalculationRowStatus</c> — the view test is red.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalculationRowStatusStoreTests(SqlServerFixture sql)
{
    private static readonly DateTime T0 = new(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Прогін_пише_статуси_рядків_одним_пакетом_а_вʼюха_і_читання_дають_статус_рядка()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202611);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Current", T0);
        var store = new CalculationRowStatusStore(db);
        var table = f.Document.TableInstanceId;
        var doc = f.Document.DocumentId;
        var other = await SecondMethodologyAsync(db);

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var (written, carried) = await store.WriteAsync(
                run,
                [
                    new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.Counted),
                    new RowStatusInput(doc, table, "R2", f.MethodologyId, RowCalculationReason.ExcludedInactive),
                    new RowStatusInput(doc, table, "R3", f.MethodologyId, RowCalculationReason.ExcludedEmptyStatus),
                    new RowStatusInput(doc, table, "R4", f.MethodologyId, RowCalculationReason.ExcludedInactive),
                    new RowStatusInput(doc, table, "R4", other, RowCalculationReason.Counted),

                    // Two bindings of one methodology: «counted» wins, one row.
                    new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.ExcludedInactive),
                ],
                [table], [], CancellationToken.None);
            await tx.CommitAsync();
            Assert.Equal((5, 0), (written, carried));
        }

        var rows = await store.ReadCurrentAsync(doc, f.Period, table, null, CancellationToken.None);
        Assert.Equal(5, rows.Count);

        // A repeated switch of the same run replaces its own rows (no duplicate key, nothing left over).
        await using (var again = await db.Database.BeginTransactionAsync())
        {
            await store.WriteAsync(
                run, [.. rows.Select(r => new RowStatusInput(doc, table, r.RowKey, r.MethodologyId, r.Reason))],
                [table], [], CancellationToken.None);
            await again.CommitAsync();
        }

        Assert.Equal(5, (await store.ReadCurrentAsync(doc, f.Period, table, null, CancellationToken.None)).Count);
        Assert.Equal(RowCalculationReason.Counted, rows.Single(r => r.RowKey == "R1").Reason);

        var view = await db.Database
            .SqlQuery<string>($"SELECT CONCAT(RowKey, N'=', CalculationStatus, N'|', ISNULL(CountedBy, N''), N'|', ISNULL(NotCountedBy, N'')) AS Value FROM rpt.v_CalculationRowStatus WHERE DocumentId = {doc} AND PeriodKey = {f.Period}")
            .ToListAsync();
        var code = await db.Methodologies.Where(m => m.Id == f.MethodologyId).Select(m => m.Code).SingleAsync();
        var otherCode = await db.Methodologies.Where(m => m.Id == other).Select(m => m.Code).SingleAsync();
        Assert.Equal(
            [
                $"R1=Calculated|{code}|",
                $"R2=Not calculated — inactive||{code} (inactive)",
                $"R3=Not calculated — empty status||{code} (empty status)",
                $"R4=Partly|{otherCode}|{code} (inactive)",
            ],
            view.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Неперерахована_таблиця_переносить_статуси_на_новий_прогін_а_видалення_прогону_їх_прибирає()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202610);
        await using var db = f.Builder.CreateContext();
        var store = new CalculationRowStatusStore(db);
        var table = f.Document.TableInstanceId;
        var doc = f.Document.DocumentId;

        var unbound = await SecondMethodologyAsync(db);
        await BindAsync(db, f, f.MethodologyId);

        var first = await PurgeKit.AddRunAsync(db, f, "Current", T0);
        await InTransactionAsync(db, () => store.WriteAsync(
            first,
            [
                new RowStatusInput(doc, table, "R2", f.MethodologyId, RowCalculationReason.ExcludedInactive),

                // MED-1: no active binding of this methodology on the table — its outcome must not be carried.
                new RowStatusInput(doc, table, "R2", unbound, RowCalculationReason.Counted),
            ],
            [table], [], CancellationToken.None));

        // Second run of the same document period: the approved sheet was not recalculated (evaluated: none).
        var second = await PurgeKit.AddRunAsync(db, f, "Running", T0.AddMinutes(5));
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {first}");
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET Status = N'Current' WHERE Id = {second}");
        var (written, carried) = (-1, -1);
        await InTransactionAsync(db, async () => (written, carried) = await store.WriteAsync(second, [], [], [first], CancellationToken.None));
        Assert.Equal((0, 1), (written, carried));

        var rows = await store.ReadCurrentAsync(doc, f.Period, table, "R2", CancellationToken.None);
        var row = Assert.Single(rows);
        Assert.Equal(second, row.CalculationRunId);
        Assert.Equal(RowCalculationReason.ExcludedInactive, row.Reason);

        // The binding is switched off: the outcome goes at once (not at the next run), other bindings of the table stay out of it.
        Assert.Equal(0, await store.DeleteUnboundAsync(f.Document.TableDefId, f.MethodologyId, CancellationToken.None));
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE TableDefId = {f.Document.TableDefId}");
        Assert.Equal(1, await store.DeleteUnboundAsync(f.Document.TableDefId, f.MethodologyId, CancellationToken.None));
        Assert.Empty(await store.ReadCurrentAsync(doc, f.Period, table, "R2", CancellationToken.None));
        await InTransactionAsync(db, () => store.WriteAsync(
            second, [new RowStatusInput(doc, table, "R2", f.MethodologyId, RowCalculationReason.ExcludedInactive)],
            [table], [], CancellationToken.None));

        // Same lifecycle as calc.CalculationIssue: the run's rows go first, then the run (FK NO ACTION).
        await CalculationIssueRunCleanup.DeleteForRunsAsync(db, [second], CancellationToken.None);
        await db.CalculationRuns.Where(r => r.Id == second).ExecuteDeleteAsync();
        Assert.False(await db.CalculationRowStatuses.AnyAsync(s => s.CalculationRunId == second));
    }

    /// <remarks>Mutation (build OK): drop the project-run row status DELETE in <c>DocumentDeletionStore</c> — red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Видалення_документа_прибирає_його_статуси_і_з_прогону_проєкту()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202609);
        await using var db = f.Builder.CreateContext();
        var run = await PurgeKit.AddRunAsync(db, f, "Current", T0, documentScoped: false);
        var doc = f.Document.DocumentId;
        await new CalculationRowStatusStore(db).WriteAsync(
            run, [new RowStatusInput(doc, f.Document.TableInstanceId, "R1", f.MethodologyId, RowCalculationReason.Counted)],
            [f.Document.TableInstanceId], [], CancellationToken.None);
        Assert.True(await db.CalculationRowStatuses.AnyAsync(s => s.DocumentId == doc));

        // R4: an approval with a hidden row and a column added after it; the keys between them have no cascade.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES ({doc}, {f.Document.SheetDefId}, {f.Period}, 2, '2026-12-01');
            DECLARE @state bigint = SCOPE_IDENTITY();
            INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId) VALUES (@state, {f.Document.RowIds[0]});
            INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId) VALUES (@state, 987654);
            """);
        db.ChangeTracker.Clear();

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await new DocumentDeletionStore(db).DeleteAsync(doc, CancellationToken.None);
            await tx.CommitAsync();
        }

        Assert.False(await db.CalculationRowStatuses.AnyAsync(s => s.DocumentId == doc));
        Assert.False(await db.ApprovedHiddenRows.AnyAsync(h => h.TableRowId == f.Document.RowIds[0]));
        Assert.False(await db.ApprovedLateColumns.AnyAsync(c => c.ColumnDefId == 987654));
        Assert.True(await db.CalculationRuns.AnyAsync(r => r.Id == run));
    }

    /// <summary>LAND year layout: the inspector holds the anchor instance, the month's run stored rows under its own.</summary>
    /// <remarks>Mutation (build OK): compare <c>s.TableInstanceId == instance</c> in <c>ReadCurrentAsync</c> — red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R3-F2-AC8")]
    public async Task Інспектор_річного_документа_читає_місяць_за_екземпляром_якоря()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202608);
        await using var db = f.Builder.CreateContext();
        var doc = f.Document.DocumentId;
        var anchor = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new Ecr.Domain.Entities.Documents.TableInstance(
            new Ecr.Domain.ValueObjects.PeriodKey(202601), anchor, doc, f.Document.TableDefId, T0));
        await db.SaveChangesAsync();
        var run = await PurgeKit.AddRunAsync(db, f, "Current", T0);
        var store = new CalculationRowStatusStore(db);
        await store.WriteAsync(
            run, [new RowStatusInput(doc, f.Document.TableInstanceId, "R1", f.MethodologyId, RowCalculationReason.ExcludedInactive)],
            [f.Document.TableInstanceId], [], CancellationToken.None);

        var row = Assert.Single(await store.ReadCurrentAsync(doc, 202608, anchor, "R1", CancellationToken.None));
        Assert.Equal(f.Document.TableInstanceId, row.TableInstanceId);
        Assert.Empty(await store.ReadCurrentAsync(doc, 202601, anchor, "R1", CancellationToken.None));
    }

    /// <remarks>Mutation (build OK): <c>ORDER BY s.CalculationRunId ASC</c> in the carry-over — red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Кілька_витіснених_прогонів_ключ_дає_найновіший()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202607);
        await using var db = f.Builder.CreateContext();
        var store = new CalculationRowStatusStore(db);
        var (doc, table) = (f.Document.DocumentId, f.Document.TableInstanceId);
        await BindAsync(db, f, f.MethodologyId);
        var older = await PurgeKit.AddRunAsync(db, f, "Superseded", T0);
        var newer = await PurgeKit.AddRunAsync(db, f, "Superseded", T0.AddMinutes(1));
        foreach (var (run, reason) in new[] { (older, RowCalculationReason.Counted), (newer, RowCalculationReason.ExcludedInactive) })
        {
            await InTransactionAsync(db, () => store.WriteAsync(
                run, [new RowStatusInput(doc, table, "R1", f.MethodologyId, reason)], [table], [], CancellationToken.None));
        }

        var current = await PurgeKit.AddRunAsync(db, f, "Current", T0.AddMinutes(2));
        await InTransactionAsync(db, () => store.WriteAsync(current, [], [], [older, newer], CancellationToken.None));

        var row = Assert.Single(await store.ReadCurrentAsync(doc, f.Period, table, "R1", CancellationToken.None));
        Assert.Equal(RowCalculationReason.ExcludedInactive, row.Reason);
    }

    /// <summary>Review LOW-c: with trace kept (<c>IncludeTrace = false</c>) the run row stays — its statuses must not.</summary>
    /// <remarks>Mutation (build OK): drop <c>.Append(RowStatusTable)</c> in <c>SupersededResultsPurger.PurgeRunAsync</c> — red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Прибирання_витісненого_прогону_забирає_статуси_разом_з_результатами(bool includeTrace)
    {
        var f = await PurgeKit.ArrangeAsync(sql, includeTrace ? 202606 : 202605);
        await using var db = f.Builder.CreateContext();
        var (doc, table) = (f.Document.DocumentId, f.Document.TableInstanceId);
        var old = await PurgeKit.AddRunAsync(db, f, "Superseded", T0);
        await PurgeKit.AddRunAsync(db, f, "Current", T0.AddMinutes(1));
        await PurgeKit.InsertRowsAsync(db, f, old, 1, 0, 0, "A");
        await InTransactionAsync(db, () => new CalculationRowStatusStore(db).WriteAsync(
            old, [new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.Counted)], [table], [], CancellationToken.None));

        var results = new CalculationResultStore(
            db, new TestClock(T0.AddHours(1)), purgeOptions: PurgeKit.On() with { IncludeTrace = includeTrace });
        await results.PurgeSupersededRunsAsync([new SupersededRun(old, f.Period, doc)], CancellationToken.None);

        Assert.Equal(0, await db.CalculationResults.AsNoTracking().CountAsync(r => r.CalculationRunId == old));
        Assert.False(await db.CalculationRowStatuses.AsNoTracking().AnyAsync(s => s.CalculationRunId == old));
        Assert.Equal(!includeTrace, await PurgeKit.RunExistsAsync(db, old));
    }

    /// <summary>
    /// MED-1: a methodology whose binding on the table is switched OFF (row still there, IsActive = 0) is not carried to the
    /// new run; the active one is. Mutation: drop <c>b.IsActive = 1</c> from the carry-over statement — red.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Вимкнена_привʼязка_методології_не_переносить_її_статус()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202612);
        await using var db = f.Builder.CreateContext();
        var store = new CalculationRowStatusStore(db);
        var table = f.Document.TableInstanceId;
        var doc = f.Document.DocumentId;
        var off = await SecondMethodologyAsync(db);
        await BindAsync(db, f, f.MethodologyId);
        db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
            f.Document.TableDefId, f.Document.ColumnDefIds[0], off, "OUT2", "{}"));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE TableDefId = {f.Document.TableDefId} AND MethodologyId = {off}");

        var first = await PurgeKit.AddRunAsync(db, f, "Current", T0);
        await InTransactionAsync(db, () => store.WriteAsync(
            first,
            [
                new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.ExcludedInactive),
                new RowStatusInput(doc, table, "R1", off, RowCalculationReason.Counted),
            ],
            [table], [], CancellationToken.None));
        var second = await PurgeKit.AddRunAsync(db, f, "Running", T0.AddMinutes(5));
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {first}");
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET Status = N'Current' WHERE Id = {second}");
        var (written, carried) = (-1, -1);
        await InTransactionAsync(db, async () => (written, carried) = await store.WriteAsync(second, [], [], [first], CancellationToken.None));

        Assert.Equal((0, 1), (written, carried));
        var row = Assert.Single(await store.ReadCurrentAsync(doc, f.Period, table, "R1", CancellationToken.None));
        Assert.Equal(f.MethodologyId, row.MethodologyId);
    }

    /// <summary>
    /// H20: a run that is not in use yet has no statuses to remove. Every calculation writes to such a run, so it pays only for that answer, however many
    /// tables were calculated.
    /// </summary>
    /// <remarks>MUTATION: <c>WriteAsync</c> asks what a run that stays has lost for every run, not only for a current one - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    public async Task A_new_run_pays_no_pages_for_statuses_it_does_not_have()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202609);
        await using var db = f.Builder.CreateContext();
        var store = new CalculationRowStatusStore(db);
        long[] calculated = [.. Enumerable.Range(0, 40).Select(i => f.Document.TableInstanceId + i)];
        var warm = await PurgeKit.AddRunAsync(db, f, "Running", T0);
        var next = await PurgeKit.AddRunAsync(db, f, "Running", T0.AddMinutes(1));

        // One connection for all of it: the counter belongs to the session.
        await using var tx = await db.Database.BeginTransactionAsync();
        await store.WriteAsync(warm, [], calculated, [], CancellationToken.None);
        _ = await PagesOfSessionAsync(db);
        var before = await PagesOfSessionAsync(db);
        await store.WriteAsync(next, [], calculated, [], CancellationToken.None);
        var pages = await PagesOfSessionAsync(db) - before;

        Assert.True(pages <= 20, $"{pages} pages for a run without statuses");
    }

    private static Task<long> PagesOfSessionAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    /// <summary>The current calculations of other projects cost a reader nothing, whether they are 10 or 5,000.</summary>
    /// <remarks>MUTATION: look for the calculation of the document without its project - the calculations of every project are read, red.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "I03")]
    public async Task The_calculations_of_other_projects_are_not_read(bool year)
    {
        const int few = 10;
        const int many = 5_000;
        const long far = 80_000_000;
        var f = await PurgeKit.ArrangeAsync(sql, 202611);
        var other = await PurgeKit.ArrangeAsync(sql, 202611);
        var (doc, table) = (f.Document.DocumentId, f.Document.TableInstanceId);
        await using var db = f.Builder.CreateContext();
        var store = new CalculationRowStatusStore(db);
        var run = await PurgeKit.AddRunAsync(db, f, "Current", T0);
        await InTransactionAsync(db, () => store.WriteAsync(
            run, [new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.Counted)], [table], [], CancellationToken.None));
        await db.Database.OpenConnectionAsync();
        try
        {
            await AddAsync(1, few);
            var before = await PagesAsync();
            await AddAsync(few + 1, many);
            var after = await PagesAsync();

            // An index of thousands of entries may be one or two levels deeper than one of ten, and a few searches go down it.
            Assert.True(after <= before + 10, $"{few} calculations of another project: {before} pages, {many}: {after}");
        }
        finally
        {
            // The other tests of the database.
            await db.Database.ExecuteSqlAsync($"DELETE FROM calc.CalculationRun WHERE ProjectId = {other.Document.ProjectId} AND DocumentId > {doc + far}");
        }

        Task<int> AddAsync(int from, int to)
            => db.Database.ExecuteSqlAsync($"""
                INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, ModulesProfileJson)
                SELECT {other.Document.ProjectId}, {f.Period}, {doc + far} + n.N, N'Current', {T0}, {T0}, NULL
                  FROM (SELECT TOP ({many}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS N FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
                 WHERE n.N >= {from} AND n.N <= {to}
                """);

        // The least of three after the first, which makes the plan.
        async Task<long> PagesAsync()
        {
            var least = long.MaxValue;
            for (var i = 0; i < 4; i++)
            {
                var start = await PagesOfSessionAsync(db);
                var found = year
                    ? (await store.ReadYearAsync(doc, f.Period / 100, CancellationToken.None)).Count
                    : (await store.ReadCurrentAsync(doc, f.Period, null, null, CancellationToken.None)).Count;
                var read = await PagesOfSessionAsync(db) - start;
                Assert.Equal(1, found);
                least = i == 0 ? least : Math.Min(least, read);
            }

            return least;
        }
    }

    /// <summary>
    /// H20: a calculation without a change keeps the present run, and with it the statuses of tables that were not calculated. What would not be
    /// carried over to a new run goes: a methodology whose binding was switched off and a table that is not in the document any more.
    /// </summary>
    /// <remarks>MUTATION: <c>WriteAsync</c> deletes only the rows of the calculated tables - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H20")]
    public async Task A_run_that_stays_loses_the_statuses_that_would_not_be_carried_over()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202611);
        await using var db = f.Builder.CreateContext();
        var store = new CalculationRowStatusStore(db);
        var (doc, table) = (f.Document.DocumentId, f.Document.TableInstanceId);
        var off = await SecondMethodologyAsync(db);
        await BindAsync(db, f, f.MethodologyId);
        var present = await PurgeKit.AddRunAsync(db, f, "Current", T0);
        await InTransactionAsync(db, () => store.WriteAsync(
            present,
            [
                new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.ExcludedInactive),
                new RowStatusInput(doc, table, "R1", off, RowCalculationReason.Counted),
                new RowStatusInput(doc, long.MaxValue, "R1", f.MethodologyId, RowCalculationReason.Counted),
            ],
            [table], [], CancellationToken.None));
        Assert.Equal(3, await db.CalculationRowStatuses.AsNoTracking().CountAsync(s => s.CalculationRunId == present));

        // The next calculation gave the same numbers; the table was not among the calculated ones.
        await InTransactionAsync(db, () => store.WriteAsync(present, [], [], [], CancellationToken.None));

        var left = await db.CalculationRowStatuses.AsNoTracking().SingleAsync(s => s.CalculationRunId == present);
        Assert.Equal((table, f.MethodologyId), (left.TableInstanceId, left.MethodologyId));
    }

    /// <summary>
    /// The view shows the sheet copy ordinal of the instance (1 = original, 2… = copy) — the join key of the generated views.
    /// Mutation: constant <c>SheetCopyOrdinal</c> in <c>rpt.v_CalculationRowStatus</c> — red.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Вʼюха_статусу_віддає_номер_копії_аркуша()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202609);
        await using var db = f.Builder.CreateContext();
        var table = f.Document.TableInstanceId;
        var doc = f.Document.DocumentId;
        var original = new Ecr.Domain.Entities.Documents.DocumentSheet(doc, f.Document.SheetDefId);
        db.DocumentSheets.Add(original);
        await db.SaveChangesAsync();
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE doc.TableInstance SET SheetCopyId = {copy.Id} WHERE PeriodKey = {f.Period} AND Id = {table}");

        var run = await PurgeKit.AddRunAsync(db, f, "Current", T0);
        await InTransactionAsync(db, () => new CalculationRowStatusStore(db).WriteAsync(
            run, [new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.Counted)], [table], [], CancellationToken.None));

        var ordinals = await db.Database
            .SqlQuery<int>($"SELECT CAST(SheetCopyOrdinal AS int) AS Value FROM rpt.v_CalculationRowStatus WHERE DocumentId = {doc} AND PeriodKey = {f.Period}")
            .ToListAsync();
        Assert.Equal([2], ordinals);
    }

    /// <summary>
    /// F321: a run of the whole project says the state of the rows until the document has a run of its own; from then on only that one does, also for a row
    /// it says nothing of. A superseded run says nothing.
    /// </summary>
    /// <remarks>Mutation: show both runs at once in <c>rpt.v_CalculationRowStatus</c> - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F321")]
    public async Task The_run_of_the_document_says_the_state_of_its_rows_before_the_run_of_the_project()
    {
        var f = await PurgeKit.ArrangeAsync(sql, 202608);
        await using var db = f.Builder.CreateContext();
        var table = f.Document.TableInstanceId;
        var doc = f.Document.DocumentId;
        var store = new CalculationRowStatusStore(db);

        var old = await PurgeKit.AddRunAsync(db, f, "Superseded", T0, documentScoped: false);
        await InTransactionAsync(db, () => store.WriteAsync(
            old, [new RowStatusInput(doc, table, "R9", f.MethodologyId, RowCalculationReason.Counted)], [table], [], CancellationToken.None));
        var project = await PurgeKit.AddRunAsync(db, f, "Current", T0, documentScoped: false);
        await InTransactionAsync(db, () => store.WriteAsync(
            project,
            [
                new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.Counted),
                new RowStatusInput(doc, table, "R2", f.MethodologyId, RowCalculationReason.Counted),
            ],
            [table], [], CancellationToken.None));
        Assert.Equal([$"{project} R1 Calculated", $"{project} R2 Calculated"], await ShownAsync());

        var own = await PurgeKit.AddRunAsync(db, f, "Current", T0.AddHours(1));
        await InTransactionAsync(db, () => store.WriteAsync(
            own, [new RowStatusInput(doc, table, "R1", f.MethodologyId, RowCalculationReason.ExcludedInactive)], [table], [], CancellationToken.None));
        Assert.Equal([$"{own} R1 Not calculated — inactive"], await ShownAsync());

        async Task<List<string>> ShownAsync() => await db.Database
            .SqlQuery<string>($"SELECT CONCAT(CalculationRunId, N' ', RowKey, N' ', CalculationStatus) AS Value FROM rpt.v_CalculationRowStatus WHERE DocumentId = {doc} ORDER BY RowKey OFFSET 0 ROWS")
            .ToListAsync();
    }

    private static async Task BindAsync(EcrDbContext db, PurgeStand f, int methodologyId)
    {
        db.CalculationBindings.Add(new Ecr.Domain.Entities.Configuration.CalculationBinding(
            f.Document.TableDefId, f.Document.ColumnDefIds[0], methodologyId, "OUT1", "{}"));
        await db.SaveChangesAsync();
    }

    /// <summary>The bulk path (<c>SqlBulkCopy</c>) works only inside a transaction — as in the real switch.</summary>
    private static async Task InTransactionAsync(EcrDbContext db, Func<Task> action)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await action();
        await tx.CommitAsync();
    }

    private static async Task<int> SecondMethodologyAsync(EcrDbContext db)
    {
        var methodology = new Methodology(
            Ecr.Domain.ValueObjects.EcrCode.Create($"PG2_{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "second" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        return methodology.Id;
    }
}
