using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ⛔ B56: «живі» записи історії дозволів (j) для лічильників «де використовується» — дозволу (<c>PermitStore</c>) і запису
/// довідника (<c>RegistryStore.FindEntryDocumentsAsync</c>, C-13). Одне правило на всіх споживачів.
/// </summary>
/// <remarks>
/// <para>
/// Логічне видалення рядка (<c>TableRow.SoftDelete</c>) сегменти й частини НЕ прибирає, а видалений рядок — не використання
/// (як <c>where !r.IsDeleted</c> у комірках). Тому ціль-рядок вимагає невидалений рядок того ж документа, таблиці, копії
/// аркуша й ключа: для сегмента (він логічний, без періоду) — у періоді, де сегмент чинний (B128c), для частини — у її місяці. Сегмент поля
/// шапки (<c>HeaderFieldDefId != null</c>) — як є: шапка не видаляється логічно.
/// </para>
/// <para>
/// Корельований <c>EXISTS</c> іде від <c>doc.TableInstance</c> документа (одиниці-десятки на документ) до рядка за ключем —
/// без N+1: усе в тому ж SQL-запиті споживача.
/// </para>
/// </remarks>
internal static class PermitHistoryUsage
{
    /// <summary>
    /// The pairs "column, table that holds it in some template version" for the columns in the permit history of the entries, as JSON for
    /// <see cref="LiveSegments"/>, <see cref="LiveSegmentsIn"/>, <see cref="LiveParts"/> and <see cref="ArchivedEntryUsage"/>.
    /// </summary>
    /// <remarks>
    /// After a move "from a month" the segments have the ids of the current version, while the instances of older months, live or
    /// archived, keep the old one: comparing the table ids lost those months. The rule is the one of <see cref="ColumnPathMapper"/>: the same
    /// sheet, table and column codes in the versions of the template, and the columns a move renamed (<c>cfg.ColumnRename</c>). A column
    /// belongs to its own table even when removed; in another version only what is not removed counts. A rename is not asked for its
    /// project: the callers compare the pairs with the instances of one document.
    /// <para>
    /// ⛔ One command before the question, not joins inside it: the codes have no index of their own, and inside a question the
    /// server read the whole catalog, or worse, for each segment (30 seconds for one document).
    /// </para>
    /// </remarks>
    public static Task<string> TablesOfEntriesAsync(EcrDbContext db, IReadOnlyCollection<long> entryIds, CancellationToken ct)
        => PairsAsync(
            db,
            """
            SELECT s.ColumnDefId FROM doc.PermitSegment AS s
             WHERE s.ColumnDefId IS NOT NULL AND s.RegistryEntryId IN (SELECT q.Id FROM @asked AS q)
             UNION
            SELECT p.ColumnDefId FROM doc.CellPermitPart AS p
             WHERE p.RegistryEntryId IN (SELECT q.Id FROM @asked AS q)
             UNION
            SELECT a.ColumnDefId FROM arc.CellPermitPart AS a
             WHERE a.RegistryEntryId IN (SELECT q.Id FROM @asked AS q)
            """,
            entryIds, ct);

    /// <summary>The ids of a table in every template version: the tables that hold one of its columns.</summary>
    public static async Task<IReadOnlyList<int>> VersionsOfTableAsync(EcrDbContext db, int tableDefId, CancellationToken ct)
        => [.. JsonSerializer.Deserialize<List<ColumnTable>>(await PairsAsync(
                db, "SELECT c.Id FROM cfg.ColumnDef AS c WHERE c.TableDefId IN (SELECT q.Id FROM @asked AS q)",
                [tableDefId], ct).ConfigureAwait(false))!
            .Select(p => p.TableDefId).Distinct()];

