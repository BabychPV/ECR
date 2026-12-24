using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-month-rows-two-numbers: the nightly rule about year tables that hold their months in rows. It names a table whose rows are the months of
/// the year although nobody recorded it (<see cref="RowMonthFill"/> left it, or it was made later): it keeps a copy in every month, so one cell
/// can show two numbers. The finding says what stands against one table of the year, and what to do about it; also when the rows do not prove
/// the months. And it names a value typed into a copy that is not read any more.
/// </summary>
/// <param name="db">Context.</param>
/// <param name="routing">Whether year tables are kept once a year at all; without it every copy is read.</param>
/// <param name="compareSeconds">The most seconds one table is compared.</param>
internal sealed class MonthRowsCheck(EcrDbContext db, bool routing, int compareSeconds = RowMonthFillDoubts.DefaultCompareSeconds)
{
    /// <summary>Rule code.</summary>
    public const string Rule = "MONTHS_IN_ROWS";

    /// <summary>A fixed table is taken for months when its top rows name more than half of them.</summary>
    private const int Likely = 7;

    /// <summary>Twelve months with a total or a heading each; more rows on the top level are something else.</summary>
    private const int MostTopRows = 24;

    /// <summary>Findings, at most <paramref name="limit"/> of each kind; the number of commands grows with the tables that are named, not with documents.</summary>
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
                      && (version.Status == TemplateVersionStatus.Published || db.Documents.Any(
                          d => d.TemplateId == version.TemplateId && db.Periods.Any(
                              p => p.ProjectId == d.ProjectId && db.TableInstances.Any(
                                  i => i.PeriodKeyValue == p.PeriodKeyValue && i.DocumentId == d.Id && i.TableDefId == table.Id)))
                          || db.TemplateVersions.Any(main => main.TemplateId == version.TemplateId && db.Projects.Any(
                              project => project.TemplateVersionId == main.Id && db.Documents.Any(
                                  d => d.ProjectId == project.Id && d.TemplateId == null && db.Periods.Any(
                                      p => p.ProjectId == d.ProjectId && db.TableInstances.Any(
                                          i => i.PeriodKeyValue == p.PeriodKeyValue && i.DocumentId == d.Id && i.TableDefId == table.Id))))))
                      && !table.IsDeleted && !sheet.IsDeleted && !row.IsDeleted
                      && (table.LayoutKind == TableLayoutKind.Static || table.LayoutKind == TableLayoutKind.MonthsInRows)
                      && !db.RowDefs.Any(r => r.TableDefId == table.Id && !r.IsDeleted && r.MonthNumber != null)
                      && (table.LayoutKind == TableLayoutKind.MonthsInRows
                          || (db.RowDefs.Count(r => r.TableDefId == table.Id && !r.IsDeleted && r.ParentRowDefId == null) >= Likely
                              && db.RowDefs.Count(r => r.TableDefId == table.Id && !r.IsDeleted && r.ParentRowDefId == null) <= MostTopRows))
                select new { Row = row, Table = table.Code, Sheet = sheet.Code, VersionId = version.Id, table.LayoutKind })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var found = new List<MonthRowsFinding>();
        foreach (var table in rows.GroupBy(r => r.Row.TableDefId).OrderBy(t => t.Key))
        {
            var first = table.First();
            var top = table.Select(r => r.Row).Where(r => r.ParentRowDefId is null).ToList();
            var recognised = RowMonthProof.Recognised(top);
            if (found.Count == limit || (recognised < Likely && first.LayoutKind != TableLayoutKind.MonthsInRows))
            {
                continue;
            }

            // One text of nine names the setting; the others leave it out.
            var name = new (string, object)[] { ("table", first.Table), ("sheet", first.Sheet), ("versionId", first.VersionId), ("setting", RowMonthFillDoubts.CompareSecondsKey) };
            string text;
            if (RowMonthProof.Prove(table.Select(r => r.Row)).Months is null)
            {
                text = ConsistencyCheckJob.FindingText("MONTHS_IN_ROWS_NOT_PROVEN", [.. name, ("rows", top.Count), ("months", recognised)]);
            }
            else if (await RowMonthFillDoubts.FindAsync(db, table.Key, compareSeconds, ct).ConfigureAwait(false) is { } doubt)
            {
                text = ConsistencyCheckJob.FindingText(
                    doubt.Finding, doubt.Periods is { } periods ? [.. name, ("periods", periods)] : name);
            }
            else
            {
                text = ConsistencyCheckJob.FindingText("MONTHS_IN_ROWS_NOT_RECORDED", name);
            }

            found.Add(new MonthRowsFinding(table.Key, text, null));
        }

        return found;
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
                  CROSS APPLY (SELECT x.Id, x.ProjectId FROM doc.Document AS x WITH (FORCESEEK) WHERE x.TemplateId = v.TemplateId
                               UNION ALL
                               SELECT x.Id, x.ProjectId
                                 FROM cfg.TemplateVersion AS main
                                 JOIN doc.Project AS project ON project.TemplateVersionId = main.Id
                                 JOIN doc.Document AS x WITH (FORCESEEK (UQ_Document (ProjectId))) ON x.ProjectId = project.Id AND x.TemplateId IS NULL
                                WHERE main.TemplateId = v.TemplateId) AS d
                   JOIN doc.Period AS month WITH (FORCESEEK) ON month.ProjectId = d.ProjectId
                   JOIN doc.TableInstance AS i WITH (FORCESEEK) ON i.PeriodKey = month.PeriodKey AND i.DocumentId = d.Id AND i.TableDefId = t.Id AND i.SheetCopyId IS NULL
                  WHERE t.LayoutKind = {(byte)TableLayoutKind.PerPeriodInstance}
                    AND EXISTS (SELECT 1 FROM cfg.RowDef AS m WHERE m.TableDefId = t.Id AND m.IsDeleted = 0 AND m.MonthNumber IS NOT NULL)
                    AND EXISTS (SELECT 1 FROM doc.Period AS p WITH (FORCESEEK)
                                 WHERE p.ProjectId = d.ProjectId AND p.PeriodKey / 100 = i.PeriodKey / 100 AND p.PeriodKey < i.PeriodKey)
                    AND EXISTS (SELECT 1 FROM doc.TableRow AS r
                                  JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.IsCalculated = 0 AND c.IsEmpty = 0
                                 WHERE r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0)
                  ORDER BY i.Id
                 OPTION (FORCE ORDER, LOOP JOIN)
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
