using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// A recalculation that was needed ends without a result: what the month shows and whether it can be submitted. The tests are in small
/// classes of their own (<see cref="HeaderChangeWithoutResultTests"/>, <see cref="PublishedVersionWithoutResultTests"/>), so that they
/// can be run without the other scenarios of this class.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>A value of the document header is read by a formula, the formula by a methodology; the header changes.</summary>
    internal async Task HeaderChangeAsync(JobEnd end)
    {
        const string header = "FACTOR";
        const string formula = "F_FACTOR";
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        await IncludeSheetAsync(s.Builder, s.Document).ConfigureAwait(true);
        await AddHeaderFormulaAsync(s, header, formula).ConfigureAwait(true);

        var ending = new JobEnding(s.Document.DocumentId);
        using var app = AppWith(ending);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        await PatchHeaderAsync(app, u.Worker, s, header, "5").ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

        var m = await CreateScriptVersionAsync(u.Author, "H").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {s.TableCode};\noutput OUT_A : t = row.{formula} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [(formula, 5m)], expected: """{"OUT_A":10}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(["OUT_A 10, Stale = False"], await ShownAsync(u.Worker, s).ConfigureAwait(true));

        ending.Arm(end);
        await PatchHeaderAsync(app, u.Worker, s, header, "7").ConfigureAwait(true);
        await EndAndCheckAsync(app, u.Worker, s, ending, end, "OUT_A 14, Stale = False", $"version{m.VersionId}").ConfigureAwait(true);
    }

    /// <summary>
    /// The process is stopped in order while the job of the header change runs. The next one has the work: the month is held until it is done
    /// and then goes with the new number, nobody asks for anything.
    /// </summary>
    internal async Task HeaderChangeLeftToTheNextProcessAsync(ITestOutputHelper output)
    {
        const string header = "FACTOR";
        const string formula = "F_FACTOR";
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        await IncludeSheetAsync(s.Builder, s.Document).ConfigureAwait(true);
        await AddHeaderFormulaAsync(s, header, formula).ConfigureAwait(true);
        var ending = new JobEnding(s.Document.DocumentId);
        await using (var app = AppWith(ending))
        {
            var u = await SignInAllAsync(app, s).ConfigureAwait(true);
            await PatchHeaderAsync(app, u.Worker, s, header, "5").ConfigureAwait(true);
            await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
            var m = await CreateScriptVersionAsync(u.Author, "L").ConfigureAwait(true);
            await SaveTextAsync(u.Author, m, $"rows from {s.TableCode};\noutput OUT_A : t = row.{formula} * 2;").ConfigureAwait(true);
            await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [(formula, 5m)], expected: """{"OUT_A":10}""").ConfigureAwait(true);
            await PublishAsync(u.Publisher, m).ConfigureAwait(true);
            await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
            ending.Arm(JobEnd.IsCancelled);
            await PatchHeaderAsync(app, u.Worker, s, header, "7").ConfigureAwait(true);
            await ending.Reached.WaitAsync(Deadline).ConfigureAwait(true);
        }

        ending.Arm(JobEnd.Succeeds);
        using var next = AppWith(ending);
        var worker = await SignInAsync(next, ["Document.View", "Calculation.View"], s, GrantLevel.Write).ConfigureAwait(true);
        var submitter = await SignInAsync(next, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        var (status, body) = await SubmitAsync(submitter, s).ConfigureAwait(true);
        var waiting = await WaitingAsync(s).ConfigureAwait(true);
        output.WriteLine($"right after the start: {(int)status} {body}\n{waiting}");
        Assert.True(
            status == HttpStatusCode.UnprocessableEntity && body.Contains(SourceCascadePendingCheck.OwnRecalculationMessageKey, StringComparison.Ordinal),
            $"The month is not held for the recalculation left to this process: {(int)status} {body}\n{waiting}");

        var until = DateTime.UtcNow + (Deadline * 2); // What a stopping process leaves is taken after a minute (RecalcOutbox.CallerGrace).
        while (status != HttpStatusCode.NoContent)
        {
            Assert.True(DateTime.UtcNow < until, $"The month is held for ever: {(int)status} {body}\n{await WaitingAsync(s).ConfigureAwait(true)}\n{next.ErrorsText}");
            await Task.Delay(1000).ConfigureAwait(true);
            (status, body) = await SubmitAsync(submitter, s).ConfigureAwait(true);
        }

        output.WriteLine($"later: {(int)status}\n{await WaitingAsync(s).ConfigureAwait(true)}");
        Assert.Equal(["OUT_A 14, Stale = False"], await ShownAsync(worker, s).ConfigureAwait(true));
    }

    /// <summary>Jobs of the document and the stored intents that become jobs.</summary>
    private static async Task<string> WaitingAsync(Stand s)
    {
        var jobs = await JobsAsync(s).ConfigureAwait(false);
        var named = $"\"documentId\":{s.Document.DocumentId.ToString(CultureInfo.InvariantCulture)},";
        await using var db = s.Builder.CreateContext();
        var intents = await db.RecalcOutbox.AsNoTracking()
            .Where(i => i.DispatchedAt == null && i.PayloadJson.Contains(named)).Select(i => i.Kind + " " + i.DedupKey).ToListAsync().ConfigureAwait(false);
        return $"jobs: {string.Join(", ", jobs)}; intents: {string.Join(", ", intents)}";
    }

    /// <summary>The bindings of the calculated table are switched off, then the header changes and its job succeeds.</summary>
    internal async Task HeaderChangeWithoutBindingsAsync()
    {
        const string header = "FACTOR";
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        await IncludeSheetAsync(s.Builder, s.Document).ConfigureAwait(true);
        await AddHeaderFormulaAsync(s, header, "F_FACTOR").ConfigureAwait(true);
        using var app = AppWith(new JobEnding(s.Document.DocumentId));
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "N").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(["OUT_A 20, Stale = False"], await ShownAsync(u.Worker, s).ConfigureAwait(true));

        await using (var db = s.Builder.CreateContext())
        {
            Assert.True(
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE TableDefId = {s.Document.TableDefId}").ConfigureAwait(true) > 0,
                "Set-up: the table has no binding.");
        }

        await PatchHeaderAsync(app, u.Worker, s, header, "7").ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

        await using var after = s.Builder.CreateContext();
        Assert.Equal(1, await after.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS Value FROM aud.RowChange WHERE DocumentId = {s.Document.DocumentId} AND Origin = N'HeaderChanged'").SingleAsync().ConfigureAwait(true));
        var status = await JsonAsync(
            await u.Worker.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/calc-status?periodKey={s.PeriodKey}", UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        Assert.True(status.GetProperty("staleMonths").GetArrayLength() == 0, $"The mark stayed: {status}\n{app.ErrorsText}");
    }

    /// <summary>A new version of the methodology is published over a calculated month.</summary>
    internal async Task PublishedVersionAsync(JobEnd end)
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        await IncludeSheetAsync(s.Builder, s.Document).ConfigureAwait(true);

        var ending = new JobEnding(s.Document.DocumentId);
        using var app = AppWith(ending);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var first = await CreateScriptVersionAsync(u.Author, "V").ConfigureAwait(true);
        await SaveTextAsync(u.Author, first, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, first, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, first).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(["OUT_A 20, Stale = False"], await ShownAsync(u.Worker, s).ConfigureAwait(true));

        var second = await NewVersionAsync(u.Author, first).ConfigureAwait(true);
        await SaveTextAsync(u.Author, second, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, second, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":30}""").ConfigureAwait(true);
        ending.Arm(end);
        await JsonAsync(
            await u.Publisher.PostAsJsonAsync(
                new Uri(Root(second) + "/publish", UriKind.Relative), new { changeReason = "v2", effectiveFrom = "2099-02-01" }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        await EndAndCheckAsync(app, u.Worker, s, ending, end, "OUT_A 30, Stale = False", $"version{second.VersionId}").ConfigureAwait(true);
    }

    /// <summary>
    /// A template version that a calculated month already runs on is published with one more result column. Its methodology has not calculated the month: its
    /// only binding is switched off. So there is no number for the new column until a calculation succeeds.
    /// </summary>
    internal async Task TemplateConnectionAsync(JobEnd end)
    {
        var s = await ArrangeAsync(209911, ["OUT_A", "OUT_C"], [("gas", 10m)]).ConfigureAwait(true);
        await IncludeSheetAsync(s.Builder, s.Document).ConfigureAwait(true);
        var ending = new JobEnding(s.Document.DocumentId);
        using var app = AppWith(ending);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        var idle = await PublishedAsync(u, s, "TF", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE MethodologyId = {idle.MethodologyId}").ConfigureAwait(true));
        }

        await PublishedAsync(u, s, "TG", ["OUT_C"]).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(["OUT_C 20, Stale = False"], await ShownAsync(u.Worker, s).ConfigureAwait(true));
        await BackToDraftAsync(s).ConfigureAwait(true);
        await AddCalculatedAsync(s, s.Document.TemplateVersionId, "OUT_B").ConfigureAwait(true);

        ending.Arm(end);
        await PublishTemplateAsync(app, builder, s.Document.TemplateVersionId).ConfigureAwait(true);
        Assert.Contains((await BindingsOfVersionAsync(s, s.Document.TemplateVersionId).ConfigureAwait(true)), b => b.Column == "OUT_B" && b.IsActive);
        await EndJobsAsync(app, u.Worker, s, ending, end).ConfigureAwait(true);

        var submitter = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        if (end != JobEnd.Succeeds)
        {
            Assert.Equal((0, 1), await StoredAsync(s, "OUT_B").ConfigureAwait(true));
            Assert.Null(await SliceValueAsync(u.Worker, s, 0, "OUT_B").ConfigureAwait(true));
            await RefusedAsStaleAsync(u.Worker, submitter, s, $"The recalculation after the connection ended with {end}, OUT_B is empty").ConfigureAwait(true);
            await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        }

        Assert.Contains("OUT_B 30, Stale = False", await ShownAsync(u.Worker, s).ConfigureAwait(true));
        await IsNewAndSubmittedAsync(app, u.Worker, submitter, s).ConfigureAwait(true);
    }

    /// <summary>
    /// The same publication, but the methodology has calculated the month, and a run keeps every result, also one without a column: the new column
    /// shows it at once. The mark is there all the same, until a calculation succeeds.
    /// </summary>
    internal async Task TemplateConnectionToStoredResultAsync()
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        await IncludeSheetAsync(s.Builder, s.Document).ConfigureAwait(true);
        var ending = new JobEnding(s.Document.DocumentId);
        using var app = AppWith(ending);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var builder = await TemplateAuthorAsync(app, s).ConfigureAwait(true);
        await PublishedAsync(u, s, "TF", ["OUT_A", "OUT_B"]).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal((1, 0), await StoredAsync(s, "OUT_B").ConfigureAwait(true));
        await BackToDraftAsync(s).ConfigureAwait(true);
        await AddCalculatedAsync(s, s.Document.TemplateVersionId, "OUT_B").ConfigureAwait(true);

        ending.Arm(JobEnd.FailsForGood);
        await PublishTemplateAsync(app, builder, s.Document.TemplateVersionId).ConfigureAwait(true);
        await EndJobsAsync(app, u.Worker, s, ending, JobEnd.FailsForGood).ConfigureAwait(true);

        var submitter = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        Assert.Equal((1, 1), await StoredAsync(s, "OUT_B").ConfigureAwait(true));
        Assert.Equal(30m, await SliceValueAsync(u.Worker, s, 0, "OUT_B").ConfigureAwait(true));
        await RefusedAsStaleAsync(u.Worker, submitter, s, "The month is not calculated since OUT_B is connected").ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await IsNewAndSubmittedAsync(app, u.Worker, submitter, s).ConfigureAwait(true);
    }

    /// <summary>The month is shown as out of date and is not submitted.</summary>
    private static async Task RefusedAsStaleAsync(HttpClient worker, HttpClient submitter, Stand s, string what)
    {
        var old = await ShownAsync(worker, s).ConfigureAwait(false);
        var (refused, why) = await SubmitAsync(submitter, s).ConfigureAwait(false);
        Assert.True(
            refused == HttpStatusCode.UnprocessableEntity
                && why.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, StringComparison.Ordinal)
                && old.Count > 0 && old.TrueForAll(r => r.EndsWith("Stale = True", StringComparison.Ordinal)),
            $"{what}: submitted with {(int)refused} {why}; {string.Join("; ", old)}");
    }

    private static async Task IsNewAndSubmittedAsync(EcrApiFactory app, HttpClient worker, HttpClient submitter, Stand s)
    {
        var shown = await ShownAsync(worker, s).ConfigureAwait(false);
        Assert.True(shown.TrueForAll(r => r.EndsWith("Stale = False", StringComparison.Ordinal)), $"The mark stayed: {string.Join("; ", shown)}");
        Assert.Equal(30m, await SliceValueAsync(worker, s, 0, "OUT_B").ConfigureAwait(false));
        var (status, body) = await SubmitAsync(submitter, s).ConfigureAwait(false);
        Assert.True(status == HttpStatusCode.NoContent, $"After a calculation that succeeded: submitted with {(int)status} {body}\n{app.ErrorsText}");
    }

    /// <summary>Stored numbers of the output in the current run of the month, and the marks a connection has written for the document.</summary>
    private static async Task<(int Numbers, int Marks)> StoredAsync(Stand s, string output)
    {
        await using var db = s.Builder.CreateContext();
        var numbers = await db.Database.SqlQuery<int>(
            $"""
            SELECT COUNT(*) AS Value
              FROM calc.CalculationResult AS c
              JOIN calc.CalculationRun AS r ON r.Id = c.CalculationRunId AND r.PeriodKey = c.PeriodKey
             WHERE c.DocumentId = {s.Document.DocumentId} AND c.PeriodKey = {s.PeriodKey} AND c.OutputCode = {output} AND r.Status = N'Current'
            """).SingleAsync().ConfigureAwait(false);
        var marks = await db.Database.SqlQuery<int>(
            $"""
            SELECT COUNT(*) AS Value FROM aud.RowChange
             WHERE DocumentId = {s.Document.DocumentId} AND Origin = {Ecr.Application.Documents.CellChangeOrigins.CalculationSettings}
            """).SingleAsync().ConfigureAwait(false);
        return (numbers, marks);
    }

    /// <summary>The job ends; a lost one takes its process along, and the next process answers.</summary>
    private async Task EndAndCheckAsync(EcrApiFactory app, HttpClient worker, Stand s, JobEnding ending, JobEnd end, string calculated, string? intent = null)
    {
        if (end != JobEnd.IsLost)
        {
            await EndJobsAsync(app, worker, s, ending, end).ConfigureAwait(false);
            await MonthTellsTheTruthAsync(app, worker, s, end, calculated).ConfigureAwait(false);
            return;
        }

        await ending.LoseAsync(app, s.Builder.CreateContext, intent).ConfigureAwait(false);
        using var next = AppWith(ending);
        var user = await SignInAsync(next, ["Document.View", "Calculation.View"], s, GrantLevel.Write).ConfigureAwait(false);
        await MonthTellsTheTruthAsync(next, user, s, end, calculated).ConfigureAwait(false);
    }

    private EcrApiFactory AppWith(JobEnding ending)
        => new(sql)
        {
            ExtraServices = services => services.AddScoped<ICalculationRunner>(sp => new JobEndingRunner(
                sp.GetRequiredService<Ecr.Calculations.CalculationOrchestrator>(),
                (documentId, _, ct) => ending.PassAsync(documentId, ct))),
        };

    /// <summary>
    /// The old number is never presented as the present one: either the month has the new number, or its results are stale and the submit is
    /// refused with the words about stale results. The next calculation that succeeds takes the mark away, and the month is submitted.
    /// </summary>
    private async Task MonthTellsTheTruthAsync(EcrApiFactory app, HttpClient worker, Stand s, JobEnd end, string calculated)
    {
        var shown = await ShownAsync(worker, s).ConfigureAwait(false);
        var submitter = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(false);
        var (status, body) = await SubmitAsync(submitter, s).ConfigureAwait(false);
        var facts = $"submitted with {(int)status} {body}; {string.Join("; ", shown)}";
        if (end == JobEnd.Succeeds)
        {
            Assert.True(status == HttpStatusCode.NoContent && shown.Count == 1 && shown[0] == calculated, $"Set-up: expected {calculated}: {facts}");
            return;
        }

        Assert.True(
            status == HttpStatusCode.UnprocessableEntity
                && body.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, StringComparison.Ordinal)
                && shown.Count > 0 && shown.TrueForAll(r => r.EndsWith("Stale = True", StringComparison.Ordinal)),
            $"The recalculation of the month ended with {end}, the month keeps the old number: {facts}");

        await RecalculateAsync(app, worker, s).ConfigureAwait(false);
        shown = await ShownAsync(worker, s).ConfigureAwait(false);
        (status, body) = await SubmitAsync(submitter, s).ConfigureAwait(false);
        Assert.True(
            status == HttpStatusCode.NoContent && shown.Count == 1 && shown[0] == calculated,
            $"After a calculation that succeeded, expected {calculated}: submitted with {(int)status} {body}; {string.Join("; ", shown)}");
    }

    /// <summary>What the results panel says about the month.</summary>
    private static async Task<List<string>> ShownAsync(HttpClient client, Stand s)
        => [.. (await ResultsAsync(client, s).ConfigureAwait(false))
            .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Output} {r.Value:0.####}, Stale = {r.Stale}"))];

    /// <summary>Lets the jobs of the document end as the case wants; the test does not go on until the queue says so.</summary>
    private async Task EndJobsAsync(EcrApiFactory app, HttpClient worker, Stand s, JobEnding ending, JobEnd end)
    {
        if (end != JobEnd.Succeeds)
        {
            await ending.Reached.WaitAsync(Deadline).ConfigureAwait(false);
        }

        if (end == JobEnd.IsCancelled)
        {
            var administrator = await SignInAsync(app, ["Document.View", "System.RunJob"], s, GrantLevel.Read).ConfigureAwait(false);
            await CancelJobsAsync(app, administrator, s).ConfigureAwait(false);
        }

        await DrainDocumentJobsAsync(app, worker, s).ConfigureAwait(false);
        ending.Arm(JobEnd.Succeeds);
        if (end != JobEnd.Succeeds)
        {
            var state = end == JobEnd.IsCancelled ? "Cancelled" : "Failed";
            var states = (await JobsAsync(s).ConfigureAwait(false)).ConvertAll(j => j.State);
            Assert.True(states.Contains(state), $"Set-up: no recalculation of the document is {state}: {string.Join(", ", states)}\n{app.ErrorsText}");
        }
    }

    /// <summary>The button "Cancel" on every live job of the document.</summary>
    private static async Task CancelJobsAsync(EcrApiFactory app, HttpClient administrator, Stand s)
    {
        var until = DateTime.UtcNow + Deadline;
        while (true)
        {
            var live = (await JobsAsync(s).ConfigureAwait(false)).FindAll(j => j.State is "Queued" or "Running");
            if (live.Count == 0)
            {
                return;
            }

            foreach (var (jobId, _) in live)
            {
                using var answer = await administrator.PostAsync(
                    new Uri($"/api/v1/jobs/{Uri.EscapeDataString(jobId)}/cancel", UriKind.Relative), content: null).ConfigureAwait(false);

                // 409: it ended between the reading and the click.
                Assert.True(
                    answer.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.Conflict,
                    $"Cancel {jobId}: {(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync().ConfigureAwait(false)}");
            }

            Assert.True(DateTime.UtcNow < until, $"Jobs were not cancelled: {string.Join(", ", live)}\n{app.ErrorsText}");
            await Task.Delay(300).ConfigureAwait(false);
        }
    }

    private static async Task<List<(string JobId, string State)>> JobsAsync(Stand s)
    {
        var prefix = $"IRecalculationJob~doc{s.Document.DocumentId.ToString(CultureInfo.InvariantCulture)}-";
        await using var db = s.Builder.CreateContext();
        var rows = await db.JobProgresses.AsNoTracking()
            .Where(p => p.JobId.StartsWith(prefix) || p.TargetKey!.StartsWith(prefix))
            .Select(p => new { p.JobId, p.State })
            .ToListAsync().ConfigureAwait(false);
        return rows.ConvertAll(r => (r.JobId, r.State));
    }

    private static async Task PatchHeaderAsync(EcrApiFactory app, HttpClient client, Stand s, string code, string value)
    {
        var uri = new Uri($"/api/v1/documents/{s.Document.DocumentId}/header", UriKind.Relative);
        var before = await JsonAsync(await client.GetAsync(uri).ConfigureAwait(false), HttpStatusCode.OK).ConfigureAwait(false);
        var after = await JsonAsync(
            await client.PatchAsJsonAsync(
                uri,
                new
                {
                    fields = new[] { new { code, value = (object?)value, isEmpty = false } },
                    baseVersion = before.GetProperty("version").GetString(),
                }).ConfigureAwait(false),
            HttpStatusCode.OK).ConfigureAwait(false);
        Assert.True(
            after.GetProperty("recalculationJobs").GetArrayLength() == 1,
            $"Set-up: the change of the header queues one recalculation of the open month: {after}\n{app.ErrorsText}");
    }

    /// <summary>A number in the header of the document and a formula column that shows it.</summary>
    private static async Task AddHeaderFormulaAsync(Stand s, string headerCode, string columnCode)
    {
        var versionId = s.Document.TemplateVersionId;
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {versionId}").ConfigureAwait(false);
        db.HeaderFieldDefs.Add(new HeaderFieldDef(versionId, EcrCode.Create(headerCode), Name(headerCode), 0, CellDataType.Decimal));
        var column = new ColumnDef(s.Document.TableDefId, EcrCode.Create(columnCode), Name(columnCode), 30, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var formula = new FormulaDef(s.Document.TableDefId, FormulaScope.Column, $"HDR.{headerCode}", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Published} WHERE Id = {versionId}").ConfigureAwait(false);
    }
}
