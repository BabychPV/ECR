using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.TestKit;

/// <summary>F328: a write that meets the archiving of its project. The meeting is a real block in the database, not a pause.</summary>
public static class ArchivingRace
{
    /// <summary>
    /// Archives the project in an open transaction, starts the write, waits until the write is blocked by that transaction, commits it and
    /// gives the result of the write.
    /// </summary>
    /// <param name="connectionString">Database of the test.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="write">The write; it must have asked its first questions while the project was not archived.</param>
    public static async Task<T> ArchivedWhileWaitingAsync<T>(string connectionString, int projectId, Func<Task<T>> write)
    {
        ArgumentNullException.ThrowIfNull(write);

        var builder = new TestDocumentBuilder(connectionString);
        await using var archive = builder.CreateContext();
        await using var transaction = await archive.Database.BeginTransactionAsync().ConfigureAwait(false);
        await archive.Database
            .ExecuteSqlAsync($"UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived} WHERE Id = {projectId}")
            .ConfigureAwait(false);
        var session = await archive.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS Value").SingleAsync().ConfigureAwait(false);

        var writing = write();
        var until = DateTime.UtcNow.AddSeconds(30);
        await using (var watch = builder.CreateContext())
        {
            while (await watch.Database
                       .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = {session}")
                       .SingleAsync().ConfigureAwait(false) == 0)
            {
                Assert.False(writing.IsCompleted, "The write did not wait for the row of the project.");
                Assert.True(DateTime.UtcNow < until, "Nobody waits for the row of the project.");
                await Task.Delay(50).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync().ConfigureAwait(false);
        return await writing.ConfigureAwait(false);
    }
}