    /// <summary>How many segments of the history name each of the entries, of rows and of header fields; an entry without any is not in the answer.</summary>
    public static Task<List<ArchivedEntryUsage.EntryCount>> CountSegmentsAsync(EcrDbContext db, IReadOnlyCollection<long> entryIds, CancellationToken ct)
        => db.Database
            .SqlQuery<ArchivedEntryUsage.EntryCount>(FormattableStringFactory.Create(
                $"""
                {AskedIds}
                SELECT CAST(s.RegistryEntryId AS bigint) AS EntryId, COUNT(*) AS Places
                  FROM doc.PermitSegment AS s
                 WHERE s.RegistryEntryId IN (SELECT q.Id FROM @asked AS q)
                 GROUP BY s.RegistryEntryId
                OPTION (RECOMPILE);
                """,
                JsonSerializer.Serialize(entryIds)))
            .ToListAsync(ct);

    /// <summary>The ids of the parameter {0} as <c>@asked</c>, for a statement with RECOMPILE after it.</summary>
    /// <remarks>
    /// RECOMPILE tells the server how many ids there are. From JSON it guesses 50, and for the 2 500 permits of a type it sought the index of the history once for
    /// each: 5 000 to 7 500 pages, where the whole history had 110. A few ids still go by the index.
    /// </remarks>
    private const string AskedIds = """
        DECLARE @asked TABLE (Id int NOT NULL);
        INSERT @asked (Id) SELECT DISTINCT CAST(j.[value] AS int) FROM OPENJSON({0}) AS j;
        """;

    /// <summary>
    /// The columns step by step: the same codes in the other versions, then what they were renamed from, until nothing new is found.
    /// <paramref name="columns"/> is the question for the ids of the columns, <c>@asked</c> in it is <paramref name="ids"/>.
    /// </summary>
    private static async Task<string> PairsAsync(EcrDbContext db, string columns, IReadOnlyCollection<long> ids, CancellationToken ct)
        => JsonSerializer.Serialize(await db.Database
            .SqlQuery<ColumnTable>(FormattableStringFactory.Create(
                $$"""
                {{AskedIds}}
                DECLARE @linked TABLE (SourceId int NOT NULL, Id int NOT NULL, Step int NOT NULL, PRIMARY KEY (SourceId, Id));
                INSERT @linked (SourceId, Id, Step) SELECT c.Id, c.Id, 0 FROM ({{columns}}) AS c(Id) OPTION (RECOMPILE);
                DECLARE @added int = @@ROWCOUNT, @step int = 0;
                WHILE @added > 0
                BEGIN
                    INSERT @linked (SourceId, Id, Step)
                    SELECT DISTINCT x.SourceId, x.Id, @step + 1
                      FROM (SELECT l.SourceId, c2.Id
                              FROM @linked AS l
                              JOIN cfg.ColumnDef AS c ON c.Id = l.Id
                              JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                              JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                              JOIN cfg.TemplateVersion AS v2 ON v2.TemplateId = v.TemplateId
                              JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = v2.Id AND s2.Code = s.Code
                              JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
                              JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id AND c2.Code = c.Code
                             WHERE l.Step = @step
                             UNION ALL
                            SELECT l.SourceId, rn.FromColumnDefId
                              FROM @linked AS l
                              JOIN cfg.ColumnRename AS rn ON rn.ToColumnDefId = l.Id
                             WHERE l.Step = @step) AS x
                     WHERE NOT EXISTS (SELECT 1 FROM @linked AS k WHERE k.SourceId = x.SourceId AND k.Id = x.Id);
                    SELECT @added = @@ROWCOUNT, @step += 1;
                END;
                SELECT DISTINCT l.SourceId AS ColumnDefId, c.TableDefId, c.Id AS HeldColumnId
                  FROM @linked AS l
                  JOIN cfg.ColumnDef AS c ON c.Id = l.Id
                  JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                  JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                 WHERE l.Id = l.SourceId OR (c.IsDeleted = 0 AND t.IsDeleted = 0 AND s.IsDeleted = 0);
                """,
                JsonSerializer.Serialize(ids)))
            .ToListAsync(ct).ConfigureAwait(false));

