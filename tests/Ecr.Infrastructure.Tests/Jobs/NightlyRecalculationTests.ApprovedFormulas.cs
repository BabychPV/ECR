using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-registry-use-complete: a month with an approved sheet stays marked after its draft is recalculated. The mark is for the person:
/// no planner may queue the month again because of it.
/// </summary>
public sealed partial class NightlyRecalculationTests
{
    /// <summary>One night recalculates the change; the following nights and the year button leave the month alone.</summary>
    /// <remarks>
    /// The assertion of the mark needs <c>calc.CalculationRun.FullAsOfUtc</c>. Mutation proof: use that column in the baseline of
    /// <c>NightlyDecisionAsync</c> or <c>ChangedMonthsAsync</c> - the month is queued every night, red.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task Marked_month_with_an_approved_sheet_is_not_queued_again()
    {
        var arranged = await ArrangeAsync();
        var (sheetId, registryId) = await AddSecondSheetAsync(arranged);
        var night = QuietSlot.AddDays(200);
        await BaselineAsync(arranged, night);
        try
        {
            await using (var db = arranged.Builder.CreateContext())
            {
                var state = new ApprovalState(arranged.Document.DocumentId, sheetId, January.Value);
                state.Submit(userId: 5, night.AddHours(5));
                state.Approve(userId: 6, night.AddHours(5));
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync();
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.RegistryDef SET DataChangedAt = {night.AddHours(6)} WHERE Id = {registryId}");
            }

            var woken = await NightlyAsync(arranged, night.AddDays(1));
            Assert.Equal("registry", Assert.Single(Reasons(woken.Details)).Key);
            await RunChildrenAsync(arranged, woken.Children, night.AddDays(1));
            Assert.Equal([January.Value], await MarkedMonthsAsync(arranged));

            foreach (var day in new[] { 2, 3 })
            {
                var quiet = await NightlyAsync(arranged, night.AddDays(day));
                Assert.Empty(quiet.Children);
                Assert.Empty(await YearButtonAsync(arranged, night.AddDays(day)));
            }

            Assert.Equal([January.Value], await MarkedMonthsAsync(arranged));
        }
        finally
        {
            // The database is shared by the collection: a change of any registry in the far future wakes documents of other tests.
            await using var db = arranged.Builder.CreateContext();
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET DataChangedAt = NULL WHERE Id = {registryId}");
        }
    }

    /// <summary>A second sheet with a table in January; its formula reads a new registry.</summary>
    private async Task<(int SheetId, int RegistryId)> AddSecondSheetAsync(Arranged arranged)
    {
        await using var db = arranged.Builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create($"NF{tag}"), Name("Registry"), isTemporal: false);
        var sheet = new SheetDef(arranged.Document.TemplateVersionId, EcrCode.Create($"SHN{tag}"), Name("Sheet 2"), 2);
        db.RegistryDefs.Add(registry);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(
            sheet.Id, EcrCode.Create($"TBN{tag}"), Name("Table 2"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(table.Id, EcrCode.Create($"CN{tag}"), Name("Col 1"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, $"REGCOUNT('{registry.Code}')", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        var instanceId = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(
            January, instanceId, arranged.Document.DocumentId, table.Id, QuietSlot.AddYears(-40)));
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        await db.SaveChangesAsync();
        return (sheet.Id, registry.Id);
    }

    private static async Task<IReadOnlyList<int>> MarkedMonthsAsync(Arranged arranged)
    {
        await using var db = arranged.Builder.CreateContext();
        var months = await new MethodologyStore(db).GetCalculationFreshnessManyAsync(
            arranged.Document.DocumentId, [January.Value, February.Value], null, CancellationToken.None);
        return [.. months.Where(m => m.Value.IsStale).Select(m => m.Key).Order()];
    }

    /// <summary>Months the button "Recalculate" of a year document finds changed.</summary>
    private static async Task<IReadOnlyCollection<int>> YearButtonAsync(Arranged arranged, DateTime at)
    {
        await using var db = arranged.Builder.CreateContext();
        var press = new RecalculationRequest(
            arranged.Document.ProjectId, arranged.Document.DocumentId, PeriodKey: null, TriggeredByUserId: 7)
        {
            Year = Year,
            SkipUnchanged = true,
        };
        int[] open = [January.Value, February.Value];
        return await Job(db, new RecordingRunner(), Substitute.For<Ecr.Application.Ports.IBackgroundJobScheduler>(), at)
            .ChangedMonthsAsync(press, open, open, [], CancellationToken.None);
    }
}
