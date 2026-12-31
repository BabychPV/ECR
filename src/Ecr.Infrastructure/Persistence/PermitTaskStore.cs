using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IPermitTaskStore"/> as one batch of T-SQL: only reading, no database objects of its own.</summary>
/// <remarks>
/// <para>
/// Not a call of "Where used" (<c>PermitStore.FindUsagesAsync</c>): that one answers about one permit, in some twenty commands, a page of the
/// first places with closed and archived months among them, so a permit needed now could be cut off. What the reader may see is asked by the
/// caller, by the column and month of each place. Which columns are the same after moves is the rule of the reports (<c>rpt.fn_PermitColumnsNow</c>), not the wider one of "Where used": there a column too many names one more
/// place, here it would take a needed permit away.
/// </para>
/// <para>
/// The permits are narrowed first (the end, a renewal), so documents are asked only about the few that remain. A cell is found by the index
/// "period, permit" in the months of the projects that are still worked on. A header value has no index by the permit: the values of these
/// documents are read once, whatever the number of template versions.
/// </para>
/// <para>
/// The last word of a place counts. In a table kept by month it is the latest month that says something: another permit, a permit that was
/// cleared, a deleted row. A row of a later month where no permit was chosen yet says nothing: it still has to get one. Only an open month counts.
/// A template of the year layout keeps the permit of a row in the first month of the year (<see cref="AnnualPeriodRule.IsKeptOnce"/>, and static
/// tables): it is the permit of every month, also after the first one is closed, and a cell of a later month is a leftover nobody reads. Months
/// in rows that were not turned into such a table keep a copy in every month: the first one counts all year, the others for themselves. A column
/// of a month belongs to that month alone. All this only in a project of months: a quarter or a year has permits of its own.
/// </para>
/// <para>
/// A copy of a sheet keeps its months apart, and a row of it has its own permit: it follows only cells and history of the same copy. A row added
/// after a month was approved counts like the others: it is no part of that month, but the months after it need its permit.
/// </para>
/// <para>
/// The price is the table variables, not the data: outside a stored procedure the server creates and drops each one in every call, also one that
/// is never touched - about 280 pages of the catalogue of tempdb and some milliseconds of processor time. So another one is added only when
/// nothing here can hold its rows.
/// </para>
/// <para>
/// F352: one place that the reader sees is enough for a permit, and 20,000 cells may hold a hundred permits. So a first look takes a few candidates of
/// each kind for each permit (<see cref="FirstLook"/>), of cells those of the latest months, and says whether it may have left any out. Only then, and
/// only for a permit without a place that the reader sees, all are looked at.
/// </para>
/// </remarks>
public sealed partial class PermitTaskStore(EcrDbContext db) : IPermitTaskStore
{
    /// <summary>Candidates of a permit in the first look: header values, histories and cells, so many of each.</summary>
    private const int FirstLook = 10;

    /// <summary>
    /// How the column keeps its months: 0 - each apart; 1 - once, in the first month; 2 - a copy in each, of which the first counts all year;
    /// 3 - once, in the month the column is for.
    /// </summary>
    private const string ModeOfTable = """
        CASE WHEN v.Layout <> @yearLayout OR per.IsMonthly = 0 OR ti.SheetCopyId IS NOT NULL THEN 0
                             WHEN t.LayoutKind = @monthsInRows THEN 2
                             WHEN c.IsMonthColumn = 1 AND t.LayoutKind IN (@monthsInColumns, @perPeriod) THEN 3
                             ELSE 1 END
        """;

    /// <summary>The month still needs the permit (k, per, u, ti, c): open and reached by its end, or the first one of a year that is.</summary>
    private const string NeededMonth = """
        ((k.Mode IN (1, 2) AND ti.PeriodKey = per.FirstOfYear AND per.YearOpenUntil >= u.LastDay)
         OR (k.Mode <> 1 AND (k.Mode <> 3 OR c.MonthNumber = ti.PeriodKey % 100) AND per.IsOpen = 1 AND per.OpenUntil >= u.LastDay))
        """;

    /// <summary>The document shows the sheet of the instance (ti, sh). By the hint the sheets of that document are looked up, not all sheets read (F352).</summary>
    private const string ShownSheet = """
        NOT EXISTS (SELECT 1 FROM doc.DocumentSheet AS h WITH (FORCESEEK) JOIN cfg.SheetDef AS hs ON hs.Id = h.SheetDefId
                     WHERE h.DocumentId = ti.DocumentId AND h.IsIncluded = 0
                       AND (h.Id = ti.SheetCopyId OR (ti.SheetCopyId IS NULL AND h.CopyOfId IS NULL AND hs.Code = sh.Code)))
        """;

