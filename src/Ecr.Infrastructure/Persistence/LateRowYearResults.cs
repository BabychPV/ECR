using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Results of the whole year that a row does not get: they are worked out in the first month, and that month was approved before the row
/// (<see cref="LateRowRule"/>) or the column (<see cref="LateColumnRule"/>) was added. No run writes such an entry, because a run
/// leaves the approved sheet out; it is read from the approval, the rows and the marks of the columns, so it goes by itself when the month is
/// reopened. One entry per column.
/// </summary>
/// <remarks>
/// A row that the methodology leaves out (an inactive one) gets no number after a reopening either, so nobody is asked to reopen for it:
/// the same rule as in the run, <see cref="IRowExclusion"/>, takes such rows out.
/// </remarks>
internal static class LateRowYearResults
{
    /// <summary>Whether the column <c>c</c> was added after the approval <c>a</c>; then no row of it has a result.</summary>
    internal const string LateColumn = """
        EXISTS (SELECT 1 FROM wf.ApprovedLateColumn m WHERE m.ApprovalStateId = a.Id AND m.ColumnDefId = c.Id)
        """;

    /// <summary>
    /// A row <c>r</c> of the instance <c>i</c>, added after the approval <c>a</c> or any row of a column that was (<c>col.IsLate</c>), that the
    /// binding <c>b</c> gave no current result.
    /// </summary>
    private const string LateRow = $"""
        r.PeriodKey = a.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0
                       AND (col.IsLate = 1 OR (r.RowDefId IS NULL AND r.Id > a.ApprovedRowMark))
                       -- An administrator may calculate an approved month too.
                       AND NOT EXISTS (SELECT 1 FROM calc.MethodologyVersion mv
                                       JOIN calc.CalculationResult q ON q.PeriodKey = a.PeriodKey AND q.DocumentId = a.DocumentId
                                            AND q.MethodologyVersionId = mv.Id AND q.OutputCode = b.OutputCode
                                       JOIN calc.CalculationRun run ON run.Id = q.CalculationRunId AND run.Status = N'{CalculationRun.CurrentStatus}'
                                       WHERE mv.MethodologyId = b.MethodologyId AND q.TableInstanceId = i.Id AND q.SourceRowKey = r.RowKey)
        """;

    /// <summary>
    /// The approved original sheets of a first month of a year layout, for a few documents: the only ones that can have an entry. Everything else
    /// (<see cref="ListSql"/>) is asked about these alone, and not at all when there are none.
    /// </summary>
    private const string ApprovedSheetsSql = $"""
        SELECT a.Id AS [Value]
        FROM (SELECT d.Id AS d, d.ProjectId AS j
              FROM (SELECT DISTINCT CAST(k.value AS bigint) AS id FROM OPENJSON(@lateDocuments) k) w
              INNER LOOP JOIN doc.Document d ON d.Id = w.id) x
        {OutdatedYearResults.ApprovalsSql}
        {Hints}
        """;

    /// <summary>
    /// The sheets <see cref="ApprovedSheetsSql"/> gave: <c>a</c> - approval, <c>x</c> - its document (<c>d</c>) and project (<c>j</c>), <c>s</c> - sheet.
    /// </summary>
    /// <remarks>
    /// The months are not a parameter here. The server plans a statement for the values of whoever asks first and keeps that plan for everybody:
    /// planned for a month nobody has, this one took twelve processors and 99 MB for every document after it. A list of sheets gives every
    /// caller the same plan. The state is asked again, because a sheet may have been returned in between.
    /// </remarks>
    internal const string FromApprovedSheetsSql = """
        FROM (SELECT DISTINCT CAST(k.value AS bigint) AS id FROM OPENJSON(@lateApprovals) k) w
        INNER LOOP JOIN wf.ApprovalState a ON a.Id = w.id AND a.Status = 2   -- 2: Approved
        INNER LOOP JOIN doc.Document d ON d.Id = a.DocumentId
        CROSS APPLY (SELECT d.Id AS d, d.ProjectId AS j) x
        INNER LOOP JOIN cfg.SheetDef s ON s.Id = a.SheetDefId
        """;

