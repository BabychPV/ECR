using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-list-issue-after-failed-recalc: a document is checked while its recalculation waits, and then the recalculation really fails. The
/// document list never shows an exact number of issues that is smaller than the Issues panel.
/// </summary>
public sealed partial class SourceDocumentDependentsAcceptanceTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-list-issue-after-failed-recalc")]
    public async Task Recalculation_that_fails_after_the_check_leaves_no_wrong_exact_number_in_the_list()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var failing = new FailingStep(s.Consumer.DocumentId);
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.AddScoped<ICalculationRunner>(sp => new FailingRunner(
                sp.GetRequiredService<Ecr.Calculations.CalculationOrchestrator>(), failing)),
        };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);

        // The document is calculated and checked: the number of the list is exact.
        await PatchAsync(app, client, s, 0.81m).ConfigureAwait(true);
        await ExpectConsumerAsync(app, s, 0.81m).ConfigureAwait(true);
        await NoJobIsLeftAsync(s, app).ConfigureAwait(true);
        await CheckAsync(app, client, s).ConfigureAwait(true);
        var before = await ListedAsync(app, client, s).ConfigureAwait(true);
        Assert.False(before.AtLeast);

        // The source changes; the document is checked while its recalculation runs; then the recalculation fails.
        failing.Arm();
        try
        {
            await PatchAsync(app, client, s, 0.95m).ConfigureAwait(true);
            await failing.Started.WaitAsync(Deadline).ConfigureAwait(true);
            await CheckAsync(app, client, s).ConfigureAwait(true);
        }
        finally
        {
            failing.Fail();
        }

        await NoJobIsLeftAsync(s, app).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var prefix = $"IRecalculationJob~doc{s.Consumer.DocumentId}-";
            Assert.True(
                await db.JobProgresses.AsNoTracking().AnyAsync(j => j.JobId.StartsWith(prefix) && j.State == "Failed").ConfigureAwait(true),
                "The recalculation of the document did not fail.");
        }

        Assert.Contains(ISourceIssueReader.SourceChangedAfterCalculation, await PanelAsync(app, client, s).ConfigureAwait(true));
        var after = await ListedAsync(app, client, s).ConfigureAwait(true);
        Assert.True(
            after.AtLeast || after.Issues > before.Issues,
            $"The panel shows one issue more, the list still says exactly {after.Issues}.");

        // A recalculation that succeeds and a new check: the number is exact again.
        failing.Disarm();
        await PatchAsync(app, client, s, 0.96m).ConfigureAwait(true);
        await ExpectConsumerAsync(app, s, 0.96m).ConfigureAwait(true);
        await NoJobIsLeftAsync(s, app).ConfigureAwait(true);
        await CheckAsync(app, client, s).ConfigureAwait(true);
        Assert.Equal(before, await ListedAsync(app, client, s).ConfigureAwait(true));
    }

    private static async Task CheckAsync(EcrApiFactory app, HttpClient client, Scenario s)
        => await ExpectAsync(
                app, HttpStatusCode.OK,
                client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Consumer.DocumentId}/validate", UriKind.Relative), new { periodKey = PeriodKeyValue }))
            .ConfigureAwait(false);

    /// <summary>Kinds of the source problems in the Issues panel.</summary>
    private static async Task<List<string?>> PanelAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        using var panel = JsonDocument.Parse(await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Consumer.DocumentId}/calculation-issues?periodKey={PeriodKeyValue}", UriKind.Relative)))
            .ConfigureAwait(false));
        return panel.RootElement.TryGetProperty("sourceIssues", out var issues) && issues.ValueKind == JsonValueKind.Array
            ? [.. issues.EnumerateArray().Select(i => i.GetProperty("kind").GetString())]
            : [];
    }

    /// <summary>What the row of the document in the list says.</summary>
    private static async Task<(int Issues, bool AtLeast)> ListedAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        using var list = JsonDocument.Parse(await ExpectAsync(
                app, HttpStatusCode.OK,
                client.GetAsync(new Uri(
                    $"/api/v1/documents?limit=200&projectId={s.Source.ProjectId}&periodKey={PeriodKeyValue}", UriKind.Relative)))
            .ConfigureAwait(false));
        var row = list.RootElement.GetProperty("items").EnumerateArray().Single(d => d.GetProperty("id").GetInt64() == s.Consumer.DocumentId);
        return (row.GetProperty("errorCount").GetInt32() + row.GetProperty("warningCount").GetInt32(),
            row.TryGetProperty("issuesAtLeast", out var atLeast) && atLeast.ValueKind == JsonValueKind.True);
    }

    /// <summary>Waits until nothing of this test is queued or runs.</summary>
    private static async Task NoJobIsLeftAsync(Scenario s, EcrApiFactory app)
    {
        var until = DateTime.UtcNow + Deadline;
        var quiet = 0;
        List<string> left = [];
        string[] marks =
        [
            $"doc{s.Consumer.DocumentId}-", $"doc{s.Source.DocumentId}-",
            RegistryImpactRecalculationTarget.ForDirectSourceChange(s.SourceTemplateId, Year, Month, s.Source.ProjectId),
        ];
        while (DateTime.UtcNow < until)
        {
            await using (var db = s.Builder.CreateContext())
            {
                left = [.. (await db.JobProgresses.AsNoTracking()
                        .Where(j => j.State != "Succeeded" && j.State != "Failed" && j.State != "Cancelled")
                        .Select(j => (j.TargetKey ?? j.JobId) + " " + j.State)
                        .ToListAsync().ConfigureAwait(false))
                    .Where(j => marks.Any(m => j.Contains(m, StringComparison.Ordinal)))];
            }

            // A finished job may queue the next one: the queue has to be empty for a while.
            quiet = left.Count == 0 ? quiet + 1 : 0;
            if (quiet == 4)
            {
                return;
            }

            await Task.Delay(250).ConfigureAwait(false);
        }

        Assert.Fail($"Jobs are left: {string.Join(", ", left)}\n{app.ErrorsText}");
    }

    /// <summary>When armed, a calculation of the document waits and then fails.</summary>
    private sealed class FailingStep(long documentId)
    {
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource fail = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool armed;

        public Task Started => started.Task;

        public void Arm() => armed = true;

        public void Disarm() => armed = false;

        public void Fail() => fail.TrySetResult();

        public async Task PassAsync(long document, CancellationToken ct)
        {
            if (!armed || document != documentId)
            {
                return;
            }

            started.TrySetResult();
            await fail.Task.WaitAsync(ct).ConfigureAwait(false);

            // A verdict about the data: the queue does not try it again.
            throw new BusinessRuleException(ErrorCodes.RequestInvalid, "injected: the calculation of the document fails");
        }
    }

    private sealed class FailingRunner(ICalculationRunner inner, FailingStep step) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings,
            IJobProgress progress, CancellationToken ct)
        {
            await step.PassAsync(documentId, ct).ConfigureAwait(false);
            return await inner.RunAsync(calculationRunId, documentId, periodKey, bindings, progress, ct).ConfigureAwait(false);
        }
    }
}
