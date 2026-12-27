// src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Rows.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// Rows added or deleted since the approval in a table that the approved sheet reads: a sum or a count over the rows would be another one today,
/// and the journal of cells says nothing of it.
/// </content>
internal static partial class ApprovedReadsMark
{
    /// <summary>
    /// How many records of rows are looked up in all months together. The lookups are the price, not the months: a year keeps the rows of all months
    /// in its first one.
    /// </summary>
    internal const int RowRecords = 10_000;

    /// <summary>Rows of a table that are in a month now and were not at a moment, or the other way round.</summary>
    /// <param name="Since">The moment.</param>
    /// <param name="PeriodKey">Month of the records.</param>
    /// <param name="TableCode">Table.</param>
    /// <param name="RowId">The lowest id of these rows, the one of the moment if they were there; 0 - older than any approval.</param>
    /// <param name="At">When the first of them changed.</param>
    /// <param name="Was">They were there at the moment. A row added since is <c>false</c>, except in a month that was not compared.</param>
    /// <param name="SheetCopyId">The copy of the sheet they are on, 0 - the original; <c>null</c> - not known: in such a month, or the page is gone.</param>
    internal sealed record RowsChanged(
        DateTime Since, int PeriodKey, string TableCode, long RowId, DateTime At, bool Was, long? SheetCopyId = null);

