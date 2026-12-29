// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.SourceWatermark.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-recalc-source-skew: the source-document branch of the year-press detector compares DATA, not the clock. The source state
/// seen by the consumer's run (<c>CalculationRun.SourceStateJson</c>, the fingerprint of rows and <c>F_</c> results) against the state
/// now: recalculating a source with the same numbers does not wake the consumer, and an already-seen source edit does not wake it a second time
/// within the 60-minute margin of D-562.
/// </summary>
/// <remarks>
/// MUTATIONS (local): (1) <c>SourceMonthsProbe</c> does not decide by the fingerprint (everything in SQL by time) - red: "recalculation without
/// changes", "repeated press", "several sources"; (2) the fingerprint comparison is always "same" - red: "real change",
/// "F_ change", "row deletion", "several sources", "year data".
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>A full consumer press after the source appears: each month records the source state it saw.</summary>
    private static readonly DateTime SeenSource = Baseline.AddHours(1);

    /// <summary>
    /// AC-2: a new current March run of the source replaces the previous one (which is no longer current), same numbers - after
    /// the consumer's run and within the 60-minute margin. Previously it woke March (the source run is "newer" than the bound - 60 min).
    /// </summary>
    [Fact]
    public async Task Перерахунок_джерела_без_зміни_чисел_не_будить_споживача()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await SourceRunAsync(sources[0], 1.5m, SeenSource.AddMinutes(1));

        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601], run.Steps);
    }

    /// <summary>A new current source run with a DIFFERENT <c>F_</c> value wakes March (source rows unchanged).</summary>
    [Fact]
    public async Task Перерахунок_джерела_зі_зміною_F_будить_споживача()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await SourceRunAsync(sources[0], 2.5m, SeenSource.AddMinutes(1));

        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// AC-R + AC-1: a real edit of the source's March (a row write and a journal entry) wakes March once; the next press (the same
    /// source state was already seen) - screen only, even though the edit is younger than the bound - 60 min.
    /// </summary>
    [Fact]
    public async Task Побачена_зміна_джерела_не_будить_споживача_вдруге()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await TouchRowAsync(sources[0]);
        await CellChangeAsync(
            sources[0], 202603, sources[0].MonthColumnDefIds[2], Application.Documents.CellChangeOrigins.UserEdit, SeenSource.AddMinutes(1));

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601, 202603], first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>
    /// Deleting a source row without a cell journal (an event): the row fingerprint differs - decision by journals, March is woken;
    /// a repeated press - screen only.
    /// </summary>
    [Fact]
    public async Task Видалення_рядка_джерела_будить_споживача_один_раз()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await using (var db = Sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE Id = {sources[0].RowIds[0]}");
        }

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Contains(202603, first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>
    /// Two sources: recalculating one without changes - screen only; a real change in the other - March. Each source's fingerprint is
    /// its own key (<c>t{template}:{document}:{period}</c>); a change in one is not masked by the other.
    /// </summary>
    [Fact]
    public async Task Кілька_джерел_будить_лише_зміна_даних()
    {
        var (builder, document, sources) = await SeenSourceAsync(count: 2);
        await SourceRunAsync(sources[0], 1.5m, SeenSource.AddMinutes(1));

        var unchanged = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        await SourceRunAsync(sources[1], 9.5m, SeenSource.AddMinutes(6));
        var changed = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601], unchanged.Steps);
        Assert.Equal([202601, 202603], changed.Steps);
    }

    /// <summary>
    /// Year data (a non-monthly column of the source anchor, a table with monthly columns) - for each month: a changed fingerprint
    /// hands the decision to the journals, and all months are woken; a repeated press - screen only.
    /// </summary>
    [Fact]
    public async Task Зміна_даних_року_джерела_будить_усі_місяці_один_раз()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await TouchRowAsync(sources[0]);
        await CellChangeAsync(
            sources[0], 202603, sources[0].ColumnDefIds[1], Application.Documents.CellChangeOrigins.UserEdit, SeenSource.AddMinutes(1));

        var first = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        var second = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal(Months, first.Steps);
        Assert.Equal([202601], second.Steps);
    }

    /// <summary>
    /// Consumer runs without a recorded state (before the migration: <c>SourceStateJson = NULL</c>) - decision by journals, as before:
    /// a new source run within the margin wakes March (safe) rather than being skipped.
    /// </summary>
    [Fact]
    public async Task Без_записаного_стану_рішення_за_журналами()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await using (var db = Sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET SourceStateJson = NULL WHERE DocumentId = {document.DocumentId}");
        }

        await SourceRunAsync(sources[0], 1.5m, SeenSource.AddMinutes(1));
        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// A source was added to the dependencies AFTER the consumer's run (it is not in the recorded state) - decision by journals: a new
    /// source run wakes March rather than being skipped as "same".
    /// </summary>
    [Fact]
    public async Task Нове_джерело_в_залежностях_рішення_за_журналами()
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        var seen = await PressAsync(builder, document, screen: 202601, SeenSource, full: true);
        Assert.Equal(Months, seen.Steps);

        var (source, _) = await ConsumerReadsSourceAsync(builder, document, "month");
        await SourceRunAsync(source, 1.5m, SeenSource.AddMinutes(1));
        var run = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));

        Assert.Equal([202601, 202603], run.Steps);
    }

    /// <summary>
    /// v1 records (before the SQL fingerprint; a partial run, such as a sheet press, carries the recorded state over) are compared with "now"
    /// in v1: recalculating a source without changes - screen only (not the journals with the 60-minute margin), a real change - March.
    /// </summary>
    [Fact]
    public async Task Записаний_стан_v1_порівнюється_у_форматі_v1()
    {
        var (builder, document, sources) = await SeenSourceAsync();
        await using (var db = Sql.CreateContext())
        {
            var legacy = await new Ecr.Infrastructure.Persistence.DocumentSourceIssues(db, SourceDependencyWorld.Graph(db, _graphMemory))
                .SourceStatesJsonAsync(document.DocumentId, [Year], CancellationToken.None, legacy: true);
            Assert.Contains($":{sources[0].DocumentId}:202603\"", legacy, StringComparison.Ordinal);
            Assert.DoesNotContain(Ecr.Infrastructure.Persistence.DocumentSourceIssues.ResultsMarkerV2, legacy, StringComparison.Ordinal);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET SourceStateJson = {legacy} WHERE DocumentId = {document.DocumentId} AND Status = N'Current'");
        }

        await SourceRunAsync(sources[0], 1.5m, SeenSource.AddMinutes(1));
        var unchanged = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(5));
        await SourceRunAsync(sources[0], 2.5m, SeenSource.AddMinutes(6));
        var changed = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601], unchanged.Steps);
        Assert.Equal([202601, 202603], changed.Steps);
    }

    /// <summary>
    /// The consumer reads March of <paramref name="count"/> sources (a "month" edge), each with a current March run with
    /// <c>F_1 = 1.5</c>, and has already seen them with a full press.
    /// </summary>
    private async Task<(TestDocumentBuilder Builder, TestDocument Document, IReadOnlyList<TestDocument> Sources)> SeenSourceAsync(
        int count = 1)
    {
        _withGraph = true;
        var (builder, document) = await ArrangeAsync();
        IReadOnlyList<TestDocument> sources = count == 1
            ? [(await ConsumerReadsSourceAsync(builder, document, "month")).Source]
            : await ConsumerReadsSourcesAsync(builder, document, count);
        foreach (var source in sources)
        {
            await SourceRunAsync(source, 1.5m, Baseline.AddMinutes(30));
        }

        var seen = await PressAsync(builder, document, screen: 202601, SeenSource, full: true);
        Assert.Equal(Months, seen.Steps);

        await using var db = Sql.CreateContext();
        var states = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == document.DocumentId && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.SourceStateJson)
            .ToListAsync();
        Assert.All(sources, source => Assert.All(
            states, s => Assert.Contains($":{source.DocumentId}:202603\"", s, StringComparison.Ordinal)));
        return (builder, document, sources);
    }

    /// <summary>Several sources, one consumer formula reads them all (<c>DOCVALUE(A) + DOCVALUE(B) …</c>).</summary>
    private async Task<IReadOnlyList<TestDocument>> ConsumerReadsSourcesAsync(
        TestDocumentBuilder builder, TestDocument document, int count)
    {
        var sources = new List<TestDocument>();
        var codes = new List<string>();
        await using var db = builder.CreateContext();
        for (var k = 0; k < count; k++)
        {
            var source = await builder.BuildAsync(periodKey: 202603, monthColumns: 12);
            await SourceDependencyWorld.MakeSourceAsync(Sql, source.TemplateId);
            codes.Add(await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync());
            await SourceDependencyWorld.MoveAsync(Sql, source.DocumentId, document.ProjectId);
            sources.Add(source with { ProjectId = document.ProjectId });
        }

        var formula = new FormulaDef(
            document.TableDefId, FormulaScope.Column,
            string.Join(" + ", codes.Select(c => $"DOCVALUE('{c}', 'FG_Internal', 'Density20')")), ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[2]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        return sources;
    }

    /// <summary>
    /// A new current March run of the source with result <c>F_1 = <paramref name="value"/></c>; the previous current
    /// run is made non-current (results replacement, as in a real recalculation).
    /// </summary>
    private async Task SourceRunAsync(TestDocument source, decimal value, DateTime at, string rowKey = "F_1")
    {
        await using var db = Sql.CreateContext();
        await CalculatedRow.EnsureAsync(db, source.TableDefId, rowKey);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE calc.CalculationRun SET Status = N'Superseded'
             WHERE DocumentId = {source.DocumentId} AND PeriodKey = 202603 AND Status = N'Current';
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            VALUES ({source.ProjectId}, 202603, {source.DocumentId}, N'Current', {at}, {at.AddSeconds(30)});
            DECLARE @run bigint = SCOPE_IDENTITY();
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, @run, {_methodologyVersionId}, 202603, {source.DocumentId},
                    {rowKey}, N'CO2', {value}, {_unitId}, {source.TableInstanceId});
            """);
    }

    /// <summary>A source row write (a new <c>RowVersion</c>), as a cell save.</summary>
    private async Task TouchRowAsync(TestDocument source)
    {
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE doc.TableRow SET IsDeleted = IsDeleted WHERE Id = {source.RowIds[0]}");
    }
}
