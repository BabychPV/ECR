// src/Ecr.Infrastructure/Jobs/EmptiedWindowCells.cs
using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Application.Documents;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// F145: cells of row windows that a person emptied after their window was read. The next load asks the source for them again until it has
/// answered: the new record is younger than the clearing. An answer of a source that failed is none.
/// </summary>
/// <remarks>
/// <para>
/// The newest entry in the journal of the cell decides: a person emptied it. An empty cell nobody touched is left alone. The cell of a row lies in
/// its own month; in a table kept once a year in the month of its column or in the first one (<see cref="MonthColumnRouter"/>).
/// </para>
/// <para>
/// It begins with the records whose cell is EMPTY and asks the journal for these cells only, one seek each: what people enter in the other cells
/// and tables costs nothing. Entries without a value can't be looked for in the journal, no index holds the value.
/// </para>
/// <para>
/// Left out is what no load can settle, or the hourly run would come back for it for ever: a month that is approved or not open, a mapping or
/// source that is switched off, a mapping whose columns this version of the table has not.
/// </para>
/// </remarks>
internal static class EmptiedWindowCells
{
    // Records that are asked for once: a window that is not valid or has no source is judged anew at every run.
    private const string Asked = $"""
        v.IsCurrent = 1
               AND v.Status IN (N'{nameof(RowWindowValueStatus.Fetched)}', N'{nameof(RowWindowValueStatus.Partial)}',
                                N'{nameof(RowWindowValueStatus.KeptManual)}', N'{nameof(RowWindowValueStatus.NoData)}',
                                N'{nameof(RowWindowValueStatus.SourceError)}')
        """;

    // The source has not answered. The other codes of such a record are of the write into the cell: its own job or a person decides there.
    private const string Failed = $"v.Status = N'{nameof(RowWindowValueStatus.SourceError)}' AND v.ErrorCode LIKE N'ECR-INT-%'";

    // Step by step, each with its rows counted: in one statement the server takes a wrong guess and reads all records anew for every table.
    private const string Tables = """
        SELECT DISTINCT p.PeriodKey INTO #open FROM doc.Period AS p WHERE p.State IN (@open, @grace);
        -- H09: only the open months, each with a seek of its own; those that are closed are not read, whatever the server expects.
        -- F401: and of these only the current records. The hourly run adds a new one each time a window is read again, and the old ones stay. This index does
        -- not hold the state of a record: #records asks for it, and a table without such a record goes no further.
        SELECT DISTINCT v.PeriodKey, v.TableInstanceId
          INTO #asked
          FROM #open AS o
         INNER LOOP JOIN ext.RowWindowValue AS v WITH (FORCESEEK (UX_RowWindowValue_Current (PeriodKey))) ON v.PeriodKey = o.PeriodKey
         WHERE v.IsCurrent = 1;
        """;

    private const string OneTable = $"""
        SELECT DISTINCT v.PeriodKey, v.TableInstanceId
          INTO #asked
          FROM ext.RowWindowValue AS v
         WHERE {Asked} AND v.PeriodKey = @period AND v.TableInstanceId = @instance;
        """;

