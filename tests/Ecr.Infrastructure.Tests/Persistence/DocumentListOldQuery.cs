// tests/Ecr.Infrastructure.Tests/Persistence/DocumentListOldQuery.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Frozen copy of the two queries behind a document list page as they were before card perf-doc-list-load (origin/main
/// 13ccdb8a4: <c>DocumentStore.ProjectRows</c> and <c>DocumentStore.SheetStatesQuery</c>). It is the reference side of
/// <see cref="DocumentListLoadParityTests"/>.
/// </summary>
/// <remarks>Do not "improve" this copy together with the store: its only value is that it does not change.</remarks>
internal static class DocumentListOldQuery
{
    /// <summary>Rows of the given documents, ascending by id, in the form <see cref="Describe"/> gives a list item.</summary>
    public static async Task<List<string>> DescribeAsync(EcrDbContext db, long[] ids, int? periodKey, int? year)
    {
        var noneScope = periodKey is { } nonePeriod
            ? await WorkflowNoneScope.ForPeriodAsync(db, nonePeriod, CancellationToken.None)
            : year is { } noneYear
                ? await WorkflowNoneScope.ForYearAsync(db, noneYear, CancellationToken.None)
                : WorkflowNoneScope.Empty;
        var noneKeys = noneScope.Keys(db);
        var layoutKey = periodKey ?? (year is { } layoutYear ? (layoutYear * 100) + 99 : 0);

        var rows = await db.Documents.AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .OrderBy(d => d.Id)
            .Select(d => new Row(
                d.Id,
                d.ProjectId,
                d.BusinessKey,
                d.CreatedAt,
                db.DocumentSheets.Count(s => s.DocumentId == d.Id && s.IsIncluded),
                d.NameL10n,
                d.ModifiedAt,
                db.Users.Where(u => u.Id == d.ModifiedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                db.Users.Where(u => u.Id == d.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                db.Users.Where(u => u.Id ==
                    (db.ApprovalEvents
                        .Where(e => e.DocumentId == d.Id && e.ByUserId != null
                                    && (e.Action == Domain.Entities.Workflow.ApprovalAction.Approve
                                        || e.Action == Domain.Entities.Workflow.ApprovalAction.ApproveStep)
                                    && (!db.ApprovalEvents.Any(r => r.DocumentId == d.Id && r.At >= e.At
                                        && (r.Action == Domain.Entities.Workflow.ApprovalAction.Reject
                                            || r.Action == Domain.Entities.Workflow.ApprovalAction.Reopen
                                            || r.Action == Domain.Entities.Workflow.ApprovalAction.Recall))))
                        .OrderByDescending(e => e.At)
                        .Select(e => e.ByUserId)
                        .FirstOrDefault()
                    ?? db.ApprovalStates
                        .Where(a => a.DocumentId == d.Id && a.Status == DocumentStatus.Approved && a.ApprovedByUserId != null)
                        .OrderByDescending(a => a.ApprovedAt)
                        .Select(a => a.ApprovedByUserId)
                        .FirstOrDefault()))
                .Select(u => u.DisplayName).FirstOrDefault(),
                db.Projects.Where(p => p.Id == d.ProjectId).Select(p => (PeriodKind?)p.PeriodKind).FirstOrDefault(),
                d.CreatedByUserId,
                db.TemplateVersions
                    .Where(v => v.Id == (db.ProjectTemplates
                                             .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                                             .Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault()
                                         ?? db.Projects.Where(p => p.Id == d.ProjectId).Select(p => p.TemplateVersionId).FirstOrDefault()))
                    .Select(v => v.Version)
                    .FirstOrDefault(),
                db.TemplateVersions
                    .Where(v => layoutKey != 0 && v.Id == (d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, layoutKey)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, layoutKey)))
                    .Select(v => (TemplateLayout?)v.Layout)
                    .FirstOrDefault()
                ?? db.TemplateVersions
                    .Where(v => v.Id == (db.ProjectTemplates
                                             .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                                             .Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault()
                                         ?? db.Projects.Where(p => p.Id == d.ProjectId).Select(p => p.TemplateVersionId).FirstOrDefault()))
                    .Select(v => (TemplateLayout?)v.Layout)
                    .FirstOrDefault(),
                db.ProjectTemplateVersions.Any(t => t.ProjectId == d.ProjectId
                    && (d.TemplateId == null || t.TemplateId == d.TemplateId)
                    && t.TemplateVersionId != (db.ProjectTemplates
                                                   .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                                                   .Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault()
                                               ?? db.Projects.Where(p => p.Id == d.ProjectId).Select(p => p.TemplateVersionId).FirstOrDefault())),
                noneKeys.Any(n => n.ProjectId == d.ProjectId && n.TemplateId == d.TemplateId),
                d.TemplateId,
                db.Templates.Where(t => t.Id == d.TemplateId).Select(t => t.Code).FirstOrDefault()))
            .ToListAsync();

        var states = periodKey is { } key ? await States(db, ids, key).ToListAsync() : [];
        return [.. rows.Select(d => Line(d, ToSheets([.. states.Where(s => s.DocumentId == d.Id)]), periodKey))];
    }