    /// <summary>
    /// The months are counted from the index alone. The records of the months with the fewest, up to <see cref="RowRecords"/> together, are looked up
    /// and compared row by row: a row that was added and deleted again is no change, nor is a deleted one that was restored. ⛔ Of any other month
    /// every table that has a record is named, without a comparison: a mark too many, never a change that is not seen. An entry of a migration
    /// without a row counts there too: only the lookup tells it from the record of a row.
    /// ⛔ A row that came back under its key with another id is a change, also with the values it had: the sync of events deletes a row with its cells
    /// and records none of them, so nothing here knows what they were, and an event that came back empty takes its volume out of the sums.
    /// </summary>
    private static readonly string RowsSql = $"""
        DECLARE @s TABLE (Since datetime2(7) NOT NULL PRIMARY KEY);
        INSERT INTO @s (Since) SELECT DISTINCT CAST(j.[value] AS datetime2(7)) FROM OPENJSON(@moments) AS j;

        DECLARE @m TABLE (PeriodKey int NOT NULL PRIMARY KEY, Compared bit NOT NULL);
        INSERT INTO @m (PeriodKey, Compared)
        SELECT g.PeriodKey, CASE WHEN SUM(g.Records) OVER (ORDER BY g.Records, g.PeriodKey ROWS UNBOUNDED PRECEDING) <= @rows THEN 1 ELSE 0 END
          FROM (SELECT c.PeriodKey, COUNT_BIG(*) AS Records
                  FROM aud.RowChange AS c
                 WHERE c.DocumentId = @document AND c.ChangedAt > @since AND {RowOrigins("c")}
                 GROUP BY c.PeriodKey) AS g
        OPTION (RECOMPILE);

        DECLARE @w TABLE (PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL, RowKey nvarchar(100) NOT NULL, ChangedAt datetime2(3) NOT NULL,
                          Id bigint NOT NULL, TableDefId int NOT NULL, RowId bigint NOT NULL, Action tinyint NOT NULL,
                          PRIMARY KEY (PeriodKey, TableInstanceId, RowKey, ChangedAt, Id));
        -- A migration adds rows of the template, and those belong to every month whatever their id: 0, older than any approval.
        INSERT INTO @w (PeriodKey, TableInstanceId, RowKey, ChangedAt, Id, TableDefId, RowId, Action)
        SELECT x.PeriodKey, x.TableInstanceId, x.RowKey, x.ChangedAt, x.Id, x.TableDefId,
               CASE WHEN x.Origin = N'{CellChangeOrigins.VersionMigration}' THEN 0 ELSE x.TableRowId END, x.Action
          FROM @m AS m
         CROSS APPLY (SELECT TOP (@rows) k.ChangedAt, k.Id
                        FROM aud.RowChange AS k WITH (FORCESEEK, INDEX(IX_RowChange_Document))
                       WHERE k.DocumentId = @document AND k.PeriodKey = m.PeriodKey AND k.ChangedAt > @since AND {RowOrigins("k")}) AS c
          JOIN aud.RowChange AS x ON x.ChangedAt = c.ChangedAt AND x.Id = c.Id
         WHERE m.Compared = 1 AND x.TableRowId <> 0
        OPTION (RECOMPILE, LOOP JOIN);

        -- The first record says whether the row was there, the last one whether it is: a deleted row was, an added one was not.
        -- ROWS: the usual frame of a window is kept on disk. 10,000 records and 12 approvals: 896,000 reads with it, 56,000 with this one.
        WITH ends AS (
            SELECT s.Since, w.PeriodKey, w.TableDefId, w.TableInstanceId, w.ChangedAt AS At, w.RowId AS FirstId,
                   CASE WHEN w.Action = @deleted THEN 1 ELSE 0 END AS Was,
                   ROW_NUMBER() OVER (PARTITION BY s.Since, w.PeriodKey, w.TableInstanceId, w.RowKey ORDER BY w.ChangedAt, w.Id) AS R,
                   CASE WHEN FIRST_VALUE(w.Action) OVER (PARTITION BY s.Since, w.PeriodKey, w.TableInstanceId, w.RowKey
                                                         ORDER BY w.ChangedAt DESC, w.Id DESC ROWS UNBOUNDED PRECEDING) = @deleted THEN 0 ELSE 1 END AS IsNow,
                   FIRST_VALUE(w.RowId) OVER (PARTITION BY s.Since, w.PeriodKey, w.TableInstanceId, w.RowKey
                                              ORDER BY w.ChangedAt DESC, w.Id DESC ROWS UNBOUNDED PRECEDING) AS LastId
              FROM @s AS s
              JOIN @w AS w ON w.ChangedAt > s.Since)
        -- The pages are looked up once each, after the rows are put together. Of a month that is not compared they are not known: the index has none.
        SELECT f.Since AS Since, f.PeriodKey AS PeriodKey, t.Code AS TableCode, MIN(f.RowId) AS RowId, MIN(f.At) AS At, CAST(f.Was AS bit) AS Was,
               CASE WHEN i.Id IS NULL THEN NULL ELSE ISNULL(i.SheetCopyId, 0) END AS SheetCopyId
          FROM (SELECT e.Since, e.PeriodKey, e.TableDefId, e.TableInstanceId, e.Was,
                       MIN(CASE WHEN e.Was = 1 THEN e.FirstId ELSE e.LastId END) AS RowId, MIN(e.At) AS At
                  FROM ends AS e
                 WHERE e.R = 1 AND (e.Was <> e.IsNow OR (e.Was = 1 AND e.FirstId <> e.LastId))
                 GROUP BY e.Since, e.PeriodKey, e.TableDefId, e.TableInstanceId, e.Was
                UNION ALL
                SELECT s.Since, c.PeriodKey, c.TableDefId, CAST(NULL AS bigint), 1, CAST(0 AS bigint), MIN(c.ChangedAt)
                  FROM @m AS m
                  JOIN aud.RowChange AS c ON c.DocumentId = @document AND c.PeriodKey = m.PeriodKey AND c.ChangedAt > @since
                  JOIN @s AS s ON c.ChangedAt > s.Since
                 WHERE m.Compared = 0 AND {RowOrigins("c")}
                 GROUP BY s.Since, c.PeriodKey, c.TableDefId) AS f
          JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
          LEFT JOIN doc.TableInstance AS i WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id))) ON i.PeriodKey = f.PeriodKey AND i.Id = f.TableInstanceId
         GROUP BY f.Since, f.PeriodKey, t.Code, f.Was, CASE WHEN i.Id IS NULL THEN NULL ELSE ISNULL(i.SheetCopyId, 0) END
        OPTION (RECOMPILE);
        """;

    /// <summary>
    /// Records of rows, not the entries "out of date" without a row. A migration writes both kinds under one name; those without a row are left
    /// out when the records are looked up.
    /// </summary>
    private static string RowOrigins(string alias)
        => $"{alias}.Origin NOT IN ({CellChangeOrigins.NotInputOriginsSql}, "
           + string.Join(", ", OutOfDateMarks.Origins.Where(o => o != CellChangeOrigins.VersionMigration).Select(o => $"N'{o}'")) + ")";

