using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>integ-recalc-self-heal AC-1 (A3): the range recalculation of a published methodology version, through HTTP.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The enqueue fails after the publish committed. With the outbox the request only plans the work, the dispatcher enqueues it
    /// and tries again within the bound; with the old after-commit path (<c>false</c>) the publisher sees the failure and nothing
    /// is ever enqueued again.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "integ-recalc-self-heal")]
    [Trait("AC", "AC-1")]
    public async Task Publish_recalculation_failing_after_commit_is_enqueued_again_only_with_the_outbox(bool outbox)
    {
        var s = await ArrangeAsync(209905, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            // The month has results (of an earlier calculation): a publish refreshes only calculated months.
            var run = new CalculationRun(s.Document.ProjectId, s.PeriodKey, null, DateTime.UtcNow, s.Document.DocumentId);
            run.Complete("Succeeded", DateTime.UtcNow, null, null);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var plan = new FailFirstEnqueue.Plan(typeof(IRecalculationJob), documentId: s.Document.DocumentId);
        using var app = new EcrApiFactory(sql) { ExtraServices = services => FailFirstEnqueue.Register(services, plan, outbox) };
        using (var scope = app.Services.CreateScope())
        {
            // Without the outbox nothing else may queue the work again either, or the second case would prove nothing.
            Assert.Equal(outbox, scope.ServiceProvider.GetService<IRecalcOutbox>() is not null);
            Assert.Equal(outbox, scope.ServiceProvider.GetService<Ecr.Infrastructure.Jobs.LostRecalculations>() is not null);
        }

        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var a = await CreateScriptVersionAsync(u.Author, "H").ConfigureAwait(true);
        await SaveTextAsync(u.Author, a, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, a, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);

        var published = await JsonAsync(
            await u.Publisher.PostAsJsonAsync(
                new Uri(Root(a) + "/publish", UriKind.Relative), new { changeReason = "self-heal", effectiveFrom = "2099-01-01" }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        var recalculation = published.GetProperty("recalculation");
        Assert.Equal(outbox ? 0 : 1, recalculation.GetProperty("failedPeriods").GetInt32());
        Assert.Equal(outbox ? 1 : 0, recalculation.GetProperty("queuedPeriods").GetInt32());

        await FailFirstEnqueue.AssertHealedAsync(plan, outbox).ConfigureAwait(true);
    }
}
