using System.Net.Http.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>integ-recalc-self-heal: a change of the gas composition holds the documents calculated from it.</summary>
public sealed partial class GasCompositionApiTests
{
    /// <summary>
    /// A change of a composition is saved, the recalculation of the year cannot be enqueued: submit and approval of a dependent
    /// document are refused, until the dispatcher has enqueued it. The next change, with a working queue, leaves nothing waiting.
    /// </summary>
    [Theory]
    [InlineData("createVersion")]
    [InlineData("updateVersion")]
    [InlineData("deleteVersion")]
    [InlineData("renameCase")]
    [InlineData("updateStream")]
    [InlineData("deleteStream")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Changed_composition_holds_its_documents_when_the_recalculation_is_not_enqueued(string change)
    {
        var plan = new FailFirstEnqueue.Plan(typeof(IRegistryImpactRecalculationJob));
        using var app = new EcrApiFactory(sql) { ExtraServices = services => FailFirstEnqueue.Register(services, plan, outbox: true) };
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);
        var name = $"Test stream {Guid.NewGuid():N}"[..30];
        var created = await OkAsync(await editor.PostAsJsonAsync(Url("streams"), Stream(name)), app);
        var stream = created.GetProperty("stream").GetProperty("id").GetInt64();
        var (document, version) = await CalculatedFromCompositionAsync();
        try
        {
            var period = document.PeriodKey.Value;
            var from = $"{period / 100}-01-01";
            var before = change == "createVersion"
                ? default
                : await OkAsync(
                    await editor.PostAsJsonAsync(Url($"streams/{stream}/versions"), Version("Case A", from, ("Methane", 100m))), app);
            await ClearIntentsAsync();
            plan.Rearm();

            // The database is shared: documents of other tests may read the composition too, so the first enqueue is of the first year.
            var changed = await OkAsync(
                await (change switch
                {
                    "createVersion" => editor.PostAsJsonAsync(
                        Url($"streams/{stream}/versions"), Version("Case A", from, ("Methane", 100m))),
                    "updateVersion" => editor.PutAsJsonAsync(
                        Url($"versions/{VersionId(before)}"), Update(from, ("Methane", 99m), ("H2S", 1m))),
                    "deleteVersion" => editor.DeleteAsync(Url($"versions/{VersionId(before)}")),
                    "renameCase" => editor.PutAsJsonAsync(Url($"streams/{stream}/cases"), new { from = "Case A", to = "Case A2" }),
                    "updateStream" => editor.PutAsJsonAsync(
                        Url($"streams/{stream}"),
                        new { name, number = "T-2", isOnshore = true, isSour = false, isHmb = false, hmbDoc = (string?)null, group = 1, hidden = false }),
                    _ => editor.DeleteAsync(Url($"streams/{stream}")),
                }),
                app);
            Assert.Equal(1, plan.Failures);
            Assert.Equal([period / 100], changed.GetProperty("failedYears").EnumerateArray().Select(y => y.GetInt32()));
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var refusal = await SourceCascadePendingCheck.FindAsync(
                    scope.ServiceProvider.GetRequiredService<ISourceCascadePendingGate>(), document.DocumentId, period, "Submit",
                    CancellationToken.None);
                Assert.Equal(SourceCascadePendingCheck.MessageKey, refusal?.Details?["messageKey"]);
            }

            await GateFreeAsync(app, document.DocumentId, period);

            if (change != "createVersion")
            {
                return;
            }

            await ClearIntentsAsync();
            await OkAsync(await editor.PostAsJsonAsync(
                Url($"streams/{stream}/versions"), Version("Case B", from, ("Methane", 100m))), app);
            await using var read = Context();
            Assert.Equal(0, await read.RecalcOutbox.CountAsync(i => i.DispatchedAt == null));
        }
        finally
        {
            await using var db = Context();
            await db.RegistryUses.Where(u => u.SourceId == version).ExecuteDeleteAsync();
        }
    }

    private static long VersionId(System.Text.Json.JsonElement stream) => Versions(stream, "Case A")[0].GetProperty("id").GetInt64();

    /// <summary>A document with an open month whose current run used a methodology that reads the streams and cases of the composition.</summary>
    private async Task<(TestDocument Document, int VersionId)> CalculatedFromCompositionAsync()
    {
        var now = new DateTime(2026, 11, 24, 9, 0, 0, DateTimeKind.Utc);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        var period = await db.Periods.SingleAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == document.PeriodKey.Value);
        period.TransitionTo(PeriodState.Open, now);

        var registry = await db.RegistryDefs.SingleAsync(r => r.Code == EcrCode.Create("STREAM_CASE"));
        var streams = await db.RegistryDefs.SingleAsync(r => r.Code == EcrCode.Create("STREAM"));
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var methodology = new Methodology(EcrCode.Create($"GCI_{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "F1", registry.Id, "X"));
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, "F2", streams.Id, "X"));
        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, now, document.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        run.Complete("Succeeded", now, null, null);
        run.MakeCurrent();
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await new CalculationResultStore(db, new TestClock(now)).WriteResultsAsync(
            run.Id,
            [new CalculationOutput(document.DocumentId, "R-1", [new CalculationOutputValue(version.Id, null, "tons", 1m, unitId)], [])],
            CancellationToken.None);
        await db.SaveChangesAsync();
        return (document, version.Id);
    }

    private async Task ClearIntentsAsync()
    {
        await using var db = Context();
        await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox");
    }

    /// <summary>Waits until the dispatcher of the application has enqueued the work and the gate lets the month go.</summary>
    private static async Task GateFreeAsync(EcrApiFactory app, long documentId, int periodKey)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(1);
        while (true)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var reason = await scope.ServiceProvider.GetRequiredService<ISourceCascadePendingGate>()
                .GetPendingReasonAsync(documentId, periodKey, CancellationToken.None).ConfigureAwait(false);
            if (reason == CascadePendingReason.None)
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Document {documentId} is still held after a minute: {reason}. {app.ErrorsText}");
            await Task.Delay(250).ConfigureAwait(false);
        }
    }
}
