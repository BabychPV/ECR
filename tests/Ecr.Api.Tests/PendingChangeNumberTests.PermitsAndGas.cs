using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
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

/// <summary>Rows and limits of a permit, and the gas composition.</summary>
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

    /// <summary>The density of a version of the composition is corrected; every change of the page is queued by the same call.</summary>
    [Theory]
    [InlineData(Middle.Formula, true, false)]
    [InlineData(Middle.Methodology, true, false)]
    [InlineData(Middle.Formula, false, false)]
    [InlineData(Middle.Methodology, false, false)]
    [InlineData(Middle.Formula, false, true)]
    [InlineData(Middle.Methodology, false, true)]
    public async Task Gas_composition(Middle kind, bool queueFails, bool approveAfterJobs)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 1);
        await using var db = Context();
        var (_, column) = await FirstCellAsync(db, doc, doc.ColumnDefIds[1]);

        // The page does not change a composition that an approved calculation has used: the other case of this test approved one.
        // Their results go too: they would be dependents of this change.
        await db.ApprovalStates.ExecuteDeleteAsync();
        await db.CalculationRuns.Where(r => r.Status == CalculationRun.CurrentStatus)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, CalculationRun.SupersededStatus));
        var editorName = await NewUserAsync(db, doc.ProjectId);
        long version;
        string stream;
        using (var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
        using (var editor = await SignInAsync(app, editorName))
        {
            var created = await GasAsync(app, editor.PostAsJsonAsync(Gas("streams"), new
            {
                name = $"Test stream {Guid.NewGuid():N}"[..30], number = "T-1", isOnshore = true, isSour = false, isHmb = false,
                hmbDoc = (string?)null, group = 1, hidden = false,
            }));
            var id = created.GetProperty("stream").GetProperty("id").GetInt64();
            stream = await db.RegistryEntries.Where(e => e.Id == id).Select(e => e.Code).SingleAsync();
            var added = await GasAsync(app, editor.PostAsJsonAsync(Gas($"streams/{id}/versions"), Version(0.8m)));
            version = added.GetProperty("stream").GetProperty("cases")[0].GetProperty("versions")[0].GetProperty("id").GetInt64();
        }

        var registries = await db.RegistryDefs.AsNoTracking()
            .Where(r => r.Code == EcrCode.Create("STREAM") || r.Code == EcrCode.Create("STREAM_CASE")).Select(r => r.Id).ToArrayAsync();
        Assert.Equal(2, registries.Length);
        var w = await FinishAsync(
            doc, kind,
            _ => $"5 * REGFIELD(REGFIND('STREAM_CASE', REGFIND('STREAM', '{stream}'), 'Case A'), 'DENSITY_OP')",
            $"row.{column} * REGFIELD(REGFIND(\"STREAM_CASE\", REGFIND(\"STREAM\", \"{stream}\"), \"Case A\"), \"DENSITY_OP\")",
            4m, registries);

        // What the page knows of the dependents when it queues their recalculation.
        var gas = new GasCompositionStore(db);
        var dependents = await gas.ListDependentYearsAsync((await gas.FindRegistriesAsync(CancellationToken.None))!, CancellationToken.None);
        output.WriteLine($"years of dependents by reference list: {JsonSerializer.Serialize(dependents)}");

        await AssertApprovedNumberAsync(
            w, !queueFails ? null : typeof(IRegistryImpactRecalculationJob),
            async app =>
            {
                using var editor = await SignInAsync(app, w.UserName);
                await GasAsync(app, editor.PutAsJsonAsync(Gas($"versions/{version}"), Version(0.9m)));
            },
            4.5m, refusalKey: approveAfterJobs ? null : "err.ECR-SUB-4221.ownRecalculationPending", approveAfterJobs: approveAfterJobs);

        static object Version(decimal density) => new
        {
            caseName = "Case A",
            validFrom = "2026-01-01",
            temperatureC = 20m,
            densityOp = density,
            mwHysys = (decimal?)null,
            z = (decimal?)null,
            components = new[] { new { code = "Methane", molPct = 100m } },
            acceptSumDeviation = false,
        };
    }

    private static Uri Gas(string path) => new($"/api/v1/gas-composition/{path}", UriKind.Relative);

    private static async Task<JsonElement> GasAsync(EcrApiFactory app, Task<HttpResponseMessage> call)
    {
        using var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement;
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
