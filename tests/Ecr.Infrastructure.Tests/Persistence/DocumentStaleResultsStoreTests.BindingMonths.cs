using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>fx-binding-change-marks-months: the store that says which months a change of a binding reaches and where numbers are approved.</summary>
public sealed partial class DocumentStaleResultsStoreTests
{
    /// <summary>The calculated month is listed (not the month without a run), with the state of the original sheet.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Calculated_months_of_the_table_carry_the_approval()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.YearWithMonthColumns);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            var store = new BindingMonthStore(db);

            var month = Assert.Single(await store.ListCalculatedAsync([chain.TableDefId], CancellationToken.None));
            Assert.Equal((chain.DocumentId, YearMonth, false), (month.DocumentId, month.PeriodKey, month.Approved));

            await ApprovedAsync(db, chain, Now.AddHours(1));
            Assert.True(Assert.Single(await store.ListCalculatedAsync([chain.TableDefId], CancellationToken.None)).Approved);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>An approved sheet counts when the current run holds results of the output; an output without results alters nothing.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Approved_sheet_counts_only_with_results_of_the_output()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            var store = new BindingMonthStore(db);
            BindingNumbersQuestion Ask(string output, bool on)
                => new(chain.TableDefId, chain.ColumnDefIds[1], version.MethodologyId, output, on);

            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithResults, false), CancellationToken.None));

            var state = await ApprovedAsync(db, chain, Now.AddHours(1));
            var signed = Assert.Single(await store.ListApprovedWithNumbersAsync(Ask(OutputWithResults, false), CancellationToken.None));
            Assert.Equal(new ApprovedSheetNumbers(chain.DocumentId, YearMonth, chain.SheetDefId, null), signed);

            // J17: the refusal and the warning name the period by the kind of the project of the document.
            await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET PeriodKind = {(byte)PeriodKind.Quarterly} WHERE Id = {chain.ProjectId};");
            var quarter = Assert.Single(await store.ListApprovedWithNumbersAsync(Ask(OutputWithResults, false), CancellationToken.None));
            Assert.Equal((int)PeriodKind.Quarterly, JsonSerializer.SerializeToElement(quarter).GetProperty("PeriodKind").GetInt32());
            await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET PeriodKind = {(byte)PeriodKind.Monthly} WHERE Id = {chain.ProjectId};");

            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithoutResults, false), CancellationToken.None));

            // Results without a table instance: the next run would calculate the approved sheet, so a binding switched on counts.
            Assert.Single(await store.ListApprovedWithNumbersAsync(Ask(OutputWithoutResults, true), CancellationToken.None));

            // An approval that holds its bindings keeps its number: no change of a binding counts, so the open months are not blocked by it.
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                var held = await new ApprovedContentStore(db).CaptureAsync(chain.SheetDefId, CancellationToken.None);
                state.HoldApprovedContent(held.BindingSetId, held.RowMark);
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }

            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithResults, false), CancellationToken.None));
            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithResults, true), CancellationToken.None));
            Assert.Empty(await store.ListApprovedWithNumbersAsync(Ask(OutputWithoutResults, true), CancellationToken.None));
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>
    /// A column of the whole year shows the number of the first month in every month: an approval of September that does not know its
    /// bindings counts, although September itself has no result. A month column does not ask the first month.
    /// </summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-result-held-binding")]
    public async Task Approved_month_counts_with_the_number_of_the_year(bool monthColumn, int expected)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.YearWithMonthColumns);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE cfg.ColumnDef SET IsMonthColumn = {monthColumn}, MonthNumber = {(monthColumn ? 9 : (int?)null)}
                 WHERE Id = {chain.ColumnDefIds[1]};
                UPDATE cfg.TableDef SET LayoutKind = {(int)TableLayoutKind.MonthsInColumns} WHERE Id = {chain.TableDefId};
                """);
            await MonthRunAsync(db, chain, version.VersionId, YearAnchor, Now);
            await ApprovedAsync(db, chain, Now.AddHours(1));

            var signed = await new BindingMonthStore(db).ListApprovedWithNumbersAsync(
                new BindingNumbersQuestion(chain.TableDefId, chain.ColumnDefIds[1], version.MethodologyId, OutputWithResults, false),
                CancellationToken.None);

            Assert.Equal(expected, signed.Count);
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {chain.ProjectId} AND Status = N'Current';");
        }
    }

    /// <summary>
    /// A project of quarters keeps a copy of the document for every quarter, whatever the layout: a column shows the number of its own quarter, never that of
    /// the first one, and a column of any month is told when its binding changes under a submitted quarter. A project of months stays as it was.
    /// </summary>
    [Theory]
    [InlineData(PeriodKind.Quarterly, 0, 1)]
    [InlineData(PeriodKind.Monthly, 1, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F245")]
    public async Task A_quarter_shows_its_own_numbers_when_a_binding_changes(PeriodKind kind, int approvedByFirstPeriod, int submittedToldOfApril)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.YearWithMonthColumns);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            db.CalculationBindings.Add(new CalculationBinding(chain.TableDefId, chain.ColumnDefIds[0], version.MethodologyId, OutputWithoutResults, "{}"));
            await db.SaveChangesAsync(CancellationToken.None);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE doc.Project SET PeriodKind = {(int)kind} WHERE Id = {chain.ProjectId};
                UPDATE cfg.TableDef SET LayoutKind = {(int)TableLayoutKind.MonthsInColumns} WHERE Id = {chain.TableDefId};
                """);
            var store = new BindingMonthStore(db);
            var question = new BindingNumbersQuestion(
                chain.TableDefId, chain.ColumnDefIds[1], version.MethodologyId, OutputWithResults, SwitchesOn: false);

            // The column has no month, only the first period has a number, the later one is approved.
            await MonthRunAsync(db, chain, version.VersionId, YearAnchor, Now);
            var state = await ApprovedAsync(db, chain, Now.AddHours(1));
            Assert.Equal(approvedByFirstPeriod, (await store.ListApprovedWithNumbersAsync(question, CancellationToken.None)).Count);

            // The column is of April, the later period has a number of its own and is submitted.
            db.ApprovalStates.Remove(state);
            var submitted = new ApprovalState(chain.DocumentId, chain.SheetDefId, YearMonth);
            submitted.Submit(Me, Now.AddHours(1));
            db.ApprovalStates.Add(submitted);
            await db.SaveChangesAsync(CancellationToken.None);
            await MonthInstanceAsync(db, chain);
            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE cfg.ColumnDef SET IsMonthColumn = 1, MonthNumber = 4 WHERE Id = {chain.ColumnDefIds[1]};
                UPDATE calc.CalculationResult SET TableInstanceId = -{chain.DocumentId} WHERE DocumentId = {chain.DocumentId} AND PeriodKey = {YearMonth};
                """);
            Assert.Equal(submittedToldOfApril, (await store.NoteSubmittedAsync(question, Now.AddHours(2), CancellationToken.None)).Count);
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {chain.ProjectId} AND Status = N'Current';");
        }
    }

    /// <summary>
    /// F230: the first calculation of the month goes on while the settings change. It has no current run yet, and what it ends with was made with the settings
    /// from before: the month gets one mark, later than the start of that run, also from the first month of a year template and from a run of the project.
    /// </summary>
    /// <remarks>Mutation: count only current runs in <c>OutOfDateMarks</c> (take <c>Running</c> out) - red.</remarks>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F230")]
    public async Task First_calculation_that_goes_on_is_marked_once_and_later_than_its_start(bool published, bool tableInMonth, bool ofProject)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            if (tableInMonth)
            {
                await MonthInstanceAsync(db, chain);
            }

            var run = await RunningAsync(db, chain, ofProject);

            Assert.Equal(1, await MarkGoingAsync(db, chain, published));
            run.Complete("Succeeded", Now.AddMinutes(10), "{}", errorMessage: null);
            run.MakeCurrent();
            await db.SaveChangesAsync(CancellationToken.None);

            var (origin, at) = Assert.Single(await MarksOfMonthAsync(db, chain));
            Assert.Equal(published ? CellChangeOrigins.MethodologyPublished : CellChangeOrigins.CalculationSettings, origin);
            Assert.True(at > run.StartedAt, $"the mark {at:O} is not later than the run {run.StartedAt:O}");
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }

    /// <summary>Control: a run that has failed gives the month no numbers, and a returned sheet does not wait for a first calculation: no mark.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F230")]
    public async Task Failed_run_or_another_reason_marks_no_month_without_numbers(bool failed)
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        await MonthInstanceAsync(db, chain);
        var run = await RunningAsync(db, chain, ofProject: false);
        if (failed)
        {
            run.Complete("Failed", Now.AddMinutes(1), profileJson: null, "stopped");
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.Equal(0, await new BindingMonthStore(db, new TestClock(Now.AddMinutes(5))).MarkPublishedAsync(
                [chain.TableDefId], [MonthOf(chain)], CancellationToken.None));
        }
        else
        {
            Assert.Equal(0, await OutOfDateMarks.MarkAsync(
                db, new TestClock(Now.AddMinutes(5)), chain.ProjectId, [new OutOfDateMarks.SheetMonth(chain.DocumentId, YearMonth, chain.SheetDefId)],
                CellChangeOrigins.SheetReturned, CancellationToken.None));
            run.Supersede();
            await db.SaveChangesAsync(CancellationToken.None);
        }

        Assert.Empty(await MarksOfMonthAsync(db, chain));
    }

    /// <summary>
    /// The marked first calculation fails or is stopped: the month has a mark and no numbers. It reads as never calculated and not as out of date, and the next
    /// calculation takes the mark away.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F230")]
    public async Task Marked_month_whose_first_calculation_fails_is_never_calculated_until_the_next_one()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            await MonthInstanceAsync(db, chain);
            var run = await RunningAsync(db, chain, ofProject: false);
            Assert.Equal(1, await MarkGoingAsync(db, chain, published: true));
            run.Complete("Failed", Now.AddMinutes(10), profileJson: null, "stopped");
            await db.SaveChangesAsync(CancellationToken.None);

            Assert.True((await FreshnessAsync()).NeverCalculated);
            await AssertEveryReaderAsync(db, chain, stale: false);

            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now.AddMinutes(20));
            Assert.False((await FreshnessAsync()).NeverCalculated);
            await AssertEveryReaderAsync(db, chain, stale: false);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }

        Task<CalculationFreshness> FreshnessAsync()
            => new MethodologyStore(db).GetCalculationFreshnessAsync(chain.DocumentId, YearMonth, null, CancellationToken.None);
    }

    private static CalculatedTableMonth MonthOf(TestDocument chain)
        => new(chain.DocumentId, YearMonth, new DateOnly(YearMonth / 100, YearMonth % 100, 30), Approved: false, chain.ProjectId);

    /// <summary>The first calculation of the month, begun and not finished.</summary>
    private static async Task<CalculationRun> RunningAsync(EcrDbContext db, TestDocument chain, bool ofProject)
    {
        var run = new CalculationRun(chain.ProjectId, YearMonth, triggeredByUserId: null, Now, ofProject ? null : chain.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync(CancellationToken.None);
        return run;
    }

    /// <summary>The months that are being calculated are marked as a change of the settings does it; how many entries that wrote.</summary>
    private static async Task<int> MarkGoingAsync(EcrDbContext db, TestDocument chain, bool published)
    {
        var store = new BindingMonthStore(db, new TestClock(Now.AddMinutes(5)));
        var going = await store.ListCalculatedDuringAsync([chain.TableDefId], Now.AddMinutes(4), Now.AddMinutes(5), CancellationToken.None);
        Assert.Equal((chain.DocumentId, YearMonth), (Assert.Single(going).DocumentId, going[0].PeriodKey));
        return published
            ? await store.MarkPublishedAsync([chain.TableDefId], going, CancellationToken.None)
            : await store.MarkAsync([chain.TableDefId], going, CancellationToken.None);
    }

    private static async Task<List<(string Origin, DateTime At)>> MarksOfMonthAsync(EcrDbContext db, TestDocument chain)
        => [.. (await db.Database
            .SqlQuery<MarkRow>($"""
                SELECT rc.Origin AS Origin, rc.ChangedAt AS ChangedAt FROM aud.RowChange AS rc
                 WHERE rc.DocumentId = {chain.DocumentId} AND rc.PeriodKey = {YearMonth} AND rc.TableRowId = 0
                """)
            .ToListAsync(CancellationToken.None)).Select(r => (r.Origin, r.ChangedAt))];

    private sealed record MarkRow(string Origin, DateTime ChangedAt);

    /// <summary>
    /// A run that started at the moment of the change or later counts, current or still running; an older one only when it is still running
    /// and the caller asks for it. A run of a whole year counts only when it is of a project that has the table.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Run_that_overlaps_the_change_is_found()
    {
        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            var store = new BindingMonthStore(db);
            Task<bool> AskAsync(DateTime since, bool alsoRunning)
                => store.RunOverlapsAsync([chain.TableDefId], since, alsoRunning, CancellationToken.None);

            // A run of a whole year that nobody finished, of a project without the table: it cannot have calculated its months.
            var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
            var foreign = new CalculationRun(other.ProjectId, periodKey: null, triggeredByUserId: null, Now);
            db.CalculationRuns.Add(foreign);
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.False(await AskAsync(Now, alsoRunning: true));
            foreign.Supersede();

            var year = new CalculationRun(chain.ProjectId, periodKey: null, triggeredByUserId: null, Now);
            db.CalculationRuns.Add(year);
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.True(await AskAsync(Now, alsoRunning: false));
            year.Supersede();
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.False(await AskAsync(Now, alsoRunning: true));

            await MonthRunAsync(db, chain, version.VersionId, YearMonth, Now);
            Assert.True(await AskAsync(Now, alsoRunning: false));
            Assert.False(await AskAsync(Now.AddSeconds(1), alsoRunning: true));

            var running = new CalculationRun(chain.ProjectId, YearMonth, triggeredByUserId: null, Now, chain.DocumentId);
            db.CalculationRuns.Add(running);
            await db.SaveChangesAsync(CancellationToken.None);
            Assert.True(await AskAsync(Now.AddSeconds(1), alsoRunning: true));
            Assert.False(await AskAsync(Now.AddSeconds(1), alsoRunning: false));
            running.Supersede();
            await db.SaveChangesAsync(CancellationToken.None);
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }
    }
}
