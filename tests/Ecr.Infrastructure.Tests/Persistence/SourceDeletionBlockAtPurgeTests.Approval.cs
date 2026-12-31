// tests/Ecr.Infrastructure.Tests/Persistence/SourceDeletionBlockAtPurgeTests.Approval.cs
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence.Deletion;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class SourceDeletionBlockAtPurgeTests
{
    /// <summary>
    /// F424: the approval of a sheet that exists already changes only the status of its state. The deletion of a source holds that status, so
    /// the approval waits for it.
    /// </summary>
    /// <remarks>
    /// Mutation: in <c>SourceDeletionStore.LockBlockersAsync</c> count the states instead of reading their status - the approval does not wait.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F424")]
    public async Task The_approval_of_an_existing_sheet_waits_for_the_deletion_of_the_source()
    {
        var kit = await ArrangeAsync();
        await using (var db = kit.Builder.CreateContext())
        {
            var state = new ApprovalState(kit.Doc.DocumentId, kit.Doc.SheetDefId, kit.Doc.PeriodKey.Value);
            state.Submit(1, Now.AddDays(-1));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        await using var one = kit.Builder.CreateContext();
        var store = new SourceDeletionStore(one);
        var scope = (await store.ResolveScopeAsync(SourceDeletionKind.SourceEntity, kit.EntityId, default))!;
        await using var deleting = await one.Database.BeginTransactionAsync();
        await store.LockBlockersAsync(scope, default);

        await using var two = kit.Builder.CreateContext();
        await using var approving = await two.Database.BeginTransactionAsync();
        await two.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 1000;");
        var approved = await two.ApprovalStates.SingleAsync(s => s.DocumentId == kit.Doc.DocumentId);
        approved.Approve(1, Now);
        var refused = await Record.ExceptionAsync(() => two.SaveChangesAsync());
        Assert.True(refused?.GetBaseException() is SqlException { Number: 1222 }, $"The approval did not wait: {refused?.Message ?? "it is saved"}");
    }
}
