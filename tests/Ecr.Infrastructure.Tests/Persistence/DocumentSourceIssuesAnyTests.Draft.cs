// tests/Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Draft.cs
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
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

    private async Task<bool> GateSaysChangedAsync(AnyWorld w)
    {
        await using var db = sql.CreateContext();
        Ecr.Application.Ports.ISourceCascadePendingGate gate =
            new Ecr.Infrastructure.Jobs.SourceCascadePendingGate(db, gateCache: null, DependencyGraphTestKit.Provider(db));
        return await gate.SourceDataChangedAsync(w.World.Land.DocumentId, March, sheetDefId: null, CancellationToken.None);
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