    private const string EmptyCells = $"""
        SELECT DISTINCT o.p AS ProjectId, o.t AS TableDefId, o.c AS MapColumnId, o.o AS OwnColumnId INTO #own
          FROM OPENJSON(@own) WITH (p int, t int, c int, o int) AS o;
        SELECT v.PeriodKey, v.TableInstanceId, i.DocumentId, i.TableDefId, d.ProjectId, t.SheetDefId, y.IsYear, o.TemplateId,
               CASE WHEN y.IsYear = 1
                    THEN (SELECT MIN(f.PeriodKey) FROM doc.Period AS f WHERE f.ProjectId = d.ProjectId AND f.PeriodKey / 100 = v.PeriodKey / 100)
                    ELSE v.PeriodKey END AS FirstKey
          INTO #tables
          FROM #asked AS v
          JOIN doc.TableInstance AS i ON i.PeriodKey = v.PeriodKey AND i.Id = v.TableInstanceId AND i.SheetCopyId IS NULL
          JOIN doc.Document AS d ON d.Id = i.DocumentId
          JOIN doc.Project AS j ON j.Id = d.ProjectId
          JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS o ON o.Id = s.TemplateVersionId
          JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey = v.PeriodKey AND p.State IN (@open, @grace)
         CROSS APPLY (SELECT CASE WHEN j.PeriodKind = @monthly
                                        AND ((o.Layout = @yearLayout AND t.LayoutKind IN (@monthsInColumns, @perPeriod)) -- AnnualPeriodRule.IsKeptOnce
                                             OR (@allYearTables = 1 AND t.LayoutKind = @monthsInColumns))
                                  THEN 1 ELSE 0 END AS IsYear) AS y
         WHERE NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                            WHERE a.DocumentId = i.DocumentId AND a.SheetDefId = t.SheetDefId AND a.SheetCopyId IS NULL
                              AND a.PeriodKey = v.PeriodKey AND a.Status = @approved);
        CREATE UNIQUE CLUSTERED INDEX IX_tables ON #tables (PeriodKey, TableInstanceId);

        -- The month that keeps the cell of each record. Of a failure only the start of the window is known to lie before the clearing.
        SELECT v.Id, v.RowWindowMapId, w.PeriodKey, w.TableInstanceId, w.TableDefId, w.DocumentId, w.ProjectId, w.SheetDefId, v.RowKey,
               tc.Id AS ColumnDefId, w.TemplateId, CAST(CASE WHEN w.IsYear = 1 AND tc.IsMonthColumn = 0 THEN 1 ELSE 0 END AS bit) AS OfYear,
               CASE WHEN tc.IsMonthColumn = 1 THEN ISNULL(month.PeriodKey, w.PeriodKey) ELSE w.FirstKey END AS CellPeriod,
               CASE WHEN {Failed} THEN v.FromUtc ELSE v.RetrievedAt END AS Since
          INTO #records
          FROM #tables AS w
          JOIN ext.RowWindowValue AS v WITH (FORCESEEK (UX_RowWindowValue_Current (PeriodKey, TableInstanceId)))
            ON v.PeriodKey = w.PeriodKey AND v.TableInstanceId = w.TableInstanceId
          JOIN ext.RowWindowMap AS m ON m.Id = v.RowWindowMapId AND m.IsActive = 1
          JOIN cfg.ColumnDef AS vc ON vc.Id = v.ColumnDefId
          JOIN cfg.ColumnDef AS mc ON mc.Id = m.TargetColumnDefId
          -- Another project may have taken the mapping to this version before: the record still names the former column, whose code may be another one.
          -- Or the month stayed on the version before, while a move from a later month took the mapping and the record along (#own).
          LEFT JOIN #own AS o ON o.ProjectId = w.ProjectId AND o.TableDefId = w.TableDefId AND o.MapColumnId = m.TargetColumnDefId
          LEFT JOIN cfg.ColumnDef AS oc ON oc.Id = o.OwnColumnId
          JOIN cfg.ColumnDef AS tc ON tc.TableDefId = w.TableDefId AND tc.IsDeleted = 0
                                  AND tc.Code = CASE WHEN vc.TableDefId = w.TableDefId THEN vc.Code
                                                     WHEN mc.TableDefId = w.TableDefId THEN mc.Code
                                                     WHEN o.MapColumnId IS NOT NULL THEN oc.Code
                                                     ELSE vc.Code END
          LEFT JOIN doc.Period AS month ON w.IsYear = 1 AND tc.IsMonthColumn = 1 AND month.ProjectId = w.ProjectId
                                       AND month.PeriodKey = w.PeriodKey / 100 * 100 + tc.MonthNumber
         WHERE {Asked}
           AND EXISTS (SELECT 1 FROM ext.SourceEntity AS s WHERE s.Id = v.SourceEntityId AND s.IsActive = 1)
           -- Read since: the record under the former column says nothing more.
           AND (v.ColumnDefId = tc.Id
                OR NOT EXISTS (SELECT 1 FROM ext.RowWindowValue AS own
                                WHERE own.PeriodKey = v.PeriodKey AND own.TableInstanceId = v.TableInstanceId AND own.RowKey = v.RowKey
                                  AND own.ColumnDefId = tc.Id AND own.IsCurrent = 1));

        -- Those whose cell holds nothing. The row has to live in the month of the record as well: it is read there.
        SELECT w.Id, w.RowWindowMapId, w.PeriodKey, w.TableInstanceId, w.TableDefId, w.DocumentId, w.SheetDefId, w.CellPeriod, w.ColumnDefId, w.Since,
               r.Id AS TableRowId, w.ProjectId, w.TemplateId, w.OfYear
          INTO #empty
          FROM #records AS w
          JOIN doc.Period AS p ON p.ProjectId = w.ProjectId AND p.PeriodKey = w.CellPeriod AND p.State IN (@open, @grace)
          JOIN doc.TableInstance AS k ON k.PeriodKey = w.CellPeriod AND k.DocumentId = w.DocumentId AND k.TableDefId = w.TableDefId
                                     AND k.SheetCopyId IS NULL
          JOIN doc.TableRow AS r ON r.PeriodKey = w.CellPeriod AND r.TableInstanceId = k.Id AND r.RowKey = w.RowKey AND r.IsDeleted = 0
          JOIN doc.TableRow AS own ON own.PeriodKey = w.PeriodKey AND own.TableInstanceId = w.TableInstanceId AND own.RowKey = w.RowKey
                                  AND own.IsDeleted = 0
          LEFT JOIN doc.CellValue AS x ON x.PeriodKey = w.CellPeriod AND x.TableRowId = r.Id AND x.ColumnDefId = w.ColumnDefId AND x.IsEmpty = 0
         WHERE x.TableRowId IS NULL;

        -- The columns its entries may stand under: that of today and, if the project has moved since the record, that of each version it left. A move leaves
        -- the entries where they are and takes the record along, so the record does not say where they stand. The moves are told by their events, as in
        -- EntriesUnderCodesOfToday; a day more, for the clocks of two servers differ.
        -- F234: from a template of one version nobody can have moved, and the log holds every sign-in: it is read only where there is another version.
        SELECT TOP (0) CAST(0 AS bigint) AS Id, 0 AS ProjectId, 0 AS FromVersionId, 0 AS ToVersionId, CAST('99991231' AS datetime2(3)) AS LeftAt
          INTO #moves;
        DECLARE @since datetime2(3) = (
            SELECT DATEADD(day, -1, MIN(w.Since))
              FROM #empty AS w
              JOIN cfg.TableDef AS t ON t.Id = w.TableDefId
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
              JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
             WHERE EXISTS (SELECT 1 FROM cfg.TemplateVersion AS o WHERE o.TemplateId = v.TemplateId AND o.Id <> v.Id));
        IF @since IS NOT NULL
        INSERT #moves (Id, ProjectId, FromVersionId, ToVersionId, LeftAt)
        SELECT e.Id, j.ProjectId, j.FromVersionId, j.ToVersionId, e.ChangedAt
          FROM aud.SecurityEvent AS e
         CROSS APPLY (SELECT CASE WHEN ISJSON(e.DetailsJson) = 1 THEN TRY_CONVERT(int, JSON_VALUE(e.DetailsJson, '$.projectId')) END AS ProjectId,
                             CASE WHEN ISJSON(e.DetailsJson) = 1 THEN TRY_CONVERT(int, JSON_VALUE(e.DetailsJson, '$.fromVersionId')) END AS FromVersionId,
                             CASE WHEN ISJSON(e.DetailsJson) = 1 THEN TRY_CONVERT(int, JSON_VALUE(e.DetailsJson, '$.toVersionId')) END AS ToVersionId) AS j
         WHERE e.ChangedAt >= @since AND e.EventType = N'{MigrateDocumentVersionHandler.EventType}' AND j.FromVersionId <> j.ToVersionId
           AND j.ProjectId IN (SELECT w.ProjectId FROM #empty AS w);
        SELECT DISTINCT w.ProjectId, w.ColumnDefId, w.ColumnDefId AS EntryColumnId, CAST('99991231' AS datetime2(3)) AS LeftAt
          INTO #entries
          FROM #empty AS w;
        CREATE CLUSTERED INDEX IX_entries ON #entries (ProjectId, ColumnDefId);

        -- From move to move, the last one first: the pair the move kept decides, else the same path, unless that move gave the column of this path
        -- another one. An old pair that does not name its project counts only where the path says nothing.
        IF EXISTS (SELECT 1 FROM #moves)
        BEGIN
            DECLARE @pair TABLE (ToId int NOT NULL, FromId int NOT NULL, ProjectId int NOT NULL, IsGlobal bit NOT NULL, FromVersionId int NOT NULL, ToVersionId int NOT NULL,
                                 PRIMARY KEY (ToId, FromId, ProjectId));
            INSERT @pair (ToId, FromId, ProjectId, IsGlobal, FromVersionId, ToVersionId)
            SELECT p.ToId, p.FromId, p.ProjectId, p.IsGlobal, fs.TemplateVersionId, ts.TemplateVersionId
              FROM (SELECT o.ToColumnDefId AS ToId, o.FromColumnDefId AS FromId, o.ProjectId, 0 AS IsGlobal
                      FROM cfg.ColumnRenameProject AS o
                     WHERE o.ProjectId IN (SELECT m.ProjectId FROM #moves AS m)
                    UNION ALL
                    SELECT g.ToColumnDefId, g.FromColumnDefId, 0, 1 FROM cfg.ColumnRename AS g WHERE g.IsLegacyGlobal = 1) AS p
              JOIN cfg.ColumnDef AS fc ON fc.Id = p.FromId
              JOIN cfg.TableDef AS ft ON ft.Id = fc.TableDefId
              JOIN cfg.SheetDef AS fs ON fs.Id = ft.SheetDefId
              JOIN cfg.ColumnDef AS oc ON oc.Id = p.ToId
              JOIN cfg.TableDef AS ot ON ot.Id = oc.TableDefId
              JOIN cfg.SheetDef AS ts ON ts.Id = ot.SheetDefId;
            DECLARE @walk TABLE (ProjectId int NOT NULL, ColumnDefId int NOT NULL, VersionId int NOT NULL, AtId int NOT NULL, MoveId bigint NOT NULL, Step int NOT NULL,
                                 PRIMARY KEY (ProjectId, ColumnDefId));
            INSERT @walk (ProjectId, ColumnDefId, VersionId, AtId, MoveId, Step)
            SELECT n.ProjectId, n.ColumnDefId, s.TemplateVersionId, n.ColumnDefId, 9223372036854775807, 0
              FROM #entries AS n
              JOIN cfg.ColumnDef AS c ON c.Id = n.ColumnDefId
              JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId;
            DECLARE @step int = 0;
            WHILE EXISTS (SELECT 1 FROM @walk)
            BEGIN
                SET @step += 1;
                UPDATE w
                   SET VersionId = m.FromVersionId, AtId = x.Id, MoveId = m.Id, Step = @step
                OUTPUT inserted.ProjectId, inserted.ColumnDefId, inserted.AtId, m.LeftAt INTO #entries (ProjectId, ColumnDefId, EntryColumnId, LeftAt)
                  FROM @walk AS w
                 CROSS APPLY (SELECT TOP (1) k.Id, k.FromVersionId, k.LeftAt
                                FROM #moves AS k
                               WHERE k.ProjectId = w.ProjectId AND k.ToVersionId = w.VersionId AND k.Id < w.MoveId
                               ORDER BY k.Id DESC) AS m
                 CROSS APPLY (SELECT TOP (1) f.Id
                                FROM (SELECT p.FromId AS Id, CASE WHEN p.IsGlobal = 1 THEN 3 ELSE 1 END AS Rank
                                        FROM @pair AS p
                                       WHERE p.ToId = w.AtId AND p.FromVersionId = m.FromVersionId AND (p.IsGlobal = 1 OR p.ProjectId = w.ProjectId)
                                      UNION ALL
                                      SELECT c.Id, 2
                                        FROM cfg.ColumnDef AS ac
                                        JOIN cfg.TableDef AS a ON a.Id = ac.TableDefId
                                        JOIN cfg.SheetDef AS ash ON ash.Id = a.SheetDefId
                                        JOIN cfg.SheetDef AS s ON s.TemplateVersionId = m.FromVersionId AND s.Code = ash.Code
                                        JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = a.Code
                                        JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id AND c.Code = ac.Code
                                       WHERE ac.Id = w.AtId
                                         AND NOT EXISTS (SELECT 1 FROM @pair AS p
                                                          WHERE p.FromId = c.Id AND p.ToVersionId = w.VersionId AND p.ProjectId = w.ProjectId)) AS f
                               ORDER BY f.Rank, f.Id) AS x;
                DELETE FROM @walk WHERE Step < @step;
            END;
        END;
        """;

