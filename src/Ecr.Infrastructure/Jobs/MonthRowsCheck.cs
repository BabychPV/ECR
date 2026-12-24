using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-month-rows-two-numbers: the nightly rule about year tables that hold their months in rows. It names a table whose rows are the twelve
/// months of the year although nobody recorded it (<see cref="RowMonthFill"/> left it, or it was imported later): it keeps a copy in every
/// month, so one cell can show two numbers. And it names a value typed into a copy that is not read any more.
/// </summary>
/// <param name="db">Context.</param>
/// <param name="routing">Whether year tables are kept once a year at all; without it every copy is read.</param>
internal sealed class MonthRowsCheck(EcrDbContext db, bool routing)
{
    /// <summary>Rule code.</summary>
    public const string Rule = "MONTHS_IN_ROWS";

    /// <summary>Findings, at most <paramref name="limit"/> of each kind; two commands whatever the number of documents.</summary>
    /// <param name="limit">The most findings of one kind.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<List<MonthRowsFindings>> RunAsync(int limit, CancellationToken ct)
        => [new("cfg.TableDef", await NotRecordedAsync(limit, ct).ConfigureAwait(false)),
            new("doc.TableInstance", routing ? await NotShownAsync(limit, ct).ConfigureAwait(false) : [])];

    private async Task<List<MonthRowsFinding>> NotRecordedAsync(int limit, CancellationToken ct)
    {
        var rows = await (
                from table in db.TableDefs.AsNoTracking()
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                join row in db.RowDefs.AsNoTracking() on table.Id equals row.TableDefId
                where version.Layout == TemplateLayout.YearWithMonthColumns
                      && (version.Status == TemplateVersionStatus.Published || db.TableInstances.Any(i => i.TableDefId == table.Id))
                      && !table.IsDeleted && !sheet.IsDeleted && !row.IsDeleted
                      && (table.LayoutKind == TableLayoutKind.Static || table.LayoutKind == TableLayoutKind.MonthsInRows)
                      && !db.RowDefs.Any(r => r.TableDefId == table.Id && !r.IsDeleted && r.MonthNumber != null)
                      && db.RowDefs.Count(r => r.TableDefId == table.Id && !r.IsDeleted && r.ParentRowDefId == null) == 12
                select new { Row = row, Table = table.Code, Sheet = sheet.Code, VersionId = version.Id })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. rows.GroupBy(r => r.Row.TableDefId).OrderBy(t => t.Key)
                .Where(t => RowMonthProof.Prove(t.Select(r => r.Row)).Months is not null)
                .Take(limit)
                .Select(t => new MonthRowsFinding(
                    t.Key,
                    ConsistencyCheckJob.FindingText(
                        "MONTHS_IN_ROWS_NOT_RECORDED",
                        ("table", t.First().Table), ("sheet", t.First().Sheet), ("versionId", t.First().VersionId)),
                    null)),
        ];
    }

    private async Task<List<MonthRowsFinding>> NotShownAsync(int limit, CancellationToken ct)
    {
        var found = await db.Database
            .SqlQuery<HiddenValue>(
                $"""
                 SELECT TOP ({limit}) i.Id, i.DocumentId, i.PeriodKey, t.Code AS TableCode
                   FROM cfg.TableDef AS t
                   JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                   JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.Layout = {(byte)TemplateLayout.YearWithMonthColumns}
                   JOIN doc.TableInstance AS i ON i.TableDefId = t.Id AND i.SheetCopyId IS NULL
                   JOIN doc.Document AS d ON d.Id = i.DocumentId
                  WHERE t.LayoutKind = {(byte)TableLayoutKind.PerPeriodInstance}
                    AND EXISTS (SELECT 1 FROM cfg.RowDef AS m WHERE m.TableDefId = t.Id AND m.IsDeleted = 0 AND m.MonthNumber IS NOT NULL)
                    AND EXISTS (SELECT 1 FROM doc.Period AS p
                                 WHERE p.ProjectId = d.ProjectId AND p.PeriodKey / 100 = i.PeriodKey / 100 AND p.PeriodKey < i.PeriodKey)
                    AND EXISTS (SELECT 1 FROM doc.TableRow AS r
                                  JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.IsCalculated = 0 AND c.IsEmpty = 0
                                 WHERE r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0)
                  ORDER BY i.Id
                 """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. found.Select(f => new MonthRowsFinding(
                f.Id,
                ConsistencyCheckJob.FindingText(
                    "MONTHS_IN_ROWS_NOT_SHOWN", ("documentId", f.DocumentId), ("period", f.PeriodKey), ("table", f.TableCode)),
                f.PeriodKey)),
        ];
    }

    private sealed record HiddenValue(long Id, long DocumentId, int PeriodKey, string TableCode);
}

/// <summary>Findings of <see cref="MonthRowsCheck"/> about one kind of thing.</summary>
/// <param name="EntityType">What the ids are of.</param>
/// <param name="Found">Findings.</param>
internal sealed record MonthRowsFindings(string EntityType, List<MonthRowsFinding> Found);

/// <summary>One finding.</summary>
/// <param name="Id">Table or its instance.</param>
/// <param name="Text">Envelope of the text.</param>
/// <param name="PeriodKey">Month; <c>null</c> - of no month.</param>
internal sealed record MonthRowsFinding(long Id, string Text, int? PeriodKey);
