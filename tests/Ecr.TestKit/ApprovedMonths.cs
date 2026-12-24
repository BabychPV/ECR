// tests/Ecr.TestKit/ApprovedMonths.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.TestKit;

/// <summary>An approved sheet month with the bindings of the moment, and a later change of the bindings (R4).</summary>
public static class ApprovedMonths
{
    private static readonly DateTime Now = new(2026, 2, 5, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// A methodology of its own for a binding. A made-up id finds, sooner or later, the methodology of another test in the shared
    /// database, and that one then has bindings it never made.
    /// </summary>
    /// <param name="db">Context of the test database.</param>
    public static async Task<int> MethodologyIdAsync(EcrDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        var code = $"R4_{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        var methodology = new Methodology(
            EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return methodology.Id;
    }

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