    /// <summary>The projects that are asked about. By the hint they are looked up; left to itself the server looked up the project of every month there is.</summary>
    private const string AskedProjects = """
        FROM OPENJSON(@projects) AS j
        INNER LOOP JOIN doc.Project AS pr ON pr.Id = CAST(j.[value] AS int) AND pr.Status <> @archived
        """;

    /// <summary>The same, and projects of which only the documents of one owner are asked about.</summary>
    private const string AskedAndOwnProjects = """
        FROM (SELECT p.Id, p.PeriodKind, j.OwnerId
                FROM (SELECT CAST(a.[value] AS int) AS Id, CAST(NULL AS int) AS OwnerId FROM OPENJSON(@projects) AS a
                       UNION ALL
                      SELECT CAST(o.[value] AS int), @owner FROM OPENJSON(@owned) AS o) AS j
               INNER LOOP JOIN doc.Project AS p ON p.Id = j.Id AND p.Status <> @archived) AS pr
        """;

    /// <summary>The cells of each permit by itself, <c>@most</c> of them at most.</summary>
    /// <param name="ofPeriod">One more condition on the month of a project (per).</param>
    private static string CellsOfEach(string ofPeriod = "") => $"""
        INSERT @cell (PermitId, DocumentId, ProjectId, PeriodKey, SheetCopyId, RowKey, ColumnDefId, Mode)
        SELECT u.Id, x.DocumentId, x.ProjectId, x.PeriodKey, x.SheetCopyId, x.RowKey, x.ColumnDefId, x.Mode
          FROM @due AS u
         CROSS APPLY (
            SELECT TOP (@most) d.Id AS DocumentId, d.ProjectId, cv.PeriodKey, ti.SheetCopyId, r.RowKey, cv.ColumnDefId,
                   CASE WHEN k.Mode = 2 AND ti.PeriodKey <> per.FirstOfYear THEN 0 ELSE k.Mode END AS Mode
              FROM (SELECT DISTINCT p.PeriodKey FROM @period AS p WHERE p.IsOpen = 1 OR (p.PeriodKey = p.FirstOfYear AND p.YearOpenUntil IS NOT NULL)) AS m
             INNER LOOP JOIN doc.CellValue AS cv ON cv.PeriodKey = m.PeriodKey AND cv.ValueRegistryEntryId = u.Id
              JOIN doc.TableRow AS r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId AND r.IsDeleted = 0
              JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
              JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = ti.DocumentId
              JOIN @period AS per ON per.ProjectId = d.ProjectId AND per.PeriodKey = cv.PeriodKey{ofPeriod}
              JOIN cfg.ColumnDef AS c ON c.Id = cv.ColumnDefId AND c.IsDeleted = 0
              JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId AND t.IsDeleted = 0
              JOIN cfg.SheetDef AS sh ON sh.Id = t.SheetDefId AND sh.IsDeleted = 0
              JOIN cfg.TemplateVersion AS v ON v.Id = sh.TemplateVersionId
             CROSS APPLY (SELECT {ModeOfTable} AS Mode) AS k
             WHERE {NeededMonth} AND {ShownSheet}
             ORDER BY m.PeriodKey DESC) AS x;
        """;

    /// <summary>
    /// The cells in the documents of one owner, and of the other projects as ever. Not one cell after another: a permit that only documents of others use would
    /// be read to its last cell, a million of them for 40 seconds. The rows of the owner and the cells of the permits are matched as two lists, both read from narrow
    /// indexes, so neither many documents of the owner nor many cells of others cost more than their reading.
    /// Compiled for each owner: with the memory planned for one who has few documents, the list of one who has thousands spilled to the disk.
    /// </summary>
    private static readonly string CellsOfOwnerToo = $"""
        IF EXISTS (SELECT 1 FROM @period WHERE OwnerId IS NULL)
        BEGIN
        {CellsOfEach(" AND per.OwnerId IS NULL")}
        END;
        INSERT @cell (PermitId, DocumentId, ProjectId, PeriodKey, SheetCopyId, RowKey, ColumnDefId, Mode)
        SELECT x.PermitId, x.DocumentId, x.ProjectId, x.PeriodKey, x.SheetCopyId, x.RowKey, x.ColumnDefId, x.Mode
          FROM (SELECT u.Id AS PermitId, d.Id AS DocumentId, d.ProjectId, ti.PeriodKey, ti.SheetCopyId, r.RowKey, c.Id AS ColumnDefId,
                       CASE WHEN k.Mode = 2 AND ti.PeriodKey <> per.FirstOfYear THEN 0 ELSE k.Mode END AS Mode,
                       ROW_NUMBER() OVER (PARTITION BY u.Id ORDER BY ti.PeriodKey DESC) AS N
                  FROM doc.Document AS d
                 INNER LOOP JOIN @period AS per ON per.ProjectId = d.ProjectId AND per.OwnerId = d.CreatedByUserId
                 INNER LOOP JOIN doc.TableInstance AS ti ON ti.PeriodKey = per.PeriodKey AND ti.DocumentId = d.Id
                 INNER LOOP JOIN doc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
                 INNER HASH JOIN (@due AS u
                                  CROSS JOIN (SELECT DISTINCT p.PeriodKey FROM @period AS p
                                               WHERE p.OwnerId IS NOT NULL AND (p.IsOpen = 1 OR (p.PeriodKey = p.FirstOfYear AND p.YearOpenUntil IS NOT NULL))) AS m
                                  INNER LOOP JOIN doc.CellValue AS cv ON cv.PeriodKey = m.PeriodKey AND cv.ValueRegistryEntryId = u.Id)
                    ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id
                  JOIN cfg.ColumnDef AS c ON c.Id = cv.ColumnDefId AND c.IsDeleted = 0
                  JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId AND t.IsDeleted = 0
                  JOIN cfg.SheetDef AS sh ON sh.Id = t.SheetDefId AND sh.IsDeleted = 0
                  JOIN cfg.TemplateVersion AS v ON v.Id = sh.TemplateVersionId
                 CROSS APPLY (SELECT {ModeOfTable} AS Mode) AS k
                 WHERE d.CreatedByUserId = @owner AND (per.IsOpen = 1 OR (per.PeriodKey = per.FirstOfYear AND per.YearOpenUntil IS NOT NULL))
                   AND {NeededMonth} AND {ShownSheet}) AS x
         WHERE x.N <= @most
        OPTION (RECOMPILE);
        """;