    /// <summary>The approvals of the target months for the tables that keep their rows once a year.</summary>
    /// <param name="YearSheets">Sheets of the yearly versions: every table of theirs.</param>
    /// <param name="RoutedTables">F180: tables that <c>Collection:MonthColumnRouting</c> keeps so in the other versions.</param>
    /// <param name="Approvals">Approvals by sheet and month.</param>
    private sealed record RowApprovals(
        HashSet<int> YearSheets, HashSet<int> RoutedTables, Dictionary<(int SheetDefId, int PeriodKey), SheetMonthApproval> Approvals)
    {
        public static RowApprovals None { get; } = new([], [], []);

        /// <summary>The approval that the rows of the table are held against; <c>null</c> - every row counts.</summary>
        public SheetMonthApproval? Of(TableDef table, int periodKey)
            => YearSheets.Contains(table.SheetDefId) || RoutedTables.Contains(table.Id)
                ? Approvals.GetValueOrDefault((table.SheetDefId, periodKey))
                : null;
    }

    /// <summary>The approvals of the target months whose rows are kept once a year, by sheet and month: those with a mark of their rows.</summary>
    /// <remarks>
    /// Only there: a year keeps its rows once, so a row added in June is recorded in January too. With a table per month, unless the
    /// setting keeps it once, the record of January is a row of January, and an approved March that sums it would have another number today.
    /// </remarks>
    private static async Task<RowApprovals> YearApprovalsAsync(
        EcrDbContext db, long documentId, List<Target> targets, IMonthColumnRouter? router, CancellationToken ct)
    {
        var versions = targets.Select(t => t.TemplateVersionId).Distinct().ToList();
        var sheets = await db.SheetDefs
            .AsNoTracking()
            .Where(s => versions.Contains(s.TemplateVersionId)
                        && db.TemplateVersions.Any(v => v.Id == s.TemplateVersionId && v.Layout == TemplateLayout.YearWithMonthColumns))
            .Select(s => s.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var routed = (await SharedMonthColumns.RoutedAsync(router, [documentId], ct).ConfigureAwait(false)).Contains(documentId)
            ? await db.TableDefs
                .AsNoTracking()
                .Where(t => !t.IsDeleted && t.LayoutKind == TableLayoutKind.MonthsInColumns && !sheets.Contains(t.SheetDefId)
                            && db.SheetDefs.Any(s => s.Id == t.SheetDefId && versions.Contains(s.TemplateVersionId)))
                .Select(t => new { t.Id, t.SheetDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false)
            : [];
        return sheets.Count == 0 && routed.Count == 0
            ? RowApprovals.None
            : new RowApprovals(
                [.. sheets],
                [.. routed.Select(t => t.Id)],
                (await SheetMonthApprovals
                    .OfOriginalsAsync(
                        db, documentId, [.. sheets.Union(routed.Select(t => t.SheetDefId))], [.. targets.Select(t => t.PeriodKey).Distinct()], ct)
                    .ConfigureAwait(false))
                .ToDictionary(a => (a.SheetDefId, a.PeriodKey)));
    }

    /// <summary>The pages of the approved copies: a copy that has none in a month reads the original there.</summary>
    private sealed class CopyPages(HashSet<(long SheetCopyId, int PeriodKey, string TableCode)> pages)
    {
        public static CopyPages None { get; } = new([]);

        /// <summary>Whether a script of the approved sheet reads the page; one of which the copy is not known is read by everybody.</summary>
        /// <param name="target">The approved sheet.</param>
        /// <param name="sheetCopyId">The copy the page is on, 0 - the original.</param>
        /// <param name="periodKey">Its month.</param>
        /// <param name="tableCode">Its table.</param>
        public bool IsRead(Target target, long? sheetCopyId, int periodKey, string tableCode)
            => sheetCopyId is not { } copy || copy == (target.SheetCopyId ?? 0)
               || (copy == 0 && !pages.Contains((target.SheetCopyId ?? 0, periodKey, tableCode)));
    }

    /// <summary>Nothing is asked of a document whose approved sheets are all originals.</summary>
    private static async Task<CopyPages> CopyPagesAsync(EcrDbContext db, long documentId, List<Target> targets, CancellationToken ct)
    {
        var copies = targets.Select(t => t.SheetCopyId).OfType<long>().Distinct().ToList();
        return copies.Count == 0
            ? CopyPages.None
            : new CopyPages(
            [
                .. (await db.TableInstances
                        .AsNoTracking()
                        .Where(i => i.DocumentId == documentId && i.SheetCopyId != null && copies.Contains(i.SheetCopyId.Value))
                        .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (i, t) => new { i.SheetCopyId, i.PeriodKeyValue, t.Code })
                        .ToListAsync(ct)
                        .ConfigureAwait(false))
                    .Select(i => (i.SheetCopyId!.Value, i.PeriodKeyValue, i.Code)),
            ]);
    }

    private static readonly IReadOnlyDictionary<int, long> NoMirrors = new Dictionary<int, long>();

    /// <summary>
    /// Whether the approved month would show other rows of the table: <see cref="LateRowRule"/> for the sheet of the TABLE in that month. A row that
    /// came after its approval was not there and is not there; where that sheet is still open, the row really shows. A row that was there and is
    /// back under another id counts by the old one. The approval is the one of the original, so a row of a copy is not held against it.
    /// </summary>
    private static bool ShowsOtherRows(
        RowsChanged change, TableDef table, int periodKey, RowApprovals approvals)
    {
        var approval = approvals.Of(table, periodKey);
        return approval is null || change.SheetCopyId > 0 || !LateRowRule.IsLate(approval, new RowOfYear(table.SheetDefId, null, change.RowId, NoMirrors));
    }

    /// <summary>
    /// The row mark that a value is held against: it may be in a row that the approved month does not have, whichever month it is typed for.
    /// <c>null</c> - every value counts, as does a computed one where only the setting keeps the rows once: it stays in its own month.
    /// </summary>
    private static long? RowMarkOf(
        VersionReads version, int columnDefId, int periodKey, RowApprovals approvals)
        => version.Columns.Find(c => c.Id == columnDefId) is { } column
           && version.Tables.Find(t => t.Id == column.TableDefId) is { } table
           && (!column.IsComputed || !approvals.RoutedTables.Contains(table.Id))
            ? approvals.Of(table, periodKey)?.RowMark
            : null;

    /// <summary>
    /// The columns that approvals of the document do not have (<see cref="LateColumnRule"/>).
    /// </summary>
    private static async Task<LateColumns> LateColumnsAsync(EcrDbContext db, long documentId, List<Target> targets, CancellationToken ct)
        => new(await LateColumnReader
            .OfApprovalsAsync(db, documentId, [.. targets.Select(t => t.PeriodKey).Distinct()], ct)
            .ConfigureAwait(false));

    /// <summary>Which approved sheets are older than a column: a value in it is no part of what was approved.</summary>
    /// <remarks>
    /// The move that adds the column writes a pair for the approvals of its sheet and of the sheets with a formula that reads it, not for one whose
    /// script reads it. That one is judged by the moments: the column is newer than every approval that has a pair with it, so it is newer than an
    /// approval that is no later. ⚠ Everything else counts as having the column: a mark too many can be answered, one that is missing is not seen.
    /// </remarks>
    private sealed class LateColumns(IReadOnlyList<LateColumnReader.LateColumnOfApproval> pairs)
    {
        private readonly HashSet<(int PeriodKey, int SheetDefId, int ColumnDefId)> own =
            [.. pairs.Where(p => p.IsOncePerYear).Select(p => (p.PeriodKey, p.SheetDefId, p.ColumnDefId))];

        /// <summary>The same with the columns of which every month keeps its own value.</summary>
        private readonly HashSet<(int PeriodKey, int SheetDefId, int ColumnDefId)> ownOfAnyKind =
            [.. pairs.Select(p => (p.PeriodKey, p.SheetDefId, p.ColumnDefId))];

        /// <summary>The latest known approval without the column.</summary>
        private readonly Dictionary<int, DateTime> newerThan = pairs
            .Where(p => p.IsOncePerYear && p.ApprovedAt is not null)
            .GroupBy(p => p.ColumnDefId)
            .ToDictionary(p => p.Key, p => p.Max(x => x.ApprovedAt!.Value));

        /// <summary>
        /// For what a formula reads: a formula names its column, so an approval without the column was made without the formula, whichever month it reads.
        /// Where every month keeps its own value only the pair of the approval itself says so. Its moment does not: another month may have had the column
        /// before.
        /// </summary>
        public bool IsOlderThanRead(Target target, int columnDefId)
            => (target.SheetCopyId is null && ownOfAnyKind.Contains((target.PeriodKey, target.SheetDefId, columnDefId))) || IsOlder(target, columnDefId);

        /// <summary>
        /// For what a script reads. As with the rows only where one value serves the whole year: with a table per month the value of January is another cell.
        /// </summary>
        public bool IsOlder(Target target, int columnDefId)
            => (target.SheetCopyId is null && own.Contains((target.PeriodKey, target.SheetDefId, columnDefId)))
               || (target.NumbersAt is { } at && newerThan.TryGetValue(columnDefId, out var approved) && at <= approved);
    }

    private static Task<List<RowsChanged>> RowsAsync(EcrDbContext db, long documentId, List<Target> targets, CancellationToken ct)
        => db.Database
            .SqlQueryRaw<RowsChanged>(
                RowsSql,
                new SqlParameter("@document", documentId),
                new SqlParameter("@moments", JsonSerializer.Serialize(targets.Select(t => t.Since).Distinct())),
                new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = targets.Min(t => t.Since) },
                new SqlParameter("@rows", RowRecords),
                new SqlParameter("@deleted", (byte)RowChangeAction.Deleted))
            .ToListAsync(ct);

