using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The change of the window has looked for months older than their methodologies and is not committed; the version is published from
    /// beginning to end; the change commits. The month must be calculated by a job or say that it is out of date.
    /// </summary>
    internal async Task PublishedBesideTheOpeningOfTheWindowAsync()
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        Func<Task>? publish = null;
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.AddScoped<IUnlockedMonthRecalculation>(sp => new PausedAfterComparison(
                ActivatorUtilities.CreateInstance<UnlockedMonthRecalculation>(sp),
                () => Interlocked.Exchange(ref publish, null)?.Invoke() ?? Task.CompletedTask)),
        };
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var m = await CreateScriptVersionAsync(u.Author, "W").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);
        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {s.Document.ProjectId};
                UPDATE doc.Project SET PeriodStart = '2024-01-01', PeriodEnd = '2024-12-31', WindowOffsetDays = 0 WHERE Id = {s.Document.ProjectId};
                """).ConfigureAwait(true);
        }

        var next = await NewVersionAsync(u.Author, m).ConfigureAwait(true);
        await SaveTextAsync(u.Author, next, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, next, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":30}""").ConfigureAwait(true);
        var published = HttpStatusCode.Unused;
        publish = async () =>
        {
            using var answer = await u.Publisher.PostAsJsonAsync(
                new Uri(Root(next) + "/publish", UriKind.Relative), new { changeReason = "v2", effectiveFrom = "2099-02-01" }).ConfigureAwait(false);
            published = answer.StatusCode;
            await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(false);
        };

        using var admin = await SignInAsync(app, ["Document.View", "Project.Manage"], s, GrantLevel.Manage).ConfigureAwait(true);
        using var opened = await admin.PutAsJsonAsync(
            new Uri($"/api/v1/projects/{s.Document.ProjectId}/window", UriKind.Relative),
            new { offsetDays = ProjectWindowSettings.MaxOffsetDays, reason = "correction" }).ConfigureAwait(true);
        Assert.True(opened.IsSuccessStatusCode, await opened.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.True(published == HttpStatusCode.OK, $"Set-up: published beside the change of the window with {published}.\n{app.ErrorsText}");
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

        var result = Assert.Single(await ResultsAsync(u.Worker, s).ConfigureAwait(true));
        Assert.True(
            result.Value == 30m || result.Stale,
            $"The month is open, a newer version is in force, no job has calculated it and it is shown as up to date: {result}\n{app.ErrorsText}");
    }

    /// <summary>The real one; after the comparison of the months with the publications a step of the test follows, before the commit.</summary>
    /// <param name="inner">The real one.</param>
    /// <param name="after">The step.</param>
    private sealed class PausedAfterComparison(IUnlockedMonthRecalculation inner, Func<Task> after) : IUnlockedMonthRecalculation
    {
        public async Task<RecalcIntentRef?> MarkAsync(UnlockedMonths scope, CancellationToken ct)
        {
            var stored = await inner.MarkAsync(scope, ct).ConfigureAwait(false);
            await after().ConfigureAwait(false);
            return stored;
        }

        public Task MarkMigratedAsync(int projectId, IReadOnlyCollection<CalculationTarget>? changed, CancellationToken ct)
            => inner.MarkMigratedAsync(projectId, changed, ct);

        public Task EnqueueAsync(RecalcIntentRef? stored, CancellationToken ct) => inner.EnqueueAsync(stored, ct);
    }
}
