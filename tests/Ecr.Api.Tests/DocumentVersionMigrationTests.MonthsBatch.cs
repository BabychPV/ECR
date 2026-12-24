using System.Runtime.CompilerServices;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What the job of the project costs, after the commit that opened the months.</summary>
public sealed partial class DocumentVersionMigrationTests
{
    private static readonly AsyncLocal<StrongBox<bool>?> InMonthsJob = new();

    /// <summary>
    /// The job of the project sends the same number of commands for 2 and for 20 documents with two months each, and queues one job per
    /// document with exactly its months.
    /// </summary>
    /// <remarks>MUTATION: <c>RequestSourceCascadesAsync</c> asks document by document - red.</remarks>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-window-months-one-batch")]
    public async Task Job_of_the_project_costs_the_same_commands_for_2_and_for_20_documents()
    {
        var (two, twoDetail) = await MonthsJobCommandsAsync(documents: 2).ConfigureAwait(true);
        var (twenty, twentyDetail) = await MonthsJobCommandsAsync(documents: 20).ConfigureAwait(true);

        Assert.True(two == twenty, $"2 documents - {two} commands, 20 documents - {twenty}.\n{twoDetail}\n{twentyDetail}");
    }

    private async Task<(int Commands, string Detail)> MonthsJobCommandsAsync(int documents)
    {
        var (s, ids) = await ArrangeMigratedDocumentsAsync("window", documents).ConfigureAwait(false);
        int[] months = [s.Doc.PeriodKey.Value, s.Doc.PeriodKey.Value + 1];
        using var app = QueueHost(database: true);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(false);
        try
        {
            await OpenAsync(client, s, sheet: false).ConfigureAwait(false);
            var job = Assert.Single(await MonthsJobsAsync(s, live: true).ConfigureAwait(false));

            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => InMonthsJob.Value is { Value: true });
            var measured = new StrongBox<bool>(true);
            InMonthsJob.Value = measured;
            try
            {
                await RunMonthsJobAsync(app, job.Payload!).ConfigureAwait(false);
            }
            finally
            {
                measured.Value = false;
                InMonthsJob.Value = null;
            }

            counter.AssertObserved();
            var queued = await DocumentJobsAsync(ids).ConfigureAwait(false);
            Assert.Equal(ids.Order(), queued.Select(q => q.DocumentId!.Value).Order());
            Assert.All(queued, q => Assert.Equal(months, CascadePeriods(q.Payload!)));

            var seen = counter.Tally.Snapshot();
            return (seen.Total, seen.Format());
        }
        finally
        {
            await EndMonthsJobsAsync(s).ConfigureAwait(false);
            await EndDocumentJobsAsync(ids).ConfigureAwait(false);
        }
    }
}
