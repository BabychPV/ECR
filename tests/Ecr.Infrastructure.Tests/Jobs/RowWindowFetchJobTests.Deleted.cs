using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A document is deleted while its row windows are being read.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>
    /// The deletion has listed the records of the document and is not finished. The job waits with its own and then finds no table for them, so no record
    /// stays without a document.
    /// </summary>
    /// <remarks>MUTATION: record without the lock of the structure, or without the look at the table after it - one record stays, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_record_does_not_outlive_a_document_that_is_deleted_meanwhile()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await using var db = sql.CreateContext();
        var document = await db.TableInstances.Where(i => i.Id == stand.InstanceId).Select(i => i.DocumentId).SingleAsync();

        await using var deletion = await db.Database.BeginTransactionAsync();
        var resource = SheetEditGate.StructureResourceOf(document);
        await db.Database.ExecuteSqlAsync($"EXEC sys.sp_getapplock @Resource = {resource}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000;");
        await new DocumentDeletionStore(db).DeleteAsync(document, CancellationToken.None);

        // No number from the source: nothing is written to the row, the job goes on to its record.
        var run = RunAsync(stand, new FakeWindowSource(Result(null, percentGood: 0m)));
        for (var i = 0; i < 200 && !run.IsCompleted && !await IsWaitedForAsync(); i++)
        {
            await Task.Delay(50);
        }

        await deletion.CommitAsync();
        await run;

        Assert.Empty(await ValuesAsync(stand));
    }

    /// <summary>Whether somebody in this database waits for a lock by name.</summary>
    private async Task<bool> IsWaitedForAsync()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT' AND resource_database_id = DB_ID()";
        return (int)(await command.ExecuteScalarAsync())! > 0;
    }
}