    /// <summary>The permits a question is about, for <see cref="LiveSegments"/>, <see cref="LiveSegmentsIn"/> and <see cref="LiveParts"/>.</summary>
    public static string Entries(IEnumerable<long> entryIds) => JsonSerializer.Serialize(entryIds);

    /// <summary>The pairs of <see cref="TablesOfEntriesAsync"/> as a table.</summary>
    public static IQueryable<ColumnTable> Pairs(EcrDbContext db, string tables)
        => db.Database.SqlQuery<ColumnTable>(
            $"SELECT j.ColumnDefId, j.TableDefId, j.HeldColumnId FROM OPENJSON({tables}) WITH (ColumnDefId int, TableDefId int, HeldColumnId int) AS j");

    /// <summary>
    /// Сегменти, чия ціль жива: поле шапки або рядок, невидалений у періоді, де сегмент ЧИННИЙ (правило B128:
    /// <c>ValidFrom &lt;= PeriodEnd</c> і немає наступного сегмента тієї ж цілі з <c>ValidFrom &lt;= PeriodStart</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ B128c (рішення координатора, F13): лічильники рахують рівно ті записи, що й перелік — сегмент рядка, живого лише
    /// до початку дії сегмента (чи після його перекриття), не рахується ні в «де використовується» дозволу, ні в
    /// <c>usedInDocumentCount</c>, ні в C-13. Ті самі періоди дає <c>PermitStore</c> для перевірки меж читання.
    /// ⛔ Дві непересічні гілки через <c>UNION ALL</c>, а не <c>HeaderFieldDefId IS NOT NULL OR EXISTS (…)</c>: OR над
    /// корельованим підзапитом оптимізатор не розкладає на seek-и (F13 p227, сторож <c>RegistryEntryUsageTests</c>).
    /// The hints lead from the segment to the periods of its project, its tables and its row. Without them the server copied every row of
    /// <c>doc.TableRow</c>, of all projects, into a temporary index by the row key for one question about one document.
    /// Only the history of <paramref name="entries"/> (<see cref="Entries"/>) is asked whether it is alive, some fifteen pages a record. TOP keeps that order: as
    /// a plain condition the server put it last and asked for the history of every permit in the database. The parts have no index by permit and are
    /// read whole: the pages follow their number (some 80 records a page), not the documents, rows or permits of others.
    /// </remarks>
    public static IQueryable<PermitSegment> LiveSegments(EcrDbContext db, string tables, string entries)
        => db.PermitSegments.AsNoTracking().Where(s => s.HeaderFieldDefId != null)
            .Concat(db.PermitSegments.FromSql(FormattableStringFactory.Create($$"""
                SELECT s.Id, s.DocumentId, s.HeaderFieldDefId, s.TableDefId, s.SheetCopyId, s.RowKey, s.ColumnDefId, s.ValidFrom, s.RegistryEntryId,
                       s.CreatedByUserId, s.CreatedAt
                  FROM (SELECT TOP (9223372036854775807) h.* FROM doc.PermitSegment AS h
                         WHERE h.HeaderFieldDefId IS NULL AND h.RegistryEntryId IN (SELECT e.Id FROM OPENJSON({1}) WITH (Id bigint '$') AS e)) AS s
                 WHERE {{SegmentIsLive(PairsOfParameter)}}
                """, tables, entries)).AsNoTracking());

