// src/Ecr.Infrastructure/Persistence/FieldMapConversionStore.cs
using System.Data;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ D-603 крок 10: реалізація <see cref="IFieldMapConversionStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⚠ Звернень — сталий набір незалежно від кількості мапінгів і документів: кандидати з усіма ознаками — один запит;
/// B2 — один; комірки людини — одна команда (<see cref="HumanCellsSql"/>) на весь перелік цілей.
/// </remarks>
public sealed partial class FieldMapConversionStore(
    EcrDbContext db, IMonthColumnRouter? months = null, Caching.MonthMoveMemory? moves = null) : IFieldMapConversionStore
{
    /// <summary>
    /// The numbers of people in the cells of the targets (<c>@cells</c>: table, column, row, binding) into <c>@found</c>: original instances only
    /// (the integration does not write into sheet copies), a live row, a value that is entered and not empty. <c>Marked</c> - the cell has the mark
    /// of a manual value already, for instance from a binding that was removed: it stays too.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In a table kept once a year the number that counts is in ONE month: that of the month column, otherwise the first month of the year
    /// (<see cref="MonthColumnRouter"/>). Its history may be in another: the move to a year layout copies a number typed in a later month to the
    /// first one without an entry in the journal. So such a cell is judged by the month its number came from, as the patcher does
    /// (<see cref="Integration.IntegrationCellPatcher.ManualCellsRoutedSql"/>): the one that keeps it, when its last entry is a number, otherwise the
    /// latest month with one. A month column has only the entries of its own month, and only they are read (H14: a return that marks month by month read the
    /// journal of the year twelve times). The mark is set where the number counts.
    /// </para>
    /// <para>
    /// The number is that of a person when the newest entry is his and holds a value. The newest entry is the one with the highest number: clocks of
    /// two servers differ. After a move to another template version the history stands under the former column: it is known by its CODE, and where a move
    /// renamed it or put it into months, by what the move kept (<c>@renamed</c>, <see cref="EntriesUnderCodesOfToday"/>), for each project its own. The
    /// journal of a row is read once for all its columns: <c>IX_CellChange_Cell (DocumentId, TableRowId)</c>, then one entry per cell by its key.
    /// </para>
    /// </remarks>
    internal const string HumanCellsSql = $"""
        SET NOCOUNT ON;
        DECLARE @asked TABLE (BindingId int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL, RowKey nvarchar(100) NOT NULL,
                              INDEX IX_asked CLUSTERED (TableDefId, ColumnDefId));
        INSERT @asked (BindingId, TableDefId, ColumnDefId, RowKey)
        SELECT s.b, s.t, s.c, s.r
          FROM OPENJSON(@cells) WITH (b int '$.b', t int '$.t', c int '$.c', r nvarchar(100) '$.r') AS s;

        -- What the version says of a column is read once for the column, not for each cell in it.
        DECLARE @columns TABLE (TableDefId int NOT NULL, ColumnDefId int NOT NULL, Code nvarchar(200) NOT NULL, IsMonth bit NOT NULL, MonthNumber int NULL,
                                KeptOnce bit NOT NULL, PRIMARY KEY (TableDefId, ColumnDefId));
        INSERT @columns (TableDefId, ColumnDefId, Code, IsMonth, MonthNumber, KeptOnce)
        SELECT s.TableDefId, s.ColumnDefId, cd.Code, cd.IsMonthColumn, cd.MonthNumber,
               -- TemplateLayout.YearWithMonthColumns = 1; TableLayoutKind.MonthsInColumns = 0, PerPeriodInstance = 3 (AnnualPeriodRule.IsKeptOnce).
               CASE WHEN (tv.Layout = 1 AND td.LayoutKind IN (0, 3)) OR (@allVersions = 1 AND td.LayoutKind = 0) THEN 1 ELSE 0 END
          FROM (SELECT DISTINCT TableDefId, ColumnDefId FROM @asked) AS s
          JOIN cfg.ColumnDef AS cd ON cd.Id = s.ColumnDefId
          JOIN cfg.TableDef AS td ON td.Id = s.TableDefId
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId;

        -- The first month of each year and all its months (one bit each), for projects that go by months (PeriodKind.Monthly = 0).
        DECLARE @years TABLE (ProjectId int NOT NULL, Yr int NOT NULL, FirstKey int NOT NULL, Months int NOT NULL, PRIMARY KEY (ProjectId, Yr));
        IF EXISTS (SELECT 1 FROM @columns WHERE KeptOnce = 1)
            INSERT @years (ProjectId, Yr, FirstKey, Months)
            SELECT p.ProjectId, p.PeriodKey / 100, MIN(p.PeriodKey), SUM(DISTINCT POWER(2, CASE WHEN p.PeriodKey % 100 <= 12 THEN p.PeriodKey % 100 ELSE 0 END))
              FROM doc.Period AS p
              JOIN doc.Project AS j ON j.Id = p.ProjectId AND j.PeriodKind = 0
             WHERE @ofProject IS NULL OR p.ProjectId = @ofProject
             GROUP BY p.ProjectId, p.PeriodKey / 100
            OPTION (RECOMPILE);

        -- Where the numbers of each column stand: looked for by column, before the cells, whose rows would all be read in every month of the year otherwise.
        DECLARE @places TABLE (TableDefId int NOT NULL, ColumnDefId int NOT NULL, Code nvarchar(200) NOT NULL, IsMonth bit NOT NULL,
                               PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL,
                               DocumentId bigint NOT NULL, ProjectId int NOT NULL, FromKey int NOT NULL, ToKey int NOT NULL,
                               INDEX IX_places CLUSTERED (TableDefId, ColumnDefId));
        INSERT @places (TableDefId, ColumnDefId, Code, IsMonth, PeriodKey, TableInstanceId, DocumentId, ProjectId, FromKey, ToKey)
        SELECT a.TableDefId, a.ColumnDefId, a.Code, a.IsMonth, i.PeriodKey, i.Id, i.DocumentId, d.ProjectId,
               CASE WHEN y.Yr IS NULL OR a.IsMonth = 1 THEN i.PeriodKey ELSE y.Yr * 100 + 1 END,
               CASE WHEN y.Yr IS NULL OR a.IsMonth = 1 THEN i.PeriodKey ELSE y.Yr * 100 + 99 END
          FROM @columns AS a
          JOIN doc.TableInstance AS i
            ON i.TableDefId = a.TableDefId AND i.SheetCopyId IS NULL
          JOIN doc.Document AS d ON d.Id = i.DocumentId
          LEFT JOIN @years AS y ON a.KeptOnce = 1 AND y.ProjectId = d.ProjectId AND y.Yr = i.PeriodKey / 100
         WHERE (@fromPeriod IS NULL OR i.PeriodKey BETWEEN @fromPeriod AND @toPeriod)
           AND (@ofProject IS NULL OR d.ProjectId = @ofProject)
           AND (y.Yr IS NULL
                OR (a.IsMonth = 0 AND i.PeriodKey = y.FirstKey)
                OR (a.IsMonth = 1 AND (i.PeriodKey % 100 = a.MonthNumber
                                       OR a.MonthNumber IS NULL
                                       OR y.Months & POWER(2, a.MonthNumber) = 0)))
        OPTION (RECOMPILE);

        -- The former columns of each project whose code does not say which column they are today (EntriesUnderCodesOfToday).
        DECLARE @name TABLE (ProjectId int NOT NULL, ColumnDefId int NOT NULL, Code nvarchar(200) NULL, Doubt bit NOT NULL, [Month] int NULL,
                             {EntriesUnderCodesOfToday.StayTableSql}, INDEX IX_name CLUSTERED (ColumnDefId));
        INSERT @name (ProjectId, ColumnDefId, Code, Doubt, [Month], Visit, FromTime, ToTime, FirstKey, LastKey)
        SELECT p.p, j.c, j.n, j.d, j.m, {EntriesUnderCodesOfToday.StayValuesSql}
          FROM OPENJSON(@renamed) WITH (p int '$.p', e nvarchar(max) '$.e' AS JSON) AS p
         CROSS APPLY OPENJSON(p.e) WITH (c int '$.c', n nvarchar(200) '$.n', d bit '$.d', m int '$.m', {EntriesUnderCodesOfToday.StayColumnsSql}) AS j;

        DECLARE @found TABLE (BindingId int NOT NULL, ColumnDefId int NOT NULL, RowKey nvarchar(100) NOT NULL, Code nvarchar(200) NOT NULL,
                              PeriodKey int NOT NULL, TableRowId bigint NOT NULL, TableInstanceId bigint NOT NULL,
                              DocumentId bigint NOT NULL, ProjectId int NOT NULL, TableDefId int NOT NULL, FromKey int NOT NULL, ToKey int NOT NULL,
                              Marked bit NOT NULL, IsMonth bit NOT NULL,
                              INDEX IX_found CLUSTERED (DocumentId, TableDefId, RowKey, FromKey));
        INSERT @found (BindingId, ColumnDefId, RowKey, Code, PeriodKey, TableRowId, TableInstanceId, DocumentId, ProjectId, TableDefId, FromKey, ToKey, Marked, IsMonth)
        SELECT a.BindingId, a.ColumnDefId, a.RowKey, p.Code, r.PeriodKey, r.Id, p.TableInstanceId, p.DocumentId, p.ProjectId, p.TableDefId,
               p.FromKey, p.ToKey, CASE WHEN o.TableRowId IS NULL THEN 0 ELSE 1 END, p.IsMonth
          FROM @places AS p
          -- In this order and each by its whole key: with a wrong guess of the rows the server went through all cells of the month for each asked cell.
         INNER LOOP JOIN @asked AS a
            ON a.TableDefId = p.TableDefId AND a.ColumnDefId = p.ColumnDefId
         INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
            ON r.PeriodKey = p.PeriodKey AND r.TableInstanceId = p.TableInstanceId AND r.RowKey = a.RowKey AND r.IsDeleted = 0
         INNER LOOP JOIN doc.CellValue AS v
            ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = a.ColumnDefId
           AND v.IsEmpty = 0 AND v.IsCalculated = 0
          LEFT JOIN doc.CellFormulaOverride AS o WITH ({ByCell})
            ON o.PeriodKey = r.PeriodKey AND o.TableRowId = r.Id AND o.ColumnDefId = a.ColumnDefId
        OPTION (RECOMPILE);

        -- The codes looked for, one row each, found by their key. As a subquery over @found they were left to the estimate of the server, which in some runs
        -- read all found cells again for each entry of the journal.
        DECLARE @wanted TABLE (Code nvarchar(200) NOT NULL PRIMARY KEY, N int NOT NULL);
        INSERT @wanted (Code, N) SELECT f.Code, MIN(f.ColumnDefId) FROM @found AS f WHERE f.Marked = 0 GROUP BY f.Code;

        DECLARE @typed TABLE (DocumentId bigint NOT NULL, TableDefId int NOT NULL, RowKey nvarchar(100) NOT NULL, FromKey int NOT NULL,
                              Code nvarchar(200) NOT NULL, PeriodKey int NOT NULL, INDEX IX_typed CLUSTERED (DocumentId, TableDefId, RowKey, FromKey));
        INSERT @typed (DocumentId, TableDefId, RowKey, FromKey, Code, PeriodKey)
        SELECT k.DocumentId, k.TableDefId, k.RowKey, k.FromKey, k.Code, k.KeptKey
          FROM (
        SELECT n.DocumentId, n.TableDefId, n.RowKey, n.FromKey, n.Code, kept.PeriodKey AS KeptKey, x.IsTyped,
               ROW_NUMBER() OVER (PARTITION BY n.DocumentId, n.TableDefId, n.RowKey, n.FromKey, n.Code, kept.PeriodKey
                                  ORDER BY x.HasNumber DESC, CASE WHEN n.PeriodKey = kept.PeriodKey THEN 1 ELSE 0 END DESC, n.PeriodKey DESC, n.Doubt DESC) AS Place
          FROM (SELECT f.DocumentId, f.TableDefId, f.RowKey, f.FromKey, nm.Code, r.PeriodKey, c.ChangedAt, c.Id, nm.Doubt,
                       ROW_NUMBER() OVER (PARTITION BY f.DocumentId, f.TableDefId, f.RowKey, f.FromKey, wanted.N, r.PeriodKey, nm.Doubt,
                                                       CASE WHEN nm.Doubt = 1 THEN c.ColumnDefId END, CASE WHEN nm.Doubt = 1 THEN b.Visit END ORDER BY c.Id DESC) AS Nth,
                       SUM(CASE WHEN nm.Doubt = 0 THEN 1 ELSE 0 END) OVER (PARTITION BY f.DocumentId, f.TableDefId, f.RowKey, f.FromKey, wanted.N, r.PeriodKey
                                                                                ORDER BY c.Id DESC ROWS UNBOUNDED PRECEDING) AS CertainSince
                  FROM (SELECT DISTINCT DocumentId, ProjectId, TableDefId, RowKey, FromKey, ToKey FROM @found WHERE Marked = 0) AS f
                  JOIN doc.TableInstance AS i
                    ON i.DocumentId = f.DocumentId AND i.TableDefId = f.TableDefId AND i.SheetCopyId IS NULL
                   AND i.PeriodKey BETWEEN f.FromKey AND f.ToKey
                  JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                    ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = f.RowKey
                  -- The row first, then its entries: by the document alone the whole journal of the document was read again for each cell.
                  JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId))) ON c.DocumentId = f.DocumentId AND c.TableRowId = r.Id
                  JOIN cfg.ColumnDef AS known ON known.Id = c.ColumnDefId
                  LEFT JOIN @name AS b
                    ON b.ProjectId = f.ProjectId AND {EntriesUnderCodesOfToday.CoversSql} AND (b.[Month] IS NULL OR b.[Month] = r.PeriodKey % 100)
                 CROSS APPLY (SELECT known.Code, 0 AS Doubt WHERE b.ColumnDefId IS NULL
                              UNION ALL
                              SELECT b.Code, CAST(b.Doubt AS int) WHERE b.Code IS NOT NULL) AS nm
                  -- A row has entries of all its columns: those of other codes are left out before they are sorted and numbered, by code.
                  -- They are numbered by N, which only this join knows: by the code itself the server may number all entries first and join later.
                  JOIN @wanted AS wanted ON wanted.Code = nm.Code) AS n
          JOIN @found AS kept
            ON kept.DocumentId = n.DocumentId AND kept.TableDefId = n.TableDefId AND kept.RowKey = n.RowKey AND kept.FromKey = n.FromKey
           AND kept.Code = n.Code AND kept.Marked = 0 AND (kept.IsMonth = 0 OR kept.PeriodKey = n.PeriodKey)
          JOIN aud.CellChange AS lc WITH (FORCESEEK (PK_CellChange (ChangedAt, Id)))
            ON lc.ChangedAt = n.ChangedAt AND lc.Id = n.Id AND lc.PeriodKey = n.PeriodKey
         CROSS APPLY (SELECT CASE WHEN DATALENGTH(lc.NewValue) > 0 THEN 1 ELSE 0 END AS HasNumber,
                             CASE WHEN DATALENGTH(lc.NewValue) > 0 AND lc.Origin IN ({CellChangeOrigins.HumanOriginsSql}) THEN 1 ELSE 0 END AS IsTyped) AS x
         WHERE n.Nth = 1 AND (n.Doubt = 0 OR (n.CertainSince = 0 AND x.IsTyped = 1))) AS k
         WHERE k.Place = 1 AND k.IsTyped = 1
        OPTION (RECOMPILE);

        DELETE f
          FROM @found AS f
         WHERE f.Marked = 0
           AND NOT EXISTS (SELECT 1 FROM @typed AS t
                            WHERE t.DocumentId = f.DocumentId AND t.TableDefId = f.TableDefId AND t.RowKey = f.RowKey
                              AND t.FromKey = f.FromKey AND t.Code = f.Code AND t.PeriodKey = f.PeriodKey)
        OPTION (RECOMPILE);
        """;

    /// <summary>How many numbers of people each target has.</summary>
    internal const string CountHumanCellsSql = $"""
        {HumanCellsSql}
        SELECT f.ColumnDefId, f.RowKey, COUNT(*) AS Cells FROM @found AS f GROUP BY f.ColumnDefId, f.RowKey;
        """;

    private const string InsertMarksSql = """
        INSERT INTO doc.CellFormulaOverride WITH (ROWLOCK)
            (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
        SELECT m.PeriodKey, m.TableRowId, m.ColumnDefId, m.TableInstanceId, @reason, m.SetByUserId, @at, 1, m.BindingId
          FROM @mark AS m
         WHERE m.Place BETWEEN @from AND @from + @portion - 1
        """;

    /// <summary>
    /// ⛔ The key is named: left to choose, the server took <c>IX_CellFormulaOverride_Instance (PeriodKey, TableInstanceId)</c> by the month alone, read all marks
    /// of the month, those of other documents too, for each cell.
    /// </summary>
    private const string ByCell = "FORCESEEK (PK_CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId))";

    private const string SameMarkSql = "o.PeriodKey = m.PeriodKey AND o.TableRowId = m.TableRowId AND o.ColumnDefId = m.ColumnDefId";

    /// <summary>Marks them as manual values instead of PI, those that have no mark yet; answers how many numbers stay for each binding.</summary>
    /// <remarks>
    /// The marks go in portions of <c>@portion</c>, each a statement of its own in the transaction of the caller (the nightly mark has none). A statement with about 5,000 locks takes the
    /// whole table instead, until the commit, and a recalculation of any other project then waits and is told "busy".
    /// A mark that another command has set meanwhile stays: the key is looked at under a lock that waits for its commit. Outside a transaction (two folds
    /// of one table) the place of a missing key is held too, until the end of the statement. Inside one it is not: it would keep others from
    /// setting marks beside it until the commit, and a mark set in the instant between the look and the insert can still meet
    /// the key: then the command runs once more in the same transaction (<see cref="AgainAfterACollisionAsync{T}"/>).
    /// ⛔ The first error ends the loop: a wait for a lock that is too long ends only its own statement, and every portion would wait as long again.
    /// </remarks>
    internal const string KeepHumanCellsSql = $"""
        {HumanCellsSql}
        DECLARE @mark TABLE (Place int IDENTITY(1, 1) NOT NULL PRIMARY KEY, PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL,
                             TableInstanceId bigint NOT NULL, SetByUserId int NOT NULL, BindingId int NOT NULL);
        INSERT @mark (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, SetByUserId, BindingId)
        SELECT f.PeriodKey, f.TableRowId, f.ColumnDefId, f.TableInstanceId, ISNULL(@user, b.CreatedByUserId), f.BindingId
          FROM @found AS f
          JOIN ext.CellSourceBinding AS b ON b.Id = f.BindingId
         WHERE f.Marked = 0
         ORDER BY f.PeriodKey, f.TableRowId, f.ColumnDefId
        OPTION (RECOMPILE);
        DECLARE @from int = 1, @last int = (SELECT MAX(m.Place) FROM @mark AS m);
        WHILE @from <= @last
        BEGIN
            IF @@TRANCOUNT = 0
                {InsertMarksSql}
                   AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS o WITH (UPDLOCK, HOLDLOCK, ROWLOCK, {ByCell}) WHERE {SameMarkSql})
                 ORDER BY m.Place;
            ELSE
                {InsertMarksSql}
                   AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS o WITH (UPDLOCK, ROWLOCK, {ByCell}) WHERE {SameMarkSql})
                 ORDER BY m.Place;
            IF @@ERROR <> 0 BREAK;
            SET @from += @portion;
        END;
        SELECT f.BindingId, COUNT(*) AS Cells FROM @found AS f GROUP BY f.BindingId;
        """;

    /// <inheritdoc />
    public Task<bool> TemplateVersionExistsAsync(int templateVersionId, CancellationToken ct)
        => db.TemplateVersions.AsNoTracking().AnyAsync(v => v.Id == templateVersionId, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FieldMapConversionCandidate>> FindCandidatesAsync(FieldMapConversionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var query =
            from m in db.EntityFieldMaps.AsNoTracking()
            where m.TargetKind == FieldTargetKind.Column && m.TargetColumnDefId != null && m.TargetRowKey != null
            join c in db.ColumnDefs.AsNoTracking() on m.TargetColumnDefId equals c.Id
            join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
            join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
            select new { Map = m, Column = c, Table = t, Sheet = s };

        if (scope.SourceEntityId is { } entityId)
        {
            query = query.Where(x => x.Map.SourceEntityId == entityId);
        }

        if (scope.TableDefId is { } tableDefId)
        {
            query = query.Where(x => x.Table.Id == tableDefId);
        }

        if (scope.TemplateVersionId is { } versionId)
        {
            query = query.Where(x => x.Sheet.TemplateVersionId == versionId);
        }

        var rows = await query
            .OrderBy(x => x.Table.Id)
            .ThenBy(x => x.Column.Ordinal)
            .ThenBy(x => x.Map.TargetRowKey)
            .ThenBy(x => x.Map.Id)
            .Select(x => new
            {
                x.Map,
                x.Column,
                x.Table,
                SheetDeleted = x.Sheet.IsDeleted,
                x.Sheet.TemplateVersionId,
                Shared = db.EntityFieldMaps.Count(o => o.TargetColumnDefId == x.Map.TargetColumnDefId
                                                       && o.TargetRowKey == x.Map.TargetRowKey),
                Taken = db.CellSourceBindings.Any(b => b.IsActive && b.ColumnDefId == x.Column.Id
                                                       && b.RowKey == x.Map.TargetRowKey),
                RowExists = db.RowDefs.Any(r => r.TableDefId == x.Table.Id && r.RowKeyValue == x.Map.TargetRowKey
                                                && !r.IsDeleted),
            })
            .Take(IFieldMapConversionStore.MaxCandidates + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => new FieldMapConversionCandidate(
            r.Map, r.Column, r.Table, r.SheetDeleted, r.TemplateVersionId, r.Shared, r.Taken, r.RowExists))];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Та сама умова, якою legacy-синк знаходить екземпляри періодів «до X» (<c>MaterializeCollectedDataJob</c>,
    /// <see cref="MappingTargetResolver.Correspondences"/>): таблиця іншої версії того самого шаблону, а версія мапінгу в
    /// шкалі проєкту починається пізніше за період екземпляра. Закриті періоди не рахуються — туди не пише ні legacy, ні
    /// прив'язка.
    /// </remarks>
    public async Task<IReadOnlySet<int>> VersionSplitTablesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableDefIds);

        var ids = tableDefIds.Distinct().ToList();
        var split = await (
                from k in MappingTargetResolver.Correspondences(db)
                where ids.Contains(k.MapTableDefId)
                from v in db.ProjectTemplateVersions.AsNoTracking()
                where v.TemplateVersionId == k.MapVersionId
                from i in db.TableInstances.AsNoTracking().OriginalOnly()
                where i.TableDefId == k.TableDefId && i.PeriodKeyValue < v.FromPeriodKey
                join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                where d.ProjectId == v.ProjectId
                join p in db.Periods.AsNoTracking()
                    on new { d.ProjectId, i.PeriodKeyValue } equals new { p.ProjectId, p.PeriodKeyValue }
                where p.State != PeriodState.Closed
                select k.MapTableDefId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return split.ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<(int ColumnDefId, string RowKey), int>> CountHumanCellsAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        if (cells.Count == 0)
        {
            return new Dictionary<(int, string), int>();
        }

        var renamed = await RenamedParameterAsync(cells, ct).ConfigureAwait(false);
        var rows = await db.Database
            .SqlQueryRaw<HumanCellCount>(CountHumanCellsSql, [CellsParameter(cells), AllVersionsParameter(), renamed, .. MonthsParameters(null)])
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => (r.ColumnDefId, r.RowKey), r => r.Cells);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, int>> KeepHumanCellsAsManualAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, string reason, int userId, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (cells.Count == 0)
        {
            return new Dictionary<int, int>();
        }

        return await KeepAsync(cells, reason, userId, at, null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task KeepHumanCellsOfReturnedMonthsAsync(int? projectId, int fromPeriodKey, int toPeriodKey, DateTime at, CancellationToken ct)
    {
        var tables = projectId is { } project
            ? (await TablesOfProjectAsync(project, fromPeriodKey, toPeriodKey, ct).ConfigureAwait(false)).ConvertAll(t => t.TableDefId)
            : await db.TableInstances.AsNoTracking().OriginalOnly()
                .Where(i => i.PeriodKeyValue >= fromPeriodKey && i.PeriodKeyValue <= toPeriodKey)
                .Select(i => i.TableDefId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        if (tables.Count == 0)
        {
            return;
        }

        var ofOtherMonths = await ColumnsOfOtherMonthsAsync(projectId, fromPeriodKey, toPeriodKey, tables, ct).ConfigureAwait(false);
        var cells = await db.CellSourceBindings.AsNoTracking()
            .Where(b => b.IsActive && tables.Contains(b.TableDefId) && !ofOtherMonths.Contains(b.ColumnDefId))
            .Select(b => new ConvertedCellTarget(b.Id, b.TableDefId, b.ColumnDefId, b.RowKey))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (cells.Count == 0)
        {
            return;
        }

        // One command for the whole project or year: measured 50-60 s for 120 000 typed cells with three entries each, so the limit of ordinary commands
        // would refuse a large project every time. The night has a longer limit already, and it stays.
        var previousTimeout = db.Database.GetCommandTimeout();
        if (previousTimeout is null or (> 0 and < DocumentVersionMigrationStore.ApplyCommandTimeoutSeconds))
        {
            db.Database.SetCommandTimeout(DocumentVersionMigrationStore.ApplyCommandTimeoutSeconds);
        }

        try
        {
            _ = await KeepAsync(cells, CreateCellBindingsHandler.ManualReason, null, at, (fromPeriodKey, toPeriodKey, projectId), ct).ConfigureAwait(false);
        }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
        }
    }

    /// <summary>
    /// The tables a project has in these months, not of sheet copies, each with a document of it: from its documents to their tables, by the key for each month.
    /// The months are counted out and not taken from the calendar: a table may stand in a month the calendar has no more.
    /// </summary>
    private Task<List<TableOfProject>> TablesOfProjectAsync(int projectId, int fromPeriodKey, int toPeriodKey, CancellationToken ct)
        => db.Database.SqlQuery<TableOfProject>($"""
                SELECT i.TableDefId, MIN(i.DocumentId) AS DocumentId
                  FROM doc.Document AS d
                 CROSS JOIN OPENJSON({JsonSerializer.Serialize(Enumerable.Range(fromPeriodKey, Math.Max(0, toPeriodKey - fromPeriodKey + 1)))}) WITH (PeriodKey int '$') AS m
                 INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                    ON i.PeriodKey = m.PeriodKey AND i.DocumentId = d.Id
                 WHERE d.ProjectId = {projectId} AND i.SheetCopyId IS NULL
                 GROUP BY i.TableDefId
                """)
            .ToListAsync(ct);

    /// <summary>A line of <see cref="TablesOfProjectAsync"/>.</summary>
    internal sealed record TableOfProject(int TableDefId, long DocumentId);

    /// <summary>
    /// The month columns whose numbers stand in a month outside of the range, so none of their cells is looked for: a return that goes month by month
    /// would otherwise send every bound cell of the year twelve times. The rule is that of <see cref="HumanCellsSql"/>: the table is kept once a
    /// year, and the calendar of the project has the month of the column.
    /// </summary>
    private async Task<List<int>> ColumnsOfOtherMonthsAsync(
        int? projectId, int fromPeriodKey, int toPeriodKey, List<int> tables, CancellationToken ct)
    {
        var year = fromPeriodKey / 100;
        if (projectId is not { } project || toPeriodKey / 100 != year)
        {
            return [];
        }

        var first = (year * 100) + 1;
        var last = (year * 100) + 12;
        var others = await (
                from p in db.Periods.AsNoTracking()
                where p.ProjectId == project && p.PeriodKeyValue >= first && p.PeriodKeyValue <= last
                      && (p.PeriodKeyValue < fromPeriodKey || p.PeriodKeyValue > toPeriodKey)
                join j in db.Projects.AsNoTracking() on p.ProjectId equals j.Id
                where j.PeriodKind == PeriodKind.Monthly
                select p.PeriodKeyValue % 100)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (others.Count == 0)
        {
            return [];
        }

        var allVersions = months?.AllVersions ?? false;
        return await (
                from c in db.ColumnDefs.AsNoTracking()
                where tables.Contains(c.TableDefId) && c.IsMonthColumn && c.MonthNumber != null && others.Contains(c.MonthNumber.Value)
                join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                where (v.Layout == TemplateLayout.YearWithMonthColumns
                       && (t.LayoutKind == TableLayoutKind.MonthsInColumns || t.LayoutKind == TableLayoutKind.PerPeriodInstance))
                      || (allVersions && t.LayoutKind == TableLayoutKind.MonthsInColumns)
                select c.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task KeepHumanCellsOfFoldAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, int projectId, int fromPeriodKey, int toPeriodKey, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        if (cells.Count > 0)
        {
            _ = await KeepAsync(cells, CreateCellBindingsHandler.ManualReason, null, at, (fromPeriodKey, toPeriodKey, projectId), ct).ConfigureAwait(false);
        }
    }

    private async Task<Dictionary<int, int>> KeepAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, string reason, int? userId, DateTime at, (int From, int To, int? ProjectId)? range, CancellationToken ct)
    {
        var renamed = await RenamedParameterAsync(cells, ct, range).ConfigureAwait(false);
        return await AgainAfterACollisionAsync(
            () => MarkAsync(cells, reason, userId, at, range, (SqlParameter)((ICloneable)renamed).Clone(), ct)).ConfigureAwait(false);
    }

    /// <summary>Runs a command that sets marks, and once more if somebody has set one of them in the instant between its look and its insert.</summary>
    /// <remarks>
    /// The error ends only its statement: the marks set so far stay, and the second look finds the other one. A person who binds a cell or moves a
    /// project would otherwise read a general error.
    /// </remarks>
    private static async Task<T> AgainAfterACollisionAsync<T>(Func<Task<T>> mark)
    {
        try
        {
            return await mark().ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number == SqlConflict.DuplicateKeyNumber)
        {
            return await mark().ConfigureAwait(false);
        }
    }

    private async Task<Dictionary<int, int>> MarkAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, string reason, int? userId, DateTime at, (int From, int To, int? ProjectId)? range,
        SqlParameter renamed, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<MarkedCount>(
                KeepHumanCellsSql,
                [
                    CellsParameter(cells),
                    AllVersionsParameter(),
                    renamed,
                    .. MonthsParameters(range),
                    new SqlParameter("@reason", SqlDbType.NVarChar, 1000) { Value = reason },
                    new SqlParameter("@user", SqlDbType.Int) { Value = userId is { } user ? user : DBNull.Value },
                    new SqlParameter("@at", SqlDbType.DateTime2) { Value = at },
                    new SqlParameter("@portion", SqlDbType.Int) { Value = NormalizedCellStore.CellWriteChunkSize },
                ])
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.BindingId, r => r.Cells);
    }

    /// <summary>The months whose numbers are looked for, and the project; <c>null</c> - all.</summary>
    private static SqlParameter[] MonthsParameters((int From, int To, int? ProjectId)? range) =>
    [
        new("@fromPeriod", SqlDbType.Int) { Value = range is { } first ? first.From : DBNull.Value },
        new("@toPeriod", SqlDbType.Int) { Value = range is { } last ? last.To : DBNull.Value },
        new("@ofProject", SqlDbType.Int) { Value = range?.ProjectId is { } project ? project : DBNull.Value },
    ];

    /// <summary>The setting that keeps the "months in columns" tables of every version once a year.</summary>
    private SqlParameter AllVersionsParameter()
        => new("@allVersions", SqlDbType.Bit) { Value = months?.AllVersions ?? false };

    /// <summary>
    /// The former columns of the tables under their codes of today, for each project that has such a table: <c>p</c> project, <c>e</c> its columns as
    /// <see cref="EntriesUnderCodesOfToday.OfTablesAsync"/> gives them. A rename holds only in the project whose move made it.
    /// </summary>
    private async Task<SqlParameter> RenamedParameterAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, CancellationToken ct, (int From, int To, int? ProjectId)? range = null)
    {
        var tables = cells.Select(c => c.TableDefId).Distinct().ToList();
        // Of one project the tables in its months are enough: a number is found there, and its entries belong to the same table of the same document.
        var used = range is { } of && of.ProjectId is { } own
            ? (await TablesOfProjectAsync(own, of.From, of.To, ct).ConfigureAwait(false))
                .Where(t => tables.Contains(t.TableDefId))
                .Select(t => new { ProjectId = own, t.TableDefId, t.DocumentId })
                .ToList()
            : await (
                from i in db.TableInstances.AsNoTracking().OriginalOnly()
                where tables.Contains(i.TableDefId)
                join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                group d.Id by new { d.ProjectId, i.TableDefId } into g
                select new { g.Key.ProjectId, g.Key.TableDefId, DocumentId = g.Min() })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => tables.Contains(c.TableDefId) && !c.IsDeleted)
            .Select(c => new { c.TableDefId, c.Id, c.Code, c.IsMonthColumn, c.MonthNumber }).ToListAsync(ct).ConfigureAwait(false);

        var entries = new EntriesUnderCodesOfToday(db, moves);
        var projects = new List<string>();
        foreach (var project in used.GroupBy(u => u.ProjectId).OrderBy(g => g.Key))
        {
            var tablesOfIt = project.Select(u => u.TableDefId).ToList();
            var today = columns.Where(c => tablesOfIt.Contains(c.TableDefId))
                .ToDictionary(c => c.Id, c => new ColumnOfToday(c.Code, c.IsMonthColumn ? c.MonthNumber : null));
            var former = await entries.OfTablesAsync(project.Key, project.Min(u => u.DocumentId), tablesOfIt, today, ct).ConfigureAwait(false);
            if (former != EntriesUnderCodesOfToday.None)
            {
                projects.Add(string.Create(CultureInfo.InvariantCulture, $"{{\"p\":{project.Key},\"e\":{former}}}"));
            }
        }

        return new SqlParameter("@renamed", SqlDbType.NVarChar, -1) { Value = $"[{string.Join(',', projects)}]" };
    }

    private static SqlParameter CellsParameter(IReadOnlyCollection<ConvertedCellTarget> cells)
        => new("@cells", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(cells.Select(c => new { b = c.BindingId, t = c.TableDefId, c = c.ColumnDefId, r = c.RowKey })),
        };

    /// <summary>Рядок <see cref="CountHumanCellsSql"/>.</summary>
    internal sealed class HumanCellCount
    {
        public int ColumnDefId { get; init; }

        public string RowKey { get; init; } = null!;

        public int Cells { get; init; }
    }

    /// <summary>Рядок <see cref="KeepHumanCellsSql"/>.</summary>
    internal sealed class MarkedCount
    {
        public int BindingId { get; init; }

        public int Cells { get; init; }
    }
}