    /// <summary>
    /// When the first row that the approved sheet may read was added or deleted; <c>null</c> - none. A changed row counts as a change of every column of
    /// its table, so the same rule as for a value says who reads it and from which months.
    /// </summary>
    /// <remarks>
    /// A table is known by its code: after a migration the journal still names the table of the version of before. <paramref name="approvals"/>:
    /// see <see cref="YearApprovalsAsync"/>.
    /// </remarks>
    private static async Task<DateTime?> RowsReadAsync(
        EcrDbContext db, ScriptRuntimeStore runtime, IReadOnlyList<MethodologyEdge> edges, VersionReads version, Target target,
        List<RowsChanged> rows, RowApprovals approvals, CopyPages copies,
        Dictionary<(int Version, int Sheet, int Month, int Table), bool> known, CancellationToken ct)
    {
        DateTime? first = null;
        var year = target.PeriodKey / 100;
        foreach (var change in rows.Where(r => r.Since == target.Since && r.PeriodKey / 100 == year && !(r.At >= first)))
        {
            var table = version.Tables.Find(t => t.Code == change.TableCode);
            if (table is null || (change.PeriodKey == target.PeriodKey && table.SheetDefId == target.SheetDefId)
                || (change.PeriodKey > target.PeriodKey && !target.OtherMonths)
                || !copies.IsRead(target, change.SheetCopyId, change.PeriodKey, change.TableCode)
                || !ShowsOtherRows(change, table, target.PeriodKey, approvals))
            {
                continue;
            }

            var month = version.MonthThatCounts(target.SheetDefId, target.PeriodKey);
            var key = (target.TemplateVersionId, target.SheetDefId, month, table.Id);
            if (!known.TryGetValue(key, out var reads))
            {
                known[key] = reads = await ReadsChangedAsync(
                        runtime, edges, version, target.SheetDefId, month, [.. version.Columns.Where(c => c.TableDefId == table.Id).Select(c => c.Id)], ct)
                    .ConfigureAwait(false);
            }

            if (reads && (change.PeriodKey <= target.PeriodKey || await ReadsRowsLaterAsync(table.Id, change.PeriodKey).ConfigureAwait(false)))
            {
                first = change.At;
            }
        }

        return first;

        async Task<bool> ReadsRowsLaterAsync(int tableDefId, int periodKey)
        {
            var month = new PeriodKey(periodKey).Sequence;
            version.Indexes ??= await IndexesAsync(db, [.. version.Bound.Select(b => b.MethodologyId).Distinct()], ct).ConfigureAwait(false);
            return await ReadsLaterAsync(
                    runtime, edges, version, target.SheetDefId, new PeriodKey(target.PeriodKey).Sequence,
                    [.. version.Columns.Where(c => c.TableDefId == tableDefId && c.IsMonthColumn && c.MonthNumber == month).Select(c => c.Id)], ct)
                .ConfigureAwait(false);
        }
    }
}
