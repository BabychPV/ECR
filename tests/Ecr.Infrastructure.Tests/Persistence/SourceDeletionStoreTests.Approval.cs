// tests/Ecr.Infrastructure.Tests/Persistence/SourceDeletionStoreTests.Approval.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Persistence.Deletion;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class SourceDeletionStoreTests
{
    /// <summary>F424: the approval of a month of a stream that exists already waits for the deletion of the source the stream reads.</summary>
    /// <remarks>Mutation: in <c>SourceDeletionStore.LockBlockersAsync</c> leave the months of streams out - the approval does not wait.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F424")]
    public async Task The_approval_of_an_existing_month_of_a_stream_waits_for_the_deletion_of_the_source()
    {
        var kit = await ArrangeAsync(points: 1, rows: 1);
        await using (var db = Context())
        {
            var runId = await db.CalculationRuns.Where(r => r.CalcSubjectId == kit.StreamId).Select(r => r.Id).SingleAsync();
            var month = new CalcSubjectPeriod(kit.StreamId, 202602);
            month.RecordRun(runId, 1, 1, null, Now);
            db.CalcSubjectPeriods.Add(month);
            await db.SaveChangesAsync();
        }

        await using var one = Context();
        var store = new SourceDeletionStore(one);
        var scope = (await store.ResolveScopeAsync(SourceDeletionKind.SourceEntity, kit.EntityId, default))!;
        Assert.Equal([kit.StreamId], scope.StreamIds);
        await using var deleting = await one.Database.BeginTransactionAsync();
        await store.LockBlockersAsync(scope, default);

        await using var two = Context();
        await using var approving = await two.Database.BeginTransactionAsync();
        await two.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 1000;");

        // Read without waiting: only the write of the approval is measured.
        var approved = await two.CalcSubjectPeriods.FromSqlRaw("SELECT * FROM calc.CalcSubjectPeriod WITH (NOLOCK)")
            .SingleAsync(p => p.CalcSubjectId == kit.StreamId && p.PeriodKey == 202602);
        approved.Approve(1, Now);
        var refused = await Record.ExceptionAsync(() => two.SaveChangesAsync());
        Assert.True(refused?.GetBaseException() is SqlException { Number: 1222 }, $"The approval did not wait: {refused?.Message ?? "it is saved"}");
    }
}