    /// <summary>Every field of a list item that the page query or the sheet state query fills.</summary>
    public static string Describe(DocumentSummary d)
        => string.Join(" | ",
            d.Id, d.ProjectId, d.BusinessKey, d.CreatedAt.ToString("O", CultureInfo.InvariantCulture), d.SheetCount,
            d.NameL10n?.ToJson() ?? "-", d.ModifiedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "-", d.ModifiedByDisplayName ?? "-",
            d.OwnerDisplayName ?? "-", d.ApproverDisplayName ?? "-", d.PeriodKind ?? "-", d.OwnerUserId, d.TemplateVersion ?? "-",
            d.TemplateLayout ?? "-", d.WorkflowMode ?? "-", d.TemplateId?.ToString(CultureInfo.InvariantCulture) ?? "-",
            d.TemplateCode ?? "-",
            string.Join("; ", (d.Sheets ?? []).Select(s => $"{s.Code}={s.NameL10n.ToJson()}={s.State}")));

    private static string Line(Row d, List<DocumentSheetState> sheets, int? periodKey)
        => string.Join(" | ",
            d.Id, d.ProjectId, d.BusinessKey, d.CreatedAt.ToString("O", CultureInfo.InvariantCulture), d.SheetCount,
            d.NameL10n?.ToJson() ?? "-", d.ModifiedAt.ToString("O", CultureInfo.InvariantCulture), d.ModifiedByDisplayName ?? "-",
            d.OwnerDisplayName ?? "-", d.ApproverDisplayName ?? "-", d.ProjectPeriodKind?.ToString() ?? "-", d.OwnerUserId, d.TemplateVersion ?? "-",
            d.Layout?.ToString() ?? "-",
            periodKey is null ? "-" : (d.WorkflowNone ? WorkflowMode.None : WorkflowMode.SubmitApprove).ToString(),
            d.TemplateId?.ToString(CultureInfo.InvariantCulture) ?? "-", d.TemplateCode ?? "-",
            string.Join("; ", sheets.Select(s => $"{s.Code}={s.NameL10n.ToJson()}={(d.WorkflowNone ? nameof(DocumentStatus.Draft) : s.State)}")));

    private static IQueryable<SheetStateRow> States(EcrDbContext db, long[] documentIds, int periodKey)
        => ApprovalSheetScope.InScope(db, periodKey)
            .AsNoTracking()
            .Where(s => documentIds.Contains(s.DocumentId))
            .Join(
                db.SheetDefs,
                s => s.SheetDefId,
                d => d.Id,
                (s, d) => new
                {
                    RowId = s.Id, s.DocumentId, s.SheetDefId, s.CopyOfId, s.CopyOrdinal, s.NameOverrideL10n,
                    d.Code, d.NameL10n, d.Ordinal,
                    StateDefId = PeriodSheetRule.StateOf(s, periodKey),
                })
            .OrderBy(s => s.DocumentId)
            .ThenBy(s => s.Ordinal)
            .ThenBy(s => s.Code)
            .ThenBy(s => s.CopyOrdinal)
            .Select(s => new SheetStateRow(
                s.DocumentId,
                s.Code,
                s.NameL10n,
                db.ApprovalStates
                    .Where(a => a.DocumentId == s.DocumentId
                                && a.SheetDefId == s.StateDefId
                                && a.PeriodKey == periodKey
                                && (a.SheetCopyId == s.RowId || (a.SheetCopyId == null && s.CopyOfId == null)))
                    .Select(a => (DocumentStatus?)a.Status)
                    .FirstOrDefault(),
                s.RowId, s.SheetDefId, s.CopyOfId, s.CopyOrdinal, s.NameOverrideL10n))
            .Expand(db);

    private static List<DocumentSheetState> ToSheets(IReadOnlyList<SheetStateRow> rows)
    {
        var overrides = rows.Where(r => r.CopyOfId is null)
            .GroupBy(r => (r.DocumentId, r.SheetDefId))
            .ToDictionary(g => g.Key, g => g.First().NameOverride);
        var withCopies = rows.Where(r => r.CopyOfId is not null).Select(r => (r.DocumentId, r.SheetDefId)).ToHashSet();

        return
        [
            .. rows.Select(r => new DocumentSheetState(
                SheetCopyNaming.StateKey(r.Code, r.CopyOfId is null ? null : r.RowId),
                SheetCopyNaming.Display(
                    SheetCopyNaming.Effective(r.NameL10n, overrides.GetValueOrDefault((r.DocumentId, r.SheetDefId))),
                    r.CopyOrdinal, withCopies.Contains((r.DocumentId, r.SheetDefId))),
                (r.Status ?? DocumentStatus.Draft).ToString())),
        ];
    }

    private sealed record SheetStateRow(
        long DocumentId, string Code, LocalizedText NameL10n, DocumentStatus? Status,
        long RowId, int SheetDefId, long? CopyOfId, short CopyOrdinal, LocalizedText? NameOverride);

    private sealed record Row(
        long Id, int ProjectId, string BusinessKey, DateTime CreatedAt, int SheetCount,
        LocalizedText? NameL10n, DateTime ModifiedAt, string? ModifiedByDisplayName,
        string? OwnerDisplayName, string? ApproverDisplayName, PeriodKind? ProjectPeriodKind, int OwnerUserId,
        string? TemplateVersion, TemplateLayout? Layout, bool MultiVersion, bool WorkflowNone,
        int? TemplateId, string? TemplateCode);
}
