using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-registry-use-complete: a document whose template formulas read a registry becomes out of date when that registry changes, also
/// when no methodology ever gave it a result.
/// </summary>
/// <remarks>
/// Mutation proof: remove the template formula branch from a reader of the staleness - the check that all readers agree is red.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-registry-use-complete")]
public sealed partial class TemplateFormulaRegistryStalenessTests(SqlServerFixture sql)
{
    private const string OtherSheetOnly = """{"modules":[],"inputsScope":"sheet:0"}""";

    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    /// <summary>State of the month when the registry changes.</summary>
    public enum MonthKind
    {
        /// <summary>Open month: marked and listed for recalculation.</summary>
        Open,

        /// <summary>Closed month: marked; listed only while it can be recalculated.</summary>
        Closed,

        /// <summary>Open month with every sheet approved: marked, not listed, because nobody recalculates it.</summary>
        Approved,
    }

    /// <summary>The document has no methodology result at all.</summary>
    [Theory]
    [InlineData(MonthKind.Open, true)]
    [InlineData(MonthKind.Closed, false)]
    [InlineData(MonthKind.Approved, false)]
    public async Task Edited_registry_makes_a_document_with_only_template_formulas_out_of_date(MonthKind kind, bool listed)
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, kind);
        Assert.False(await StaleAsync(document));

        await EditAsync(registry);

        Assert.True(await StaleAsync(document));
        Assert.Equal(listed ? [document.DocumentId] : [], await ImpactAsync(registry));
    }

    /// <summary>A closed month is offered by the same rule as for methodologies: the project window, or the month reopened for the document.</summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task A_closed_month_is_offered_while_it_can_be_recalculated(bool windowEnded, bool reopened, bool offered)
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Closed);
        await EditAsync(registry);
        await using var db = _builder.CreateContext();
        await db.Projects.Where(p => p.Id == document.ProjectId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProjectStatus.Active));
        var end = await db.Projects.Where(p => p.Id == document.ProjectId).Select(p => p.PeriodEnd).SingleAsync();
        var now = end.AddYears(windowEnded ? 3 : 0).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        if (reopened)
        {
            db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
                document.DocumentId, document.PeriodKey.Value, now.AddDays(1), "test", 1, now));
            await db.SaveChangesAsync();
        }

        var clock = new TestClock(now);
        var store = new RegistryImpactStore(db, new PeriodStore(db, clock), clock);

        Assert.Equal(offered ? 1 : 0, (await store.ListImpactedAsync(registry.Id, null, 100, CancellationToken.None)).Count);

        // The chosen documents are asked in every state of the month: the trigger decides.
        Assert.Single(await store.ListImpactedForDocumentsAsync(registry.Id, [document.DocumentId], CancellationToken.None));
    }

    /// <summary>A run made after the edit makes the month up to date again; a run of the whole project counts as well.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Next_run_removes_the_mark(bool wholeProject)
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await EditAsync(registry);

        await RunAsync(document, wholeProject);

        Assert.False(await StaleAsync(document));
        Assert.Empty(await ImpactAsync(registry));
    }

    /// <summary>
    /// The edge between the two: a run that starts one tick before the moment of the registry, so in the millisecond of the edit, is older; one that starts
    /// at that moment has read the edit.
    /// </summary>
    [Theory]
    [InlineData(false, -1, true)]
    [InlineData(false, 0, false)]
    [InlineData(true, -1, true)]
    [InlineData(true, 0, false)]
    public async Task A_run_in_the_millisecond_of_the_edit_is_older_than_it(bool wholeProject, int ticks, bool stale)
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await EditAsync(registry);
        await using var db = _builder.CreateContext();
        var changedAt = await db.RegistryDefs.Where(d => d.Id == registry.Id).Select(d => d.DataChangedAt).SingleAsync();

        await RunAsync(document, wholeProject, changedAt!.Value.AddTicks(ticks));

        Assert.Equal(stale, await StaleAsync(document));
        Assert.Equal(stale ? [document.DocumentId] : [], await ImpactAsync(registry));
    }

    /// <summary>
    /// A run of one other sheet did not calculate the formula, so the month stays marked and stays in the list: a mark without an offer to
    /// recalculate would leave the user alone with it.
    /// </summary>
    [Fact]
    public async Task Run_of_another_sheet_keeps_the_mark_and_the_offer()
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await EditAsync(registry);

        await RunAsync(document, wholeProject: false);
        await using (var db = _builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE calc.CalculationRun SET ModulesProfileJson = {OtherSheetOnly}, FullAsOfUtc = DATEADD(HOUR, -1, StartedAt)
                 WHERE DocumentId = {document.DocumentId} AND Status = {CalculationRun.CurrentStatus}
                """);
        }

        Assert.True(await StaleAsync(document));
        Assert.Equal([document.DocumentId], await ImpactAsync(registry));
    }

    /// <summary>
    /// H16: the run of the very sheet that reads the registry has calculated the formula: the month is neither marked nor offered. It was
    /// still offered, because only a run of the whole document counted for the list.
    /// </summary>
    [Fact]
    public async Task Run_of_the_sheet_itself_ends_the_mark_and_the_offer()
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await EditAsync(registry);

        await RunOfSheetAsync(document, document.SheetDefId);

        Assert.False(await StaleAsync(document));
        Assert.Empty(await ImpactAsync(registry));
    }

    /// <summary>
    /// A full run that took over older results of an approved sheet calculated the formula all the same: the month leaves the list, or it
    /// would be offered for ever.
    /// </summary>
    [Fact]
    public async Task Full_run_that_took_over_older_results_ends_the_offer()
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await EditAsync(registry);

        await RunAsync(document, wholeProject: false);
        await using (var db = _builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE calc.CalculationRun SET InputsAsOfUtc = DATEADD(HOUR, -1, StartedAt), FullAsOfUtc = StartedAt
                 WHERE DocumentId = {document.DocumentId} AND Status = {CalculationRun.CurrentStatus}
                """);
        }

        Assert.False(await StaleAsync(document));
        Assert.Empty(await ImpactAsync(registry));
    }

    /// <summary>A month without a run is not marked, but the list offers it: nothing says that its numbers know the change.</summary>
    [Fact]
    public async Task Month_without_a_run_is_not_marked()
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open, run: false);

        await EditAsync(registry);

        Assert.False(await StaleAsync(document));
        Assert.Equal([document.DocumentId], await ImpactAsync(registry));
    }

    /// <summary>Another registry, a deleted formula, a formula of a table the document does not have: nothing is marked.</summary>
    [Fact]
    public async Task Only_the_formulas_of_the_document_count()
    {
        var (used, other, ofDeleted) = (await RegistryAsync(), await RegistryAsync(), await RegistryAsync());
        var document = await MonthAsync(used, MonthKind.Open);
        await MonthAsync(other, MonthKind.Open);
        await AddFormulaAsync(document, ofDeleted, deleted: true);

        await EditAsync(other);
        await EditAsync(ofDeleted);

        Assert.False(await StaleAsync(document));
        Assert.DoesNotContain(document.DocumentId, await ImpactAsync(other));
        Assert.Empty(await ImpactAsync(ofDeleted));
    }

    /// <summary>The registry is named once, however many formulas read it and however many fields they read.</summary>
    [Fact]
    public async Task Registry_is_named_once()
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await AddFormulaAsync(document, registry, column: 2);

        await EditAsync(registry);

        await using var db = _builder.CreateContext();
        var freshness = await new MethodologyStore(db).GetCalculationFreshnessAsync(
            document.DocumentId, document.PeriodKey.Value, null, CancellationToken.None);
        Assert.Equal([registry.Code], freshness.ChangedRegistryCodes);
        Assert.Null(freshness.CalculatedAt);
        Assert.Single(await new RegistryImpactStore(db).ListImpactedAsync(registry.Id, null, 100, CancellationToken.None));
    }

    /// <summary>The submission of a sheet asks about its own tables: a registry edit does not block it, as for methodologies.</summary>
    [Fact]
    public async Task Check_of_a_sheet_does_not_see_the_registry()
    {
        var registry = await RegistryAsync();
        var document = await MonthAsync(registry, MonthKind.Open);
        await EditAsync(registry);

        await using var db = _builder.CreateContext();
        var freshness = await new MethodologyStore(db).GetCalculationFreshnessAsync(
            document.DocumentId, document.PeriodKey.Value, [document.TableDefId], CancellationToken.None);
        Assert.False(freshness.IsStale);
    }

    private async Task<RegistryDef> RegistryAsync()
    {
        await using var db = _builder.CreateContext();
        var registry = new RegistryDef(
            EcrCode.Create($"TF{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}"), Text("Registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        return registry;
    }

    private async Task EditAsync(RegistryDef registry)
    {
        await using var db = _builder.CreateContext();
        (await db.RegistryDefs.SingleAsync(d => d.Id == registry.Id)).BumpDataRevision();
        await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None);
    }

    private async Task AddFormulaAsync(TestDocument document, RegistryDef registry, int column = 1, bool deleted = false)
    {
        await using var db = _builder.CreateContext();
        var formula = new FormulaDef(
            document.TableDefId, FormulaScope.Column, $"REGCOUNT('{registry.Code}')", ExpressionDialect.Template);
        formula.AssignColumn(document.ColumnDefIds[column]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        await db.SaveChangesAsync();
        if (deleted)
        {
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.FormulaDef SET IsDeleted = 1 WHERE Id = {formula.Id}");
        }
    }

    private async Task<TestDocument> MonthAsync(RegistryDef registry, MonthKind kind, bool run = true)
    {
        var document = await _builder.BuildAsync();
        await AddFormulaAsync(document, registry);
        if (run)
        {
            // Every test edits the registry after this run. In the same millisecond the two moments would be equal, and that is no change.
            await RunAsync(document, wholeProject: false, DateTime.UtcNow.AddMinutes(-1));
        }

        await using var db = _builder.CreateContext();
        var period = await db.Periods.SingleAsync(
            p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value);
        period.TransitionTo(PeriodState.Open, DateTime.UtcNow);
        if (kind == MonthKind.Closed)
        {
            period.TransitionTo(PeriodState.Closed, DateTime.UtcNow);
        }
        else if (kind == MonthKind.Approved)
        {
            var state = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value);
            state.Submit(userId: 5, DateTime.UtcNow);
            state.Approve(userId: 6, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync();
        return document;
    }

    /// <summary>
    /// A current run that gave no methodology result. ⛔ Its start is the clock of the application, as in <c>RecalculationJob</c>, because
    /// that is the clock of the edit (<c>UnitOfWork</c>): the clock of the server was up to 5 ms behind it, and a run after the edit
    /// looked older than the edit. <c>startedAt</c> is for a run that has to be older than what follows.
    /// </summary>
    private async Task RunAsync(TestDocument document, bool wholeProject, DateTime? startedAt = null)
    {
        await using var db = _builder.CreateContext();
        // ⛔ Not the bare clock: the moment of a registry is rounded up to the end of its millisecond (JournalOrder.OfRegistry), and a run that starts in
        // the same millisecond counts as older on purpose. An edit and the run after it can be that close, so the run starts clearly later.
        var now = startedAt ?? DateTime.UtcNow.AddSeconds(1);
        await db.CalculationRuns
            .Where(r => r.DocumentId == document.DocumentId && r.Status == CalculationRun.CurrentStatus)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, CalculationRun.SupersededStatus));
        var run = new CalculationRun(
            document.ProjectId, document.PeriodKey.Value, null, now, wholeProject ? null : document.DocumentId);
        run.Complete("Succeeded", now, null, null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
    }

    /// <summary>A run of one sheet as the calculation leaves it: its scope, and the month as a whole still as old as before.</summary>
    private async Task RunOfSheetAsync(TestDocument document, int sheetDefId)
    {
        await RunAsync(document, wholeProject: false);
        var profile = $$"""{"modules":[],"inputsScope":"sheet:{{sheetDefId}}"}""";
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE calc.CalculationRun SET ModulesProfileJson = {profile}, FullAsOfUtc = DATEADD(HOUR, -1, StartedAt)
             WHERE DocumentId = {document.DocumentId} AND Status = {CalculationRun.CurrentStatus}
            """);
    }

    private async Task<IReadOnlyList<long>> ImpactAsync(RegistryDef registry)
    {
        await using var db = _builder.CreateContext();
        var rows = await new RegistryImpactStore(db).ListImpactedAsync(registry.Id, null, 100, CancellationToken.None);
        Assert.All(rows, r => Assert.Equal(string.Empty, r.MethodologyCode));
        return [.. rows.Select(r => r.DocumentId)];
    }

    /// <summary>Card, whole month map, list, results panel and year panel: all five must agree.</summary>
    private async Task<bool> StaleAsync(TestDocument document)
    {
        await using var db = _builder.CreateContext();
        var (id, period) = (document.DocumentId, document.PeriodKey.Value);
        var card = await StaleResultsByIdsQuery.Documents(db, period, [id]).AnyAsync();
        var map = await StaleResultsByIdsQuery.PeriodDocuments(db, period).AnyAsync(r => r.DocumentId == id);
        var list = await StaleResultsQuery.Documents(db, period).AnyAsync(r => r.DocumentId == id);
        var store = new MethodologyStore(db);
        var panel = (await store.GetCalculationFreshnessAsync(id, period, null, CancellationToken.None)).IsStale;
        var year = (await store.GetCalculationFreshnessManyAsync(id, [period], null, CancellationToken.None))[period].IsStale;
        Assert.Equal((card, card, card, card), (map, list, panel, year));
        return card;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
