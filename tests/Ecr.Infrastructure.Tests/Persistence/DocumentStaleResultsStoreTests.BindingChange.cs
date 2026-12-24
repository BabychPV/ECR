using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-binding-change-marks-months: a change of a calculation binding makes the calculated months of its table out of date until the next
/// calculation - in the list, the card, the map and the results panels. Approved sheets and months saved with the archive are left
/// alone.
/// </summary>
/// <remarks>Mutation proof: drop the call of <c>OutOfDateMarks</c> from <c>BindingMonthStore.MarkAsync</c> - the tests that expect a mark are red.</remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    private const string OutputWithResults = "E_CO2";
    private const string OutputWithoutResults = "E_NEW";

    /// <summary>Open and closed month, both layouts, an output with results and one that has none yet; the next run lifts the mark.</summary>
    [Theory]
    [InlineData(TemplateLayout.PerMonthCopies, OutputWithResults, false)]
    [InlineData(TemplateLayout.PerMonthCopies, OutputWithoutResults, false)]
    [InlineData(TemplateLayout.PerMonthCopies, OutputWithoutResults, true)]
    [InlineData(TemplateLayout.YearWithMonthColumns, OutputWithResults, true)]
    [InlineData(TemplateLayout.YearWithMonthColumns, OutputWithoutResults, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Binding_change_marks_the_calculated_month_until_the_next_run(TemplateLayout layout, string output, bool closed)
    {
        var (db, chain) = await YearChainAsync(layout);
        await using var _ = db;
        try
        {
            var view = layout == TemplateLayout.YearWithMonthColumns ? YearAnchor : YearMonth;
            var version = await BoundVersionAsync(db, chain, output);

            // In a year template the month may have no table of its own: the mark stands at the table of the first month then.
            if (layout == TemplateLayout.PerMonthCopies)
            {
                await MonthInstanceAsync(db, chain);
            }

            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            if (closed)
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {chain.ProjectId} AND PeriodKey = {YearMonth}");
            }

            Assert.False((await CardAsync(db, chain, view)).ResultsStale);

            var changedAt = Now.AddHours(1);
            await MarkAsync(db, chain, changedAt);

            var card = await CardAsync(db, chain, view);
            Assert.True(card.ResultsStale);
            Assert.True(Math.Abs((card.ResultsStaleSince!.Value - changedAt).TotalSeconds) < 1, $"{card.ResultsStaleSince:O}");
            await AssertEveryReaderAsync(db, chain, stale: true);

            await ReleaseMonthRunsAsync(db, chain);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now.AddHours(2));

            Assert.False((await CardAsync(db, chain, view)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>
    /// The owner's rule: a change does not mark an approved sheet. When the sheet returns to work, its return marks it (batch 14), so no mark
    /// is lost by it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Approved_sheet_gets_no_mark()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthInstanceAsync(db, chain);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            await ApprovedAsync(db, chain, Now.AddHours(1));

            await MarkAsync(db, chain, Now.AddHours(2));

            Assert.False((await CardAsync(db, chain, YearMonth)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>
    /// The version of the template has no approval any more, the document still holds an old approved state: nothing protects its numbers, the
    /// next calculation changes them, so the month is marked.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Old_approval_of_a_document_without_workflow_does_not_keep_the_mark_away()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthInstanceAsync(db, chain);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            await ApprovedAsync(db, chain, Now.AddHours(1));
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE v SET WorkflowMode = {(byte)WorkflowMode.None}
                  FROM cfg.TemplateVersion AS v JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id WHERE s.Id = {chain.SheetDefId}
                """));

            var month = Assert.Single(await new BindingMonthStore(db).ListCalculatedAsync([chain.TableDefId], CancellationToken.None));
            Assert.False(month.Approved, "a document without workflow is listed as approved");
            await MarkAsync(db, chain, Now.AddHours(2));

            Assert.True((await CardAsync(db, chain, YearMonth)).ResultsStale);
            await AssertEveryReaderAsync(db, chain, stale: true);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>A month whose calculated values were saved with the archive shows the saved bindings: it is not reached and gets no mark.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Month_saved_with_the_archive_is_not_marked()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthInstanceAsync(db, chain);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt) VALUES ({YearMonth}, 1, {Now});");

            await MarkAsync(db, chain, Now.AddHours(1));

            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {YearMonth};");
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>
    /// What the person who saves waits for: the marks of 1,000 documents with twelve calculated months are written in the transaction of the
    /// change. One reading of the instances finds the months, also for many tables.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    [Trait("AC", "AC-P")]
    public async Task Marks_of_a_thousand_documents_are_written_with_the_change()
    {
        const int documents = 1_000;
        const int year = 2035;
        const string profile = """{"inputsScope":"doc"}""";
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(periodKey: (year * 100) + 1, ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        db.Database.SetCommandTimeout(120);
        try
        {
            for (var month = 2; month <= 12; month++)
            {
                await builder.AddPeriodAsync(chain, new PeriodKey((year * 100) + month));
            }

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedByUserId, CreatedAt, ModifiedByUserId, ModifiedAt)
                SELECT TOP ({documents - 1}) {chain.ProjectId}, CONCAT(N'BT-', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), 1, {Now}, 1, {Now}
                  FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
                INSERT INTO doc.TableInstance (Id, DocumentId, TableDefId, PeriodKey, CreatedAt, ModifiedAt)
                SELECT -(d.Id * 100 + m.n), d.Id, {chain.TableDefId}, {year * 100} + m.n, {Now}, {Now}
                  FROM doc.Document AS d
                 CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m (n)
                 WHERE d.ProjectId = {chain.ProjectId}
                   AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS t
                                    WHERE t.PeriodKey = {year * 100} + m.n AND t.DocumentId = d.Id AND t.TableDefId = {chain.TableDefId});
                INSERT INTO calc.CalculationRun (ProjectId, DocumentId, PeriodKey, StartedAt, FinishedAt, Status, ModulesProfileJson)
                SELECT d.ProjectId, d.Id, {year * 100} + m.n, {Now}, {Now}, N'Current', {profile}
                  FROM doc.Document AS d
                 CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m (n)
                 WHERE d.ProjectId = {chain.ProjectId};
                """);

            var counter = new DbCommandCounter();
            await using var saving = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
            var time = System.Diagnostics.Stopwatch.StartNew();
            await using (var transaction = await saving.Database.BeginTransactionAsync())
            {
                var store = new BindingMonthStore(saving, new TestClock(Now.AddHours(1)));
                var months = await store.ListCalculatedAsync([chain.TableDefId], CancellationToken.None);
                var listed = time.ElapsedMilliseconds;
                await store.MarkAsync([chain.TableDefId], months, CancellationToken.None);
                await transaction.CommitAsync();
                Assert.Equal(documents * 12, months.Count);
                Console.WriteLine($"SETTINGS MARKS {months.Count} months: listed in {listed} ms, all in {time.ElapsedMilliseconds} ms");
            }

            // Which way to the months is cheaper, the months, the sheets and one insert per thousand marks. The second insert is for sheets
            // without a table in their month: with it for every portion there were twelve commands more.
            var seen = counter.Tally.Snapshot();
            Assert.True(seen.Total <= 3 + (documents * 12 / OutOfDateMarks.PortionSize), seen.Format());

            Assert.Equal(documents * 12, await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM aud.RowChange WHERE Origin = {CellChangeOrigins.CalculationSettings} AND TableDefId = {chain.TableDefId}
                """).SingleAsync());
            Assert.InRange(time.ElapsedMilliseconds, 0, 20_000);
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {chain.ProjectId} AND Status = N'Current';");
        }
    }

    private static async Task AssertEveryReaderAsync(EcrDbContext db, TestDocument chain, bool stale)
    {
        Assert.Equal(stale, (await StaleResultsQuery.Documents(db, YearMonth).Select(r => r.DocumentId).ToListAsync()).Contains(chain.DocumentId));
        Assert.Equal(
            stale,
            (await StaleResultsByIdsQuery.PeriodDocuments(db, YearMonth).Select(r => r.DocumentId).ToListAsync()).Contains(chain.DocumentId));

        var methodologies = new MethodologyStore(db);
        Assert.Equal(
            stale, (await methodologies.GetCalculationFreshnessAsync(chain.DocumentId, YearMonth, null, CancellationToken.None)).IsStale);
        Assert.Equal(
            stale,
            (await methodologies.GetCalculationFreshnessManyAsync(chain.DocumentId, [YearMonth], null, CancellationToken.None))[YearMonth].IsStale);
    }

    /// <summary>A published methodology whose output is bound to a column of the table.</summary>
    private static async Task<(int VersionId, int MethodologyId, int BindingId)> BoundVersionAsync(
        EcrDbContext db, TestDocument chain, string output)
    {
        var versionId = await VersionAsync(db);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE calc.MethodologyVersion
               SET Status = 1, PublishedAt = {Now}, PublishedByUserId = 1, EffectiveFrom = '20260101', ChangeReason = N'test'
             WHERE Id = {versionId};
            """);
        var methodologyId = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.Id == versionId).Select(v => v.MethodologyId).SingleAsync(CancellationToken.None);
        var binding = new CalculationBinding(chain.TableDefId, chain.ColumnDefIds[1], methodologyId, output, "{}");
        db.CalculationBindings.Add(binding);
        await db.SaveChangesAsync(CancellationToken.None);
        return (versionId, methodologyId, binding.Id);
    }

    /// <summary>The marks of a change of the table's settings, as the handlers write them.</summary>
    private static async Task MarkAsync(EcrDbContext db, TestDocument chain, DateTime at)
    {
        var store = new BindingMonthStore(db, new TestClock(at));
        await store.MarkAsync(
            [chain.TableDefId], await store.ListCalculatedAsync([chain.TableDefId], CancellationToken.None), CancellationToken.None);
    }

    /// <summary>The table of the calculated month: the chain has only that of the first month.</summary>
    private static Task<int> MonthInstanceAsync(EcrDbContext db, TestDocument chain)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO doc.TableInstance (Id, DocumentId, TableDefId, PeriodKey, CreatedAt, ModifiedAt)
            VALUES (-{chain.DocumentId}, {chain.DocumentId}, {chain.TableDefId}, {YearMonth}, {Now}, {Now});
            """);

    private static async Task<ApprovalState> ApprovedAsync(EcrDbContext db, TestDocument chain, DateTime at)
    {
        var state = new ApprovalState(chain.DocumentId, chain.SheetDefId, YearMonth);
        state.Submit(Me, at.AddMinutes(-1));
        state.Approve(Me, at);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync(CancellationToken.None);
        return state;
    }
}
