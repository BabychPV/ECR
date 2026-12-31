// src/Ecr.Infrastructure/Persistence/ArchivedEntryUsage.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Where the archived years use an entry of a list: cells, parts of a month and the history of a row. The ONE place that asks <c>arc.*</c>
/// this question: the check before a deletion and every "where used" add it to what they find in the live tables.
/// </summary>
/// <remarks>
/// The rules are those of the live tables (<see cref="PermitHistoryUsage"/>): a deleted row uses nothing, and a permit of the history of a row
/// is used where the row stands in a month in which the permit is in force, whatever template version the month is on. A part
/// belongs to the period of its number (F308). The archive has no index by entry: a question scans the compressed
/// column of the entries, so a caller asks once for all its entries.
/// </remarks>
internal static class ArchivedEntryUsage
{
    /// <summary>An entry and a document that uses it.</summary>
    internal sealed record EntryDocument(long EntryId, long DocumentId);

    /// <summary>An entry and a document, month and column that use it; a header field has neither month nor column.</summary>
    internal sealed record EntryPlace(long EntryId, long DocumentId, int? PeriodKey, int? ColumnDefId);

    /// <summary>How many cells (<c>IsPart</c> false) or parts of a month of a document name the entry.</summary>
    internal sealed record DocumentPlaces(bool IsPart, long DocumentId, int Places);

    /// <summary>
    /// A cell or a part of a month with the entry; <c>ValidFrom</c> is the first day of the part. <c>Number</c> is its place in the page of its
    /// kind, <c>InDocument</c> among those of its document, <c>Places</c> how many the document has; <c>InColumn</c> and <c>OfColumn</c> the same for its month
    /// and column, 0 when not asked for.
    /// </summary>
    internal sealed record Place(
        bool IsPart, long Id, long DocumentId, string DocumentKey, int ProjectId, string ProjectCode, int PeriodKey, int TableDefId,
        string SheetCode, string TableCode, string RowKey, int Ordinal, int ColumnDefId, string FieldCode, DateOnly? ValidFrom,
        long Number, long InDocument, int Places, long InColumn, int OfColumn);

    /// <summary>How many cells or parts of a month a document has with the entry in one month and column.</summary>
    internal sealed record ColumnPlaces(bool IsPart, long DocumentId, int PeriodKey, int ColumnDefId, int Places);

    /// <summary>
    /// Where the archive uses an entry: the numbers by document, the first places of each kind in the order of the page of a permit, and the numbers by
    /// month and column when they were asked for.
    /// </summary>
    internal sealed record EntryPlaces(IReadOnlyList<DocumentPlaces> Documents, IReadOnlyList<Place> First, IReadOnlyList<ColumnPlaces> Columns)
    {
        /// <summary>No places.</summary>
        public static EntryPlaces None { get; } = new([], [], []);
    }

    /// <summary>An entry and how many values of the archive name it.</summary>
    internal sealed record EntryCount(long EntryId, int Places);

    /// <summary>A permit of the history of a row in an archived month in which it is in force and the row stands.</summary>
    internal sealed record SegmentMonth(int SegmentId, int PeriodKey, long DocumentId, int ColumnDefId);

    /// <summary>
    /// Values in the archive that name each of the entries, deleted rows included: they hold the entry as a live cell does. An entry that nothing
    /// names is not in the answer.
    /// </summary>
    public static Task<List<EntryCount>> CountAsync(EcrDbContext db, IReadOnlyCollection<long> entryIds, CancellationToken ct)
        => db.Database
            .SqlQuery<EntryCount>($"""
                SELECT CAST(used.EntryId AS bigint) AS EntryId, CAST(SUM(used.n) AS int) AS Places
                  FROM (SELECT c.ValueRegistryEntryId AS EntryId, COUNT_BIG(*) AS n FROM arc.CellValue AS c
                         WHERE c.ValueRegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({JsonSerializer.Serialize(entryIds)}) AS j)
                         GROUP BY c.ValueRegistryEntryId
                         UNION ALL
                        SELECT p.RegistryEntryId, COUNT_BIG(*) FROM arc.CellPermitPart AS p
                         WHERE p.RegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({JsonSerializer.Serialize(entryIds)}) AS j)
                         GROUP BY p.RegistryEntryId) AS used
                 GROUP BY used.EntryId
                """)
            .ToListAsync(ct);

