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

        var templateId = await documents.FindTemplateIdAsync(documentId, ct).ConfigureAwait(false);
        var versions = new Dictionary<int, int>();
        foreach (var month in asked.Select(c => c.PeriodKey).OfType<int>().Distinct())
        {
            versions[month] = await timeline.VersionOfAsync(scope.ProjectId, templateId, month, ct).ConfigureAwait(false);
        }

        var tables = today.Sheets.Where(s => asked.Exists(c => c.SheetDefId == s.Id)).ToDictionary(s => s.Id, s => s.Tables.Select(t => t.Id).ToList());
        var lineage = versions.Values.Any(v => v != today.TemplateVersionId) || asked.Exists(c => c.PeriodKey is null)
            ? await columnPaths.TableLineageAsync([.. tables.Values.SelectMany(t => t)], documentId, ct).ConfigureAwait(false)
            : new Dictionary<int, IReadOnlyList<int>>();
        return (sheet, month) =>
        {
            int? version = month is { } m ? (m == periodKey ? today.TemplateVersionId : versions.GetValueOrDefault(m)) : null;
            if (version == today.TemplateVersionId)
            {
                return [sheet];
            }

            var linked = tables.GetValueOrDefault(sheet, []).SelectMany(t => lineage.GetValueOrDefault(t, [])).ToHashSet();
            List<int> there =
            [
                .. others.Where(s => (version is null || s.TemplateVersionId == version) && s.Tables.Any(t => linked.Contains(t.Id))).Select(s => s.Id),
            ];
            return there.Count == 0 && version is not null ? null : [.. there, sheet];
        };
    }
}