    private const string Waiting = $"""
          FROM #empty AS w
         INNER LOOP JOIN #entries AS n ON n.ProjectId = w.ProjectId AND n.ColumnDefId = w.ColumnDefId AND n.LeftAt >= DATEADD(day, -1, w.Since)
         INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK, INDEX(IX_CellChange_Cell))
            ON c.DocumentId = w.DocumentId AND c.TableRowId = w.TableRowId AND c.ColumnDefId = n.EntryColumnId AND c.ChangedAt > w.Since
          JOIN ext.RowWindowMap AS m ON m.Id = w.RowWindowMapId
         WHERE c.PeriodKey = w.CellPeriod
           AND c.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND ISNULL(DATALENGTH(c.NewValue), 0) = 0
           AND EXISTS (SELECT 1 FROM ext.RowWindowSource AS rs JOIN ext.SourceEntity AS s ON s.Id = rs.SourceEntityId
                        WHERE rs.RowWindowMapId = m.Id AND s.IsActive = 1)
           AND NOT EXISTS (SELECT 1
                             FROM cfg.ColumnDef AS need
                             LEFT JOIN #own AS o ON o.ProjectId = w.ProjectId AND o.TableDefId = w.TableDefId AND o.MapColumnId = need.Id
                             LEFT JOIN cfg.ColumnDef AS oc ON oc.Id = o.OwnColumnId
                            WHERE need.Id IN (m.TargetColumnDefId, m.StartColumnDefId, m.EndColumnDefId, m.SelectorColumnDefId)
                              AND need.TableDefId <> w.TableDefId
                              AND NOT EXISTS (SELECT 1 FROM cfg.ColumnDef AS own
                                               WHERE own.TableDefId = w.TableDefId AND own.IsDeleted = 0
                                                 AND own.Code = CASE WHEN o.MapColumnId IS NULL THEN need.Code ELSE oc.Code END))
           AND NOT EXISTS (SELECT 1 FROM #entries AS name
                            INNER LOOP JOIN aud.CellChange AS later WITH (FORCESEEK, INDEX(IX_CellChange_Cell))
                               ON later.DocumentId = c.DocumentId AND later.TableRowId = c.TableRowId AND later.ColumnDefId = name.EntryColumnId
                              AND later.ChangedAt > w.Since
                            WHERE name.ProjectId = w.ProjectId AND name.ColumnDefId = w.ColumnDefId AND name.LeftAt >= DATEADD(day, -1, w.Since)
                              AND later.PeriodKey = c.PeriodKey AND later.Id > c.Id)
           AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                            WHERE a.DocumentId = w.DocumentId AND a.SheetDefId = w.SheetDefId AND a.SheetCopyId IS NULL
                              AND a.PeriodKey = w.CellPeriod AND a.Status = @approved)
        """;

