using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// An entry of an ordinary registry changed, somebody asked for the recalculation, and it waits in the queue. Somebody else approves the
    /// submitted sheet meanwhile. When the queue has worked, the approved number is the one of the changed entry.
    /// </summary>
    /// <param name="how">Who asked: "Recalculate affected" of the registry, or the recalculation of the whole project.</param>
    /// <remarks>The queue is healthy, only its worker is stopped: this keeps the moment between the request and the recalculation open.</remarks>
    [Theory(Skip = "TEMP")]
    [InlineData("recalculate affected")]
    [InlineData("recalculate project")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    public async Task Approved_number_is_the_one_of_the_changed_registry_while_its_recalculation_waits(string how)
    {
        var s = await ArrangeAsync(209908, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var code = "RIW_" + tag;
        await using var db = s.Builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create(code), Name("factors"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(true);
        var field = new RegistryFieldDef(registry.Id, EcrCode.Create("FACTOR"), Name("factor"), CellDataType.Decimal, 1);
        var entry = new RegistryEntry(registry.Id, EcrCode.Create("C1"), Name("c1"), 1, DateTime.UtcNow);
        entry.SetOrdinal(1);
        db.AddRange(field, entry, new DocumentSheet(s.Document.DocumentId, s.Document.SheetDefId));
        await db.SaveChangesAsync().ConfigureAwait(true);
        var value = new RegistryValue(entry.Id, field.Id);
        value.Set(CellDataType.Decimal, 2m, null);
        db.RegistryValues.Add(value);
        await db.SaveChangesAsync().ConfigureAwait(true);

        using (var app = new EcrApiFactory(sql))
        {
            var u = await SignInAllAsync(app, s).ConfigureAwait(true);
            var m = await CreateScriptVersionAsync(u.Author, "R").ConfigureAwait(true);
            await SaveTextAsync(
                u.Author, m,
                $"rows from {s.TableCode};\nvar factor = REGFIELD(REGFIND(\"{code}\", \"C1\"), \"FACTOR\");\noutput OUT_A : t = row.{s.ValueColumn} * factor;")
                .ConfigureAwait(true);
            await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
            await PublishAsync(u.Publisher, m).ConfigureAwait(true);
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
            Assert.Equal(20m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));
        }

        var submitted = new ApprovalState(s.Document.DocumentId, s.Document.SheetDefId, s.PeriodKey);
        submitted.Submit(5, DateTime.UtcNow);
        db.ApprovalStates.Add(submitted);
        await db.SaveChangesAsync().ConfigureAwait(true);
        string[] permissions =
            ["Document.View", "Calculation.View", "Calculation.Recalculate", "Registry.View", "Registry.EditData"];

        HttpStatusCode early;
        string earlyBody;
        (string JobId, string JobCode, string? TargetKey, string? Payload) job;
        using (var waiting = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
        {
            var client = await SignInAsync(waiting, permissions, s, GrantLevel.Manage).ConfigureAwait(true);
            var page = await JsonAsync(
                await client.GetAsync(new Uri($"/api/v1/registries/{code}/rows?limit=50", UriKind.Relative)).ConfigureAwait(true),
                HttpStatusCode.OK).ConfigureAwait(true);
            var changed = await JsonAsync(
                await client.PostAsJsonAsync(new Uri($"/api/v1/registries/{code}/entries/batch?dryRun=false", UriKind.Relative), new
                {
                    items = new object[]
                    {
                        new
                        {
                            clientRowId = "r1", op = "upsert", id = entry.Id,
                            baseVersion = page.GetProperty("items")[0].GetProperty("version").GetString(),
                            values = new Dictionary<string, object?> { ["FACTOR"] = "3" },
                        },
                    },
                }).ConfigureAwait(true),
                HttpStatusCode.OK).ConfigureAwait(true);
            Assert.True(changed.GetProperty("applied").GetBoolean(), changed.ToString());

            var before = await db.JobProgresses.AsNoTracking().Select(j => j.JobId).ToListAsync().ConfigureAwait(true);
            using (var asked = how == "recalculate affected"
                       ? await client.PostAsJsonAsync(
                           new Uri($"/api/v1/registries/{code}/recalculate-impacted", UriKind.Relative), new { reason = "changed factor" }).ConfigureAwait(true)
                       : await client.PostAsJsonAsync(
                           new Uri($"/api/v1/projects/{s.Document.ProjectId}/recalculate", UriKind.Relative), new { periodKey = s.PeriodKey }).ConfigureAwait(true))
            {
                Assert.True(asked.StatusCode == HttpStatusCode.Accepted, $"{asked.StatusCode}: {await asked.Content.ReadAsStringAsync().ConfigureAwait(true)}");
            }

            var queued = Assert.Single(await db.JobProgresses.AsNoTracking()
                .Where(j => !before.Contains(j.JobId) && j.State == "Queued" && j.JobCode.Contains("Recalculation")).ToListAsync().ConfigureAwait(true));
            job = (queued.JobId, queued.JobCode, queued.TargetKey, queued.Payload);

            using var response = await ApproveSheetAsync(client, s).ConfigureAwait(true);
            early = response.StatusCode;
            earlyBody = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        }

        // The worker takes the job.
        using var host = new EcrApiFactory(sql);
        var reader = await SignInAsync(host, permissions, s, GrantLevel.Manage).ConfigureAwait(true);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            IBackgroundJob run = job.JobCode.EndsWith(nameof(IRegistryImpactRecalculationJob), StringComparison.Ordinal)
                ? scope.ServiceProvider.GetRequiredService<IRegistryImpactRecalculationJob>()
                : scope.ServiceProvider.GetRequiredService<IRecalculationJob>();
            await run.ExecuteAsync(job.Payload!, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(true);
        }

        await db.JobProgresses.Where(j => j.JobId == job.JobId)
            .ExecuteUpdateAsync(j => j.SetProperty(x => x.State, "Succeeded")).ConfigureAwait(true);
        await DrainDocumentJobsAsync(host, reader, s).ConfigureAwait(true);
        if (early != HttpStatusCode.NoContent)
        {
            using var later = await ApproveSheetAsync(reader, s).ConfigureAwait(true);
            Assert.True(
                later.StatusCode == HttpStatusCode.NoContent,
                $"{later.StatusCode}: {await later.Content.ReadAsStringAsync().ConfigureAwait(true)}; early: {earlyBody}\n{host.ErrorsText}");
        }

        var approved = await SliceValueAsync(reader, s, 0, "OUT_A").ConfigureAwait(true);
        Assert.True(approved == 30m, $"early approval {early} {earlyBody} while {job.TargetKey} waited; approved with {approved}, a recalculation gives 30");
    }

    private static Task<HttpResponseMessage> ApproveSheetAsync(HttpClient client, Stand s)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/approve", UriKind.Relative),
            new { sheetDefId = s.Document.SheetDefId, periodKey = s.PeriodKey, approved = true });
}