    /// <summary>
    /// The columns, after <see cref="FromApprovedSheetsSql"/>: <c>t</c> - table, <c>c</c> - column, <c>b</c> - binding, <c>late</c> - the first
    /// row and the number of rows without a current result, those the methodology leaves out included (<see cref="FindAsync"/> takes them out).
    /// </summary>
    /// <remarks>The order is fixed: the approvals of a document are few, and only the approved sheets of the first month ask for rows.</remarks>
    private const string ColumnsSql = $"""
        INNER LOOP JOIN cfg.TableDef t ON t.SheetDefId = s.Id AND t.IsDeleted = 0
        INNER LOOP JOIN cfg.CalculationBinding b ON b.TableDefId = t.Id AND b.IsActive = 1
        INNER LOOP JOIN cfg.ColumnDef c ON c.Id = b.ColumnDefId AND c.DataType = @calculated AND c.IsMonthColumn = 0 AND c.IsDeleted = 0
        INNER LOOP JOIN doc.TableInstance i ON i.PeriodKey = a.PeriodKey AND i.DocumentId = a.DocumentId AND i.TableDefId = t.Id AND i.SheetCopyId IS NULL
        CROSS APPLY (SELECT CASE WHEN {LateColumn} THEN 1 ELSE 0 END AS IsLate) col
        CROSS APPLY (SELECT MIN(r.RowKey) AS firstRow, COUNT(*) AS n
                     FROM doc.TableRow r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                     WHERE {LateRow}) late
        WHERE late.n > 0
          AND (a.ApprovedRowMark IS NOT NULL OR EXISTS (SELECT 1 FROM wf.ApprovedLateColumn e WHERE e.ApprovalStateId = a.Id))
        """;

    /// <summary>
    /// After the approvals <c>a</c> (<see cref="OutdatedYearResults.ApprovalsSql"/>): those with a row or a column added after the approval,
    /// whether its results are missing or not. Cheap: the list of documents asks it for every document.
    /// </summary>
    public const string ApprovedBeforeRowsSql = """
        INNER LOOP JOIN cfg.TableDef t ON t.SheetDefId = a.SheetDefId AND t.IsDeleted = 0
        INNER LOOP JOIN doc.TableInstance i ON i.PeriodKey = a.PeriodKey AND i.DocumentId = a.DocumentId AND i.TableDefId = t.Id AND i.SheetCopyId IS NULL
        WHERE EXISTS (SELECT 1 FROM wf.ApprovedLateColumn m JOIN cfg.ColumnDef c ON c.Id = m.ColumnDefId
                      WHERE m.ApprovalStateId = a.Id AND c.TableDefId = t.Id)
           OR (a.ApprovedRowMark IS NOT NULL
               AND EXISTS (SELECT 1 FROM doc.TableRow r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                           WHERE r.PeriodKey = a.PeriodKey AND r.TableInstanceId = i.Id AND r.IsDeleted = 0 AND r.RowDefId IS NULL
                             AND r.Id > a.ApprovedRowMark))
        """;

    private const string ListSql = $"""
        SELECT a.DocumentId, x.j AS ProjectId, s.TemplateVersionId, i.Id AS InstanceId, a.ApprovedRowMark AS RowMark, col.IsLate, b.OutputCode,
               CAST(CASE WHEN EXISTS (SELECT 1 FROM doc.DocumentSheet h JOIN cfg.SheetDef hs ON hs.Id = h.SheetDefId
                                      WHERE h.DocumentId = a.DocumentId AND h.IsIncluded = 0 AND h.CopyOfId IS NULL AND hs.Code = s.Code)
                         THEN 1 ELSE 0 END AS bit) AS Excluded,
               a.PeriodKey, t.Id AS TableDefId, t.Code AS TableCode, c.Id AS ColumnDefId, c.Code AS ColumnCode, b.MethodologyId,
               (SELECT m.Code FROM calc.Methodology m WHERE m.Id = b.MethodologyId) AS MethodologyCode, late.firstRow AS FirstRowKey, late.n AS [Rows], ISNULL(a.ApprovedAt, a.SubmittedAt) AS ApprovedAt,
               CAST(NULL AS datetime2) AS Since
        {FromApprovedSheetsSql}
        {ColumnsSql}
        """;

    /// <summary>Neither spreads over processors nor asks for memory to join: there are few sheets, and each is looked up.</summary>
    private const string Hints = "OPTION (LOOP JOIN, MAXDOP 1)";

    private const string ListAloneSql = $"{ListSql}\n{Hints}";

    internal static readonly string ListWithOutdatedSql = $"{ListSql}\nUNION ALL\n{OutdatedYearResults.ListSql}\n{Hints}";

