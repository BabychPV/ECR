// src/Ecr.Application/Workflow/SheetsOfOtherMonths.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Workflow;

/// <summary>
/// The sheets by which a change in another month is told: the sheet itself and, when that month stands on another version of the template, what the sheet is
/// there. The same table under the same path, or under the pair that the move of the project kept, makes two sheets one.
/// </summary>
public static class SheetsOfOtherMonths
{
    /// <summary>
    /// Reads what is needed for all the changes at once: the template of the document and the lineage of the tables; the versions of the months come from the
    /// cached timeline. Nothing is read when the project has one version, no change lies in another month, or the person has no limits.
    /// </summary>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="scope">Limits of the person in the document, for no month.</param>
    /// <param name="today">Structure of the month the changes are told in.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">That month.</param>
    /// <param name="changes">Sheets of that structure with the months of the changes; <c>null</c> - not known which.</param>
    /// <param name="documents">Documents.</param>
    /// <param name="timeline">Versions by month.</param>
    /// <param name="columnPaths">Lineage of the tables.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Sheet and month → the sheets to ask; <c>null</c> - it is not known what the sheet is in the version of that month.</returns>
    public static async Task<Func<int, int?, IReadOnlyList<int>?>> LoadAsync(
        AccessProfile profile, DocumentReadScope scope, TemplateVersionSnapshot today, long documentId, int periodKey,
        IReadOnlyCollection<(int SheetDefId, int? PeriodKey)> changes, IDocumentStore documents, IProjectVersionTimeline timeline,
        IColumnPathMapper columnPaths, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(today);
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(columnPaths);
        var own = today.Sheets.Select(s => s.Id).ToHashSet();
        var others = scope.Snapshot.Sheets.Where(s => !own.Contains(s.Id)).ToList();
        var asked = changes.Where(c => c.PeriodKey != periodKey).ToList();
        if (others.Count == 0 || asked.Count == 0 || !DocumentSheetVisibility.HasRestrictions(profile))
        {
            return (sheet, _) => [sheet];
        }

        return await FindAsync(
            [.. today.Sheets, .. others], new() { [periodKey] = today.TemplateVersionId }, asked, scope.ProjectId, documentId, documents, timeline, columnPaths, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The same for sheets that a kept text names: each of them stands on the version it was written down in, which may not be the one its month is on today. A
    /// sheet of a version that the project uses no more is found by its code.
    /// </summary>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="scope">Limits of the person in the document, for no month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="named">Sheets of the text with the months they are asked for; <c>null</c> - not known which.</param>
    /// <param name="documents">Documents.</param>
    /// <param name="timeline">Versions by month.</param>
    /// <param name="columnPaths">Lineage of the tables.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>As <see cref="LoadAsync"/>.</returns>
    public static async Task<Func<int, int?, IReadOnlyList<int>?>> OfTextAsync(
        AccessProfile profile, DocumentReadScope scope, long documentId, IReadOnlyCollection<(int SheetDefId, string Code, int? PeriodKey)> named,
        IDocumentStore documents, IProjectVersionTimeline timeline, IColumnPathMapper columnPaths, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(named);
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(columnPaths);
        var sheets = scope.Snapshot.Sheets;
        var known = sheets.Select(s => s.Id).ToHashSet();
        if (!DocumentSheetVisibility.HasRestrictions(profile)
            || (named.All(n => known.Contains(n.SheetDefId)) && sheets.Select(s => s.TemplateVersionId).Distinct().Count() < 2))
        {
            return (sheet, _) => [sheet];
        }

        var codes = named.Where(n => !known.Contains(n.SheetDefId)).DistinctBy(n => n.SheetDefId).ToDictionary(n => n.SheetDefId, n => n.Code);
        return await FindAsync(sheets, [], [.. named.Select(n => (n.SheetDefId, n.PeriodKey))], scope.ProjectId, documentId, documents, timeline, columnPaths, ct, codes)
            .ConfigureAwait(false);
    }

    private static async Task<Func<int, int?, IReadOnlyList<int>?>> FindAsync(
        IReadOnlyList<SheetDef> sheets, Dictionary<int, int> versionOfMonth, IReadOnlyCollection<(int SheetDefId, int? PeriodKey)> asked, int projectId,
        long documentId, IDocumentStore documents, IProjectVersionTimeline timeline, IColumnPathMapper columnPaths, CancellationToken ct,
        Dictionary<int, string>? codes = null)
    {
        var templateId = await documents.FindTemplateIdAsync(documentId, ct).ConfigureAwait(false);
        foreach (var month in asked.Select(c => c.PeriodKey).OfType<int>().Distinct().Where(m => !versionOfMonth.ContainsKey(m)).ToList())
        {
            versionOfMonth[month] = await timeline.VersionOfAsync(projectId, templateId, month, ct).ConfigureAwait(false);
        }

        var byId = sheets.ToDictionary(s => s.Id);
        int? VersionOf(int? month) => month is { } m ? versionOfMonth.GetValueOrDefault(m) : null;
        var tables = asked.Where(c => byId.TryGetValue(c.SheetDefId, out var s) && VersionOf(c.PeriodKey) != s.TemplateVersionId).Select(c => c.SheetDefId).Distinct()
            .ToDictionary(id => id, id => byId[id].Tables.Select(t => t.Id).ToList());
        var lineage = tables.Count > 0
            ? await columnPaths.TableLineageAsync([.. tables.Values.SelectMany(t => t)], documentId, ct).ConfigureAwait(false)
            : new Dictionary<int, IReadOnlyList<int>>();
        return (sheet, month) =>
        {
            var version = VersionOf(month);
            if (!byId.TryGetValue(sheet, out var self))
            {
                List<int> same = [.. sheets.Where(s => (version is null || s.TemplateVersionId == version) && s.Code == codes?.GetValueOrDefault(sheet)).Select(s => s.Id)];
                return same.Count == 0 ? null : same;
            }

            if (version == self.TemplateVersionId)
            {
                return [sheet];
            }

            var linked = tables.GetValueOrDefault(sheet, []).SelectMany(t => lineage.GetValueOrDefault(t, [])).ToHashSet();
            List<int> there =
            [
                .. sheets.Where(s => s.TemplateVersionId != self.TemplateVersionId && (version is null || s.TemplateVersionId == version)
                                     && s.Tables.Any(t => linked.Contains(t.Id))).Select(s => s.Id),
            ];
            return there.Count == 0 ? null : [.. there, sheet];
        };
    }
}
