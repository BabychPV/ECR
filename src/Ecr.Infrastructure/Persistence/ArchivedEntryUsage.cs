// src/Ecr.Infrastructure/Persistence/ArchivedEntryUsage.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Where the archived years use an entry of a list: cells, parts of a month and the history of a row. The ONE place that asks <c>arc.*</c>
/// this question: the check before a deletion and every "where used" add it to what they find in the live tables.
/// </summary>
/// <remarks>
/// The rules are those of the live tables (<see cref="PermitHistoryUsage"/>): a deleted row uses nothing, and a permit of the history of a row
/// is used where the row stands in a month in which the permit is in force, whatever template version the month is on. The archive has no index by entry: a question scans the compressed
/// column of the entries, so a caller asks once for all its entries.
/// </remarks>
internal static class ArchivedEntryUsage
{
    /// <summary>An entry and a document that uses it.</summary>
    internal sealed record EntryDocument(long EntryId, long DocumentId);

    /// <summary>How many cells (<c>IsPart</c> false) or parts of a month of a document name the entry.</summary>
    internal sealed record DocumentPlaces(bool IsPart, long DocumentId, int Places);

    /// <summary>A cell or a part of a month with the entry; <c>ValidFrom</c> is the first day of the part.</summary>
    internal sealed record Place(
        bool IsPart, long Id, long DocumentId, string DocumentKey, int ProjectId, string ProjectCode, int PeriodKey, int TableDefId,
        string SheetCode, string TableCode, string RowKey, int Ordinal, int ColumnDefId, string FieldCode, DateOnly? ValidFrom);

    /// <summary>A permit of the history of a row in an archived month in which it is in force and the row stands.</summary>
    internal sealed record SegmentMonth(int SegmentId, int PeriodKey);

    /// <summary>Values in the archive that name one of the entries, deleted rows included: they hold the entry as a live cell does.</summary>
    public static Task<int> CountAsync(EcrDbContext db, IReadOnlyCollection<long> entryIds, CancellationToken ct)
        => db.Database
            .SqlQuery<int>($"""
                SELECT CAST(ISNULL(SUM(n), 0) AS int) AS Value
                  FROM (SELECT COUNT_BIG(*) AS n FROM arc.CellValue AS c
                         WHERE c.ValueRegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({JsonSerializer.Serialize(entryIds)}) AS j)
                         UNION ALL
                        SELECT COUNT_BIG(*) FROM arc.CellPermitPart AS p
                         WHERE p.RegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({JsonSerializer.Serialize(entryIds)}) AS j)) AS used
                """)
            .SingleAsync(ct);

    /// <summary>
    /// Whether the table of the instance <c>i</c> holds a column: the pairs follow, then the column. The history of a document has the ids of
    /// its current template version, and an archived month keeps those of its own (<see cref="PermitHistoryUsage.TablesOfEntriesAsync"/>).
    /// </summary>
    private const string TableIn =
        "i.TableDefId IN (SELECT h.TableDefId FROM OPENJSON({0}) WITH (ColumnDefId int, TableDefId int) AS h WHERE h.ColumnDefId =";

    /// <summary>The documents whose archived months use the entries, each pair once.</summary>
    public static Task<List<EntryDocument>> DocumentsAsync(
        EcrDbContext db, IReadOnlyCollection<long> entryIds, string tables, CancellationToken ct)
        => entryIds.Count == 0
            ? Task.FromResult(new List<EntryDocument>())
            : db.Database
                .SqlQuery<EntryDocument>(FormattableStringFactory.Create(
                    $$"""
                    WITH e AS (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON({1}) AS j)
                    SELECT CAST(e.Id AS bigint) AS EntryId, i.DocumentId AS DocumentId
                      FROM e
                      JOIN arc.CellValue AS c ON c.ValueRegistryEntryId = e.Id
                      JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
                      JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                     UNION
                    SELECT CAST(e.Id AS bigint), p.DocumentId
                      FROM e
                      JOIN arc.CellPermitPart AS p ON p.RegistryEntryId = e.Id
                      JOIN arc.TableInstance AS i ON i.PeriodKey = p.PeriodKey AND i.DocumentId = p.DocumentId
                                                 AND ISNULL(i.SheetCopyId, 0) = ISNULL(p.SheetCopyId, 0) AND {{TableIn}} p.ColumnDefId)
                      JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = p.RowKey AND r.IsDeleted = 0
                     UNION
                    SELECT CAST(e.Id AS bigint), s.DocumentId
                      FROM e
                      JOIN doc.PermitSegment AS s ON s.RegistryEntryId = e.Id AND s.HeaderFieldDefId IS NULL
                      JOIN doc.Document AS d ON d.Id = s.DocumentId
                      JOIN doc.Period AS pe ON pe.ProjectId = d.ProjectId AND s.ValidFrom <= pe.PeriodEnd
                      JOIN arc.TableInstance AS i ON i.PeriodKey = pe.PeriodKey AND i.DocumentId = s.DocumentId
                                                 AND ISNULL(i.SheetCopyId, 0) = ISNULL(s.SheetCopyId, 0) AND {{TableIn}} s.ColumnDefId)
                      JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = s.RowKey AND r.IsDeleted = 0
                     WHERE NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS n
                                        WHERE n.DocumentId = s.DocumentId AND n.HeaderFieldDefId IS NULL AND n.TableDefId = s.TableDefId
                                          AND ISNULL(n.SheetCopyId, 0) = ISNULL(s.SheetCopyId, 0) AND n.RowKey = s.RowKey
                                          AND n.ColumnDefId = s.ColumnDefId AND n.ValidFrom > s.ValidFrom AND n.ValidFrom <= pe.PeriodStart)
                    """,
                    tables, JsonSerializer.Serialize(entryIds)))
                .ToListAsync(ct);

