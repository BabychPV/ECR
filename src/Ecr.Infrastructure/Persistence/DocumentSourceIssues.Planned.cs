// src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.Planned.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// F268: the approved months of other documents that a move will mark as "the source has changed" (<see cref="ReasonChanged"/>), before it is made.
/// </content>
/// <remarks>
/// A move gives the rows of the template and the tables with formulas other ids, and with them a new stamp, which is a part of the state of the source
/// (<see cref="SourceFingerprintSql"/>): every month that was approved with such a page is marked, also when no number changes. So nothing is asked about the
/// numbers here.
/// </remarks>
internal sealed partial class DocumentSourceIssues
{
    /// <summary>The approved sheets that read a month that moves.</summary>
    /// <param name="move">What the move changes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Without a template that reads the moved one nothing is asked of the documents. A copy of a sheet is approved on its own, and is named with its number.
    /// </remarks>
    internal async Task<IReadOnlyList<ApprovedMonthToMark>> PlannedAsync(ApprovedMarkQuestion move, CancellationToken ct)
    {
        var templateId = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Id == move.TargetVersionId).Select(v => v.TemplateId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (!(await BindingKindsAsync(ct).ConfigureAwait(false)).Any
            || (await graph.GetAsync(ct).ConfigureAwait(false)).ConsumersOf(templateId).Count == 0)
        {
            return [];
        }

        var keys = move.PeriodKeys.ToList();
        var documents = await db.ApprovalStates.AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(s => s.Status == DocumentStatus.Approved && keys.Contains(s.PeriodKey)
                        && db.Documents.Any(d => d.Id == s.DocumentId && d.ProjectId == move.ProjectId))
            .Select(s => s.DocumentId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var bindings = await DocumentSourceMonthGate
            .ConsumerBindingsOfDocumentsAsync(db, graph, documents.ToDictionary(d => d, _ => (IReadOnlyList<int>)keys), ct).ConfigureAwait(false);
        var approvals = (await ReadApprovalsAsync([.. bindings.Keys], keys, ct).ConfigureAwait(false)).ToLookup(s => (s.DocumentId, s.PeriodKey));

        var asked = new List<(long DocumentId, int PeriodKey, ConsumerBinding Binding, SourceYear Source, int Month)>();
        foreach (var (documentId, periods) in bindings)
        {
            foreach (var (periodKey, links) in periods.Where(p => approvals[(documentId, p.Key)].Any(s => s.Approved)))
            {
                foreach (var link in links.Where(l => l.State == DocumentSourceState.Any && l.Link.SourceTemplateId == templateId))
                {
                    if (await SourceYearAsync(link, periodKey / 100, ct).ConfigureAwait(false) is { } source)
                    {
                        asked.AddRange(DocumentSourceGate.OwnedMonths(link.PeriodKind, periodKey % 100)
                            .Where(m => OwnerPeriod(source.PeriodKind, periodKey / 100, m) >= move.FromPeriodKey)
                            .Select(m => (documentId, periodKey, link, source, m)));
                    }
                }
            }
        }

        if (asked.Count == 0)
        {
            return [];
        }

        // Only the pages of the source that the move stamps: those of this project, with a row of the template or a formula.
        var sourceIds = asked.Select(a => a.Source.DocumentId).Distinct().ToList();
        var stamped = (await db.TableInstances.AsNoTracking()
                .Where(i => sourceIds.Contains(i.DocumentId) && i.SheetCopyId == null && i.PeriodKeyValue >= move.FromPeriodKey
                            && db.Documents.Any(d => d.Id == i.DocumentId && d.ProjectId == move.ProjectId)
                            && (db.TableRows.Any(r => r.PeriodKeyValue == i.PeriodKeyValue && r.TableInstanceId == i.Id && r.RowDefId != null && !r.IsDeleted)
                                || db.FormulaDefs.Any(f => f.TableDefId == i.TableDefId && !f.IsDeleted)))
                .Select(i => new { i.DocumentId, PeriodKey = i.PeriodKeyValue, i.TableDefId })
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(i => (i.DocumentId, i.PeriodKey), i => i.TableDefId);
        asked.RemoveAll(a => !stamped[(a.Source.DocumentId, OwnerPeriod(a.Source.PeriodKind, a.PeriodKey / 100, a.Month))].Any(a.Source.TableIds.Contains));

        await LoadRecordedAsync([.. asked.Select(a => (a.DocumentId, a.PeriodKey)).Distinct()], ct).ConfigureAwait(false);
        var bySheet = new List<(long DocumentId, int PeriodKey, int TemplateId)>();
        var marked = new HashSet<(long DocumentId, int PeriodKey, int SheetDefId, long? CopyId)>();
        foreach (var (documentId, periodKey, link, source, month) in asked)
        {
            var sheets = approvals[(documentId, periodKey)].ToList();
            if (await StandTogetherAsync(link.Link.StatePrefix, source, periodKey / 100, month, documentId, periodKey, sheets, ct).ConfigureAwait(false))
            {
                marked.UnionWith(sheets.Where(s => s.Approved).Select(s => (documentId, periodKey, s.SheetDefId, s.CopyId)));
            }
            else
            {
                bySheet.Add((documentId, periodKey, link.Link.SourceTemplateId));
            }
        }

        if (bySheet.Count > 0)
        {
            await LoadJudgedSheetsAsync([.. bySheet.Select(s => (s.DocumentId, s.PeriodKey)).Distinct()], ct).ConfigureAwait(false);
        }

        foreach (var (documentId, periodKey, sourceTemplateId) in bySheet.Distinct())
        {
            var reading = await ReadingSheetsAsync(sourceTemplateId, documentId, periodKey, [.. approvals[(documentId, periodKey)]], ct).ConfigureAwait(false);
            marked.UnionWith(reading.Select(s => (documentId, periodKey, s.SheetDefId, s.CopyId)));
        }

        var sheetIds = marked.Select(m => m.SheetDefId).Distinct().ToList();
        var codes = await db.SheetDefs.AsNoTracking()
            .Where(s => sheetIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Code, ct).ConfigureAwait(false);
        var copyIds = marked.Select(m => m.CopyId).OfType<long>().Distinct().ToList();
        var ordinals = copyIds.Count == 0
            ? []
            : await db.DocumentSheets.AsNoTracking()
                .Where(s => copyIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.CopyOrdinal, ct).ConfigureAwait(false);
        return
        [
            .. marked.Where(m => codes.ContainsKey(m.SheetDefId)).Select(m => new ApprovedMonthToMark(
                m.DocumentId,
                ApprovedReadsMark.NameOf(codes[m.SheetDefId], m.CopyId is { } copy && ordinals.TryGetValue(copy, out var ordinal) ? ordinal : null),
                m.PeriodKey)),
        ];
    }
}