    /// <summary>
    /// Whether the table of the instance <c>i</c> holds a column: the pairs follow, then the column. The history of a document has the ids of
    /// its current template version, and an archived month keeps those of its own (<see cref="PermitHistoryUsage.TablesOfEntriesAsync"/>).
    /// </summary>
    private const string TableIn =
        "i.TableDefId IN (SELECT h.TableDefId FROM OPENJSON({0}) WITH (ColumnDefId int, TableDefId int) AS h WHERE h.ColumnDefId =";

    /// <summary>The parts of the archived months that name an entry, as <c>@part</c> for the question after it; which entries is said at its end.</summary>
    /// <remarks>
    /// ⛔ A statement of its own, by hash. Inside the question the server took a new permit for one part (its Id is above the last step of the statistics) and
    /// read ALL parts of the archive again for each live one: 40 documents beside 20 000 archived parts read 800 000 rows. By hash the archive is
    /// read once for each branch of <c>rpt.fn_ArchivedParts</c>, and the question starts from the parts it has, with their true number.
    /// </remarks>
    private const string PartsOf = """
        DECLARE @part TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, DocumentId bigint NOT NULL, TableDefId int NOT NULL, SheetCopyId bigint NULL,
                             RowKey nvarchar(100) NOT NULL, ColumnDefId int NOT NULL, PartNo tinyint NOT NULL, RegistryEntryId int NOT NULL, DayFrom date NOT NULL);
        INSERT @part (PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom)
        SELECT q.PeriodKey, q.Id, q.DocumentId, q.TableDefId, q.SheetCopyId, q.RowKey, q.ColumnDefId, q.PartNo, q.RegistryEntryId, q.DayFrom
          FROM rpt.fn_ArchivedParts() AS q
        """;

    /// <summary>The documents whose archived months use the entries, each pair once.</summary>
    public static Task<List<EntryDocument>> DocumentsAsync(
        EcrDbContext db, IReadOnlyCollection<long> entryIds, string tables, CancellationToken ct)
        => OfEntriesAsync<EntryDocument>(db, entryIds, tables, string.Empty, string.Empty, string.Empty, ct);

    /// <summary>The places in the archived months that use the entries, each document, month and column once.</summary>
    public static Task<List<EntryPlace>> PlacesOfEntriesAsync(
        EcrDbContext db, IReadOnlyCollection<long> entryIds, string tables, CancellationToken ct)
        => OfEntriesAsync<EntryPlace>(
            db, entryIds, tables,
            ", i.PeriodKey AS PeriodKey, c.ColumnDefId AS ColumnDefId", ", h.PeriodKey, p.ColumnDefId", ", pe.PeriodKey, s.ColumnDefId", ct);