    /// <summary>
    /// Сегменти, чия ціль жива САМЕ в періоді <paramref name="periodKey"/>: поле шапки або рядок, невидалений у цьому
    /// періоді (як комірки під фільтром періоду). Рядок, видалений лише в цьому періоді, але живий в іншому, тут не рахується;
    /// без фільтра періоду — <see cref="LiveSegments"/> («бодай в одному періоді»).
    /// </summary>
    public static IQueryable<PermitSegment> LiveSegmentsIn(EcrDbContext db, string tables, string entries, int periodKey)
        => db.PermitSegments.AsNoTracking().Where(s => s.HeaderFieldDefId != null)
            .Concat(db.PermitSegments.FromSql($"""
                SELECT s.Id, s.DocumentId, s.HeaderFieldDefId, s.TableDefId, s.SheetCopyId, s.RowKey, s.ColumnDefId, s.ValidFrom, s.RegistryEntryId,
                       s.CreatedByUserId, s.CreatedAt
                  FROM (SELECT TOP (9223372036854775807) h.* FROM doc.PermitSegment AS h
                         WHERE h.HeaderFieldDefId IS NULL AND h.RegistryEntryId IN (SELECT e.Id FROM OPENJSON({entries}) WITH (Id bigint '$') AS e)) AS s
                 WHERE EXISTS (SELECT 1
                                 FROM doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                 JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                                   ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = s.RowKey AND r.IsDeleted = 0
                                WHERE i.PeriodKey = {periodKey} AND i.DocumentId = s.DocumentId
                                  AND (i.SheetCopyId = s.SheetCopyId OR (i.SheetCopyId IS NULL AND s.SheetCopyId IS NULL))
                                  AND i.TableDefId IN (SELECT t.TableDefId FROM OPENJSON({tables}) WITH (ColumnDefId int, TableDefId int) AS t
                                                        WHERE t.ColumnDefId = s.ColumnDefId))
                """).AsNoTracking());

    /// <summary>Частини поділених місяців, чий рядок у цьому місяці не видалено.</summary>
    /// <remarks>
    /// A split window opened in a later month writes the parts of an older one with the ids of its own version. F308: <c>PeriodKey</c> of the answer is the period
    /// that keeps the number, as for a cell; the key the parts are stored under may be a month the project does not have (<c>rpt.fn_PeriodOfParts</c>).
    /// </remarks>
    public static IQueryable<CellPermitPart> LiveParts(EcrDbContext db, string tables, string entries)
        => db.CellPermitParts.FromSql(FormattableStringFactory.Create($$"""
                SELECT p.Id, h.PeriodKey, p.DocumentId, p.TableDefId, p.SheetCopyId, p.RowKey, p.ColumnDefId, p.PartNo, p.RegistryEntryId, p.DayFrom, p.DayTo,
                       p.ValueNumeric, p.MethodologyId, p.OutputCode, p.SubstanceEntryId
                  FROM (SELECT TOP (9223372036854775807) q.* FROM doc.CellPermitPart AS q
                         WHERE q.RegistryEntryId IN (SELECT e.Id FROM OPENJSON({1}) WITH (Id bigint '$') AS e)) AS p
                 CROSS APPLY rpt.fn_PeriodOfParts(p.PeriodKey, p.DocumentId, p.SheetCopyId, p.ColumnDefId) AS h
                 WHERE {{PartIsLive(PairsOfParameter)}}
                """, tables, entries))
            .AsNoTracking();

    /// <summary>The documents whose live history uses the entries, each pair once. The documents of all projects: the caller leaves out those not to be seen.</summary>
    /// <param name="db">Context.</param>
    /// <param name="entryIds">Entries, also thousands: a type of permits has as many.</param>
    /// <param name="tables">The pairs of <see cref="TablesOfEntriesAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ In steps, so that no estimate decides what is read. As one question over <see cref="LiveSegments"/> and <see cref="LiveParts"/> SQL Server 2019 copied
    /// foreign documents or records into a temporary index in every third case: 21 000 to 58 000 pages for one document, 280 000 with 2 500 entries. Here the history
    /// is read once, by hash against the entries, and only what it has of them is asked whether it is alive, each record by seeks: the plan has no other way.
    /// No keys on the table variables: each costs some 300 pages more of the catalogue of tempdb, for every question.
    /// </remarks>
    public static Task<List<ArchivedEntryUsage.EntryDocument>> DocumentsAsync(
        EcrDbContext db, IEnumerable<long> entryIds, string tables, CancellationToken ct)
        => db.Database
            .SqlQuery<ArchivedEntryUsage.EntryDocument>(FormattableStringFactory.Create(DocumentsSql, tables, Entries(entryIds)))
            .ToListAsync(ct);

