// src/Ecr.Infrastructure/Persistence/ApprovalSheetScope.cs
using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>A document composition row that belongs to "all sheets" of the period.</summary>
/// <param name="Id">Composition row (for a copy — the <c>SheetCopyId</c> of its state).</param>
/// <param name="DocumentId">Document.</param>
/// <param name="SheetDefId">Template sheet.</param>
/// <param name="SheetCode">Sheet code.</param>
/// <param name="CopyOfId">The original this row is a copy of; <c>null</c> — an original.</param>
internal sealed record ApprovalSheetRow(long Id, long DocumentId, int SheetDefId, string SheetCode, long? CopyOfId);

/// <summary>
/// D-1: the SINGLE rule "which sheets of a document the approval process approves" — the document composition (<c>doc.DocumentSheet</c>,
/// <c>IsIncluded</c>), as in <c>WorkflowStore.AllSheetsApprovedAsync</c>, the sheet state list and the document band. Sheet visibility
/// (<c>SheetDef.IsVisible</c>) is presentational and does not limit approval: a hidden sheet is approved the same way, so it
/// is included. A logically deleted template sheet (<c>IsDeleted</c>) can no longer be approved — it does not block "all approved".
/// </summary>
internal static class ApprovalSheetScope
{
    /// <summary>
    /// Composition rows that belong to "all sheets": included, the template sheet is not logically deleted. The SINGLE place of the rule —
    /// it is used by the impact assessment, <c>WorkflowStore.AllSheetsApprovedAsync</c>, the sheet state list and the document state filter/band.
    /// </summary>
    /// <param name="db">Context (the subquery to <c>cfg.SheetDef</c> is translated into SQL).</param>
    public static IQueryable<DocumentSheet> InScope(EcrDbContext db)
        => db.DocumentSheets.Where(s => s.IsIncluded && !db.SheetDefs.Any(sd => sd.Id == s.SheetDefId && sd.IsDeleted));

    /// <summary>
    /// ✎ B2 L1 (finding 14): <see cref="InScope(EcrDbContext)"/> IN THE PERIOD <paramref name="periodKey"/> — only composition rows
    /// whose sheet is in the document's version for that period (<see cref="PeriodSheetScope"/>): a sheet removed by a new version is not
    /// counted in periods ≥ X, an added one — in periods &lt; X. Without a version move the result equals
    /// <see cref="InScope(EcrDbContext)"/>.
    /// </summary>
    /// <remarks>
    /// The row's state is looked up by <c>a.SheetDefId == PeriodSheetRule.StateOf(s, periodKey)</c> (not by <c>s.SheetDefId</c>: in an old
    /// period the state lies on the sheet of the OLD version); a query with <see cref="PeriodSheetRule.StateOf"/> must go through
    /// <c>PeriodSheetRule.Expand(db)</c> before execution.
    /// </remarks>
    /// <param name="db">Context.</param>
    /// <param name="periodKey">Period (<c>Year*100+No</c>); a parameter in the query.</param>
    public static IQueryable<DocumentSheet> InScope(EcrDbContext db, int periodKey)
        => InScope(db)
            .Where(s => PeriodSheetRule.StateOf(s, periodKey) != null)
            .Expand(db);

    /// <summary>Document composition by the approval rule; ascending by document, sheet order, identifier.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentIds">Documents.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<List<ApprovalSheetRow>> RowsAsync(EcrDbContext db, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        var ids = documentIds.ToList();
        return await (
                from s in InScope(db).AsNoTracking()
                join sd in db.SheetDefs.AsNoTracking() on s.SheetDefId equals sd.Id
                where ids.Contains(s.DocumentId)
                orderby s.DocumentId, sd.Ordinal, sd.Id, s.CopyOrdinal
                select new ApprovalSheetRow(s.Id, s.DocumentId, sd.Id, sd.Code, s.CopyOfId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
