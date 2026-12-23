// src/Ecr.Infrastructure/Persistence/FullyApprovedMonths.cs
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Which document months have every sheet approved (nobody recalculates them), for many documents at once.
/// </summary>
/// <remarks>
/// The rule is that of <c>WorkflowStore.AllSheetsApprovedAsync</c>: the composition by <see cref="ApprovalSheetScope"/>, the sheet of a
/// month by <see cref="PeriodSheetScope"/>, copies by their own state, a version without approval never.
/// <para>
/// ⛔ At most seven reads whatever the number of documents, months and results. The rule as a condition of a query calls the version
/// function for every sheet of every row: one document took 26 s of CPU (review H1 of #1516). Here the function is called once per project,
/// template and month, and the sheets are compared in memory.
/// </para>
/// </remarks>
internal static class FullyApprovedMonths
{
    /// <summary>Those of <paramref name="months"/> in which every sheet is approved.</summary>
    /// <param name="db">The context.</param>
    /// <param name="months">Document months.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<HashSet<(long DocumentId, int PeriodKey)>> FindAsync(
        EcrDbContext db, IReadOnlyCollection<(long DocumentId, int PeriodKey)> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(months);
        if (months.Count == 0)
        {
            return [];
        }

        var wanted = months.ToHashSet();
        var asked = wanted.Select(m => m.DocumentId).Distinct().ToList();
        var (from, to) = (wanted.Min(m => m.PeriodKey), wanted.Max(m => m.PeriodKey));
        var approved = (await db.ApprovalStates.AsNoTracking()
                .Where(a => a.Status == DocumentStatus.Approved && a.PeriodKey >= from && a.PeriodKey <= to && asked.Contains(a.DocumentId))
                .Select(a => new { a.DocumentId, a.PeriodKey, a.SheetDefId, a.SheetCopyId })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(a => wanted.Contains((a.DocumentId, a.PeriodKey)))
            .Select(a => (a.DocumentId, a.PeriodKey, a.SheetDefId, a.SheetCopyId))
            .ToHashSet();
        if (approved.Count == 0)
        {
            return [];
        }

        var candidates = approved.Select(a => (a.DocumentId, a.PeriodKey)).Distinct().ToList();
        var ids = candidates.Select(c => c.DocumentId).Distinct().ToList();
        var keys = candidates.Select(c => c.PeriodKey).Distinct().ToList();

        var documents = await db.Documents.AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .Select(d => new { d.Id, d.ProjectId, d.TemplateId })
            .ToDictionaryAsync(d => d.Id, ct)
            .ConfigureAwait(false);
        var versions = (await db.Documents.AsNoTracking()
                .Where(d => ids.Contains(d.Id))
                .Select(d => new { d.ProjectId, d.TemplateId })
                .Distinct()
                .SelectMany(
                    g => db.Periods.Where(p => p.ProjectId == g.ProjectId && keys.Contains(p.PeriodKeyValue)),
                    (g, p) => new
                    {
                        g.ProjectId,
                        g.TemplateId,
                        PeriodKey = p.PeriodKeyValue,
                        // No version for the month - the function gives NULL.
                        VersionId = (int?)(g.TemplateId == null
                            ? EcrDbContext.VersionOf(g.ProjectId, p.PeriodKeyValue)
                            : EcrDbContext.TemplateVersionOf(g.ProjectId, g.TemplateId.Value, p.PeriodKeyValue)),
                    })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(v => (v.ProjectId, v.TemplateId, v.PeriodKey), v => v.VersionId);
        var withoutApproval = (await db.NoneVersionIdsAsync(ct).ConfigureAwait(false)).ToHashSet();
        var composition = (await ApprovalSheetScope.RowsAsync(db, ids, ct).ConfigureAwait(false)).ToLookup(r => r.DocumentId);
        var versionIds = versions.Values.OfType<int>().Distinct().ToList();
        var sheetOfVersion = (await db.SheetDefs.AsNoTracking()
                .Where(s => versionIds.Contains(s.TemplateVersionId) && !s.IsDeleted)
                .Select(s => new { s.Id, s.TemplateVersionId, s.Code })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(s => (s.TemplateVersionId, s.Code))
            .ToDictionary(g => g.Key, g => g.Min(s => s.Id));

        var full = new HashSet<(long DocumentId, int PeriodKey)>();
        var withoutComposition = new List<(long DocumentId, int PeriodKey)>();
        foreach (var month in candidates)
        {
            if (!documents.TryGetValue(month.DocumentId, out var document))
            {
                continue;
            }

            var version = versions.GetValueOrDefault((document.ProjectId, document.TemplateId, month.PeriodKey));
            if (version is { } v && withoutApproval.Contains(v))
            {
                continue;
            }

            // PeriodSheetScope: the sheet with the same code in the version of the month; a document none of whose sheets is found there
            // stays on its own sheets, otherwise a sheet that is not found does not count in this month.
            var rows = composition[month.DocumentId]
                .Select(r => (Row: r, Sheet: version is { } own && sheetOfVersion.TryGetValue((own, r.SheetCode), out var s) ? s : (int?)null))
                .ToList();
            var livesOnVersion = rows.Exists(r => r.Sheet is not null);
            var counted = rows
                .Select(r => (r.Row, Sheet: r.Sheet ?? (livesOnVersion ? null : r.Row.SheetDefId)))
                .Where(r => r.Sheet is not null)
                .ToList();
            if (counted.Count == 0)
            {
                withoutComposition.Add(month);
            }
            else if (counted.TrueForAll(r => approved.Contains(
                         (month.DocumentId, month.PeriodKey, r.Sheet!.Value, r.Row.CopyOfId is null ? null : r.Row.Id))))
            {
                full.Add(month);
            }
        }

        if (withoutComposition.Count > 0)
        {
            // CalculationTrigger.AllApproved: without a composition every state the month has must be approved.
            var bare = withoutComposition.Select(m => m.DocumentId).Distinct().ToList();
            var open = (await db.ApprovalStates.AsNoTracking()
                    .Where(a => a.Status != DocumentStatus.Approved && a.PeriodKey >= from && a.PeriodKey <= to && bare.Contains(a.DocumentId))
                    .Select(a => new { a.DocumentId, a.PeriodKey })
                    .Distinct()
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .Select(a => (a.DocumentId, a.PeriodKey))
                .ToHashSet();
            full.UnionWith(withoutComposition.Where(m => !open.Contains(m)));
        }

        return full;
    }
}
