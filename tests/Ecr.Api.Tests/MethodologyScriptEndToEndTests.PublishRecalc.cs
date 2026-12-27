// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.PublishRecalc.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-publish-recalc-uncalculated (template batch AC-3 after #1367): a methodology publish refreshes the periods that ALREADY
/// have results — through HTTP, the real queue and SQL Server. A never-calculated period gets no run from a publish (before
/// the fix it got a year-wide cascade: a brand-new document was run and its submit blocked by ECR-SUB-4221 until the cascade
/// finished — e2e B30, doc-header-1366-3, issues-fresh). AC-D: after the cascade of a new version every calculated period
/// equals a fresh recalculation under that version, no result stays stale, and the submit gate is released.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <remarks>
    /// Mutation: drop the run filter in <c>CalculationBindingStore.ListBoundDocumentPeriodsAsync</c> — the first publish
    /// runs both never-calculated months (red on "no run").
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-614-template-batch-AC3")]
    public async Task Публікація_перераховує_лише_пораховані_періоди_і_звільняє_подання()
    {
        const int other = 209906;
        var s = await ArrangeAsync(209905, ["OUT_A"], [("gas", 10m), ("gas", 5m)]).ConfigureAwait(true);
        var otherInstance = await s.Builder.AddPeriodInstanceAsync(s.Document, new PeriodKey(other)).ConfigureAwait(true);
        await using (var seed = s.Builder.CreateContext())
        {
            var columns = await seed.ColumnDefs.AsNoTracking()
                .Where(c => s.Document.ColumnDefIds.Contains(c.Id))
                .OrderBy(c => c.Ordinal)
                .ToListAsync().ConfigureAwait(true);
            for (var i = 0; i < otherInstance.RowIds.Count; i++)
            {
                seed.CellValues.Add(new CellValue(
                    new CellAddress(otherInstance.PeriodKey, otherInstance.RowIds[i], columns[0].Id),
                    s.Document.TableDefId, new CellValueData { ValueString = "gas" }));
                seed.CellValues.Add(new CellValue(
                    new CellAddress(otherInstance.PeriodKey, otherInstance.RowIds[i], columns[1].Id),
                    s.Document.TableDefId, new CellValueData { ValueNumeric = 7m }));
            }

            // The other month is open too: only "never calculated" may keep it out of the publish recalculation.
            var project = await seed.Projects.FirstAsync(p => p.Id == s.Document.ProjectId).ConfigureAwait(true);
            var policy = await seed.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(true);
            var period = await seed.Periods
                .FirstAsync(p => p.ProjectId == s.Document.ProjectId && p.PeriodKeyValue == other).ConfigureAwait(true);
            period.RecomputeBoundaries(policy, SiteZone);
            if (period.State != PeriodState.Open)
            {
                period.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
            }

            await seed.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        // v1: the first publish of a methodology over a document that was never calculated queues nothing.
        var a = await CreateScriptVersionAsync(u.Author, "P").ConfigureAwait(true);
        await SaveTextAsync(u.Author, a, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, a, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, a).ConfigureAwait(true);
        Assert.False(await CascadePendingAsync(app, s, s.PeriodKey).ConfigureAwait(true), "publish over a never-calculated month: submit blocked");
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(0, await RunsAsync(s, s.PeriodKey).ConfigureAwait(true));
        Assert.Equal(0, await RunsAsync(s, other).ConfigureAwait(true));

        // The user calculates one month; the other stays never calculated.
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(20m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));

        // v2 (× 3, valid from 2099-02-01): the publish refreshes the calculated month — and only it.
        var b = await NewVersionAsync(u.Author, a).ConfigureAwait(true);
        await SaveTextAsync(u.Author, b, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, b, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":30}""").ConfigureAwait(true);
        var published = await JsonAsync(
            await u.Publisher.PostAsJsonAsync(
                new Uri(Root(b) + "/publish", UriKind.Relative), new { changeReason = "MS e2e v2", effectiveFrom = "2099-02-01" }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);

        // fx-publish-failed-run-counts AC-2: the response tells the publisher what was queued — the one calculated month.
        var recalculation = published.GetProperty("recalculation");
        Assert.Equal(
            (1, 1, 0, false),
            (recalculation.GetProperty("queuedPeriods").GetInt32(), recalculation.GetProperty("queuedJobs").GetInt32(),
             recalculation.GetProperty("failedPeriods").GetInt32(), recalculation.GetProperty("failed").GetBoolean()));
        Assert.True(await CascadePendingAsync(app, s, s.PeriodKey).ConfigureAwait(true), "the calculated month must be queued for the new version");

        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.False(await CascadePendingAsync(app, s, s.PeriodKey).ConfigureAwait(true), "submit gate not released after the cascade");
        Assert.Equal(0, await RunsAsync(s, other).ConfigureAwait(true));

        // AC-D: the cascade recalculated the month — its numbers are the new version's (× 3, not v1's 20/10), nothing stale,
        // and equal to a fresh recalculation.
        var cascaded = (await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Select(r => FormattableString.Invariant($"{r.Output}|{r.Value:0.####}|{r.Stale}")).ToArray();
        Assert.Equal(["OUT_A|30|False", "OUT_A|15|False"], cascaded);
        Assert.Equal(30m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(
            cascaded,
            (await ResultsAsync(u.Worker, s).ConfigureAwait(true)).Select(r => FormattableString.Invariant($"{r.Output}|{r.Value:0.####}|{r.Stale}")).ToArray());
    }

    /// <summary>
    /// The first calculation of a month goes on while the next version of the methodology is published: it has read the version from before. The month
    /// has no numbers yet, so it is not among the calculated ones: nothing said that what it ends with is out of date, and nobody calculated it again.
    /// </summary>
    /// <remarks>Mutation: list only the calculated months in the publication, or mark the month without queueing it - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F230")]
    public async Task Methodology_marks_a_month_whose_first_calculation_goes_on_during_the_publication()
    {
        const int periodKey = 209903;
        var s = await ArrangeAsync(periodKey, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var first = await PublishedAsync(u, s, "FG", ["OUT_A"]).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        var next = await NewVersionAsync(u.Author, first).ConfigureAwait(true);
        await SaveTextAsync(u.Author, next, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, next, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":30}""").ConfigureAwait(true);

        await using var db = s.Builder.CreateContext();
        Assert.False(
            await db.CalculationRuns.AnyAsync(r => r.ProjectId == s.Document.ProjectId && r.PeriodKey == periodKey && r.Status == CalculationRun.CurrentStatus).ConfigureAwait(true),
            "the month is calculated already");
        var run = new CalculationRun(s.Document.ProjectId, periodKey, triggeredByUserId: null, DateTime.UtcNow, s.Document.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync().ConfigureAwait(true);
        Assert.False(await CascadePendingAsync(app, s, periodKey).ConfigureAwait(true), "nothing is published yet");

        using (var published = await PublishRawAsync(u.Publisher, next, "2099-02-01").ConfigureAwait(true))
        {
            Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync().ConfigureAwait(true));
        }

        // The mark itself: the queued calculation of the publication holds the month too, but it may fail.
        var marks = await db.Database
            .SqlQuery<DateTime>($"SELECT ChangedAt AS Value FROM aud.RowChange WHERE DocumentId = {s.Document.DocumentId} AND PeriodKey = {periodKey} AND TableRowId = 0 AND Origin = {CellChangeOrigins.MethodologyPublished}")
            .ToListAsync().ConfigureAwait(true);
        Assert.True(Assert.Single(marks) > run.StartedAt, "the mark is older than the run");

        // The publication says when it ended: a late retry does not take later calculations for ones that went on.
        Assert.Equal(1, await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM itg.RecalcOutbox WHERE Id = (SELECT MAX(Id) FROM itg.RecalcOutbox WHERE Kind = N'MethodologyPublished') AND JSON_VALUE(PayloadJson, '$.stored') IS NOT NULL")
            .SingleAsync().ConfigureAwait(true));

        // Nobody presses: the publication has queued the month although it had no numbers yet.
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.False(await CascadePendingAsync(app, s, periodKey).ConfigureAwait(true), "submit gate not released after the calculation");
        Assert.Equal(30m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));
    }

    private async Task<Created> NewVersionAsync(HttpClient client, Created source)
    {
        var version = await JsonAsync(
            await client.PostAsJsonAsync(
                new Uri($"/api/v1/methodologies/{source.MethodologyId}/versions", UriKind.Relative),
                new { versionNumber = "2.0", copyFromVersionId = (int?)source.VersionId, level = "Configuration", engine = "Script" }).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        return source with { VersionId = version.GetProperty("id").GetInt32() };
    }

    private static async Task<bool> CascadePendingAsync(EcrApiFactory app, Stand s, int periodKey)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISourceCascadePendingGate>()
            .IsPendingAsync(s.Document.DocumentId, periodKey, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<int> RunsAsync(Stand s, int periodKey)
    {
        await using var db = s.Builder.CreateContext();
        return await db.CalculationRuns.AsNoTracking()
            .CountAsync(r => r.PeriodKey == periodKey && (r.DocumentId == s.Document.DocumentId || r.DocumentId == null)
                             && r.ProjectId == s.Document.ProjectId).ConfigureAwait(false);
    }
}
