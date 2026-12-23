// tests/Ecr.TestKit/ApprovedMonths.cs
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.TestKit;

/// <summary>An approved sheet month with the bindings of the moment, and a later change of the bindings (R4).</summary>
public static class ApprovedMonths
{
    private static readonly DateTime Now = new(2026, 2, 5, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Approves a sheet month the way the approval does: the bindings are stored in its transaction.</summary>
    /// <param name="sql">Test database.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="period">Month.</param>
    public static async Task ApproveAsync(SqlServerFixture sql, long documentId, int sheetDefId, PeriodKey period)
    {
        ArgumentNullException.ThrowIfNull(sql);
        await using var db = sql.CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        var content = await new ApprovedContentStore(db).CaptureAsync(sheetDefId, CancellationToken.None).ConfigureAwait(false);
        var state = new ApprovalState(documentId, sheetDefId, period.Value);
        state.Submit(1, Now);
        state.Approve(1, Now);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await tx.CommitAsync().ConfigureAwait(false);
    }

    /// <summary>Switches off every binding of a table, as an administrator may do after the approval.</summary>
    /// <param name="sql">Test database.</param>
    /// <param name="tableDefId">Table.</param>
    public static async Task SwitchOffBindingsAsync(SqlServerFixture sql, int tableDefId)
    {
        ArgumentNullException.ThrowIfNull(sql);
        await using var db = sql.CreateContext();
        foreach (var binding in await db.CalculationBindings.Where(b => b.TableDefId == tableDefId).ToListAsync().ConfigureAwait(false))
        {
            binding.Update("{}", isActive: false);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