    /// <summary>{0} the pairs of <see cref="TableIn"/>, {1} entry, {2} projects as JSON or NULL for all, {3} month or NULL for all.</summary>
    private const string Places = $$"""
        (SELECT CAST(0 AS bit) AS IsPart, c.TableRowId AS Id, i.DocumentId, c.PeriodKey, i.TableDefId, r.RowKey, r.Ordinal, c.ColumnDefId,
                CAST(NULL AS date) AS ValidFrom
           FROM arc.CellValue AS c
           JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
           JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
          WHERE c.ValueRegistryEntryId = {1} AND ({3} IS NULL OR c.PeriodKey = {3})
          UNION ALL
         SELECT CAST(1 AS bit), p.Id, p.DocumentId, p.PeriodKey, p.TableDefId, p.RowKey, r.Ordinal, p.ColumnDefId, p.DayFrom
           FROM arc.CellPermitPart AS p
           JOIN arc.TableInstance AS i ON i.PeriodKey = p.PeriodKey AND i.DocumentId = p.DocumentId
                                      AND ISNULL(i.SheetCopyId, 0) = ISNULL(p.SheetCopyId, 0) AND {{TableIn}} p.ColumnDefId)
           JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = p.RowKey AND r.IsDeleted = 0
          WHERE p.RegistryEntryId = {1} AND ({3} IS NULL OR p.PeriodKey = {3})) AS u
          JOIN doc.Document AS d ON d.Id = u.DocumentId
           AND ({2} IS NULL OR d.ProjectId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({2}) AS j))
        """;

    /// <summary>The documents of the places of an entry, with the number of places.</summary>
    public static Task<List<DocumentPlaces>> CountPlacesAsync(
        EcrDbContext db, long entryId, IReadOnlyCollection<int>? projects, int? periodKey, string tables, CancellationToken ct)
        => db.Database
            .SqlQuery<DocumentPlaces>(FormattableStringFactory.Create(
                $"SELECT u.IsPart, u.DocumentId, COUNT(*) AS Places FROM {Places} GROUP BY u.IsPart, u.DocumentId OPTION (RECOMPILE)",
                tables, entryId, Json(projects), periodKey))
            .ToListAsync(ct);

    /// <summary>The first places of one kind, in the order of the page of a permit.</summary>
    public static Task<List<Place>> ListPlacesAsync(
        EcrDbContext db, long entryId, IReadOnlyCollection<int>? projects, int? periodKey, string tables, bool parts, int take, CancellationToken ct)
        => db.Database
            .SqlQuery<Place>(FormattableStringFactory.Create(
                $$"""
                SELECT TOP ({4}) u.IsPart, u.Id, u.DocumentId, d.BusinessKey AS DocumentKey, d.ProjectId, pr.Code AS ProjectCode, u.PeriodKey,
                       u.TableDefId, sd.Code AS SheetCode, td.Code AS TableCode, u.RowKey, u.Ordinal, u.ColumnDefId, cd.Code AS FieldCode, u.ValidFrom
                  FROM {{Places}}
                  JOIN doc.Project AS pr ON pr.Id = d.ProjectId
                  JOIN cfg.TableDef AS td ON td.Id = u.TableDefId
                  JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                  JOIN cfg.ColumnDef AS cd ON cd.Id = u.ColumnDefId
                 WHERE u.IsPart = {5}
                 ORDER BY u.DocumentId, u.PeriodKey, u.ValidFrom, CASE WHEN u.IsPart = 1 THEN u.Id END, sd.Code, td.Code, u.Ordinal, u.RowKey, cd.Code, u.Id
                OPTION (RECOMPILE)
                """,
                tables, entryId, Json(projects), periodKey, take, parts))
            .ToListAsync(ct);