    /// <summary>The checks of each row by itself.</summary>
    private const string ChecksOfEach = """
        -- Neither the history of the row nor a later month of it says that this permit is not needed any more. Both are asked of one row at a time,
        -- from the column to its table in each month: a document may have hundreds of tables.
        INSERT @place (PermitId, DocumentId, PeriodKey, ColumnDefId)
        SELECT DISTINCT x.PermitId, x.DocumentId, x.PeriodKey, x.ColumnDefId
          FROM @cell AS x
         OUTER APPLY (SELECT TOP (1) 1 AS Found
                        FROM @linked AS l
                       INNER LOOP JOIN doc.PermitSegment AS g ON g.DocumentId = x.DocumentId AND g.TableDefId IS NOT NULL AND g.ColumnDefId = l.Id
                       WHERE l.ProjectId = x.ProjectId AND l.SourceId = x.ColumnDefId AND ISNULL(g.SheetCopyId, 0) = ISNULL(x.SheetCopyId, 0)
                         AND g.RowKey = x.RowKey AND g.RegistryEntryId <> x.PermitId) AS other
         OUTER APPLY (SELECT TOP (1) 1 AS Found
                        FROM @linked AS l
                       INNER LOOP JOIN cfg.ColumnDef AS c2 ON c2.Id = l.Id AND c2.IsDeleted = 0
                       INNER LOOP JOIN @period AS p2 ON p2.ProjectId = x.ProjectId AND p2.PeriodKey > x.PeriodKey
                       INNER LOOP JOIN doc.TableInstance AS ti2 ON ti2.PeriodKey = p2.PeriodKey AND ti2.DocumentId = x.DocumentId
                         AND ti2.TableDefId = c2.TableDefId AND ISNULL(ti2.SheetCopyId, 0) = ISNULL(x.SheetCopyId, 0)
                       INNER LOOP JOIN doc.TableRow AS r2 ON r2.PeriodKey = ti2.PeriodKey AND r2.TableInstanceId = ti2.Id AND r2.RowKey = x.RowKey
                        LEFT LOOP JOIN doc.CellValue AS v2 ON v2.PeriodKey = r2.PeriodKey AND v2.TableRowId = r2.Id AND v2.ColumnDefId = c2.Id
                       WHERE l.ProjectId = x.ProjectId AND l.SourceId = x.ColumnDefId AND x.Mode IN (0, 2) AND other.Found IS NULL
                         AND ((x.Mode = 0 AND (r2.IsDeleted = 1 OR v2.IsEmpty = 1))
                              OR (r2.IsDeleted = 0 AND v2.ValueRegistryEntryId <> x.PermitId))) AS later
         WHERE other.Found IS NULL AND later.Found IS NULL;
        """;

