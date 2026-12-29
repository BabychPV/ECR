using Ecr.Application.Calculations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Whoever waits for the jobs of a document does not wait for the publication of somebody else.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// A test before has ended while its host was dispatching a publication: the claim of that host holds the intent for two minutes yet
    /// (<c>RecalcOutbox.Lease</c>). It is of another methodology, and the document of this test has nothing to wait for.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_wait_for_the_jobs_of_a_document_does_not_wait_for_a_publication_of_another_methodology()
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = AppWithoutAutomaticRecalculation();
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        var key = "version" + (int.MaxValue - 7).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, ClaimedUntil, Attempts)
            VALUES ({RecalcIntents.MethodologyPublished}, {key}, N'[]', {now}, {now}, {now.AddHours(1)}, 1)
            """).ConfigureAwait(true);
        try
        {
            await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);

            // The wait is over while the other publication still waits.
            Assert.True(await db.RecalcOutbox.AnyAsync(i => i.DedupKey == key && i.DispatchedAt == null).ConfigureAwait(true));
        }
        finally
        {
            await db.RecalcOutbox.Where(i => i.DedupKey == key).ExecuteDeleteAsync().ConfigureAwait(true);
        }
    }
}
