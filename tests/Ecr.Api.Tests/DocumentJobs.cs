// tests/Ecr.Api.Tests/DocumentJobs.cs
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Waits for the jobs of documents.</summary>
/// <remarks>
/// A number on the page does not say that the calculation is over: a job shows its numbers before it ends. A job asks for the next one before it
/// ends, so nothing comes after the moment when none is open.
/// </remarks>
internal static class DocumentJobs
{
    /// <summary>Returns when no job of the documents waits or runs.</summary>
    /// <param name="builder">Gives the database.</param>
    /// <param name="within">The longest wait.</param>
    /// <param name="documentIds">Documents.</param>
    public static async Task EndAsync(TestDocumentBuilder builder, TimeSpan within, params long[] documentIds)
    {
        var deadline = DateTime.UtcNow + within;
        foreach (var id in documentIds)
        {
            while (true)
            {
                await using var db = builder.CreateContext();
                var open = await OpenAsync(db, id).ConfigureAwait(false);
                if (open.Count == 0)
                {
                    break;
                }

                Assert.True(DateTime.UtcNow < deadline, $"Jobs of document {id} are still open: {string.Join(", ", open)}");
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The jobs of a document that wait or run now.</summary>
    /// <param name="db">The database.</param>
    /// <param name="documentId">Document.</param>
    public static Task<List<string>> OpenAsync(EcrDbContext db, long documentId)
    {
        // The queue in memory has the target in the id of the job, the queue in the database in a column of its own. The job of the formulas
        // of an edit names its document only there.
        var target = string.Create(CultureInfo.InvariantCulture, $"doc{documentId}-");
        return db.JobProgresses.AsNoTracking()
            .Where(j => (j.State == "Queued" || j.State == "Running")
                        && (j.DocumentId == documentId || j.JobId.Contains(target) || (j.TargetKey != null && j.TargetKey.Contains(target))))
            .Select(j => j.JobId)
            .ToListAsync();
    }
}