    /// <summary>
    /// The rows of the entries whose methodology has a rule, with the values the rule asks for: one line per row and column. A column of a
    /// month is kept in that month, every other one in the first month of the year, which is the approved one (<c>IMonthColumnRouter</c>).
    /// </summary>
    private const string RowsSql = $"""
        SELECT a.n AS Entry, r.RowKey, w.id AS ColumnDefId, CAST(CASE WHEN v.IsEmpty IS NULL THEN 0 ELSE 1 END AS bit) AS Stored,
               v.ValueString, v.ValueNumeric, v.ValueRegistryEntryId, v.ValueBool
        FROM OPENJSON(@lateEntries) WITH (n int, DocumentId bigint, ProjectId int, PeriodKey int, TableDefId int, InstanceId bigint,
                                          ApprovedRowMark bigint, IsLate int, MethodologyId int, OutputCode nvarchar(100), cols nvarchar(max) AS JSON) a
        CROSS APPLY (SELECT a.InstanceId AS Id) i
        CROSS APPLY (SELECT a.MethodologyId, a.OutputCode) b
        CROSS APPLY (SELECT a.IsLate) col
        INNER LOOP JOIN doc.TableRow r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
          ON {LateRow}
        OUTER APPLY (SELECT c.Id AS id, ISNULL((SELECT p.PeriodKey FROM doc.Period p
                                                WHERE c.IsMonthColumn = 1 AND p.ProjectId = a.ProjectId
                                                  AND p.PeriodKey = a.PeriodKey / 100 * 100 + c.MonthNumber), a.PeriodKey) AS kept
                     FROM OPENJSON(a.cols) j JOIN cfg.ColumnDef c ON c.Id = CAST(j.value AS int)) w
        OUTER APPLY (SELECT TOP (1) cv.IsEmpty, cv.ValueString, cv.ValueNumeric, cv.ValueRegistryEntryId, cv.ValueBool
                     FROM doc.TableInstance oi
                     JOIN doc.TableRow o ON o.PeriodKey = w.kept AND o.TableInstanceId = oi.Id AND o.RowKey = r.RowKey AND o.IsDeleted = 0
                     JOIN doc.CellValue cv ON cv.PeriodKey = w.kept AND cv.TableRowId = o.Id AND cv.ColumnDefId = w.id
                     WHERE oi.PeriodKey = w.kept AND oi.DocumentId = a.DocumentId AND oi.TableDefId = a.TableDefId AND oi.SheetCopyId IS NULL
                     ORDER BY o.Id) v
        """;

    /// <summary>The entries of the months, in the order of tables and columns, together with those of <see cref="OutdatedYearResults"/>.</summary>
    /// <param name="db">Context.</param>
    /// <param name="exclusion">Which rows a methodology leaves out; <c>null</c> - worked out over the same context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months of one or more years.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>One small command while no first month is approved, two while no row is found; then <see cref="FindAsync"/> and the headers of the columns.</remarks>
    public static async Task<ILookup<int, CalculationIssueRow>> ListAsync(
        EcrDbContext db, IRowExclusion? exclusion, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var found = periodKeys.Count == 0
            ? []
            : (await FindAsync(db, exclusion, [documentId], periodKeys.Min(), periodKeys.Max(), withOutdated: true, ct).ConfigureAwait(false))
                .FindAll(f => f.Rows > 0 && periodKeys.Contains(f.PeriodKey));
        if (found.Count == 0)
        {
            return Array.Empty<CalculationIssueRow>().ToLookup(_ => 0);
        }

        var ids = found.Select(f => f.ColumnDefId).Distinct().ToList();
        var headers = await db.ColumnDefs.AsNoTracking().Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.HeaderL10n, ct).ConfigureAwait(false);
        return found
            .OrderBy(f => f.PeriodKey).ThenBy(f => f.TableDefId).ThenBy(f => f.ColumnCode, StringComparer.Ordinal)
            .ToLookup(
                f => f.PeriodKey,
                f => f.Since is { } since
                    ? OutdatedYearResults.Entry(f.TableDefId, f.TableCode, f.ColumnCode, (f.MethodologyId, f.MethodologyCode), (f.FirstRowKey, f.Rows), since)
                    : new CalculationIssueRow(
                    f.TableDefId, f.TableCode, SheetCopyId: null, RowNumber: 0, f.FirstRowKey, ICalculationIssueStore.YearResultMissing,
                    f.MethodologyCode, DateTime.SpecifyKind(f.ApprovedAt, DateTimeKind.Utc), f.MethodologyId, f.ColumnCode, Digits(f.PeriodKey % 100),
                    f.Rows)
                {
                    HeldColumn = new CalculationIssueColumn(f.ColumnDefId, f.ColumnCode, headers[f.ColumnDefId]),
                    RowKeys = f.RowKeys,
                });

