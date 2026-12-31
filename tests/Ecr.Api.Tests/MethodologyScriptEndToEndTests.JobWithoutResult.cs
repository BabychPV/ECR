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
    /// <returns>The month after the recalculation ended so, and after the next one (<see cref="EndAndSeeAsync"/>).</returns>
    /// <param name="end">How the recalculation ends.</param>
    /// <param name="directly">The methodology reads the header itself, no formula of the template between.</param>
    internal async Task<(MonthSeen Ended, MonthSeen Calculated)> HeaderChangeAsync(JobEnd end, bool directly = false)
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

        var m = await CreateScriptVersionAsync(u.Author, directly ? "HD" : "H").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {s.TableCode};\noutput OUT_A : t = {(directly ? $"header.{header}" : $"row.{formula}")} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [(formula, 5m)], expected: """{"OUT_A":10}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(["OUT_A 10, Stale = False"], await ShownAsync(u.Worker, s).ConfigureAwait(true));

        ending.Arm(end);
        await PatchHeaderAsync(app, u.Worker, s, header, "7").ConfigureAwait(true);
        return await EndAndSeeAsync(app, u.Worker, s, ending, end, $"version{m.VersionId}").ConfigureAwait(true);
    }

    /// <summary>
    /// The process is stopped in order while the job of the header change runs. The next one has the work: the month is held until it is done
    /// and then goes with the new number, nobody asks for anything.
    /// </summary>
    /// <returns>
    /// Whether the month was held right after the start, the answer of that moment, and what the month shows when it is submitted at last
    /// (nothing, if it was not held).
    /// </returns>
    internal async Task<(bool Held, string Answer, List<string> Shown)> HeaderChangeLeftToTheNextProcessAsync(ITestOutputHelper output)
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
        var answer = $"{(int)status} {body}\n{waiting}";
        output.WriteLine($"right after the start: {answer}");
        if (status != HttpStatusCode.UnprocessableEntity || !body.Contains(SourceCascadePendingCheck.OwnRecalculationMessageKey, StringComparison.Ordinal))
        {
            return (false, answer, []);
        }

        var until = DateTime.UtcNow + (Deadline * 2); // What a stopping process leaves is taken after a minute (RecalcOutbox.CallerGrace).
        while (status != HttpStatusCode.NoContent)
        {
            Assert.True(DateTime.UtcNow < until, $"The month is held for ever: {(int)status} {body}\n{await WaitingAsync(s).ConfigureAwait(true)}\n{next.ErrorsText}");
            await Task.Delay(1000).ConfigureAwait(true);
            (status, body) = await SubmitAsync(submitter, s).ConfigureAwait(true);
        }

        output.WriteLine($"later: {(int)status}\n{await WaitingAsync(s).ConfigureAwait(true)}");
        return (true, answer, await ShownAsync(worker, s).ConfigureAwait(true));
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
    /// <returns>How many months are marked as out of date after the job, and the state of the calculation.</returns>
    internal async Task<(int Marked, string Status)> HeaderChangeWithoutBindingsAsync()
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
        return (status.GetProperty("staleMonths").GetArrayLength(), $"{status}\n{app.ErrorsText}");
    }

    /// <summary>A new version of the methodology is published over a calculated month.</summary>
    /// <returns>The month after the recalculation ended so, and after the next one (<see cref="EndAndSeeAsync"/>).</returns>
    internal async Task<(MonthSeen Ended, MonthSeen Calculated)> PublishedVersionAsync(JobEnd end)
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
        return await EndAndSeeAsync(app, u.Worker, s, ending, end, $"version{second.VersionId}").ConfigureAwait(true);
    }

    /// <summary>
    /// A template version that a calculated month already runs on is published with one more result column. Its methodology has not calculated the month: its
    /// only binding is switched off. So there is no number for the new column until a calculation succeeds.
    /// </summary>
    /// <returns>The month and the new column after the recalculation ended so, and after one that succeeded (the same, if the first did).</returns>
    internal async Task<(ColumnSeen Ended, ColumnSeen Calculated)> TemplateConnectionAsync(JobEnd end)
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
        return await SeeColumnAsync(app, u.Worker, submitter, s, end).ConfigureAwait(true);
    }

    /// <summary>
    /// The same publication, but the methodology has calculated the month, and a run keeps every result, also one without a column: the new column
    /// shows it at once. The mark is there all the same, until a calculation succeeds.
    /// </summary>
    /// <returns>The month and the new column after the recalculation failed, and after one that succeeded.</returns>
    internal async Task<(ColumnSeen Ended, ColumnSeen Calculated)> TemplateConnectionToStoredResultAsync()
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
        Assert.Equal(1, await StoredNumbersAsync(s, "OUT_B").ConfigureAwait(true));
        await BackToDraftAsync(s).ConfigureAwait(true);
        await AddCalculatedAsync(s, s.Document.TemplateVersionId, "OUT_B").ConfigureAwait(true);

        ending.Arm(JobEnd.FailsForGood);
        await PublishTemplateAsync(app, builder, s.Document.TemplateVersionId).ConfigureAwait(true);
        await EndJobsAsync(app, u.Worker, s, ending, JobEnd.FailsForGood).ConfigureAwait(true);

        var submitter = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);
        return await SeeColumnAsync(app, u.Worker, submitter, s, JobEnd.FailsForGood).ConfigureAwait(true);
    }

    /// <summary>The month and its new column OUT_B now, and after a calculation when the job gave no result.</summary>
    private async Task<(ColumnSeen Ended, ColumnSeen Calculated)> SeeColumnAsync(
        EcrApiFactory app, HttpClient worker, HttpClient submitter, Stand s, JobEnd end)
    {
        var ended = await NowAsync().ConfigureAwait(false);
        if (end == JobEnd.Succeeds || !ended.Month.IsRefusedAsOld)
        {
            return (ended, ended); // A month that was submitted is not calculated again.
        }

        await RecalculateAsync(app, worker, s).ConfigureAwait(false);
        return (ended, await NowAsync().ConfigureAwait(false));

        async Task<ColumnSeen> NowAsync()
        {
            var stored = await StoredNumbersAsync(s, "OUT_B").ConfigureAwait(false);
            var cell = await SliceValueAsync(worker, s, 0, "OUT_B").ConfigureAwait(false);
            var month = await SeeMonthAsync(app, worker, submitter, s).ConfigureAwait(false);
            await using var db = s.Builder.CreateContext();
            var marks = await db.Database.SqlQuery<int>(
                $"""
                SELECT COUNT(*) AS Value FROM aud.RowChange
                 WHERE DocumentId = {s.Document.DocumentId} AND Origin = {Ecr.Application.Documents.CellChangeOrigins.CalculationSettings}
                """).SingleAsync().ConfigureAwait(false);
            return new ColumnSeen(month, stored, cell, marks);
        }
    }

    /// <summary>Stored numbers of the output in the current run of the month.</summary>
    private static async Task<int> StoredNumbersAsync(Stand s, string output)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database.SqlQuery<int>(
            $"""
            SELECT COUNT(*) AS Value
              FROM calc.CalculationResult AS c
              JOIN calc.CalculationRun AS r ON r.Id = c.CalculationRunId AND r.PeriodKey = c.PeriodKey
             WHERE c.DocumentId = {s.Document.DocumentId} AND c.PeriodKey = {s.PeriodKey} AND c.OutputCode = {output} AND r.Status = N'Current'
            """).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>The job ends; a lost one takes its process along, and the next process answers.</summary>
    /// <returns>The month after that end, and after a calculation that succeeded (the same, if the job did or the month was not refused).</returns>
    private async Task<(MonthSeen Ended, MonthSeen Calculated)> EndAndSeeAsync(
        EcrApiFactory app, HttpClient worker, Stand s, JobEnding ending, JobEnd end, string? intent = null)
    {
        if (end != JobEnd.IsLost)
        {
            await EndJobsAsync(app, worker, s, ending, end).ConfigureAwait(false);
            return await SeeMonthsAsync(app, worker, s, end).ConfigureAwait(false);
        }

        await ending.LoseAsync(app, s.Builder.CreateContext, intent).ConfigureAwait(false);
        using var next = AppWith(ending);
        var user = await SignInAsync(next, ["Document.View", "Calculation.View"], s, GrantLevel.Write).ConfigureAwait(false);
        return await SeeMonthsAsync(next, user, s, end).ConfigureAwait(false);
    }

    private EcrApiFactory AppWith(JobEnding ending)
        => new(sql)
        {
            ExtraServices = services => services.AddScoped<ICalculationRunner>(sp => new JobEndingRunner(
                sp.GetRequiredService<Ecr.Calculations.CalculationOrchestrator>(),
                (documentId, _, ct) => ending.PassAsync(documentId, ct))),
        };

    /// <summary>The month now, and after the next calculation when the job gave no result.</summary>
    private async Task<(MonthSeen Ended, MonthSeen Calculated)> SeeMonthsAsync(EcrApiFactory app, HttpClient worker, Stand s, JobEnd end)
    {
        var submitter = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(false);
        var ended = await SeeMonthAsync(app, worker, submitter, s).ConfigureAwait(false);
        if (end == JobEnd.Succeeds || !ended.IsRefusedAsOld)
        {
            return (ended, ended); // A month that was submitted is not calculated again.
        }

        await RecalculateAsync(app, worker, s).ConfigureAwait(false);
        return (ended, await SeeMonthAsync(app, worker, submitter, s).ConfigureAwait(false));
    }

    /// <summary>Reads the results panel, then submits the month.</summary>
    private static async Task<MonthSeen> SeeMonthAsync(EcrApiFactory app, HttpClient worker, HttpClient submitter, Stand s)
    {
        var shown = await ShownAsync(worker, s).ConfigureAwait(false);
        var (status, body) = await SubmitAsync(submitter, s).ConfigureAwait(false);
        return new MonthSeen(status, body, shown, app.ErrorsText);
    }

    /// <summary>What a person sees of the month: the answer to the submit and the results panel before it.</summary>
    internal sealed record MonthSeen(HttpStatusCode Submitted, string Body, List<string> Shown, string Errors)
    {
        /// <summary>The submit is refused with the words about stale results, and every result is shown as stale.</summary>
        public bool IsRefusedAsOld
            => Submitted == HttpStatusCode.UnprocessableEntity
               && Body.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, StringComparison.Ordinal)
               && Shown.Count > 0 && Shown.TrueForAll(r => r.EndsWith("Stale = True", StringComparison.Ordinal));

        /// <inheritdoc />
        public override string ToString() => $"submitted with {(int)Submitted} {Body}; {string.Join("; ", Shown)}\n{Errors}";
    }

    /// <summary>The month and its new column: numbers stored for it, the number in the cell, marks the connection wrote.</summary>
    internal sealed record ColumnSeen(MonthSeen Month, int Stored, decimal? Cell, int Marks);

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