    /// <summary>
    /// The places of the live history of the entries: a month for each one a segment is in force in and its row stands, the month of a part, none for a
    /// header field. The rules and the way of reading are those of <see cref="DocumentsAsync"/>.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="entryIds">Entries.</param>
    /// <param name="tables">The pairs of <see cref="TablesOfEntriesAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<List<ArchivedEntryUsage.EntryPlace>> PlacesAsync(
        EcrDbContext db, IEnumerable<long> entryIds, string tables, CancellationToken ct)
        => db.Database
            .SqlQuery<ArchivedEntryUsage.EntryPlace>(FormattableStringFactory.Create(PlacesSql, tables, Entries(entryIds)))
            .ToListAsync(ct);

    /// <summary>
    /// The live records of the history of rows with the entries, each by itself: a segment with every month of <see cref="PlacesAsync"/>, a part with its own.
    /// The rules and the way of reading are the same.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="entryIds">Entries.</param>
    /// <param name="tables">The pairs of <see cref="TablesOfEntriesAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<List<RowRecord>> RowRecordsAsync(EcrDbContext db, IEnumerable<long> entryIds, string tables, CancellationToken ct)
        => db.Database
            .SqlQuery<RowRecord>(FormattableStringFactory.Create(RowRecordsSql, tables, Entries(entryIds)))
            .ToListAsync(ct);

    private const string PairsOfParameter = "OPENJSON({0}) WITH (ColumnDefId int, TableDefId int)";

    /// <summary>Whether a segment <c>s</c> of a row is alive in a month in which it is in force.</summary>
    /// <param name="pairs">Where the pairs "column, table" are.</param>
    private static string SegmentIsLive(string pairs) => $$"""
        EXISTS (SELECT 1
                FROM doc.Document AS d WITH (FORCESEEK (PK_Document (Id)))
                {{MonthsOfDocument}}
               WHERE d.Id = s.DocumentId
                 AND {{IsInForce(pairs)}})
        """;

    /// <summary>The months <c>p</c> of a document <c>d</c>, and in them the tables <c>i</c> and the row <c>r</c> of a segment <c>s</c>.</summary>
    private const string MonthsOfDocument = """
        JOIN doc.Period AS p WITH (FORCESEEK (UQ_Period (ProjectId))) ON p.ProjectId = d.ProjectId AND p.PeriodEnd >= s.ValidFrom
                JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                  ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id
                 AND (i.SheetCopyId = s.SheetCopyId OR (i.SheetCopyId IS NULL AND s.SheetCopyId IS NULL))
                JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                  ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = s.RowKey AND r.IsDeleted = 0
        """;

    /// <summary>Whether the table <c>i</c> holds the column of a segment <c>s</c>, and no later one of the same row is in force when the month <c>p</c> begins.</summary>
    /// <param name="pairs">Where the pairs "column, table" are.</param>
    private static string IsInForce(string pairs) => $$"""
        i.TableDefId IN (SELECT t.TableDefId FROM {{pairs}} AS t
                                       WHERE t.ColumnDefId = s.ColumnDefId)
                 AND NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS n
                                  WHERE n.DocumentId = s.DocumentId AND n.TableDefId = s.TableDefId
                                    AND (n.SheetCopyId = s.SheetCopyId OR (n.SheetCopyId IS NULL AND s.SheetCopyId IS NULL))
                                    AND n.RowKey = s.RowKey AND n.ColumnDefId = s.ColumnDefId
                                    AND n.ValidFrom > s.ValidFrom AND n.ValidFrom <= p.PeriodStart)
        """;

    /// <summary>Whether the row of a part <c>p</c> is alive in the month <c>h</c> that keeps its number.</summary>
    /// <param name="pairs">Where the pairs "column, table" are.</param>
    private static string PartIsLive(string pairs) => $$"""
        EXISTS (SELECT 1
                FROM doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                  ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = p.RowKey AND r.IsDeleted = 0
               WHERE i.PeriodKey = h.PeriodKey AND i.DocumentId = p.DocumentId
                 AND (i.SheetCopyId = p.SheetCopyId OR (i.SheetCopyId IS NULL AND p.SheetCopyId IS NULL))
                 AND i.TableDefId IN (SELECT t.TableDefId FROM {{pairs}} AS t
                                       WHERE t.ColumnDefId = p.ColumnDefId))
        """;

    /// <summary>The history of the entries, as <c>@pair</c>, <c>@segment</c> and <c>@part</c> for the question after it.</summary>
    private const string HistoryOfEntries = $$"""
        SET NOCOUNT ON;
        DECLARE @pair TABLE (ColumnDefId int NOT NULL, TableDefId int NOT NULL);
        DECLARE @segment TABLE (Id int NOT NULL, RegistryEntryId int NOT NULL, DocumentId bigint NOT NULL, HeaderFieldDefId int NULL, TableDefId int NULL, SheetCopyId bigint NULL,
                                RowKey nvarchar(100) NULL, ColumnDefId int NULL, ValidFrom date NOT NULL);
        DECLARE @part TABLE (Id bigint NOT NULL, RegistryEntryId int NOT NULL, PeriodKey int NOT NULL, DocumentId bigint NOT NULL, SheetCopyId bigint NULL,
                             RowKey nvarchar(100) NOT NULL, ColumnDefId int NOT NULL);
        INSERT @pair (ColumnDefId, TableDefId) SELECT DISTINCT t.ColumnDefId, t.TableDefId FROM {{PairsOfParameter}} AS t;
        INSERT @segment (Id, RegistryEntryId, DocumentId, HeaderFieldDefId, TableDefId, SheetCopyId, RowKey, ColumnDefId, ValidFrom)
        SELECT s.Id, s.RegistryEntryId, s.DocumentId, s.HeaderFieldDefId, s.TableDefId, s.SheetCopyId, s.RowKey, s.ColumnDefId, s.ValidFrom
          FROM (SELECT DISTINCT j.Id FROM OPENJSON({1}) WITH (Id int '$') AS j) AS e JOIN doc.PermitSegment AS s ON s.RegistryEntryId = e.Id
        OPTION (HASH JOIN, FORCE ORDER);
        INSERT @part (Id, RegistryEntryId, PeriodKey, DocumentId, SheetCopyId, RowKey, ColumnDefId)
        SELECT p.Id, p.RegistryEntryId, p.PeriodKey, p.DocumentId, p.SheetCopyId, p.RowKey, p.ColumnDefId
          FROM (SELECT DISTINCT j.Id FROM OPENJSON({1}) WITH (Id int '$') AS j) AS e JOIN doc.CellPermitPart AS p ON p.RegistryEntryId = e.Id
        OPTION (HASH JOIN, FORCE ORDER);
        """;

    private static readonly string DocumentsSql = $$"""
        {{HistoryOfEntries}}
        SELECT CAST(s.RegistryEntryId AS bigint) AS EntryId, s.DocumentId AS DocumentId FROM @segment AS s WHERE s.HeaderFieldDefId IS NOT NULL
         UNION
        SELECT CAST(s.RegistryEntryId AS bigint), s.DocumentId FROM @segment AS s WHERE s.HeaderFieldDefId IS NULL AND {{SegmentIsLive("@pair")}}
         UNION
        SELECT CAST(p.RegistryEntryId AS bigint), p.DocumentId
          FROM @part AS p
         CROSS APPLY rpt.fn_PeriodOfParts(p.PeriodKey, p.DocumentId, p.SheetCopyId, p.ColumnDefId) AS h
         WHERE {{PartIsLive("@pair")}}
        OPTION (LOOP JOIN, FORCE ORDER, NO_PERFORMANCE_SPOOL);
        """;

    /// <summary>Every month <c>p</c> of <see cref="SegmentIsLive"/>, for the segments of <c>@segment</c>.</summary>
    /// <remarks>
    /// ⛔ One table after another, not CROSS APPLY of the four: the server makes a join of such an APPLY, FORCE ORDER keeps the four together in it, and then
    /// nothing gives FORCESEEK its document. The question had no plan at all (error 8622), whatever the tables held.
    /// </remarks>
    private static readonly string MonthsOfSegments = $$"""
        JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = s.DocumentId
        {{MonthsOfDocument}}
         WHERE s.HeaderFieldDefId IS NULL AND {{IsInForce("@pair")}}
        """;

    private static readonly string PlacesSql = $$"""
        {{HistoryOfEntries}}
        SELECT CAST(s.RegistryEntryId AS bigint) AS EntryId, s.DocumentId AS DocumentId, CAST(NULL AS int) AS PeriodKey, CAST(NULL AS int) AS ColumnDefId
          FROM @segment AS s WHERE s.HeaderFieldDefId IS NOT NULL
         UNION
        SELECT CAST(s.RegistryEntryId AS bigint), s.DocumentId, p.PeriodKey, s.ColumnDefId
          FROM @segment AS s
          {{MonthsOfSegments}}
         UNION
        SELECT CAST(p.RegistryEntryId AS bigint), p.DocumentId, h.PeriodKey, p.ColumnDefId
          FROM @part AS p
         CROSS APPLY rpt.fn_PeriodOfParts(p.PeriodKey, p.DocumentId, p.SheetCopyId, p.ColumnDefId) AS h
         WHERE {{PartIsLive("@pair")}}
        OPTION (LOOP JOIN, FORCE ORDER, NO_PERFORMANCE_SPOOL);
        """;

    private static readonly string RowRecordsSql = $$"""
        {{HistoryOfEntries}}
        SELECT s.DocumentId AS DocumentId, p.PeriodKey AS PeriodKey, s.ColumnDefId AS ColumnDefId, s.Id AS SegmentId, CAST(NULL AS bigint) AS PartId
          FROM @segment AS s
          {{MonthsOfSegments}}
         UNION
        SELECT p.DocumentId, h.PeriodKey, p.ColumnDefId, CAST(NULL AS int), p.Id
          FROM @part AS p
         CROSS APPLY rpt.fn_PeriodOfParts(p.PeriodKey, p.DocumentId, p.SheetCopyId, p.ColumnDefId) AS h
         WHERE {{PartIsLive("@pair")}}
        OPTION (LOOP JOIN, FORCE ORDER, NO_PERFORMANCE_SPOOL);
        """;

    /// <summary>Whether a column of the history is held by tables of more than one version: only then a month can have another column.</summary>
    public static bool HasOtherVersions(string tables)
        => JsonSerializer.Deserialize<List<ColumnTable>>(tables)!.Exists(p => p.HeldColumnId != p.ColumnDefId);

    /// <summary>A later permit of a row in a month it is in force in, or a part of a month: one of the two ids is there.</summary>
    internal sealed record RowRecord(long DocumentId, int? PeriodKey, int? ColumnDefId, int? SegmentId, long? PartId);

    /// <summary>A column of the permit history and a table that holds it in one of the template versions, as the column <c>HeldColumnId</c>.</summary>
    internal sealed record ColumnTable(int ColumnDefId, int TableDefId, int HeldColumnId);
}