    /// <summary>Records of one table and month whose cell a person emptied since.</summary>
    internal const string OfTableSql = $"""
        SET NOCOUNT ON;
        {OneTable}
        {EmptyCells}
        SELECT DISTINCT w.Id, w.TableInstanceId, w.PeriodKey, w.DocumentId, w.ProjectId, w.TemplateId, w.CellPeriod, w.OfYear
        {Waiting};
        """;

    /// <summary>Tables that hold such a cell. In no order: of more than the limit every one has its turn, also behind a source that keeps failing.</summary>
    internal const string TablesSql = $"""
        SET NOCOUNT ON;
        {Tables}
        {EmptyCells}
        SELECT TOP (@take) CAST(0 AS bigint) AS Id, w.TableInstanceId, w.PeriodKey, w.DocumentId, w.ProjectId, w.TemplateId, w.CellPeriod, w.OfYear
        {Waiting}
           -- The months found closed by their template, unless the document has an exception.
           AND NOT EXISTS (SELECT 1 FROM OPENJSON(@closed) WITH (ProjectId int, TemplateId int, CellPeriod int, OfYear bit) AS z
                            WHERE z.ProjectId = w.ProjectId AND z.TemplateId = w.TemplateId AND z.CellPeriod = w.CellPeriod AND z.OfYear = w.OfYear
                              AND NOT EXISTS (SELECT 1 FROM doc.DocumentPeriodReopen AS o
                                               WHERE o.DocumentId = w.DocumentId AND o.PeriodKey = w.CellPeriod AND o.ClosedAt IS NULL AND o.OpenUntil > @now))
         GROUP BY w.TableInstanceId, w.PeriodKey, w.DocumentId, w.ProjectId, w.TemplateId, w.CellPeriod, w.OfYear
         ORDER BY NEWID();
        """;

