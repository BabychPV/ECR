using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class SourceCascadePendingGateUpstreamTests
{
    /// <summary>
    /// A document that reads the registry only by a formula of its template is found by the job of the year, so it is held too; the question
    /// of the gate is about one document, and its price does not grow with the other readers.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F5")]
    public async Task Registry_job_of_a_year_holds_a_reader_by_a_template_formula()
    {
        var w = await ArrangeAsync();
        var registry = (await RegistryAsync()).Id;
        await using var db = Context();
        var formula = new FormulaDef(w.Source.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(await db.ColumnDefs.Where(c => c.TableDefId == w.Source.TableDefId).MinAsync(c => c.Id));
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry, "X"));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Period SET State = {(byte)PeriodState.Open} WHERE ProjectId = {w.Source.ProjectId} AND PeriodKey = {w.Source.PeriodKey.Value}");

        var held = (CascadePendingReason.OwnRecalculation, CascadePendingReason.SourceCascade, CascadePendingReason.None);
        Assert.Equal(held, await HeldAsync(w.Year));
        Assert.Equal(NobodyHeld, await HeldAsync(w.Year + 1));

        var (idle, one) = (await CostAsync(jobs: 0), await CostAsync(jobs: 1));
        const int More = 2_700;
        await AddReadersAsync(300);
        var (idleMany, many, two) = (await CostAsync(jobs: 0), await CostAsync(jobs: 1), await CostAsync(jobs: 2));

        await AddReadersAsync(More);
        var most = await CostAsync(jobs: 1);

        // The pages are compared between two large sizes. From 1 reader to 301 the plan may change as a whole (+11 to +16 pages, but also
        // −61 and +112); from 301 to 3,001 the index of the tables gets longer: +89 to +113 pages in ten runs. A look at every reader costs 5,400.
        var report = $"no job {idle} / {idleMany}; one job, 1 reader {one}, 301 readers {many}, 3,001 {most}; two registries {two}";
        Assert.True(idle.Commands == idleMany.Commands && one.Commands == many.Commands && many.Commands == most.Commands, report);
        Assert.True(most.Pages <= many.Pages + (More / 10), report);

        async Task<(CascadePendingReason, CascadePendingReason, CascadePendingReason)> HeldAsync(int year)
            => await WhileAsync(
                w, RegistryImpactRecalculationTarget.ForYear([registry], year), "Queued",
                new RegistryImpactRecalculationRequest(registry, [], "changed", year));

        // A document that reads neither registry: the question goes through to the end.
        async Task<(int Commands, long Pages)> CostAsync(int jobs)
        {
            int[] asked = jobs == 2 ? [registry, 900_002] : [registry];
            var key = Impact(RegistryImpactRecalculationTarget.ForYear(asked, w.Year));
            if (jobs > 0)
            {
                await InsertAsync(key, "Queued", documentId: null, System.Text.Json.JsonSerializer.Serialize(
                    new RegistryImpactRecalculationRequest(asked[0], [], "changed", w.Year, AlsoRegistryDefIds: asked[1..]), System.Text.Json.JsonSerializerOptions.Web));
            }

            try
            {
                await PriceAsync(w.Other);
                return await PriceAsync(w.Other);
            }
            finally
            {
                await SetStateAsync(key, "Succeeded");
            }
        }

        async Task AddReadersAsync(int count)
        {
            var now = DateTime.UtcNow;
            var mark = Guid.NewGuid().ToString("N")[..8];
            var others = Enumerable.Range(1, count).Select(n => new Document(w.Source.ProjectId, $"FR{mark}{n}", 1, now)).ToList();
            db.Documents.AddRange(others);
            await db.SaveChangesAsync();
            var first = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", count, CancellationToken.None);
            db.TableInstances.AddRange(others.Select((d, n) => new TableInstance(w.Source.PeriodKey, first + n, d.Id, w.Source.TableDefId, now)));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.Document;");
        }
    }
}