    /// <summary>The answer: a row for each place, with its permit.</summary>
    private const string PlacesOfPermits = """
        -- Documents of one project, template and owner have the same limits for a reader: one of them stands for all. Who takes part in single
        -- documents has limits of their own in each, and gets every one.
        -- The order is a number of the permit: to sort the rows themselves, wide as they are, spilled to the disk.
        SELECT CAST(u.Id AS bigint) AS PermitId, u.RegistryDefId, u.Number, u.EndsOn, u.[Rank], g.ProjectId, g.DocumentId, g.PeriodKey, g.ColumnDefId, g.OwnerId
          FROM (SELECT p.Id, p.RegistryDefId, p.Number, p.EndsOn, CAST(ROW_NUMBER() OVER (ORDER BY p.EndsOn, p.Number, p.Id) AS int) AS [Rank] FROM @due AS p) AS u
          JOIN (SELECT pl.PermitId, d.ProjectId, MIN(d.Id) AS DocumentId, pl.PeriodKey, pl.ColumnDefId, d.CreatedByUserId AS OwnerId
                  FROM @place AS pl
                  LEFT JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = pl.DocumentId
                 GROUP BY pl.PermitId, d.ProjectId, d.TemplateId, d.CreatedByUserId, CASE WHEN @eachDocument = 1 THEN d.Id END, pl.PeriodKey, pl.ColumnDefId) AS g
            ON g.PermitId = u.Id;
        """;

    /// <summary>The header value (hv) stands in a document that is asked about.</summary>
    private static readonly string HeaderOfOwner = $"""
         AND EXISTS (SELECT 1 FROM doc.Document AS o JOIN @period AS op ON op.ProjectId = o.ProjectId AND op.IsFirst = 1{OfOwner("op", "o")} WHERE o.Id = hv.DocumentId)
        """;

    /// <summary>The permits in question, before any document is looked at.</summary>
    private const string DuePermits = """
        -- Due, and no renewal of the same number lasts longer than the time that is asked for: one that has ended, or ends soon too, replaces
        -- nothing, and it is not named itself when no document has it. The lasting ones of a number come first, so the maximum so far is the one of
        -- all. LastDay: the last day in force that open work can need.
        DECLARE @due TABLE (Id int NOT NULL PRIMARY KEY, RegistryDefId int NOT NULL, Number nvarchar(1000) NOT NULL, EndsOn date NOT NULL,
                            LastDay date NOT NULL);
        WITH permit AS (
            SELECT e.Id, e.RegistryDefId, ISNULL(n.ValueString, e.Code) AS Number,
                   CASE WHEN a.EndsOn < e.ValidTo OR e.ValidTo IS NULL THEN a.EndsOn ELSE e.ValidTo END AS EndsOn
              FROM OPENJSON(@registries) AS j
              JOIN dic.RegistryEntry AS e ON e.RegistryDefId = CAST(j.[value] AS int) AND e.IsActive = 1 AND e.IsDeleted = 0
             OUTER APPLY (SELECT TOP (1) NULLIF(LTRIM(RTRIM(v.ValueString)), N'') AS ValueString
                            FROM cfg.RegistryFieldDef AS f
                            JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id AND v.RegistryFieldDefId = f.Id
                           WHERE f.RegistryDefId = e.RegistryDefId AND f.SystemRole = @numberRole) AS n
             OUTER APPLY (SELECT TOP (1) CAST(v.ValueDate AS date) AS EndsOn
                            FROM cfg.RegistryFieldDef AS f
                            JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id AND v.RegistryFieldDefId = f.Id
                           WHERE f.RegistryDefId = e.RegistryDefId AND f.SystemRole = @endRole) AS a),
        lasting AS (
            SELECT p.Id, p.RegistryDefId, p.Number, p.EndsOn, CASE WHEN p.EndsOn <= @lastEnd THEN 0 ELSE 1 END AS Lasts FROM permit AS p),
        renewed AS (
            SELECT p.Id, p.RegistryDefId, p.Number, p.EndsOn,
                   MAX(p.Lasts) OVER (PARTITION BY p.RegistryDefId, UPPER(p.Number) ORDER BY p.Lasts DESC ROWS UNBOUNDED PRECEDING) AS IsRenewed
              FROM lasting AS p)
        INSERT @due (Id, RegistryDefId, Number, EndsOn, LastDay)
        SELECT p.Id, p.RegistryDefId, p.Number, p.EndsOn, CASE WHEN p.EndsOn > @today THEN @today ELSE DATEADD(day, -1, p.EndsOn) END
          FROM renewed AS p
         WHERE p.EndsOn <= @lastEnd AND p.IsRenewed = 0;
        """;

    private static readonly string Batch = Compose(AskedProjects, PlacesOfPermits);

    private static readonly string BatchWithOwn = Compose(AskedAndOwnProjects, PlacesOfPermits, ownToo: true);

    /// <summary>The document may be anybody's, or it belongs to the owner that is asked about in its project.</summary>
    private static string OfOwner(string project, string document) => $" AND ({project}.OwnerId IS NULL OR {project}.OwnerId = {document}.CreatedByUserId)";

