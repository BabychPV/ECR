using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Rows and limits of a permit.</summary>
public sealed partial class PendingChangeNumberTests
{
    /// <summary>The table is opened for the first time, or its sheet is returned: the permit gives its rows and limits (12.5 + 3 + 7.25).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rows_and_limits_of_a_permit(bool afterReturn)
    {
        var (doc, h) = await PermitDocumentAsync();
        await using var _ = h;
        await using var db = Context();
        var limit = await ColumnCodeAsync(db, doc.ColumnDefIds[1]);
        var w = await FinishAsync(doc, Middle.Formula, Sum(limit), "0", 0m);
        if (afterReturn)
        {
            // The table was opened while the permit gave no rows.
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.PermitSheetBinding SET IsActive = 0 WHERE SheetTableDefId = {doc.TableDefId}");
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            Assert.Equal(1, await OpenTablesAsync(app));
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.PermitSheetBinding SET IsActive = 1 WHERE SheetTableDefId = {doc.TableDefId}");
        }

        await AssertApprovedNumberAsync(
            w, typeof(IFormulaRecalculationJob),
            async app =>
            {
                if (afterReturn)
                {
                    await using var scope = app.Services.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IMaterializationScheduler>()
                        .CreatePermitRowsAfterSheetReturnAsync(doc.DocumentId, doc.SheetDefId, PeriodKeyValue, CancellationToken.None);
                }
                else
                {
                    Assert.Equal(1, await OpenTablesAsync(app));
                }

                Assert.Equal(3, await db.TableRows.CountAsync(r => r.PeriodKeyValue == PeriodKeyValue && !r.IsDeleted
                    && db.TableInstances.Any(i => i.Id == r.TableInstanceId && i.DocumentId == doc.DocumentId && i.TableDefId == doc.TableDefId)));
            },
            22.75m, refusalKey: "err.ECR-SUB-4221.ownRecalculationPending");

        async Task<int> OpenTablesAsync(EcrApiFactory app)
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IRowStore>().EnsureTableInstancesAsync(doc.DocumentId, January, CancellationToken.None);
        }
    }

    /// <summary>
    /// Nothing fails: the quick recalculation of the formulas is queued by the opening itself, once, and nothing else follows it. The
    /// numbers that depend on the limits come from it alone.
    /// </summary>
    [Fact]
    public async Task Rows_of_a_permit_are_followed_by_one_quick_recalculation()
    {
        var (doc, h) = await PermitDocumentAsync();
        await using var _ = h;
        await using var db = Context();
        var limit = await ColumnCodeAsync(db, doc.ColumnDefIds[1]);
        var w = await FinishAsync(doc, Middle.Formula, Sum(limit), "0", 0m);
        using (var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IRowStore>().EnsureTableInstancesAsync(doc.DocumentId, January, CancellationToken.None);
        }

        var queued = Assert.Single(await JobsOfAsync(db, doc));
        Assert.Contains("FormulaRecalculationJob~", queued, StringComparison.Ordinal);
        Assert.Equal(0, await db.RecalcOutbox.CountAsync(i => i.DispatchedAt == null));

        using var working = WorkingHost(w.Kind);
        using var client = working.CreateClient();
        await SettledAsync(db);
        Assert.Equal(22.75m, await NumberAsync(db, w));
    }

    /// <summary>A document whose table takes its rows and limits from a permit; the table is not opened yet.</summary>
    private async Task<(TestDocument Doc, PermitBindingHarness Harness)> PermitDocumentAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var type = $"AIR{tag}";
        var sheet = await PermitBindingHarness.PrepareSheetAsync(sql, withDocument: false);
        var h = await PermitBindingHarness.CreateAsync(sql, PermitBindingHarness.Everything);
        await h.PublishEmissionsTypeAsync(type);
        await h.SeedPermitAsync(
            type, $"N1{tag}", "Site A", new DateOnly(2026, 1, 1), null, true, ("S1", 12.5m, null), ("S2", 3m, null), ("S3", 7.25m, null));
        await using (var save = await h.NextRequestAsync())
        {
            await save.Save.HandleAsync(
                sheet.Doc.TemplateVersionId, $"B{tag}",
                new SavePermitBindingRequest(
                    sheet.Doc.TableDefId, type, "Emissions", "Rows", "ByFacilityPeriodEnd", null, true,
                    [
                        new PermitBindingColumnRequest("RowKey", "Substance", sheet.Doc.ColumnDefIds[0]),
                        new PermitBindingColumnRequest("Limit", "Limit", sheet.Doc.ColumnDefIds[1]),
                        new PermitBindingColumnRequest("Info", "Note", sheet.NoteColumnId),
                    ]),
                CancellationToken.None);
        }

        await using var db = Context();
        var project = new Project(
            EcrCode.Create($"PRJ{tag}"), Name("Project"), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            sheet.Doc.TemplateVersionId, PeriodKind.Monthly, await db.PeriodPolicies.Select(p => p.Id).FirstAsync(), "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        db.Periods.Add(new Period(project.Id, January, 1, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        var document = new Document(project.Id, $"DOC{tag}", 1, Before);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        await new DocumentHeaderStore(db).SaveValuesAsync(
            document.Id,
            new Dictionary<int, DocumentHeaderValueData> { [sheet.FacilityHeaderId] = new() { ValueString = "Site A" } },
            CancellationToken.None);
        return (sheet.Doc with { ProjectId = project.Id, DocumentId = document.Id }, h);
    }
}
