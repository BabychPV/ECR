// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.SourceFormula.cs
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-source-state-misses-computed-cell: a formula of the source document wrote another number and no job of the consumer was queued
/// (the queueing failed, the source's job ended in an error after its first months, "recalculate dependents" is off). The formula
/// write leaves the row version alone, so the recorded source state must see it another way: the version of the table instance.
/// </summary>
/// <remarks>
/// The formula number is written through the cell store the way <c>RecalculationService</c> writes it: no touched rows, a journal
/// entry of origin <c>Recalculation</c>.
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    private const string Finding = "fx-source-state-misses-computed-cell";

    /// <summary>
    /// The next press calculates March again, and only once. This is also the process crash between the commit of the source's
    /// numbers and the queueing of its dependents: nothing was queued.
    /// </summary>
    /// <param name="dependents">The setting "recalculate dependents" of the source template: off, nobody but the state can tell.</param>
    [Theory]
    [Trait("Finding", Finding)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_recalculated_formula_cell_of_the_source_wakes_the_consumer_once(bool dependents)
    {
        var (builder, document, source) = await SeenFormulaSourceAsync();
        await SetDependentsAsync(source, dependents);
        await WriteFormulaNumberAsync(source, 42m, SeenSource.AddMinutes(1));

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601, 202603], first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>
    /// 100, then 110, then 100 again: the consumer may have calculated with 110 between the two (its state is recorded before the
    /// numbers are read). The value is the old one, the month must still be calculated again.
    /// </summary>
    [Fact]
    [Trait("Finding", Finding)]
    public async Task A_formula_number_that_went_there_and_back_wakes_the_consumer()
    {
        var (builder, document, source) = await SeenFormulaSourceAsync();
        await WriteFormulaNumberAsync(source, 110m, SeenSource.AddMinutes(1));
        await WriteFormulaNumberAsync(source, 100m, SeenSource.AddMinutes(2));

        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// A state recorded before the update has no instance part. For a source with formulas that means "changed" once: the month could
    /// already hold an old number. After that run it is quiet.
    /// </summary>
    [Fact]
    [Trait("Finding", Finding)]
    public async Task A_state_recorded_before_the_update_wakes_a_consumer_of_a_formula_source_once()
    {
        var (builder, document, _) = await SeenFormulaSourceAsync();
        await StripInstancePartAsync(document);

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601, 202603], first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>Control: a source WITHOUT formulas has no instance part and its old states stay valid - no wave after the update.</summary>
    [Fact]
    [Trait("Finding", Finding)]
    public async Task A_source_without_formulas_records_no_instance_part_and_stays_quiet()
    {
        var (builder, document, _) = await SeenSourceAsync();

        Assert.All(await StatesAsync(document), s => Assert.DoesNotContain("|I:", s, StringComparison.Ordinal));
        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        Assert.Equal([202601], run.Steps);
    }

    /// <summary>
    /// A calculated row is known by its role in the template, not by a name that starts with <c>F_</c>: another result of a row
    /// named otherwise changes the state too.
    /// </summary>
    [Fact]
    [Trait("Finding", Finding)]
    public async Task A_changed_result_of_a_calculated_row_with_another_name_wakes_the_consumer()
    {
        const string rowKey = "TOTAL_CO2";
        var (builder, document, sources) = await SeenSourceAsync();
        await SourceRunAsync(sources[0], 1.5m, SeenSource.AddMinutes(-1), rowKey);
        var seen = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(1), full: true);
        Assert.Equal(Months, seen.Steps);
        await SourceRunAsync(sources[0], 77m, SeenSource.AddMinutes(2), rowKey);

        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// The person recalculates only the sheet, as the refusal says: submission of that sheet is free again. Such a run leaves the state
    /// of the month as it was.
    /// </summary>
    /// <param name="otherSheetApproved">
    /// <c>true</c> - instead the whole document is recalculated in a month with an approved sheet, which no run may change.
    /// </param>
    [Theory]
    [Trait("Finding", Finding)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_recalculated_sheet_can_be_submitted_after_a_change_of_the_source(bool otherSheetApproved)
    {
        var (builder, document, source) = await SeenFormulaSourceAsync();
        if (otherSheetApproved)
        {
            var at = SeenSource.AddMinutes(-30);
            await Persistence.SourceIssueWorld.AddStateAsync(Sql, document.DocumentId, source.SheetDefId, 202603, at, at);
            await Persistence.SourceIssueWorld.AddStateAsync(Sql, document.DocumentId, document.SheetDefId, 202603, at);
        }

        Assert.False(await RefusedAsync(document));
        await WriteFormulaNumberAsync(source, 42m, SeenSource.AddMinutes(1));
        Assert.True(await RefusedAsync(document));

        await PressAsync(
            builder, document, screen: 202603, SeenSource.AddMinutes(5), sheet: otherSheetApproved ? null : document.SheetDefId);
        Assert.False(await RefusedAsync(document));

        // The next change of the source counts again.
        await WriteFormulaNumberAsync(source, 43m, SeenSource.AddMinutes(6));
        Assert.True(await RefusedAsync(document));
    }

    /// <summary>
    /// The sheet is approved while a run calculates its month with the new source number: the run may not switch to its numbers. So it
    /// must not count as calculated either - once the sheet is returned for edits, its submission asks for a recalculation.
    /// </summary>
    /// <remarks>MUTATION: <c>GuardSheetsAsync</c> lets an approved sheet pass - red (the state of the run becomes the current one).</remarks>
    [Fact]
    [Trait("Finding", Finding)]
    public async Task A_sheet_approved_while_the_run_calculates_does_not_count_as_recalculated()
    {
        var (builder, document, source) = await SeenFormulaSourceAsync();
        await WriteFormulaNumberAsync(source, 42m, SeenSource.AddMinutes(1));
        var approvedDuringRun = false;
        _runnerFactory = at => new AfterRunRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            async period =>
            {
                if (period == 202603)
                {
                    await ApproveMonthAsync(builder, document, 202603);
                    approvedDuringRun = true;
                }
            });
        await using (var host = NewHost())
        {
            var claim = await ClaimedPressAsync(host, document, screen: 202603, full: false);
            if (await Record.ExceptionAsync(() => RunClaimedAsync(builder, host, claim, SeenSource.AddMinutes(5), [], null)) is { } refused)
            {
                await host.Queue.FailAsync(claim.Claim, refused.Message, null, CancellationToken.None);
            }
        }

        Assert.True(approvedDuringRun);
        await using (var db = Sql.CreateContext())
        {
            await db.ApprovalStates.Where(s => s.DocumentId == document.DocumentId).ExecuteDeleteAsync();
        }

        Assert.True(await RefusedAsync(document));
        _runnerFactory = null;
        await PressAsync(builder, document, screen: 202603, SeenSource.AddMinutes(10));
        Assert.False(await RefusedAsync(document));
    }

    private async Task<bool> RefusedAsync(TestDocument document)
    {
        await using var db = Sql.CreateContext();
        ISourceCascadePendingGate gate =
            new Ecr.Infrastructure.Jobs.SourceCascadePendingGate(db, gateCache: null, DependencyGraphTestKit.Provider(db));
        return await gate.SourceDataChangedAsync(document.DocumentId, 202603, document.SheetDefId, sheetCopyId: null, CancellationToken.None);
    }

    /// <summary>Control: with "recalculate dependents" off an ENTERED source number still wakes the consumer at the next press.</summary>
    [Fact]
    [Trait("Finding", Finding)]
    public async Task An_entered_source_number_wakes_the_consumer_when_dependents_are_switched_off()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await SetDependentsAsync(sources[0], false);
        await TouchRowAsync(sources[0]);
        await CellChangeAsync(
            sources[0], 202603, sources[0].MonthColumnDefIds[2], Application.Documents.CellChangeOrigins.UserEdit, SeenSource.AddMinutes(1));

        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// Year layout: a formula number in a column that is not a month belongs to the whole year, so every month of the consumer is
    /// calculated again, once.
    /// </summary>
    [Fact]
    [Trait("Finding", Finding)]
    public async Task A_recalculated_formula_cell_of_the_year_wakes_every_month_once()
    {
        var (builder, document, source) = await SeenFormulaSourceAsync();
        int column;
        await using (var db = Sql.CreateContext())
        {
            var total = new ColumnDef(
                source.TableDefId, EcrCode.Create($"TOT_{Guid.NewGuid().ToString("N")[..8]}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "total" }), 95, CellDataType.Formula);
            db.ColumnDefs.Add(total);
            await db.SaveChangesAsync();
            column = total.Id;
        }

        await WriteFormulaNumberAsync(source, 42m, SeenSource.AddMinutes(1), column);

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal(Months, first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>A formula number in a sheet COPY of the source is not read by the consumer and does not wake it.</summary>
    [Fact]
    [Trait("Finding", Finding)]
    public async Task A_formula_number_in_a_sheet_copy_does_not_wake_the_consumer()
    {
        var (builder, document, source) = await SeenFormulaSourceAsync();
        long instanceId;
        await using (var db = Sql.CreateContext())
        {
            var original = new Ecr.Domain.Entities.Documents.DocumentSheet(source.DocumentId, source.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            instanceId = await new BulkCellLoader(Sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new Ecr.Domain.Entities.Documents.TableInstance(
                new PeriodKey(202603), instanceId, source.DocumentId, source.TableDefId, SeenSource, copy.Id));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE doc.TableInstance SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = 202603 AND Id = {instanceId}");
        }

        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601], run.Steps);
    }

    /// <summary>
    /// The source job of a year is postponed twice: its attempts announce March, then March and April, then all three. Each consumer
    /// month is calculated once.
    /// </summary>
    [Fact]
    [Trait("Finding", Finding)]
    public async Task Months_announced_again_by_a_postponed_source_job_are_calculated_once()
    {
        var (builder, document) = await ArrangeAsync();
        await using var host = NewHost();
        await EnqueueCascadeAsync(document, 202603);
        await EnqueueCascadeAsync(document, 202603, 202604);
        await EnqueueCascadeAsync(document, 202603, 202604, 202605);

        var steps = new List<int>();
        while (await ClaimAsync(host) is { } claim)
        {
            await RunClaimedAsync(builder, host, claim, SeenSource, steps, null);
        }

        Assert.Equal([202603, 202604, 202605], steps);
    }

    /// <summary><see cref="SeenSourceAsync"/> with a formula in the March column of the source, holding 100, already seen by the consumer.</summary>
    private async Task<(TestDocumentBuilder Builder, TestDocument Document, TestDocument Source)> SeenFormulaSourceAsync()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await using (var db = Sql.CreateContext())
        {
            var formula = new FormulaDef(sources[0].TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(sources[0].MonthColumnDefIds[2]);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
        }

        await WriteFormulaNumberAsync(sources[0], 100m, SeenSource.AddMinutes(-1));
        var seen = await PressAsync(builder, document, screen: 202601, SeenSource, full: true);
        Assert.Equal(Months, seen.Steps);
        return (builder, document, sources[0]);
    }

    /// <summary>A calculated number of the source's March, written as the recalculation of formulas writes it.</summary>
    private async Task WriteFormulaNumberAsync(TestDocument source, decimal value, DateTime at, int? columnDefId = null)
    {
        var column = columnDefId ?? source.MonthColumnDefIds[2];
        await using (var db = Sql.CreateContext())
        {
            await new NormalizedCellStore(db, new ArchiveAwareCellReader(db)).ApplyAsync(
                new CellChangeSet(
                    source.TableInstanceId,
                    [new CellRecord(
                        new CellAddress(new PeriodKey(202603), source.RowIds[0], column), source.TableDefId,
                        new CellValueData { ValueNumeric = value, IsCalculated = true })],
                    Deletes: [], TouchedRowIds: [], ChangedByUserId: 1, IsLateEdit: false)
                {
                    TouchesInstance = true,
                },
                CancellationToken.None);
        }

        await CellChangeAsync(source, 202603, column, Application.Documents.CellChangeOrigins.Recalculation, at);
    }

    private async Task SetDependentsAsync(TestDocument source, bool value)
    {
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.Template SET SourceRecalculateDependents = {value} WHERE Id = {source.TemplateId}");
    }

    private async Task<List<string>> StatesAsync(TestDocument document)
    {
        await using var db = Sql.CreateContext();
        return await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == document.DocumentId && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.SourceStateJson!)
            .ToListAsync();
    }

    private async Task StripInstancePartAsync(TestDocument document)
    {
        await using var db = Sql.CreateContext();
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == document.DocumentId && r.Status == CalculationRun.CurrentStatus)
            .Select(r => new { r.Id, r.SourceStateJson })
            .ToListAsync();
        foreach (var run in runs)
        {
            var old = Regex.Replace(run.SourceStateJson!, @"\|I:-?\d*", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(5));
            await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET SourceStateJson = {old} WHERE Id = {run.Id}");
        }
    }
}