    /// <summary>The archived months of the permits of the history of rows.</summary>
    public static Task<List<SegmentMonth>> SegmentMonthsAsync(
        EcrDbContext db, long entryId, int? periodKey, string tables, CancellationToken ct)
        => db.Database
            .SqlQuery<SegmentMonth>(FormattableStringFactory.Create(
                $$"""
                SELECT DISTINCT s.Id AS SegmentId, pe.PeriodKey AS PeriodKey
                  FROM doc.PermitSegment AS s
                  JOIN doc.Document AS d ON d.Id = s.DocumentId
                  JOIN doc.Period AS pe ON pe.ProjectId = d.ProjectId AND s.ValidFrom <= pe.PeriodEnd
                  JOIN arc.TableInstance AS i ON i.PeriodKey = pe.PeriodKey AND i.DocumentId = s.DocumentId
                                             AND ISNULL(i.SheetCopyId, 0) = ISNULL(s.SheetCopyId, 0) AND {{TableIn}} s.ColumnDefId)
                  JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = s.RowKey AND r.IsDeleted = 0
                 WHERE s.RegistryEntryId = {1} AND s.HeaderFieldDefId IS NULL AND ({2} IS NULL OR pe.PeriodKey = {2})
                   AND NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS n
                                    WHERE n.DocumentId = s.DocumentId AND n.HeaderFieldDefId IS NULL AND n.TableDefId = s.TableDefId
                                      AND ISNULL(n.SheetCopyId, 0) = ISNULL(s.SheetCopyId, 0) AND n.RowKey = s.RowKey
                                      AND n.ColumnDefId = s.ColumnDefId AND n.ValidFrom > s.ValidFrom AND n.ValidFrom <= pe.PeriodStart)
                """,
                tables, entryId, periodKey))
            .ToListAsync(ct);

    /// <summary>Documents that name the entry in the header (or its history) and have the month in the archive.</summary>
    public static Task<List<long>> HeaderDocumentsAsync(EcrDbContext db, long entryId, int periodKey, CancellationToken ct)
        => db.Database
            .SqlQuery<long>($"""
                SELECT h.DocumentId AS Value
                  FROM (SELECT v.DocumentId FROM doc.DocumentHeaderValue AS v WHERE v.ValueRegistryEntryId = {entryId}
                         UNION
                        SELECT s.DocumentId FROM doc.PermitSegment AS s
                         WHERE s.RegistryEntryId = {entryId} AND s.HeaderFieldDefId IS NOT NULL) AS h
                 WHERE EXISTS (SELECT 1 FROM arc.TableInstance AS i WHERE i.PeriodKey = {periodKey} AND i.DocumentId = h.DocumentId)
                """)
            .ToListAsync(ct);

    private static string? Json(IReadOnlyCollection<int>? ids) => ids is null ? null : JsonSerializer.Serialize(ids);

    /// <summary>Whether a cell of the archive holds a value of the column.</summary>
    public static async Task<bool> HasCellsAsync(EcrDbContext db, int tableDefId, int columnDefId, CancellationToken ct)
        => await db.Database
            .SqlQuery<int>($"""
                SELECT CASE WHEN EXISTS (SELECT 1 FROM arc.CellValue AS c WHERE c.TableDefId = {tableDefId} AND c.ColumnDefId = {columnDefId})
                            THEN 1 ELSE 0 END AS Value
                """)
            .SingleAsync(ct)
            .ConfigureAwait(false) == 1;

    /// <summary>Whether a cell of the archive names an entry of the registry.</summary>
    /// <remarks>The hash join reads the entries once and the compressed column once, up to the first use; a loop would scan it for each entry.</remarks>
    public static async Task<bool> HasCellsOfRegistryAsync(EcrDbContext db, int registryDefId, CancellationToken ct)
        => await db.Database
            .SqlQuery<int>($"""
                SELECT CASE WHEN EXISTS (SELECT 1 FROM dic.RegistryEntry AS e
                                          INNER HASH JOIN arc.CellValue AS c ON c.ValueRegistryEntryId = e.Id
                                          WHERE e.RegistryDefId = {registryDefId})
                            THEN 1 ELSE 0 END AS Value
                """)
            .SingleAsync(ct)
            .ConfigureAwait(false) == 1;
}