        static string Digits(int month) => string.Concat(Enumerable.Range(1, 12).Select(m => m == month ? '1' : '0'));
    }

    /// <summary>
    /// How many columns of each document miss a result of the year; a document without any is not in the answer. Sheets that are excluded
    /// from their document are not counted, as in the counts.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="exclusion">Which rows a methodology leaves out; <c>null</c> - worked out over the same context.</param>
    /// <param name="documentIds">Documents <see cref="ApprovedBeforeRowsSql"/> gave.</param>
    /// <param name="from">First month.</param>
    /// <param name="to">Last month.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyDictionary<long, int>> CountAsync(
        EcrDbContext db, IRowExclusion? exclusion, IReadOnlyCollection<long> documentIds, int from, int to, CancellationToken ct)
        => (await FindAsync(db, exclusion, documentIds, from, to, withOutdated: false, ct).ConfigureAwait(false))
            .Where(f => !f.Excluded && f.Rows > 0)
            .GroupBy(f => f.DocumentId)
            .ToDictionary(g => g.Key, g => g.Select(f => (f.PeriodKey, f.TableDefId, f.ColumnCode)).Distinct().Count());

    /// <summary>The entries with the rows the methodology counts; an entry without any is kept with no rows.</summary>
    /// <remarks>
    /// The commands do not grow with the documents: the approved sheets, the entries, the versions and the months of the methodologies, the rows of those with a
    /// rule; the rule of a table is read once per version of its methodology.
    /// </remarks>
    private static async Task<List<Found>> FindAsync(
        EcrDbContext db, IRowExclusion? exclusion, IReadOnlyCollection<long> documentIds, int from, int to, bool withOutdated, CancellationToken ct)
    {
        // Not composed (ToListAsync): the hints stand at the end of the statement.
        var sheets = await db.Database
            .SqlQueryRaw<long>(
                ApprovedSheetsSql,
                Json("@lateDocuments", JsonSerializer.Serialize(documentIds)),
                new Microsoft.Data.SqlClient.SqlParameter("@lateFrom", from),
                new Microsoft.Data.SqlClient.SqlParameter("@lateTo", to))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (sheets.Count == 0)
        {
            return [];
        }

        var found = await db.Database
            .SqlQueryRaw<Found>(
                withOutdated ? ListWithOutdatedSql : ListAloneSql,
                Json("@lateApprovals", JsonSerializer.Serialize(sheets)),
                new Microsoft.Data.SqlClient.SqlParameter("@calculated", (byte)CellDataType.Calculated))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (found.Count == 0)
        {
            return found;
        }

        using var own = exclusion is null ? RowExclusionFactory.ForDatabase(db) : null;
        var rules = await RulesAsync(db, exclusion ?? own!.Provider, found, ct).ConfigureAwait(false);

        // The cells are marked in the grid, so a list names every row; the counts need the rows only where a rule leaves some out.
        var asked = rules.ToDictionary(r => r.Key, r => (IReadOnlyCollection<int>)r.Value.ColumnIds);
        if (withOutdated)
        {
            foreach (var n in Enumerable.Range(0, found.Count).Where(n => found[n].Since is null && found[n].Rows > 0))
            {
                asked.TryAdd(n, []);
            }
        }

        if (asked.Count == 0)
        {
            return found;
        }

        var entries = asked.Select(r => new
        {
            n = r.Key,
            found[r.Key].DocumentId,
            found[r.Key].ProjectId,
            found[r.Key].PeriodKey,
            found[r.Key].TableDefId,
            found[r.Key].InstanceId,
            ApprovedRowMark = found[r.Key].RowMark,
            found[r.Key].IsLate,
            found[r.Key].MethodologyId,
            found[r.Key].OutputCode,
            cols = r.Value,
        });
        var values = await db.Database
            .SqlQueryRaw<RowValue>(RowsSql, Json("@lateEntries", JsonSerializer.Serialize(entries)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var rowsOf = values.ToLookup(v => v.Entry);
        foreach (var entry in asked.Keys)
        {
            var counted = rowsOf[entry]
                .GroupBy(v => v.RowKey, StringComparer.Ordinal)
                .Where(row => !rules.TryGetValue(entry, out var rule) || IsCounted(rule, row))
                .Select(row => row.Key)
                .Order(StringComparer.Ordinal)
                .ToList();
            found[entry] = found[entry] with { Rows = counted.Count, FirstRowKey = counted.FirstOrDefault() ?? found[entry].FirstRowKey, RowKeys = counted };
        }

        return found;

        static bool IsCounted(RowExclusionRule rule, IGrouping<string, RowValue> row)
        {
            var stored = row.Where(v => v.Stored && v.ColumnDefId is not null).ToDictionary(v => v.ColumnDefId!.Value, v => v.Text);
            return rule.Classify(column => stored.GetValueOrDefault(column), row.Key, stored.ContainsKey) == RowExclusionOutcome.Included;
        }
    }

    /// <summary>The rule of each entry (by its place in the list) that has one: of the version the first month is calculated with.</summary>
    private static async Task<Dictionary<int, RowExclusionRule>> RulesAsync(
        EcrDbContext db, IRowExclusion exclusion, List<Found> found, CancellationToken ct)
    {
        var methodologyIds = found.Select(f => f.MethodologyId).Distinct().ToList();
        var versions = (await db.MethodologyVersions.AsNoTracking()
                .Where(v => methodologyIds.Contains(v.MethodologyId) && v.EffectiveFrom != null
                            && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated))
                .Select(v => new { v.Id, v.MethodologyId, v.Version, v.EffectiveFrom, v.Engine })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(v => v.MethodologyId);
        var projectIds = found.Select(f => f.ProjectId).Distinct().ToList();
        var months = found.Select(f => f.PeriodKey).Distinct().ToList();
        var ends = await db.Periods.AsNoTracking()
            .Where(p => projectIds.Contains(p.ProjectId) && months.Contains(p.PeriodKeyValue))
            .ToDictionaryAsync(p => (p.ProjectId, p.PeriodKeyValue), p => p.PeriodEnd, ct)
            .ConfigureAwait(false);

        var rules = new Dictionary<int, RowExclusionRule>();
        for (var n = 0; n < found.Count; n++)
        {
            var entry = found[n];
            if (entry.Since is not null)
            {
                continue;
            }

            var version = ends.TryGetValue((entry.ProjectId, entry.PeriodKey), out var end)
                ? versions[entry.MethodologyId]
                    .Where(v => v.EffectiveFrom <= end)
                    .OrderByDescending(v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id), MethodologyVersionKey.Currency)
                    .FirstOrDefault()
                : null;
            if (version is null)
            {
                found[n] = entry with { Rows = 0 }; // Nothing is worked out in that month, reopened or not.
                continue;
            }

            var rule = (await exclusion
                .ForVersionsAsync(
                    entry.TemplateVersionId, entry.TableDefId,
                    [new RowExclusionVersion(version.Id, entry.MethodologyId, version.Engine)], ct)
                .ConfigureAwait(false))[version.Id];
            if (!ReferenceEquals(rule, RowExclusionRule.None) && !rule.IsInert)
            {
                rules[n] = rule;
            }
        }

        return rules;
    }

    private static Microsoft.Data.SqlClient.SqlParameter Json(string name, string value)
        => new(name, System.Data.SqlDbType.NVarChar, -1) { Value = value };

    private sealed record RowValue(
        int Entry, string RowKey, int? ColumnDefId, bool Stored, string? ValueString, decimal? ValueNumeric, long? ValueRegistryEntryId, bool? ValueBool)
    {
        /// <summary>As the run compares it (<c>MethodologyRuleMatcher.Text</c>).</summary>
        public string? Text => ValueString
                               ?? ValueNumeric?.ToString(CultureInfo.InvariantCulture)
                               ?? ValueRegistryEntryId?.ToString(CultureInfo.InvariantCulture)
                               ?? ValueBool?.ToString();
    }

    private sealed record Found(
        long DocumentId, int ProjectId, int TemplateVersionId, long InstanceId, long? RowMark, int IsLate, string OutputCode, bool Excluded, int PeriodKey, int TableDefId, string TableCode, int ColumnDefId, string ColumnCode, int MethodologyId, string MethodologyCode,
        string FirstRowKey, int Rows, DateTime ApprovedAt, DateTime? Since)
    {
        /// <summary>The rows themselves; <c>null</c> - not asked for.</summary>
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public IReadOnlyList<string>? RowKeys { get; init; }
    }
}
