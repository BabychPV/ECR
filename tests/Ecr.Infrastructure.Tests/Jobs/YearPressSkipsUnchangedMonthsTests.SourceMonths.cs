// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.SourceMonths.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ PERF-06b (<c>D-572</c>, закриває «не зроблено» D-566): гілка документів-джерел B179 детектора кнопки «Перерахувати» —
/// ПОМІСЯЧНА. Після правки джерела за березень (і його перерахунку) натискання споживача рахує березень і місяць на екрані, а не
/// всі місяці, новіші за прогін джерела.
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально): (1) <c>DocumentLevelProbeAsync</c> знову передає документи джерел у <c>FirstChangeAsync</c> (рівень
/// документа) — червоний рядок «місяць»; (2) у <c>SourceMonthsProbe</c> обсяг завжди «рік» — червоний рядок «місяць»;
/// (3) <c>SourceMonthsProbe</c> повертає порожньо — червоні рядки «рік» і «річне джерело».
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>
    /// Ребро «місяць» (<c>[Period].Year, [Period].Sequence</c>), місячне джерело: правка місячної колонки джерела в березні будить
    /// березень; «рік» (<c>[Period].Year</c>) — усі. (P4: «річне джерело місячного споживача» зникло — пряме посилання живе в одному проєкті.) Доти (рівень документа)
    /// рядок «місяць» давав усі шість місяців.
    /// </summary>
    [Theory]
    [InlineData("month", new[] { 202601, 202603 })]
    [InlineData("year", new[] { 202601, 202602, 202603, 202604, 202605, 202606 })]
    public async Task Зміна_джерела_за_березень_будить_лише_місяці_що_читають_березень(string edge, int[] expected)
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        var registryCode = await ConsumerReadsSourceAsync(builder, document, edge);

        // Правка джерела й новий актуальний прогін його березня — після базових прогонів споживача.
        var (source, sourcePeriod) = registryCode;
        await CellChangeAsync(
            source, sourcePeriod, source.MonthColumnDefIds[2], Application.Documents.CellChangeOrigins.UserEdit, Baseline.AddMinutes(1));

        var run = await PressAsync(builder, document, screen: 202601, Press);

        Assert.Equal(expected, run.Steps);
    }

    /// <summary>
    /// F231: a project of quarters. The third quarter of the source changed: only the third quarter of the reader is calculated again (and
    /// the one on the screen), not every quarter whose number is near.
    /// </summary>
    [Fact]
    [Trait("Finding", "F231")]
    public async Task A_change_of_the_third_quarter_of_the_source_wakes_only_the_third_quarter()
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        var (source, sourcePeriod) = await ConsumerReadsSourceAsync(builder, document, "month");
        await using (var db = builder.CreateContext())
        {
            await db.Projects.Where(p => p.Id == document.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly));
        }

        await CellChangeAsync(
            source, sourcePeriod, source.MonthColumnDefIds[6], Application.Documents.CellChangeOrigins.UserEdit, Baseline.AddMinutes(1));

        var run = await PressAsync(builder, document, screen: 202601, Press);

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// F231: the runs from before the update recorded the quarters of a source as 01, 04, 07 and 10. No quarter is woken because these numbers
    /// are gone: nothing has changed in the source, so only the quarter on the screen is calculated.
    /// </summary>
    [Fact]
    [Trait("Finding", "F231")]
    public async Task Quarters_recorded_before_the_update_wake_nothing_by_themselves()
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        await ConsumerReadsSourceAsync(builder, document, "month");
        await RecordQuartersAsBeforeAsync(builder, document);

        var run = await PressAsync(builder, document, screen: 202601, Press);

        Assert.Equal([202601], run.Steps);
    }

    /// <summary>
    /// F231: the note "calculated from older source data" of a draft quarter whose run recorded the quarters under the old numbers. "Recalculate
    /// the year" removes it: a quarter nothing has changed for is not calculated, a changed one is.
    /// </summary>
    [Theory]
    [InlineData(false, new[] { 202601 })]
    [InlineData(true, new[] { 202601, 202603 })]
    [Trait("Finding", "F231")]
    public async Task The_year_press_removes_the_note_of_draft_quarters_recorded_before_the_update(bool changed, int[] expected)
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        var (source, sourcePeriod) = await ConsumerReadsSourceAsync(builder, document, "month");
        await RecordQuartersAsBeforeAsync(builder, document);
        if (changed)
        {
            await CellChangeAsync(
                source, sourcePeriod, source.MonthColumnDefIds[6], Application.Documents.CellChangeOrigins.UserEdit, Baseline.AddMinutes(1));
        }

        Assert.Equal(MiddleQuarters, await NotedAsync(builder, document));

        var run = await PressAsync(builder, document, screen: 202601, Press);

        Assert.Equal(expected, run.Steps);
        Assert.Empty(await NotedAsync(builder, document));
    }

    /// <summary>
    /// F231: a press for one sheet says nothing about the other sheets of the quarter, so the note of a draft quarter stays.
    /// </summary>
    [Fact]
    [Trait("Finding", "F231")]
    public async Task A_press_for_one_sheet_leaves_the_note_of_draft_quarters()
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        await ConsumerReadsSourceAsync(builder, document, "month");
        await RecordQuartersAsBeforeAsync(builder, document);

        await using (var db = builder.CreateContext())
        {
            var request = new RecalculationRequest(
                document.ProjectId, document.DocumentId, null, null, SheetDefId: document.SheetDefId, Year: Year, SkipUnchanged: true);
            await NewJob(builder, db, Press, scheduler: null, lease: null, queue: null)
                .ChangedMonthsAsync(request, MiddleQuarters, MiddleQuarters, [], CancellationToken.None);
        }

        Assert.Equal(MiddleQuarters, await NotedAsync(builder, document));
    }

    /// <summary>
    /// F231: the last run of quarter 2 calculated one sheet, after the source had changed. The other sheets have old numbers, so the press puts the
    /// quarter into its plan and leaves the note: whoever cancels the press before that step still sees it.
    /// </summary>
    [Fact]
    [Trait("Finding", "F231")]
    public async Task A_press_keeps_the_note_of_a_quarter_last_calculated_for_one_sheet_until_it_is_calculated()
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        var (source, sourcePeriod) = await ConsumerReadsSourceAsync(builder, document, "month");
        await RecordQuartersAsBeforeAsync(builder, document);
        await CellChangeAsync(
            source, sourcePeriod, source.MonthColumnDefIds[4], Application.Documents.CellChangeOrigins.UserEdit, Baseline.AddHours(-6));
        await WasLastOfOneSheetAsync(document, 202602, document.SheetDefId, fullAgo: 24, []);

        Assert.Equal([202602], await PlannedAsync(builder, document));

        Assert.Equal([202602], await NotedAsync(builder, document));
    }

    /// <summary>
    /// F231: the last run of quarter 2 calculated the document while one sheet was approved and kept its numbers. The press removes the note of the
    /// sheet that was calculated; the approved one has its note when it is returned to work.
    /// </summary>
    [Fact]
    [Trait("Finding", "F231")]
    public async Task A_press_keeps_the_note_of_a_sheet_that_was_approved_when_the_quarter_was_calculated()
    {
        _withGraph = true;
        var openSheet = 0;
        var (builder, document) = await ArrangeAsync(
            async created => openSheet = await SecondSheetAsync(
                new TestDocumentBuilder(Sql.ConnectionString), created, createdAt: Baseline.AddDays(-2))); // Within the hour before the runs it counts as a change.
        await ConsumerReadsSourceAsync(builder, document, "month");
        await RecordQuartersAsBeforeAsync(builder, document);
        await ApproveMonthAsync(builder, document, 202602);
        await using (var db = Sql.CreateContext())
        {
            db.ApprovalStates.Add(new ApprovalState(document.DocumentId, openSheet, 202602));
            await db.SaveChangesAsync();
            DateTime? fullAsOf = Baseline.AddDays(-1);
            Assert.Equal(1, await db.CalculationRuns
                .Where(r => r.DocumentId == document.DocumentId && r.PeriodKey == 202602 && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.FullAsOfUtc, fullAsOf)));
        }

        Assert.Equal(MiddleQuarters, await NotedAsync(builder, document));

        Assert.Empty(await PlannedAsync(builder, document));

        Assert.Empty(await NotedAsync(builder, document));
        await using (var db = Sql.CreateContext())
        {
            await db.ApprovalStates.Where(s => s.DocumentId == document.DocumentId).ExecuteDeleteAsync();
        }

        Assert.Equal([202602], await NotedAsync(builder, document));
    }

    /// <summary>
    /// F231: the present run of quarter 2 does not say what it calculated (a run of before the record, or a pass over the readers of another
    /// document). It can't be given the quarters, so the press plans the quarter, as it does after a run of one sheet, and its new run records them.
    /// </summary>
    [Fact]
    [Trait("Finding", "F231")]
    public async Task A_press_calculates_a_quarter_whose_last_run_does_not_say_what_it_calculated()
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        await ConsumerReadsSourceAsync(builder, document, "month");
        await RecordQuartersAsBeforeAsync(builder, document);
        await using (var db = Sql.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE calc.CalculationRun
                   SET FullAsOfUtc = DATEADD(DAY, -1, StartedAt), ModulesProfileJson = JSON_MODIFY(ModulesProfileJson, '$.inputsScope', NULL)
                 WHERE DocumentId = {document.DocumentId} AND PeriodKey = 202602 AND Status = N'Current'
                """));
        }

        Assert.Equal([202602], await PlannedAsync(builder, document));

        // Quarter 3 is not calculated and loses its note at once; that of quarter 2 stays until it is.
        Assert.Equal([202602], await NotedAsync(builder, document));
    }

    /// <summary>The quarters 2 and 3 a press for the whole document plans; no step of it is run.</summary>
    private async Task<List<int>> PlannedAsync(TestDocumentBuilder builder, TestDocument document)
    {
        await using var db = builder.CreateContext();
        var request = new RecalculationRequest(document.ProjectId, document.DocumentId, null, null, Year: Year, SkipUnchanged: true);
        var planned = await NewJob(builder, db, Press, scheduler: null, lease: null, queue: null)
            .ChangedMonthsAsync(request, MiddleQuarters, MiddleQuarters, [], CancellationToken.None);
        return [.. planned.Order()];
    }

    private static readonly int[] MiddleQuarters = [202602, 202603];

    /// <summary>The draft quarters 2 and 3 that have the note "calculated from older source data".</summary>
    private static async Task<List<int>> NotedAsync(TestDocumentBuilder builder, TestDocument document)
    {
        await using var db = builder.CreateContext();
        var noted = await new Ecr.Infrastructure.Persistence.DocumentSourceIssues(db, SourceDependencyWorld.Graph(db, _graphMemory))
            .ListAsync(document.DocumentId, MiddleQuarters, CancellationToken.None, drafts: true);
        return [.. noted.Select(f => f.Row.PeriodKey).Distinct().Order()];
    }

    /// <summary>A project of quarters whose runs recorded the quarters of the source as 01, 04, 07 and 10, as before F231.</summary>
    private static async Task RecordQuartersAsBeforeAsync(TestDocumentBuilder builder, TestDocument document)
    {
        await using (var db = builder.CreateContext())
        {
            await db.Projects.Where(p => p.Id == document.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly));
            var now = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                await new Ecr.Infrastructure.Persistence.DocumentSourceIssues(db, SourceDependencyWorld.Graph(db, _graphMemory))
                    .SourceStatesJsonAsync(document.DocumentId, [Year], CancellationToken.None))!;
            var first = now.Single(s => s.Key.EndsWith(":202601", StringComparison.Ordinal));
            int[] oldNumbers = [202601, 202604, 202607, 202610];
            var recorded = System.Text.Json.JsonSerializer.Serialize(oldNumbers.ToDictionary(p => $"{first.Key[..^6]}{p}", _ => first.Value));
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET SourceStateJson = {recorded} WHERE DocumentId = {document.DocumentId} AND Status = N'Current'");
        }
    }

    /// <summary>
    /// The history of the source: a reopened March wakes March of the reader, a decision to leave the approved values of March changes no
    /// number and wakes nothing (the month on the screen is always calculated).
    /// </summary>
    [Theory]
    [InlineData(false, new[] { 202601, 202603 })]
    [InlineData(true, new[] { 202601 })]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task A_decision_about_waiting_values_of_the_source_wakes_no_month(bool decision, int[] expected)
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        var (source, sourcePeriod) = await ConsumerReadsSourceAsync(builder, document, "month");
        await using (var db = builder.CreateContext())
        {
            db.ApprovalEvents.Add(decision
                ? ApprovalEvent.WaitingValuesDecided(
                    source.DocumentId, source.SheetDefId, sourcePeriod, sheetCopyId: null, left: true, count: 3, byUserId: 1, Baseline.AddMinutes(1))
                : new ApprovalEvent(
                    source.DocumentId, source.SheetDefId, sourcePeriod, DocumentStatus.Approved, DocumentStatus.Draft, ApprovalAction.Reopen, 1,
                    Baseline.AddMinutes(1), "test"));
            await db.SaveChangesAsync();
        }

        var run = await PressAsync(builder, document, screen: 202601, Press);

        Assert.Equal(expected, run.Steps);
    }

    /// <summary>
    /// Зв'язка «джерело → довідник», споживач (шаблон <paramref name="document"/>) читає довідник формулою з ключами за
    /// <paramref name="edge"/>; документ джерела — березень того самого проєкту.
    /// </summary>
    private async Task<(TestDocument Source, int Period)> ConsumerReadsSourceAsync(
        TestDocumentBuilder builder, TestDocument document, string edge)
    {
        const int sourcePeriod = 202603;
        var source = await builder.BuildAsync(periodKey: sourcePeriod, monthColumns: 12);
        await using var db = builder.CreateContext();
        await SourceDependencyWorld.MakeSourceAsync(Sql, source.TemplateId);
        var code = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        var formula = new FormulaDef(
            document.TableDefId, FormulaScope.Column, $"DOCVALUE('{code}', 'FG_Internal', 'Density20')", ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[2]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        if (edge == "year")
        {
            SourceDependencyWorld.OverrideScope(document.TemplateId, "[Period].Year");
        }

        // Кожен проєкт читає свій документ: джерело — у проєкті споживача (його базові прогони лишаються дійсними).
        await SourceDependencyWorld.MoveAsync(Sql, source.DocumentId, document.ProjectId);
        return (source with { ProjectId = document.ProjectId }, sourcePeriod);
    }
}
