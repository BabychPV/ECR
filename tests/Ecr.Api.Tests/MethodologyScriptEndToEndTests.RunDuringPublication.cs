using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The marks of the publication are written and it is not committed yet; the button "Recalculate" is pressed and its run writes its row.
    /// Then the publication commits and the run reads. Every later calculation of the document fails, so that nothing but the publication
    /// itself decides whether the month is marked.
    /// </summary>
    internal async Task RunThatReadThePublishedVersionAsync()
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        await IncludeSheetAsync(s.Builder, s.Document).ConfigureAwait(true);
        var (armed, calculations) = (false, 0);
        HttpClient? worker = null;
        string? jobId = null;
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services =>
            {
                services.AddScoped<ICalculationRunner>(sp => new JobEndingRunner(
                    sp.GetRequiredService<Ecr.Calculations.CalculationOrchestrator>(),
                    (documentId, _, _) => Volatile.Read(ref armed) && documentId == s.Document.DocumentId && Interlocked.Increment(ref calculations) > 1
                        ? throw new BusinessRuleException(ErrorCodes.RequestInvalid, "injected: only the first calculation succeeds")
                        : Task.CompletedTask));
                services.AddScoped<IBindingMonthStore>(sp => new PausedAfterMarks(
                    ActivatorUtilities.CreateInstance<BindingMonthStore>(sp),
                    async () =>
                    {
                        if (Volatile.Read(ref armed) && jobId is null)
                        {
                            jobId = await StartRunAsync(worker!, s).ConfigureAwait(false);
                        }
                    }));
            },
        };
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        worker = u.Worker;
        var first = await CreateScriptVersionAsync(u.Author, "R").ConfigureAwait(true);
        await SaveTextAsync(u.Author, first, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, first, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, first).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(["OUT_A 20, Stale = False"], await ShownAsync(u.Worker, s).ConfigureAwait(true));

        var second = await NewVersionAsync(u.Author, first).ConfigureAwait(true);
        await SaveTextAsync(u.Author, second, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, second, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":30}""").ConfigureAwait(true);
        Volatile.Write(ref armed, true);
        await JsonAsync(
            await u.Publisher.PostAsJsonAsync(
                new Uri(Root(second) + "/publish", UriKind.Relative), new { changeReason = "v2", effectiveFrom = "2099-02-01" }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        Assert.True(jobId is not null, $"Set-up: the publication marked nothing.\n{app.ErrorsText}");
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

        var shown = await ShownAsync(u.Worker, s).ConfigureAwait(true);
        var facts = $"{string.Join("; ", shown)}; {await MarksAndRunsAsync(s, jobId!).ConfigureAwait(true)}";
        Assert.True(
            shown.Count == 1 && shown[0].StartsWith("OUT_A 30,", StringComparison.Ordinal),
            $"Set-up: the run of the button has not read the new version: {facts}\n{app.ErrorsText}");
        Assert.True(
            shown[0].EndsWith("Stale = False", StringComparison.Ordinal),
            $"The run read the new version, its month is marked after it all the same: {facts}");
    }

    /// <summary>Presses "Recalculate" and waits until the run has written its row: from then on it waits for the journal of its document.</summary>
    private static async Task<string> StartRunAsync(HttpClient client, Stand s)
    {
        var before = await LastRunAsync(s).ConfigureAwait(false);
        var accepted = await JsonAsync(
            await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Document.DocumentId}/recalculate", UriKind.Relative),
                new { periodKey = s.PeriodKey.ToString(CultureInfo.InvariantCulture) }).ConfigureAwait(false),
            HttpStatusCode.Accepted).ConfigureAwait(false);
        var until = DateTime.UtcNow + Deadline;
        while (await LastRunAsync(s).ConfigureAwait(false) == before)
        {
            Assert.True(DateTime.UtcNow < until, "Set-up: the run has not started during the publication.");
            await Task.Delay(20).ConfigureAwait(false);
        }

        return accepted.GetProperty("jobId").GetString()!;
    }

    private static async Task<string> MarksAndRunsAsync(Stand s, string jobId)
    {
        await using var db = s.Builder.CreateContext();
        var marks = await db.Database.SqlQuery<string>(
                $"""
                SELECT CONVERT(nvarchar(30), ChangedAt, 126) AS Value FROM aud.RowChange
                 WHERE DocumentId = {s.Document.DocumentId} AND Origin = {CellChangeOrigins.MethodologyPublished}
                """)
            .ToListAsync().ConfigureAwait(false);
        var runs = await db.CalculationRuns.AsNoTracking().Where(r => r.DocumentId == s.Document.DocumentId).OrderBy(r => r.Id)
            .Select(r => new { r.Status, r.StartedAt }).ToListAsync().ConfigureAwait(false);
        var job = await db.JobProgresses.AsNoTracking().Where(j => j.JobId == jobId).Select(j => j.State).SingleOrDefaultAsync().ConfigureAwait(false);
        return $"marks of the publication: {string.Join(", ", marks)}; the job of the button: {job}; runs: "
            + string.Join(", ", runs.Select(r => $"{r.Status} {r.StartedAt.ToString("O", CultureInfo.InvariantCulture)}"));
    }

    /// <summary>The real store; when the marks of a publication are written, a step of the test follows before the caller goes on.</summary>
    /// <param name="inner">The real one.</param>
    /// <param name="after">The step.</param>
    private sealed class PausedAfterMarks(IBindingMonthStore inner, Func<Task> after) : IBindingMonthStore
    {
        public async Task MarkPublishedAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
        {
            await inner.MarkPublishedAsync(tableDefIds, months, ct).ConfigureAwait(false);
            await after().ConfigureAwait(false);
        }

        public Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
            => inner.ListCalculatedAsync(tableDefIds, ct);

        public Task<IReadOnlyList<ApprovedSheetNumbers>> ListApprovedWithNumbersAsync(BindingNumbersQuestion change, CancellationToken ct)
            => inner.ListApprovedWithNumbersAsync(change, ct);

        public Task MarkAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
            => inner.MarkAsync(tableDefIds, months, ct);

        public Task<IReadOnlyList<SubmittedSheetNumbers>> NoteSubmittedAsync(BindingNumbersQuestion change, DateTime now, CancellationToken ct)
            => inner.NoteSubmittedAsync(change, now, ct);

        public Task<bool> RunOverlapsAsync(IReadOnlyCollection<int> tableDefIds, DateTime since, bool alsoRunning, CancellationToken ct)
            => inner.RunOverlapsAsync(tableDefIds, since, alsoRunning, ct);
    }
}