    /// <summary>The batch: which projects, and what it answers.</summary>
    /// <param name="projects">The source of the projects.</param>
    /// <param name="answer">The last statement.</param>
    /// <param name="ownToo">Some projects name an owner: documents of others are left out before the first candidates of a permit are taken.</param>
    private static string Compose(string projects, string answer, bool ownToo = false) => $"""
        {DuePermits}

        IF @only IS NOT NULL
            DELETE FROM @due WHERE Id NOT IN (SELECT CAST(o.[value] AS int) FROM OPENJSON(@only) AS o);

        -- PeriodKey 0 without a document: no place, but the first look left candidates of this permit out.
        DECLARE @place TABLE (PermitId int NOT NULL, DocumentId bigint NULL, PeriodKey int NULL, ColumnDefId int NULL);
        IF EXISTS (SELECT 1 FROM @due)
        BEGIN
            DECLARE @period TABLE (ProjectId int NOT NULL, PeriodKey int NOT NULL, IsMonthly bit NOT NULL, IsOpen bit NOT NULL, OpenUntil date NOT NULL,
                                   FirstOfYear int NOT NULL, YearOpenUntil date NULL, IsFirst bit NOT NULL{(ownToo ? ", OwnerId int NULL" : "")}, PRIMARY KEY (ProjectId, PeriodKey));
            -- IsFirst: one row of each project, for what is asked of the project only. The months are read once and matched, whatever number of projects.
            INSERT @period (ProjectId, PeriodKey, IsMonthly, IsOpen, OpenUntil, FirstOfYear, YearOpenUntil, IsFirst{(ownToo ? ", OwnerId" : "")})
            SELECT x.ProjectId, x.PeriodKey, x.IsMonthly, x.IsOpen, x.OpenUntil, x.FirstOfYear, x.YearOpenUntil, x.IsFirst{(ownToo ? ", x.OwnerId" : "")}
              FROM (SELECT per.ProjectId, per.PeriodKey, CASE WHEN pr.PeriodKind = @monthly THEN 1 ELSE 0 END AS IsMonthly,
                           CASE WHEN per.State <> @closed THEN 1 ELSE 0 END AS IsOpen,
                           MAX(CASE WHEN per.State <> @closed THEN per.PeriodEnd END) OVER (PARTITION BY per.ProjectId) AS OpenUntil,
                           MIN(per.PeriodKey) OVER (PARTITION BY per.ProjectId, per.PeriodKey / 100) AS FirstOfYear,
                           MAX(CASE WHEN per.State <> @closed THEN per.PeriodEnd END) OVER (PARTITION BY per.ProjectId, per.PeriodKey / 100) AS YearOpenUntil,
                           CASE WHEN per.PeriodKey = MIN(per.PeriodKey) OVER (PARTITION BY per.ProjectId) THEN 1 ELSE 0 END AS IsFirst{(ownToo ? ", pr.OwnerId" : "")}
        {projects}
                     INNER HASH JOIN doc.Period AS per ON per.ProjectId = pr.Id) AS x
             WHERE x.OpenUntil IS NOT NULL;

            -- From each permit to the header values that hold it, between the first and the last of these documents: a range of
            -- IX_DocumentHeaderValue_Entry, which FORCESEEK asks for. Of the foreign documents in between only those that hold the same
            -- due permit are read; as one range of the table all of them were: 6,500 pages with 80,000 such documents.
            -- The documents are found from their projects: the other way each document asks for its project.
            DECLARE @from bigint, @to bigint;
            SELECT @from = MIN(d.Id), @to = MAX(d.Id) FROM @period AS pr INNER {(ownToo ? "HASH" : "LOOP")} JOIN doc.Document AS d ON d.ProjectId = pr.ProjectId{(ownToo ? OfOwner("pr", "d") : "")} WHERE pr.IsFirst = 1;
            DECLARE @header TABLE (DocumentId bigint NOT NULL, HeaderFieldDefId int NOT NULL, PermitId int NOT NULL, LastDay date NOT NULL,
                                   PRIMARY KEY (DocumentId, HeaderFieldDefId));
            INSERT @header (DocumentId, HeaderFieldDefId, PermitId, LastDay)
            SELECT x.DocumentId, x.HeaderFieldDefId, x.Id, x.LastDay
              FROM (SELECT hv.DocumentId, hv.HeaderFieldDefId, u.Id, u.LastDay, ROW_NUMBER() OVER (PARTITION BY u.Id ORDER BY hv.DocumentId DESC) AS N
                      FROM @due AS u
                     INNER LOOP JOIN doc.DocumentHeaderValue AS hv WITH (FORCESEEK) ON hv.ValueRegistryEntryId = u.Id
                     WHERE hv.DocumentId BETWEEN @from AND @to AND hv.ValueRegistryEntryId IS NOT NULL{(ownToo ? HeaderOfOwner : "")}) AS x
             WHERE x.N <= @most;

            -- The header holds the permit and its history names no other one.
            INSERT @place (PermitId, DocumentId)
            SELECT u.PermitId, d.Id
              FROM @header AS u
              JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = u.DocumentId
              JOIN @period AS pr ON pr.ProjectId = d.ProjectId AND pr.IsFirst = 1 AND u.LastDay <= pr.OpenUntil
              JOIN cfg.HeaderFieldDef AS hf ON hf.Id = u.HeaderFieldDefId AND hf.IsDeleted = 0
             WHERE NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS g
                                 JOIN cfg.HeaderFieldDef AS gf ON gf.Id = g.HeaderFieldDefId AND gf.Code = hf.Code
                                WHERE g.DocumentId = d.Id AND g.RegistryEntryId <> u.PermitId);

            -- What the histories say of these permits: a header field, or a row. From the few permits to their histories, then to the documents of
            -- these (F352): left to itself the server read every document of the projects.
            DECLARE @history TABLE (Id int NOT NULL PRIMARY KEY, PermitId int NOT NULL, LastDay date NOT NULL, DocumentId bigint NOT NULL,
                                    ProjectId int NOT NULL, ValidFrom date NOT NULL, HeaderFieldDefId int NULL, SheetCopyId bigint NULL,
                                    RowKey nvarchar(100) NULL, ColumnDefId int NULL);
            INSERT @history (Id, PermitId, LastDay, DocumentId, ProjectId, ValidFrom, HeaderFieldDefId, SheetCopyId, RowKey, ColumnDefId)
            SELECT x.Id, x.PermitId, x.LastDay, x.DocumentId, x.ProjectId, x.ValidFrom, x.HeaderFieldDefId, x.SheetCopyId, x.RowKey, x.ColumnDefId
              FROM (SELECT s.Id, u.Id AS PermitId, u.LastDay, d.Id AS DocumentId, d.ProjectId, s.ValidFrom, s.HeaderFieldDefId, s.SheetCopyId, s.RowKey,
                           s.ColumnDefId, ROW_NUMBER() OVER (PARTITION BY u.Id ORDER BY s.Id DESC) AS N
                      FROM @due AS u
                     INNER HASH JOIN doc.PermitSegment AS s ON s.RegistryEntryId = u.Id
                     INNER LOOP JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = s.DocumentId
                      JOIN @period AS pr ON pr.ProjectId = d.ProjectId AND pr.IsFirst = 1 AND u.LastDay <= pr.OpenUntil{(ownToo ? OfOwner("pr", "d") : "")}) AS x
             WHERE x.N <= @most;
            INSERT @place (PermitId, DocumentId)
            SELECT s.PermitId, s.DocumentId
              FROM @history AS s
              JOIN cfg.HeaderFieldDef AS hf ON hf.Id = s.HeaderFieldDefId AND hf.IsDeleted = 0
             WHERE NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS g
                                 JOIN cfg.HeaderFieldDef AS gf ON gf.Id = g.HeaderFieldDefId AND gf.Code = hf.Code
                                WHERE g.DocumentId = s.DocumentId AND g.ValidFrom > s.ValidFrom AND g.RegistryEntryId <> s.PermitId);

            -- The cells of live rows that hold these permits, in the months that still need them. The hint keeps the order as written, from the few
            -- permits to their cells: left to itself the server began with all rows of the documents. The order alone does not say how a document is
            -- found: every document was read for one cell (F352).
            DECLARE @cell TABLE (PermitId int NOT NULL, DocumentId bigint NOT NULL, ProjectId int NOT NULL, PeriodKey int NOT NULL, SheetCopyId bigint NULL,
                                 RowKey nvarchar(100) NOT NULL, ColumnDefId int NOT NULL, Mode tinyint NOT NULL);
        {(ownToo ? CellsOfOwnerToo : CellsOfEach())}
            IF @most < 2147483647
                INSERT @place (PermitId, PeriodKey)
                SELECT PermitId, 0 FROM @header GROUP BY PermitId HAVING COUNT(*) >= @most
                 UNION
                SELECT PermitId, 0 FROM @history GROUP BY PermitId HAVING COUNT(*) >= @most
                 UNION
                SELECT PermitId, 0 FROM @cell GROUP BY PermitId HAVING COUNT(*) >= @most;

            -- The other ids of these columns, at most one in each version: what the moves of the project renamed as the reports read it, and where no
            -- rename of the project names the code, the same code in the versions of the template. The function is silent while the database has no
            -- permit change at all: then a code that a rename of the project names proves nothing, and nothing is taken away by it.
            DECLARE @linked TABLE (ProjectId int NOT NULL, SourceId int NOT NULL, Id int NOT NULL, PRIMARY KEY (ProjectId, SourceId, Id));
            INSERT @linked (ProjectId, SourceId, Id)
            SELECT x.ProjectId, x.ColumnDefId, x.ColumnDefId FROM @cell AS x
             UNION
            SELECT s.ProjectId, s.ColumnDefId, s.ColumnDefId FROM @history AS s WHERE s.ColumnDefId IS NOT NULL;
            IF EXISTS (SELECT 1 FROM @linked)
            BEGIN
                DECLARE @moved TABLE (ProjectId int NOT NULL, ColumnDefId int NOT NULL, NowId int NULL, PRIMARY KEY (ProjectId, ColumnDefId));
                -- The function walks the renames of all projects, so it is asked only when one of these projects has any, or an obsolete one is for all.
                IF EXISTS (SELECT 1 FROM cfg.ColumnRenameProject AS r WHERE r.ProjectId IN (SELECT l.ProjectId FROM @linked AS l))
                   OR EXISTS (SELECT 1 FROM cfg.ColumnRename AS r WHERE r.IsLegacyGlobal = 1)
                    INSERT @moved (ProjectId, ColumnDefId, NowId)
                    SELECT k.ProjectId, k.ColumnDefId, k.NowColumnDefId FROM rpt.fn_PermitColumnsNow() AS k JOIN @period AS pr ON pr.ProjectId = k.ProjectId AND pr.IsFirst = 1;
                INSERT @linked (ProjectId, SourceId, Id)
                SELECT o.ProjectId, o.SourceId, o.Id
                  FROM (SELECT l.ProjectId, l.SourceId, m.NowId AS Id
                          FROM @linked AS l
                          JOIN @moved AS m ON m.ProjectId = l.ProjectId AND m.ColumnDefId = l.SourceId AND m.NowId IS NOT NULL
                         UNION
                        SELECT l.ProjectId, l.SourceId, m.ColumnDefId
                          FROM @linked AS l
                          LEFT JOIN @moved AS own ON own.ProjectId = l.ProjectId AND own.ColumnDefId = l.SourceId
                          JOIN @moved AS m ON m.ProjectId = l.ProjectId AND m.NowId = CASE WHEN own.ColumnDefId IS NULL THEN l.SourceId ELSE own.NowId END
                         UNION
                        SELECT l.ProjectId, l.SourceId, c2.Id
                          FROM @linked AS l
                          JOIN cfg.ColumnDef AS c ON c.Id = l.SourceId
                          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
                          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                          JOIN cfg.TemplateVersion AS v2 ON v2.TemplateId = v.TemplateId
                          JOIN cfg.SheetDef AS s2 ON s2.TemplateVersionId = v2.Id AND s2.Code = s.Code
                          JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
                          JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id AND c2.Code = c.Code
                         WHERE NOT EXISTS (SELECT 1 FROM @moved AS m WHERE m.ProjectId = l.ProjectId AND m.ColumnDefId IN (l.SourceId, c2.Id))
                           AND NOT EXISTS (SELECT 1 FROM cfg.ColumnRenameProject AS r
                                            WHERE r.ProjectId = l.ProjectId AND (r.FromColumnDefId IN (l.SourceId, c2.Id) OR r.ToColumnDefId IN (l.SourceId, c2.Id)))) AS o
                 WHERE o.Id <> o.SourceId;
            END;

        {ChecksOfEach}

            -- The permit is the last one in the history of a row that is still there.
            INSERT @place (PermitId, DocumentId, PeriodKey, ColumnDefId)
            SELECT DISTINCT u.PermitId, u.DocumentId, ti.PeriodKey, c.Id
              FROM @history AS u
             INNER LOOP JOIN @linked AS l ON l.ProjectId = u.ProjectId AND l.SourceId = u.ColumnDefId
             INNER LOOP JOIN cfg.ColumnDef AS c ON c.Id = l.Id AND c.IsDeleted = 0
             INNER LOOP JOIN @period AS per ON per.ProjectId = u.ProjectId
             INNER LOOP JOIN doc.TableInstance AS ti ON ti.PeriodKey = per.PeriodKey AND ti.DocumentId = u.DocumentId AND ti.TableDefId = c.TableDefId
               AND ISNULL(ti.SheetCopyId, 0) = ISNULL(u.SheetCopyId, 0)
             INNER LOOP JOIN doc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.RowKey = u.RowKey AND r.IsDeleted = 0
              JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId AND t.IsDeleted = 0
              JOIN cfg.SheetDef AS sh ON sh.Id = t.SheetDefId AND sh.IsDeleted = 0
              JOIN cfg.TemplateVersion AS v ON v.Id = sh.TemplateVersionId
             CROSS APPLY (SELECT {ModeOfTable} AS Mode) AS k
             OUTER APPLY (SELECT TOP (1) 1 AS Found
                            FROM @linked AS gl
                           INNER LOOP JOIN doc.PermitSegment AS g ON g.DocumentId = u.DocumentId AND g.TableDefId IS NOT NULL AND g.ColumnDefId = gl.Id
                           WHERE gl.ProjectId = u.ProjectId AND gl.SourceId = u.ColumnDefId AND ISNULL(g.SheetCopyId, 0) = ISNULL(u.SheetCopyId, 0)
                             AND g.RowKey = u.RowKey AND g.ValidFrom > u.ValidFrom AND g.RegistryEntryId <> u.PermitId) AS other
             OUTER APPLY (SELECT TOP (1) 1 AS Found
                            FROM @linked AS l2
                           INNER LOOP JOIN cfg.ColumnDef AS c2 ON c2.Id = l2.Id AND c2.IsDeleted = 0
                           INNER LOOP JOIN @period AS p2 ON p2.ProjectId = u.ProjectId AND p2.PeriodKey > ti.PeriodKey
                           INNER LOOP JOIN doc.TableInstance AS ti2 ON ti2.PeriodKey = p2.PeriodKey AND ti2.DocumentId = u.DocumentId
                             AND ti2.TableDefId = c2.TableDefId AND ISNULL(ti2.SheetCopyId, 0) = ISNULL(u.SheetCopyId, 0)
                           INNER LOOP JOIN doc.TableRow AS r2 ON r2.PeriodKey = ti2.PeriodKey AND r2.TableInstanceId = ti2.Id AND r2.RowKey = u.RowKey
                             AND r2.IsDeleted = 1
                           WHERE l2.ProjectId = u.ProjectId AND l2.SourceId = u.ColumnDefId AND k.Mode = 0) AS later
             WHERE {NeededMonth} AND {ShownSheet} AND other.Found IS NULL AND later.Found IS NULL;
        END;

        {answer}
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<PermitTaskPlace>> ListAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, DateOnly today, DateOnly lastEnd, bool eachDocument, CancellationToken ct)
        => (await ReadAsync(registryDefIds, projectIds, own: null, today, lastEnd, eachDocument, only: null, most: int.MaxValue, ct).ConfigureAwait(false)).Places;

    /// <inheritdoc />
    public Task<PermitTaskPlaces> LookAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, PermitTaskOwn? own, DateOnly today, DateOnly lastEnd, bool eachDocument,
        IReadOnlyCollection<long>? only, CancellationToken ct)
        => ReadAsync(registryDefIds, projectIds, own, today, lastEnd, eachDocument, only, only is null ? FirstLook : int.MaxValue, ct);

    private async Task<PermitTaskPlaces> ReadAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, PermitTaskOwn? own, DateOnly today, DateOnly lastEnd, bool eachDocument,
        IReadOnlyCollection<long>? only, int most, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(projectIds);

        var rows = await db.Database.SqlQueryRaw<Row>(
            own is null ? Batch : BatchWithOwn,
            [
                new SqlParameter("@only", System.Data.SqlDbType.NVarChar, -1) { Value = only is null ? DBNull.Value : JsonSerializer.Serialize(only) },
                new SqlParameter("@most", most),
                new SqlParameter("@registries", JsonSerializer.Serialize(registryDefIds)),
                new SqlParameter("@projects", JsonSerializer.Serialize(projectIds)),
                new SqlParameter("@today", today),
                new SqlParameter("@lastEnd", lastEnd),
                new SqlParameter("@eachDocument", eachDocument),
                .. OwnerOf(own),
                .. Constants(),
            ]).ToListAsync(ct).ConfigureAwait(false);
        rows.Sort((x, y) => x.Rank.CompareTo(y.Rank));
        return new PermitTaskPlaces(
            [.. rows.Where(r => r.DocumentId is not null).Select(r => new PermitTaskPlace(
                r.PermitId, r.RegistryDefId, r.Number, r.EndsOn, r.ProjectId!.Value, r.DocumentId!.Value, r.PeriodKey, r.ColumnDefId, r.OwnerId!.Value, !eachDocument))],
            [.. rows.Where(r => r.DocumentId is null).Select(r => r.PermitId)],
            [.. rows.Select(r => r.PermitId).Distinct()]);
    }

    private static SqlParameter[] OwnerOf(PermitTaskOwn? own)
        => own is null ? [] : [new("@owner", own.OwnerId), new("@owned", JsonSerializer.Serialize(own.ProjectIds))];

    /// <summary>Row of the answer; the column names are the property names. Without a document: the first look left candidates of the permit out.</summary>
    private sealed record Row(
        long PermitId, int RegistryDefId, string Number, DateOnly EndsOn, int Rank, int? ProjectId, long? DocumentId, int? PeriodKey, int? ColumnDefId,
        int? OwnerId);
}