    /// <summary>An emptied cell, or the cells of a table in one month: <c>CellPeriod</c> keeps them, <c>OfYear</c> - they belong to the whole year.</summary>
    internal sealed record Found(
        long Id, long TableInstanceId, int PeriodKey, long DocumentId, int ProjectId, int TemplateId, int CellPeriod, bool OfYear);

    /// <summary>A table to be asked for again.</summary>
    internal sealed record Table(long TableInstanceId, int PeriodKey);

    /// <summary>Records of one table and month whose cell a person emptied since. One command, and those of <see cref="WritableAsync"/>.</summary>
    /// <param name="db">Context.</param>
    /// <param name="allYearTables">The installation keeps every table with months in columns once a year (<see cref="IMonthColumnRouter.AllVersions"/>).</param>
    /// <param name="tableInstanceId">Table.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="now">Moment of the decision.</param>
    /// <param name="defaults">Window of the installation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="own">What the columns of the mappings are in this table; needed for a month that stands on another version than they do.</param>
    internal static async Task<HashSet<long>> OfTableAsync(
        EcrDbContext db, bool allYearTables, long tableInstanceId, int periodKey, DateTime now, IProjectWindowDefaults? defaults, CancellationToken ct,
        IReadOnlyCollection<OwnColumn>? own = null)
    {
        var found = await db.Database
            .SqlQueryRaw<Found>(
                OfTableSql,
                [
                    .. Shared(allYearTables, own),
                    new SqlParameter("@period", SqlDbType.Int) { Value = periodKey },
                    new SqlParameter("@instance", SqlDbType.BigInt) { Value = tableInstanceId },
                ])
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. (await WritableAsync(db, found, now, defaults, ct).ConfigureAwait(false)).Select(f => f.Id)];
    }

    /// <summary>How often the tables are asked for again without the closed months the draw before had found.</summary>
    private const int MaxDraws = 10;

    /// <summary>Tables that hold such a cell, at most <paramref name="take"/>. One command for each draw, that of <see cref="OwnColumnsAsync"/> and those of <see cref="WritableAsync"/>.</summary>
    /// <remarks>
    /// A full draw in which some months turned out to be closed is repeated without them, so that they do not take the places of open ones. Only then,
    /// and at most <see cref="MaxDraws"/> times: each draw names months the former ones did not know.
    /// </remarks>
    /// <param name="db">Context.</param>
    /// <param name="allYearTables">The installation keeps every table with months in columns once a year (<see cref="IMonthColumnRouter.AllVersions"/>).</param>
    /// <param name="take">Limit.</param>
    /// <param name="now">Moment of the decision.</param>
    /// <param name="defaults">Window of the installation.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<List<Table>> TablesAsync(
        EcrDbContext db, bool allYearTables, int take, DateTime now, IProjectWindowDefaults? defaults, CancellationToken ct)
    {
        var own = await OwnColumnsAsync(db, ct).ConfigureAwait(false);
        var tables = new HashSet<Table>();
        var closed = new HashSet<ClosedMonth>();
        for (var draw = 0; draw < MaxDraws && tables.Count < take; draw++)
        {
            var found = await db.Database
                .SqlQueryRaw<Found>(
                    TablesSql,
                    [
                        .. Shared(allYearTables, own),
                        new SqlParameter("@take", SqlDbType.Int) { Value = take },
                        new SqlParameter("@now", SqlDbType.DateTime2) { Value = now },
                        new SqlParameter("@closed", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(closed) },
                    ])
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var writable = await WritableAsync(db, found, now, defaults, ct).ConfigureAwait(false);
            tables.UnionWith(writable.Select(f => new Table(f.TableInstanceId, f.PeriodKey)));
            if (found.Count < take || writable.Count == found.Count)
            {
                break; // All there are, or none of them was closed.
            }

            closed.UnionWith(found.Except(writable).Select(f => new ClosedMonth(f.ProjectId, f.TemplateId, f.CellPeriod, f.OfYear)));
        }

        return [.. tables.Take(take)];
    }

    /// <summary>
    /// A column of a mapping in the table a month of the project stands on: <c>P</c> - project, <c>T</c> - table, <c>C</c> - column of the mapping,
    /// <c>O</c> - the column there, 0 if there is none.
    /// </summary>
    internal sealed record OwnColumn(
        [property: JsonPropertyName("p")] int P, [property: JsonPropertyName("t")] int T,
        [property: JsonPropertyName("c")] int C, [property: JsonPropertyName("o")] int O);

    /// <summary>
    /// For the projects that moved "from a month on" and have renamed columns: what the columns of the mappings are in the tables the earlier months still
    /// stand on. The code does not tell it there: it may be another one, or that of another column.
    /// </summary>
    /// <remarks>One small command, and nothing more unless there is such a project. The columns are found as the load itself finds them.</remarks>
    private static async Task<List<OwnColumn>> OwnColumnsAsync(EcrDbContext db, CancellationToken ct)
    {
        var correspondences = MappingTargetResolver.Correspondences(db);
        var earlier = await (
                from m in db.RowWindowMaps.AsNoTracking()
                where m.IsActive
                join k in correspondences on m.TableDefId equals k.MapTableDefId
                join t in db.TableDefs.AsNoTracking() on k.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join before in db.ProjectTemplateVersions.AsNoTracking() on s.TemplateVersionId equals before.TemplateVersionId
                where db.ProjectTemplateVersions.Any(v => v.ProjectId == before.ProjectId && v.TemplateId == before.TemplateId
                                                          && v.TemplateVersionId == k.MapVersionId && v.FromPeriodKey > before.FromPeriodKey)
                      && (db.ColumnRenameProjects.Any(r => r.ProjectId == before.ProjectId) || db.ColumnRenames.Any(r => r.IsLegacyGlobal))
                select new { before.ProjectId, k.TableDefId, m.TargetColumnDefId, m.StartColumnDefId, m.EndColumnDefId, m.SelectorColumnDefId })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (earlier.Count == 0)
        {
            return [];
        }

        // The renames are those of the project, and any of its documents names it.
        var projects = earlier.Select(e => e.ProjectId).Distinct().ToList();
        var documents = await db.Documents.AsNoTracking()
            .Where(d => projects.Contains(d.ProjectId))
            .GroupBy(d => d.ProjectId)
            .Select(g => new { ProjectId = g.Key, DocumentId = g.Min(d => d.Id) })
            .ToDictionaryAsync(d => d.ProjectId, d => d.DocumentId, ct)
            .ConfigureAwait(false);
        var resolver = new MappingTargetResolver(db);
        var own = new List<OwnColumn>();
        foreach (var table in earlier.Where(e => documents.ContainsKey(e.ProjectId)).GroupBy(e => (e.ProjectId, e.TableDefId)))
        {
            var columns = table
                .SelectMany(e => new int?[] { e.TargetColumnDefId, e.StartColumnDefId, e.EndColumnDefId, e.SelectorColumnDefId })
                .OfType<int>().Distinct().ToList();
            var found = await resolver.MapColumnsAsync(columns, table.Key.TableDefId, documents[table.Key.ProjectId], ct).ConfigureAwait(false);
            own.AddRange(columns.Select(c => new OwnColumn(
                table.Key.ProjectId, table.Key.TableDefId, c, found.TryGetValue(c, out var column) ? column.ColumnDefId : 0)));
        }

        return own;
    }

    /// <summary>A month, or the year it begins, that a template has closed in a project.</summary>
    private sealed record ClosedMonth(int ProjectId, int TemplateId, int CellPeriod, bool OfYear);

    /// <summary>
    /// F145b: without the cells whose month (or year) the template of the document has closed while the project keeps it open. Nobody can write there, the
    /// integration neither, so the source would be asked every hour for nothing. An exception for the document keeps the cell in.
    /// </summary>
    /// <remarks>
    /// One command if no project here has a template with a rule of its own, else three, however many cells there are. The rule is that of the write:
    /// <see cref="Security.TemplateRuleFacts"/> for a month, <see cref="Security.YearEditWindowFacts"/> for the year.
    /// </remarks>
    private static async Task<List<Found>> WritableAsync(
        EcrDbContext db, List<Found> found, DateTime now, IProjectWindowDefaults? defaults, CancellationToken ct)
    {
        if (found.Count == 0)
        {
            return found;
        }

        var projects = found.Select(f => f.ProjectId).Distinct().ToList();
        var ruled = await (
                from pt in db.ProjectTemplates.AsNoTracking()
                where projects.Contains(pt.ProjectId) && pt.RuleKind != ProjectTemplateRuleKind.Inherit
                join p in db.Projects.AsNoTracking() on pt.ProjectId equals p.Id
                where p.Status == ProjectStatus.Active
                from pp in db.PeriodPolicies.Where(x => (int?)x.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                select new
                {
                    pt.ProjectId,
                    pt.TemplateId,
                    p.Status,
                    p.PeriodKind,
                    p.PeriodStart,
                    p.PeriodEnd,
                    p.WindowOffsetDays,
                    p.TimeZoneId,
                    Rule = new Security.TemplateRuleRow
                    {
                        Kind = pt.RuleKind,
                        WindowOffsetDays = pt.WindowOffsetDays,
                        YearEndAutoReopen = pt.YearEndAutoReopen,
                        OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                        GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                        HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                    },
                })
            .ToDictionaryAsync(r => (r.ProjectId, r.TemplateId), ct)
            .ConfigureAwait(false);
        var asked = found.Where(f => ruled.ContainsKey((f.ProjectId, f.TemplateId))).ToList();
        if (asked.Count == 0)
        {
            return found;
        }

        var ruledProjects = asked.Select(f => f.ProjectId).Distinct().ToList();
        var keys = asked.Select(f => f.CellPeriod).Distinct().ToList();
        var documents = asked.Select(f => f.DocumentId).Distinct().ToList();
        var periods = await db.Periods.AsNoTracking()
            .Where(p => ruledProjects.Contains(p.ProjectId) && keys.Contains(p.PeriodKeyValue))
            .ToDictionaryAsync(p => (p.ProjectId, p.PeriodKeyValue), ct)
            .ConfigureAwait(false);
        var reopened = (await db.DocumentPeriodReopens.AsNoTracking()
                .Where(r => documents.Contains(r.DocumentId) && keys.Contains(r.PeriodKeyValue) && r.ClosedAt == null && r.OpenUntil > now)
                .Select(r => new { r.DocumentId, r.PeriodKeyValue })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(r => (r.DocumentId, r.PeriodKeyValue))
            .ToHashSet();
        var offset = await ProjectWindowResolution.SystemOffsetDaysAsync(defaults, ct).ConfigureAwait(false);

        var states = new Dictionary<(int ProjectId, int TemplateId, int CellPeriod, bool OfYear), PeriodState>();
        foreach (var key in asked.Select(f => (f.ProjectId, f.TemplateId, f.CellPeriod, f.OfYear)).Distinct())
        {
            var r = ruled[(key.ProjectId, key.TemplateId)];
            var period = periods[(key.ProjectId, key.CellPeriod)];
            states[key] = key.OfYear
                ? Security.YearEditWindowFacts.Decide(
                    r.Rule.Kind, r.Status, r.PeriodKind, r.WindowOffsetDays, offset, r.TimeZoneId, key.CellPeriod / 100, now, r.Rule.WindowOffsetDays)
                  ?? period.State
                : await Security.TemplateRuleFacts.PeriodStateAsync(
                        period.State, r.Rule, period, projectActive: true,
                        new ProjectWindowFacts(r.PeriodStart, r.PeriodEnd, r.WindowOffsetDays, r.TimeZoneId), resolver: null, defaults, now, ct)
                    .ConfigureAwait(false);
        }

        return found.FindAll(f => !states.TryGetValue((f.ProjectId, f.TemplateId, f.CellPeriod, f.OfYear), out var state)
                                  || state is PeriodState.Open or PeriodState.Grace
                                  || reopened.Contains((f.DocumentId, f.CellPeriod)));
    }

    internal static object[] Shared(bool allYearTables, IReadOnlyCollection<OwnColumn>? own = null) =>
    [
        new SqlParameter("@own", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(own ?? []) },
        new SqlParameter("@allYearTables", SqlDbType.Bit) { Value = allYearTables },
        new SqlParameter("@yearLayout", SqlDbType.TinyInt) { Value = (byte)TemplateLayout.YearWithMonthColumns },
        new SqlParameter("@monthsInColumns", SqlDbType.TinyInt) { Value = (byte)TableLayoutKind.MonthsInColumns },
        new SqlParameter("@perPeriod", SqlDbType.TinyInt) { Value = (byte)TableLayoutKind.PerPeriodInstance },
        new SqlParameter("@monthly", SqlDbType.TinyInt) { Value = (byte)PeriodKind.Monthly },
        new SqlParameter("@open", SqlDbType.TinyInt) { Value = (byte)PeriodState.Open },
        new SqlParameter("@grace", SqlDbType.TinyInt) { Value = (byte)PeriodState.Grace },
        new SqlParameter("@approved", SqlDbType.TinyInt) { Value = (byte)DocumentStatus.Approved },
    ];
}