    /// <summary>What uses the entries; the texts are the columns asked for beside the entry and the document, by the kind of the use.</summary>
    private static Task<List<T>> OfEntriesAsync<T>(
        EcrDbContext db, IReadOnlyCollection<long> entryIds, string tables, string ofCell, string ofPart, string ofSegment, CancellationToken ct)
        where T : class
        => entryIds.Count == 0
            ? Task.FromResult(new List<T>())
            : db.Database
                .SqlQuery<T>(FormattableStringFactory.Create(
                    $$"""
                    {{PartsOf}} WHERE q.RegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({1}) AS j) OPTION (HASH JOIN);
                    WITH e AS (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON({1}) AS j)
                    SELECT CAST(e.Id AS bigint) AS EntryId, i.DocumentId AS DocumentId{{ofCell}}
                      FROM e
                      JOIN arc.CellValue AS c ON c.ValueRegistryEntryId = e.Id
                      JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
                      JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                     UNION
                    SELECT CAST(e.Id AS bigint), p.DocumentId{{ofPart}}
                      FROM e
                      JOIN @part AS p ON p.RegistryEntryId = e.Id
                     CROSS APPLY rpt.fn_PeriodOfParts(p.PeriodKey, p.DocumentId, p.SheetCopyId, p.ColumnDefId) AS h
                      JOIN arc.TableInstance AS i ON i.PeriodKey = h.PeriodKey AND i.DocumentId = p.DocumentId
                                                 AND ISNULL(i.SheetCopyId, 0) = ISNULL(p.SheetCopyId, 0) AND {{TableIn}} p.ColumnDefId)
                      JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = p.RowKey AND r.IsDeleted = 0
                     UNION
                    SELECT CAST(e.Id AS bigint), s.DocumentId{{ofSegment}}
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

    /// <summary>A part <c>q</c> of the same month and permit that <see cref="PermitHistoryUsage.LiveParts"/> finds; which one is said after it.</summary>
    /// <remarks>The hints, as in <see cref="SoughtRows"/>: without them the rows of all documents of a month were read while the server took the table for small.</remarks>
    private const string LivePart = $$"""
        SELECT 1
                              FROM doc.CellPermitPart AS q
                              JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId))) ON i.PeriodKey = h.PeriodKey AND i.DocumentId = q.DocumentId
                                                         AND ISNULL(i.SheetCopyId, 0) = ISNULL(q.SheetCopyId, 0) AND {{TableIn}} q.ColumnDefId)
                              JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey))) ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = q.RowKey AND r.IsDeleted = 0
                             WHERE q.PeriodKey = p.PeriodKey AND q.RegistryEntryId = {1}
        """;

    /// <summary>{0} the pairs of <see cref="TableIn"/>, {1} entry, {2} projects as JSON or NULL for all, {3} month or NULL for all.</summary>
    /// <remarks>
    /// F308: while a month is in both places (a move that failed, a return that runs or was cut off) a cell or part the live question finds is not a place of the
    /// archive, else it would be counted and listed twice. A part is known by its Id, as a move copies it and the repair at start may change the table and column
    /// of the live one, or by its address, as a return gives it a new Id. Two questions and not an OR, so that each is a search in an index. A copy that names
    /// another permit is a use of its own.
    /// </remarks>
    private const string Places = $$"""
        (SELECT CAST(0 AS bit) AS IsPart, c.TableRowId AS Id, i.DocumentId, c.PeriodKey, i.TableDefId, r.RowKey, r.Ordinal, c.ColumnDefId,
                CAST(NULL AS date) AS ValidFrom
           FROM arc.CellValue AS c
           JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
           JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
          WHERE c.ValueRegistryEntryId = {1} AND ({3} IS NULL OR c.PeriodKey = {3})
            AND NOT EXISTS (SELECT 1
                              FROM doc.CellValue AS q
                              JOIN doc.TableRow AS l WITH (FORCESEEK (PK_TableRow (PeriodKey, Id))) ON l.PeriodKey = q.PeriodKey AND l.Id = q.TableRowId AND l.IsDeleted = 0
                             WHERE q.PeriodKey = c.PeriodKey AND q.TableRowId = c.TableRowId AND q.ColumnDefId = c.ColumnDefId
                               AND q.ValueRegistryEntryId = {1})
          UNION ALL
         SELECT CAST(1 AS bit), p.Id, p.DocumentId, h.PeriodKey, p.TableDefId, p.RowKey, r.Ordinal, p.ColumnDefId, p.DayFrom
           FROM @part AS p
          CROSS APPLY rpt.fn_PeriodOfParts(p.PeriodKey, p.DocumentId, p.SheetCopyId, p.ColumnDefId) AS h
           JOIN arc.TableInstance AS i ON i.PeriodKey = h.PeriodKey AND i.DocumentId = p.DocumentId
                                      AND ISNULL(i.SheetCopyId, 0) = ISNULL(p.SheetCopyId, 0) AND {{TableIn}} p.ColumnDefId)
           JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = p.RowKey AND r.IsDeleted = 0
          WHERE ({3} IS NULL OR h.PeriodKey = {3})
            AND NOT EXISTS ({{LivePart}} AND q.Id = p.Id)
            AND NOT EXISTS ({{LivePart}} AND q.DocumentId = p.DocumentId AND q.TableDefId = p.TableDefId
                               AND (q.SheetCopyId = p.SheetCopyId OR (q.SheetCopyId IS NULL AND p.SheetCopyId IS NULL))
                               AND q.RowKey = p.RowKey AND q.ColumnDefId = p.ColumnDefId AND q.PartNo = p.PartNo)) AS u
          JOIN doc.Document AS d ON d.Id = u.DocumentId
           AND ({2} IS NULL OR d.ProjectId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({2}) AS j))
        """;

    /// <summary>A month and column of a document, one of those a page may show.</summary>
    internal sealed record PlaceKey(long DocumentId, int PeriodKey, int ColumnDefId);

    private const string PlaceKeyColumns = "WITH (DocumentId bigint, PeriodKey int, ColumnDefId int)";

    /// <summary>The keys, written as JSON, as a table.</summary>
    /// <param name="db">Context.</param>
    /// <param name="keys">JSON of <see cref="PlaceKey"/>.</param>
    public static IQueryable<PlaceKey> Keys(EcrDbContext db, string keys)
        => db.Database.SqlQuery<PlaceKey>(FormattableStringFactory.Create(
            $$"""SELECT j.DocumentId, j.PeriodKey, j.ColumnDefId FROM OPENJSON({0}) {{PlaceKeyColumns}} AS j""", keys));

    /// <summary>The order of the page of a permit, inside one document.</summary>
    private const string InDocumentOrder =
        "u.PeriodKey, u.ValidFrom, CASE WHEN u.IsPart = 1 THEN u.Id END, sd.Code, td.Code, u.Ordinal, u.RowKey, cd.Code, u.Id";

    /// <summary>
    /// The places of an entry, all from one question: the scan of the compressed cells is the price, so the numbers and the first places are not
    /// asked for separately. The answer has the first <paramref name="take"/> places of each kind and one row for each document,
    /// with <paramref name="byColumn"/> also one for each of its months and columns. <paramref name="only"/> are the keys of <see cref="Keys"/> it is
    /// limited to, <c>null</c> - all places.
    /// </summary>
    public static async Task<EntryPlaces> PlacesAsync(
        EcrDbContext db, long entryId, IReadOnlyCollection<int>? projects, int? periodKey, string tables, int take, bool byColumn, string? only, CancellationToken ct)
    {
        const string column = "OVER (PARTITION BY u.IsPart, u.DocumentId, u.PeriodKey, u.ColumnDefId";
        var ofColumn = byColumn
            ? $"ROW_NUMBER() {column} ORDER BY u.Id) AS InColumn, COUNT(*) {column}) AS OfColumn"
            : "CAST(0 AS bigint) AS InColumn, 0 AS OfColumn";
        var rows = await db.Database
            .SqlQuery<Place>(FormattableStringFactory.Create(
                $$"""
                {{PartsOf}} WHERE q.RegistryEntryId = {1} OPTION (HASH JOIN);
                SELECT p.*
                  FROM (SELECT u.IsPart, u.Id, u.DocumentId, d.BusinessKey AS DocumentKey, d.ProjectId, pr.Code AS ProjectCode, u.PeriodKey, u.TableDefId,
                               sd.Code AS SheetCode, td.Code AS TableCode, u.RowKey, u.Ordinal, u.ColumnDefId, cd.Code AS FieldCode, u.ValidFrom,
                               ROW_NUMBER() OVER (PARTITION BY u.IsPart ORDER BY u.DocumentId, {{InDocumentOrder}}) AS Number,
                               ROW_NUMBER() OVER (PARTITION BY u.IsPart, u.DocumentId ORDER BY {{InDocumentOrder}}) AS InDocument,
                               COUNT(*) OVER (PARTITION BY u.IsPart, u.DocumentId) AS Places,
                               {{ofColumn}}
                          FROM {{Places}}
                          JOIN doc.Project AS pr ON pr.Id = d.ProjectId
                          JOIN cfg.TableDef AS td ON td.Id = u.TableDefId
                          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                          JOIN cfg.ColumnDef AS cd ON cd.Id = u.ColumnDefId
                         WHERE {5} IS NULL
                            OR EXISTS (SELECT 1 FROM OPENJSON({5}) {{PlaceKeyColumns}} AS k
                                        WHERE k.DocumentId = u.DocumentId AND k.PeriodKey = u.PeriodKey AND k.ColumnDefId = u.ColumnDefId)) AS p
                 WHERE p.Number <= {4} OR p.InDocument = 1 OR p.InColumn = 1
                OPTION (RECOMPILE)
                """,
                tables, entryId, Json(projects), periodKey, take, only))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new EntryPlaces(
            [.. rows.Where(p => p.InDocument == 1).Select(p => new DocumentPlaces(p.IsPart, p.DocumentId, p.Places))],
            [.. rows.Where(p => p.Number <= take).OrderBy(p => p.Number)],
            [.. rows.Where(p => p.InColumn == 1).Select(p => new ColumnPlaces(p.IsPart, p.DocumentId, p.PeriodKey, p.ColumnDefId, p.OfColumn))]);
    }

    /// <summary>The archived months of the permits of the history of rows.</summary>
    public static Task<List<SegmentMonth>> SegmentMonthsAsync(
        EcrDbContext db, long entryId, int? periodKey, string tables, CancellationToken ct)
        => db.Database
            .SqlQuery<SegmentMonth>(FormattableStringFactory.Create(
                $$"""
                SELECT DISTINCT s.Id AS SegmentId, pe.PeriodKey AS PeriodKey, s.DocumentId AS DocumentId, s.ColumnDefId AS ColumnDefId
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

    /// <summary>The columns of the history in the months asked for, live or archived: a record of the history has the column of one version only.</summary>
    /// <param name="db">Context.</param>
    /// <param name="asked">Document, month and column of the history.</param>
    /// <param name="tables">The pairs of <see cref="PermitHistoryUsage.TablesOfEntriesAsync"/>.</param>
    /// <param name="ct">Cancellation.</param>
    public static Task<List<PermitMonthColumn>> MonthColumnsAsync(
        EcrDbContext db, IReadOnlyCollection<(long DocumentId, int PeriodKey, int ColumnDefId)> asked, string tables, CancellationToken ct)
    {
        var months = JsonSerializer.Serialize(asked.Select(a => new { a.DocumentId, a.PeriodKey, a.ColumnDefId }));
        return db.Database
            .SqlQuery<PermitMonthColumn>($"""
                SELECT DISTINCT a.DocumentId, a.PeriodKey, a.ColumnDefId, h.HeldColumnId
                  FROM OPENJSON({months}) WITH (DocumentId bigint, PeriodKey int, ColumnDefId int) AS a
                  JOIN OPENJSON({tables}) WITH (ColumnDefId int, TableDefId int, HeldColumnId int) AS h ON h.ColumnDefId = a.ColumnDefId
                 WHERE EXISTS (SELECT 1 FROM doc.TableInstance AS i
                                WHERE i.PeriodKey = a.PeriodKey AND i.DocumentId = a.DocumentId AND i.TableDefId = h.TableDefId
                                UNION ALL
                               SELECT 1 FROM arc.TableInstance AS i
                                WHERE i.PeriodKey = a.PeriodKey AND i.DocumentId = a.DocumentId AND i.TableDefId = h.TableDefId)
                """)
            .ToListAsync(ct);
    }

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
