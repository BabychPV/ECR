// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Draft.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-source-state-misses-computed-cell, part C: a DRAFT month whose source data is no longer what its numbers were calculated from
/// is marked too, whatever kept the dependent job from running.
/// </summary>
public sealed partial class DocumentSourceIssuesAnyTests
{
    private const string DraftKind = "SourceChangedAfterCalculation";

    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task A_draft_month_calculated_from_older_source_data_is_marked_until_it_is_recalculated()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        Assert.Empty(await OutdatedAsync(w));

        await ChangeSourceRowAsync(w);

        var issue = Assert.Single(await OutdatedAsync(w));
        Assert.Equal(DraftKind, issue.Kind);
        Assert.Equal((March, 3, March), (issue.PeriodKey, issue.MonthNumber, issue.SourcePeriodKey));
        Assert.Equal(w.World.Source.DocumentId, issue.SourceDocumentId);
        Assert.Null(issue.ApprovedAt);

        await RecordCurrentStateAsync(w); // what a recalculation of the document records
        Assert.Empty(await OutdatedAsync(w));
    }

    /// <summary>
    /// A draft that was never calculated, or whose run recorded no state (before the migration, unknown), is not marked: there is
    /// nothing to compare with, and the first recalculation records the state.
    /// </summary>
    [Theory]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    [InlineData("none")]
    [InlineData("null")]
    [InlineData("?")]
    public async Task A_draft_without_a_known_state_is_not_marked(string recorded)
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        await using (var db = sql.CreateContext())
        {
            var land = w.World.Land.DocumentId;
            _ = recorded switch
            {
                "none" => await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE DocumentId = {land}"),
                "null" => await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET SourceStateJson = NULL WHERE DocumentId = {land}"),
                _ => await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET SourceStateJson = {recorded} WHERE DocumentId = {land}"),
            };
        }

        await ChangeSourceRowAsync(w);

        Assert.Empty(await OutdatedAsync(w));
    }

    /// <summary>Submission asks the same question: yes after the change, no after the recalculation, never for an unchanged source.</summary>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task The_submission_gate_sees_the_changed_source_of_a_draft_month()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        Assert.False(await GateSaysChangedAsync(w));

        await ChangeSourceRowAsync(w);
        Assert.True(await GateSaysChangedAsync(w));

        await RecordCurrentStateAsync(w);
        Assert.False(await GateSaysChangedAsync(w));
    }

    /// <summary>
    /// Fifty documents read one source that has just changed. What the source costs one of them - the state a press compares and
    /// records, the check of a submission - is the same number of commands as for a single document, and the fingerprint of the source
    /// is computed once for all of them.
    /// </summary>
    /// <remarks>MUTATION: the state cache is not used - red (one computation per document).</remarks>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task Fifty_consumers_of_one_source_cost_the_same_per_document_and_one_fingerprint()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        await ChangeSourceRowAsync(w);
        await SourceCostAsync(w.World.Land.DocumentId); // compiles the queries
        var single = await SourceCostAsync(w.World.Land.DocumentId);

        var documents = new List<long> { w.World.Land.DocumentId };
        await using (var db = sql.CreateContext())
        {
            for (var k = 1; k < 50; k++)
            {
                documents.Add(await AddConsumerAsync(db, w));
            }
        }

        // The new documents gave the dependency graph a new revision, and the list of sources is cached by it: read once more, not counted.
        await SourceCostAsync(documents[0]);
        DocumentSourceIssues.ClearStateCache();
        var computed = DocumentSourceIssues.StateComputations;
        var costs = new List<int>();
        foreach (var document in documents)
        {
            costs.Add(await SourceCostAsync(document));
        }

        Assert.Equal(computed + 1, DocumentSourceIssues.StateComputations);
        Assert.Equal(single + 1, costs[0]); // the one that computes the fingerprint
        Assert.All(costs.Skip(1), cost => Assert.Equal(single, cost));
    }

    /// <summary>
    /// The graph as it is now. The provider reads its revision again after a few seconds, so on a slow machine its commands would be
    /// counted now and then.
    /// </summary>
    private static async Task<Ecr.Application.Ports.IDependencyGraphProvider> FrozenGraphAsync(EcrDbContext db)
    {
        var snapshot = await DependencyGraphTestKit.Provider(db).GetAsync(CancellationToken.None);
        var graph = Substitute.For<Ecr.Application.Ports.IDependencyGraphProvider>();
        graph.GetAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        return graph;
    }

    /// <summary>Commands for the source of one press and one submission of a document; both see the change.</summary>
    private async Task<int> SourceCostAsync(long documentId)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        var graph = await FrozenGraphAsync(db);
        counter.Tally.Reset();
        var states = await new DocumentSourceIssues(db, graph)
            .SourceStatesJsonAsync(documentId, [March / 100], CancellationToken.None);
        Ecr.Application.Ports.ISourceCascadePendingGate gate = new Ecr.Infrastructure.Jobs.SourceCascadePendingGate(db, gateCache: null, graph);

        Assert.True(await gate.SourceDataChangedAsync(documentId, March, sheetDefId: null, sheetCopyId: null, CancellationToken.None));
        Assert.NotEqual("{}", states);
        return counter.Tally.Snapshot().Total;
    }

    /// <summary>One more document of the consumer's template in its project, calculated from the same old state.</summary>
    private async Task<long> AddConsumerAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, AnyWorld w)
    {
        var land = w.World.Land;
        var document = new Ecr.Domain.Entities.Documents.Document(land.ProjectId, $"D{Guid.NewGuid():N}"[..20], 1, Approved);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        // Its project belongs to the source, so the document names its own template, as the consumer does.
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Document SET TemplateId = {land.TemplateId} WHERE Id = {document.Id}");
        var instance = await new Ecr.Infrastructure.Persistence.BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new Ecr.Domain.Entities.Documents.TableInstance(
            new Ecr.Domain.ValueObjects.PeriodKey(March), instance, document.Id, land.TableDefId, Approved));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, SourceStateJson)
            SELECT ProjectId, PeriodKey, {document.Id}, Status, StartedAt, FinishedAt, SourceStateJson
              FROM calc.CalculationRun WHERE DocumentId = {land.DocumentId} AND Status = N'Current'
            """);
        return document.Id;
    }

    /// <summary>
    /// The month is closed and the window of its project has ended: no recalculation may write it. It is marked with a kind of its own
    /// and submission is not refused for this reason - nobody could remove that refusal.
    /// </summary>
    [Theory]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    [InlineData(Ecr.Application.Calculations.RecalculationWindowState.Ended, PeriodState.Closed, true)]
    [InlineData(Ecr.Application.Calculations.RecalculationWindowState.Open, PeriodState.Closed, false)]
    [InlineData(Ecr.Application.Calculations.RecalculationWindowState.Ended, PeriodState.Open, false)]
    public async Task A_closed_month_after_the_project_window_has_its_own_mark_and_no_refusal(
        Ecr.Application.Calculations.RecalculationWindowState window, PeriodState state, bool closedForGood)
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        await ChangeSourceRowAsync(w);
        var periods = NSubstitute.Substitute.For<Ecr.Application.Ports.IPeriodStore>();
        periods.FindRecalculationWindowAsync(w.World.Land.DocumentId, Arg.Any<CancellationToken>()).Returns(window);
        periods.FindPeriodStatesAsync(w.World.Land.DocumentId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, PeriodState?> { [March] = state });

        await using var db = sql.CreateContext();
        var graph = DependencyGraphTestKit.Provider(db);
        Ecr.Application.Ports.ISourceIssueReader reader = new DocumentSourceMonthGate(db, graph, periods: periods);
        Ecr.Application.Ports.ISourceCascadePendingGate gate =
            new Ecr.Infrastructure.Jobs.SourceCascadePendingGate(db, gateCache: null, graph, periods);

        var issue = Assert.Single(await reader.ListOutdatedMonthsAsync(w.World.Land.DocumentId, [March], CancellationToken.None));
        Assert.Equal(closedForGood ? "SourceChangedInClosedMonth" : DraftKind, issue.Kind);
        Assert.Equal(
            !closedForGood,
            await gate.SourceDataChangedAsync(w.World.Land.DocumentId, March, sheetDefId: null, sheetCopyId: null, CancellationToken.None));

        // For the document list: where the submission is refused the check has a finding, otherwise its note counts the month. Never both.
        var note = await reader.CheckNoteAsync(w.World.Land.DocumentId, March, CancellationToken.None);
        Assert.Equal(closedForGood ? 1 : 0, note!.Count);
    }

    /// <summary>A year with every month outdated is checked with the commands of one month.</summary>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task Many_outdated_months_cost_the_commands_of_one()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        int[] months = [March, March + 1, March + 2, March + 3, March + 4];
        await using (var db = sql.CreateContext())
        {
            var land = w.World.Land;
            foreach (var month in months.Skip(1))
            {
                db.Periods.Add(new Ecr.Domain.Entities.Documents.Period(
                    land.ProjectId, new PeriodKey(month), (byte)(month % 100), new DateOnly(month / 100, month % 100, 1),
                    new DateOnly(month / 100, month % 100, 28)));
                await db.SaveChangesAsync();
                var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
                db.TableInstances.Add(new Ecr.Domain.Entities.Documents.TableInstance(
                    new PeriodKey(month), instance, land.DocumentId, land.TableDefId, Approved));
                await db.SaveChangesAsync();
                await db.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
                    VALUES ({land.ProjectId}, {month}, {land.DocumentId}, N'Current', {Approved}, {Approved})
                    """);
            }

            await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET SourceStateJson = N'{{}}' WHERE DocumentId = {land.DocumentId}");

            // Jobs left in the shared database by other tests are not part of the question.
            await db.Database.ExecuteSqlAsync($"UPDATE itg.JobProgress SET [State] = N'Cancelled' WHERE [State] IN (N'Queued', N'Running')");
        }

        await CommandsAsync([March]); // compiles the queries
        var one = await CommandsAsync([March]);
        var many = await CommandsAsync(months);

        Assert.Equal((1, months.Length), (one.Found, many.Found));
        Assert.Equal(one.Commands, many.Commands);

        async Task<(int Found, int Commands)> CommandsAsync(int[] periods)
        {
            var counter = new DbCommandCounter();
            await using var db = sql.CreateContext(counter);
            var graph = await FrozenGraphAsync(db);
            counter.Tally.Reset();
            Ecr.Application.Ports.ISourceIssueReader reader = new DocumentSourceMonthGate(
                db, graph, pending: new Ecr.Infrastructure.Jobs.SourceCascadePendingGate(db, new Ecr.Infrastructure.Jobs.SourceBindingGateCache(), graph));
            var rows = await reader.ListOutdatedMonthsAsync(w.World.Land.DocumentId, periods, CancellationToken.None);
            return (rows.Count, counter.Tally.Snapshot().Total);
        }
    }

    /// <summary>
    /// The list of documents asks for a page of drafts at once. Each was calculated from older source data and is found, and five of them cost the
    /// commands of one: which sources a document reads is asked for all of them together.
    /// </summary>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task Five_outdated_drafts_of_the_list_cost_the_commands_of_one()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        await MakeDraftAsync(w);
        await ChangeSourceRowAsync(w);
        var documents = new List<long> { w.World.Land.DocumentId };
        await using (var db = sql.CreateContext())
        {
            for (var k = 1; k < 5; k++)
            {
                documents.Add(await AddConsumerAsync(db, w));
            }
        }

        await CommandsAsync(documents); // compiles the queries and computes the state of the source
        var one = await CommandsAsync(documents[..1]);
        var page = await CommandsAsync(documents);

        Assert.Equal(documents[..1], one.Found);
        Assert.Equal(documents.Order(), page.Found);
        Assert.Equal(one.Commands, page.Commands);

        async Task<(List<long> Found, int Commands)> CommandsAsync(List<long> asked)
        {
            var counter = new DbCommandCounter();
            await using var db = sql.CreateContext(counter);
            var graph = await FrozenGraphAsync(db);
            counter.Tally.Reset();
            var found = await new DocumentSourceIssues(db, graph)
                .ListDraftsAsync(asked.ToDictionary(d => d, _ => (IReadOnlyList<int>)[March]), CancellationToken.None);
            return ([.. found.Keys.Order()], counter.Tally.Snapshot().Total);
        }
    }

    /// <summary>
    /// A formula typed into a new draft version of the source template. No document has moved to it and no number has changed, so
    /// no state changes: neither the draft months nor the approved ones of the consumers are marked.
    /// </summary>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task A_formula_in_a_draft_version_of_the_source_template_changes_no_state()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        string before;
        await using (var db = sql.CreateContext())
        {
            before = await StatesAsync(db, w);
            var version = new TemplateVersion(w.World.SourceTemplateId, "2.0.0-draft", 1, Approved);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });
            var sheet = new SheetDef(version.Id, EcrCode.Create("DRAFT_SHEET"), Name("Draft"), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            var table = new TableDef(sheet.Id, EcrCode.Create("FG_Internal"), Name("Draft"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();
            var month = new ColumnDef(table.Id, EcrCode.Create("M_03"), Name("March"), 1, CellDataType.Decimal);
            month.SetMonth(true, 3);
            db.ColumnDefs.Add(month);
            await db.SaveChangesAsync();
            var formula = new FormulaDef(table.Id, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(month.Id);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            Assert.Contains(table.Id, await Ecr.Infrastructure.Persistence.SourceLinks.TableIdsAsync(db, w.World.SourceTemplateId, CancellationToken.None));
        }

        DocumentSourceIssues.ClearStateCache();
        await using (var db = sql.CreateContext())
        {
            Assert.Equal(before, await StatesAsync(db, w));
        }

        Assert.Empty(await ListAsync(w.World.Land.DocumentId));
        await MakeDraftAsync(w);
        Assert.False(await GateSaysChangedAsync(w));
    }

    /// <summary>
    /// The original sheet is approved, its copy is still a draft: the copy is judged by itself. A run of the document leaves the
    /// approved original out and calculates the copy.
    /// </summary>
    [Fact]
    [Trait("Finding", "fx-source-state-misses-computed-cell")]
    public async Task A_draft_copy_of_an_approved_sheet_is_judged_by_itself()
    {
        var w = await ArrangeAsync();
        await ApproveLandAsync(w);
        var land = w.World.Land;
        long copyId;
        await using (var db = sql.CreateContext())
        {
            var original = new Ecr.Domain.Entities.Documents.DocumentSheet(land.DocumentId, land.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            copyId = copy.Id;
            var instance = await new Ecr.Infrastructure.Persistence.BulkCellLoader(sql.ConnectionString, 1000)
                .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new Ecr.Domain.Entities.Documents.TableInstance(
                new PeriodKey(March), instance, land.DocumentId, land.TableDefId, Approved, copyId));
            await db.SaveChangesAsync();
        }

        Assert.False(await RefusedAsync(land.SheetDefId, copyId));
        await ChangeSourceRowAsync(w);

        Assert.True(await RefusedAsync(land.SheetDefId, copyId));
        Assert.False(await RefusedAsync(land.SheetDefId, null)); // approved: nothing to submit
        Assert.Single(await OutdatedAsync(w));

        // What a run records that calculated the copy and left the approved original out.
        await using (var db = sql.CreateContext())
        {
            var old = await db.CalculationRuns.Where(r => r.DocumentId == land.DocumentId && r.Status == "Current").Select(r => r.SourceStateJson).SingleAsync();
            var partial = DocumentSourceIssues.WithSheets(old, await StatesAsync(db, w), [(land.SheetDefId, copyId)]);
            await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET SourceStateJson = {partial} WHERE DocumentId = {land.DocumentId} AND Status = N'Current'");
        }

        Assert.False(await RefusedAsync(land.SheetDefId, copyId));
        Assert.Empty(await OutdatedAsync(w));

        async Task<bool> RefusedAsync(int sheet, long? copy)
        {
            await using var db = sql.CreateContext();
            Ecr.Application.Ports.ISourceCascadePendingGate gate =
                new Ecr.Infrastructure.Jobs.SourceCascadePendingGate(db, gateCache: null, DependencyGraphTestKit.Provider(db));
            return await gate.SourceDataChangedAsync(land.DocumentId, March, sheet, copy, CancellationToken.None);
        }
    }

    private async Task<bool> GateSaysChangedAsync(AnyWorld w)
    {
        await using var db = sql.CreateContext();
        Ecr.Application.Ports.ISourceCascadePendingGate gate =
            new Ecr.Infrastructure.Jobs.SourceCascadePendingGate(db, gateCache: null, DependencyGraphTestKit.Provider(db));
        return await gate.SourceDataChangedAsync(w.World.Land.DocumentId, March, sheetDefId: null, sheetCopyId: null, CancellationToken.None);
    }

    private async Task<IReadOnlyList<Ecr.Application.Ports.SourceIssueRow>> OutdatedAsync(AnyWorld w)
    {
        await using var db = sql.CreateContext();
        Ecr.Application.Ports.ISourceIssueReader reader =
            new Ecr.Infrastructure.Persistence.DocumentSourceMonthGate(db, DependencyGraphTestKit.Provider(db));
        return await reader.ListOutdatedMonthsAsync(w.World.Land.DocumentId, [March], CancellationToken.None);
    }

    private async Task MakeDraftAsync(AnyWorld w)
    {
        await using var db = sql.CreateContext();
        await db.ApprovalStates.Where(s => s.DocumentId == w.World.Land.DocumentId).ExecuteDeleteAsync();
    }

    /// <summary>The source table of the link changes without any journal entry (a touched row, or a first one).</summary>
    private async Task ChangeSourceRowAsync(AnyWorld w)
    {
        await using var db = sql.CreateContext();
        var touched = await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE r SET ModifiedAt = SYSUTCDATETIME()
              FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
              JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId AND c.Id = {w.BoundColumnId}
             WHERE i.DocumentId = {w.World.Source.DocumentId} AND i.PeriodKey = {March}
            """);
        if (touched == 0)
        {
            var instance = await (
                    from i in db.TableInstances.AsNoTracking()
                    join c in db.ColumnDefs.AsNoTracking() on i.TableDefId equals c.TableDefId
                    where c.Id == w.BoundColumnId && i.DocumentId == w.World.Source.DocumentId && i.PeriodKeyValue == March
                    select i.Id)
                .SingleAsync();
            var id = await new Ecr.Infrastructure.Persistence.BulkCellLoader(sql.ConnectionString, 1000)
                .ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
            db.TableRows.Add(new Ecr.Domain.Entities.Documents.TableRow(
                new Ecr.Domain.ValueObjects.PeriodKey(March), id, instance, Ecr.Domain.ValueObjects.RowKey.Create("R_NEW"), 1, Approved));
            await db.SaveChangesAsync();
        }
    }

    private async Task RecordCurrentStateAsync(AnyWorld w)
    {
        await using var db = sql.CreateContext();
        var states = await StatesAsync(db, w);
        await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET SourceStateJson = {states} WHERE DocumentId = {w.World.Land.DocumentId}");
    }
}
