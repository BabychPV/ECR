// src/Ecr.Infrastructure/Persistence/FieldMapConversionStore.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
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
public sealed class FieldMapConversionStore(EcrDbContext db, IMonthColumnRouter? months = null) : IFieldMapConversionStore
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
    /// first one without an entry in the journal. So such a cell is judged by the journal of its row in all months of the year, as the patcher does
    /// (<see cref="Integration.IntegrationCellPatcher.ManualCellsRoutedSql"/>), and the mark is set where the number counts.
    /// </para>
    /// <para>
    /// The number is that of a person when the newest entry is his and holds a value. The newest entry is the one with the highest number: clocks of
    /// two servers differ. The column is known by its CODE: after a move to another template version the history stands under the former column. The
    /// journal of a row is read once for all its columns: <c>IX_CellChange_Cell (DocumentId, TableRowId)</c>, then one entry per cell by its key.
    /// </para>
    /// <para>
    /// F190: after a move of one project (<c>@projectId</c>) only its documents count, the entries of its former columns count under the code of today
    /// as in the patcher (<c>@renamed</c>, <see cref="EntriesUnderCodesOfToday"/>), and a submitted or approved month is left as it is.
    /// </para>
    /// </remarks>
    internal const string HumanCellsSql = $"""
        SET NOCOUNT ON;
        DECLARE @asked TABLE (BindingId int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL, RowKey nvarchar(100) NOT NULL,
                              Code nvarchar(200) NOT NULL, IsMonth bit NOT NULL, MonthNumber int NULL, KeptOnce bit NOT NULL,
                              INDEX IX_asked CLUSTERED (TableDefId, RowKey));
        INSERT @asked (BindingId, TableDefId, ColumnDefId, RowKey, Code, IsMonth, MonthNumber, KeptOnce)
        SELECT s.b, s.t, s.c, s.r, cd.Code, cd.IsMonthColumn, cd.MonthNumber,
               -- TemplateLayout.YearWithMonthColumns = 1; TableLayoutKind.MonthsInColumns = 0, PerPeriodInstance = 3 (AnnualPeriodRule.IsKeptOnce).
               CASE WHEN (tv.Layout = 1 AND td.LayoutKind IN (0, 3)) OR (@allVersions = 1 AND td.LayoutKind = 0) THEN 1 ELSE 0 END
          FROM OPENJSON(@cells) WITH (b int '$.b', t int '$.t', c int '$.c', r nvarchar(100) '$.r') AS s
          JOIN cfg.ColumnDef AS cd ON cd.Id = s.c
          JOIN cfg.TableDef AS td ON td.Id = s.t
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId;

        -- The first month of each year, for projects that go by months (PeriodKind.Monthly = 0).
        DECLARE @years TABLE (ProjectId int NOT NULL, Yr int NOT NULL, FirstKey int NOT NULL, PRIMARY KEY (ProjectId, Yr));
        IF EXISTS (SELECT 1 FROM @asked WHERE KeptOnce = 1)
            INSERT @years (ProjectId, Yr, FirstKey)
            SELECT p.ProjectId, p.PeriodKey / 100, MIN(p.PeriodKey)
              FROM doc.Period AS p
              JOIN doc.Project AS j ON j.Id = p.ProjectId AND j.PeriodKind = 0
             GROUP BY p.ProjectId, p.PeriodKey / 100;

        DECLARE @name TABLE (ColumnDefId int NOT NULL, Code nvarchar(200) NULL, Doubt bit NOT NULL, [Month] int NULL, INDEX IX_name CLUSTERED (ColumnDefId));
        INSERT @name (ColumnDefId, Code, Doubt, [Month])
        SELECT k.c, k.n, k.d, k.m FROM OPENJSON(@renamed) WITH (c int, n nvarchar(200), d bit, m int) AS k;

        DECLARE @found TABLE (BindingId int NOT NULL, ColumnDefId int NOT NULL, RowKey nvarchar(100) NOT NULL, Code nvarchar(200) NOT NULL,
                              PeriodKey int NOT NULL, TableRowId bigint NOT NULL, TableInstanceId bigint NOT NULL,
                              DocumentId bigint NOT NULL, TableDefId int NOT NULL, FromKey int NOT NULL, ToKey int NOT NULL, Marked bit NOT NULL,
                              INDEX IX_found CLUSTERED (DocumentId, TableDefId, RowKey, FromKey));
        INSERT @found (BindingId, ColumnDefId, RowKey, Code, PeriodKey, TableRowId, TableInstanceId, DocumentId, TableDefId, FromKey, ToKey, Marked)
        SELECT a.BindingId, a.ColumnDefId, a.RowKey, a.Code, r.PeriodKey, r.Id, i.Id, i.DocumentId, i.TableDefId,
               CASE WHEN y.Yr IS NULL THEN i.PeriodKey ELSE y.Yr * 100 + 1 END,
               CASE WHEN y.Yr IS NULL THEN i.PeriodKey ELSE y.Yr * 100 + 99 END,
               CASE WHEN o.TableRowId IS NULL THEN 0 ELSE 1 END
          FROM @asked AS a
          JOIN doc.TableInstance AS i
            ON i.TableDefId = a.TableDefId AND i.SheetCopyId IS NULL
          LEFT JOIN doc.Document AS d ON a.KeptOnce = 1 AND d.Id = i.DocumentId
          LEFT JOIN @years AS y ON y.ProjectId = d.ProjectId AND y.Yr = i.PeriodKey / 100
          JOIN doc.TableRow AS r
            ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = a.RowKey AND r.IsDeleted = 0
          JOIN doc.CellValue AS v
            ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = a.ColumnDefId
           AND v.IsEmpty = 0 AND v.IsCalculated = 0
          LEFT JOIN doc.CellFormulaOverride AS o
            ON o.PeriodKey = r.PeriodKey AND o.TableRowId = r.Id AND o.ColumnDefId = a.ColumnDefId
         WHERE (@projectId IS NULL
                OR (EXISTS (SELECT 1 FROM doc.Document AS own WHERE own.Id = i.DocumentId AND own.ProjectId = @projectId)
                    -- DocumentStatus.Submitted = 1, Approved = 2; WorkflowMode.SubmitApprove = 0: without approval an old state holds nothing.
                    AND NOT EXISTS (SELECT 1
                                      FROM cfg.TableDef AS st
                                      JOIN cfg.SheetDef AS ss ON ss.Id = st.SheetDefId
                                      JOIN cfg.TemplateVersion AS sv ON sv.Id = ss.TemplateVersionId AND sv.WorkflowMode = 0
                                      JOIN wf.ApprovalState AS held ON held.SheetDefId = ss.Id
                                     WHERE st.Id = i.TableDefId AND held.DocumentId = i.DocumentId
                                       AND (held.PeriodKey = i.PeriodKey OR (y.Yr IS NOT NULL AND a.IsMonth = 0 AND held.PeriodKey / 100 = y.Yr))
                                       AND held.SheetCopyId IS NULL AND held.Status IN (1, 2))))
           AND (y.Yr IS NULL
            OR (a.IsMonth = 0 AND i.PeriodKey = y.FirstKey)
            OR (a.IsMonth = 1 AND (i.PeriodKey % 100 = a.MonthNumber
                                   OR NOT EXISTS (SELECT 1 FROM doc.Period AS m
                                                   WHERE m.ProjectId = d.ProjectId AND m.PeriodKey = y.Yr * 100 + a.MonthNumber))))
        OPTION (RECOMPILE);

        DECLARE @typed TABLE (DocumentId bigint NOT NULL, TableDefId int NOT NULL, RowKey nvarchar(100) NOT NULL, FromKey int NOT NULL,
                              Code nvarchar(200) NOT NULL, INDEX IX_typed CLUSTERED (DocumentId, TableDefId, RowKey, FromKey));
        INSERT @typed (DocumentId, TableDefId, RowKey, FromKey, Code)
        SELECT n.DocumentId, n.TableDefId, n.RowKey, n.FromKey, n.Code
          FROM (SELECT f.DocumentId, f.TableDefId, f.RowKey, f.FromKey, x.Code, r.PeriodKey, ch.ChangedAt, ch.Id, x.Doubt,
                       ROW_NUMBER() OVER (PARTITION BY f.DocumentId, f.TableDefId, f.RowKey, f.FromKey, x.Code, x.Doubt,
                                                       CASE WHEN x.Doubt = 1 THEN ch.ColumnDefId END ORDER BY ch.Id DESC) AS Nth,
                       SUM(CASE WHEN x.Doubt = 0 THEN 1 ELSE 0 END) OVER (PARTITION BY f.DocumentId, f.TableDefId, f.RowKey, f.FromKey, x.Code
                                                                                ORDER BY ch.Id DESC ROWS UNBOUNDED PRECEDING) AS CertainSince
                  FROM (SELECT DISTINCT DocumentId, TableDefId, RowKey, FromKey, ToKey FROM @found WHERE Marked = 0) AS f
                  JOIN doc.TableInstance AS i
                    ON i.DocumentId = f.DocumentId AND i.TableDefId = f.TableDefId AND i.SheetCopyId IS NULL
                   AND i.PeriodKey BETWEEN f.FromKey AND f.ToKey
                  JOIN doc.TableRow AS r
                    ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = f.RowKey
                  JOIN aud.CellChange AS ch ON ch.DocumentId = f.DocumentId AND ch.TableRowId = r.Id
                  JOIN cfg.ColumnDef AS known ON known.Id = ch.ColumnDefId
                  LEFT JOIN @name AS k ON k.ColumnDefId = ch.ColumnDefId AND (k.[Month] IS NULL OR k.[Month] = r.PeriodKey % 100)
                 CROSS APPLY (SELECT known.Code, CAST(0 AS bit) AS Doubt WHERE k.ColumnDefId IS NULL
                              UNION ALL SELECT k.Code, k.Doubt WHERE k.Code IS NOT NULL) AS x) AS n
          JOIN aud.CellChange AS lc
            ON lc.ChangedAt = n.ChangedAt AND lc.Id = n.Id AND lc.PeriodKey = n.PeriodKey
         WHERE n.Nth = 1 AND (n.Doubt = 0 OR n.CertainSince = 0) AND lc.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND DATALENGTH(lc.NewValue) > 0
        OPTION (RECOMPILE);

        DELETE f
          FROM @found AS f
         WHERE f.Marked = 0
           AND NOT EXISTS (SELECT 1 FROM @typed AS t
                            WHERE t.DocumentId = f.DocumentId AND t.TableDefId = f.TableDefId AND t.RowKey = f.RowKey
                              AND t.FromKey = f.FromKey AND t.Code = f.Code)
        OPTION (RECOMPILE);
        """;

    /// <summary>How many numbers of people each target has.</summary>
    internal const string CountHumanCellsSql = $"""
        {HumanCellsSql}
        SELECT f.ColumnDefId, f.RowKey, COUNT(*) AS Cells FROM @found AS f GROUP BY f.ColumnDefId, f.RowKey;
        """;

    /// <summary>Marks them as manual values instead of PI, those that have no mark yet; answers how many numbers stay for each binding.</summary>
    internal const string KeepHumanCellsSql = $"""
        {HumanCellsSql}
        INSERT INTO doc.CellFormulaOverride
            (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
        SELECT f.PeriodKey, f.TableRowId, f.ColumnDefId, f.TableInstanceId, @reason, @user, @at, 1, f.BindingId
          FROM @found AS f
         WHERE f.Marked = 0;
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

        var rows = await db.Database
            .SqlQueryRaw<HumanCellCount>(CountHumanCellsSql, [CellsParameter(cells), AllVersionsParameter(), .. ScopeParameters(null, EntriesUnderCodesOfToday.None)])
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => (r.ColumnDefId, r.RowKey), r => r.Cells);
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<int, int>> KeepHumanCellsAsManualAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, string reason, int userId, DateTime at, CancellationToken ct)
        => KeepAsync(cells, null, EntriesUnderCodesOfToday.None, reason, userId, at, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, int>> KeepHumanCellsOfProjectAsync(
        int projectId, IReadOnlyCollection<ConvertedCellTarget> cells, string reason, int userId, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        var tables = cells.Select(c => c.TableDefId).Distinct().ToList();
        var document = await db.Documents.AsNoTracking().Where(d => d.ProjectId == projectId).MinAsync(d => (long?)d.Id, ct).ConfigureAwait(false);
        if (tables.Count == 0 || document is not { } documentId)
        {
            return new Dictionary<int, int>();
        }

        var today = (await db.ColumnDefs.AsNoTracking().Where(c => tables.Contains(c.TableDefId) && !c.IsDeleted)
                .Select(c => new { c.Id, c.Code, c.IsMonthColumn, c.MonthNumber }).ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(c => c.Id, c => new ColumnOfToday(c.Code, c.IsMonthColumn ? c.MonthNumber : null));
        var renamed = await new EntriesUnderCodesOfToday(db).OfTablesAsync(projectId, documentId, tables, today, ct).ConfigureAwait(false);
        // One command for all documents, as the other commands of the move: 60,000 typed cells take about a minute, the common limit.
        var previousTimeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(DocumentVersionMigrationStore.ApplyCommandTimeoutSeconds);
        try
        {
            return await KeepAsync(cells, projectId, renamed, reason, userId, at, ct).ConfigureAwait(false);
        }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
        }
    }

    private async Task<IReadOnlyDictionary<int, int>> KeepAsync(
        IReadOnlyCollection<ConvertedCellTarget> cells, int? projectId, string renamed, string reason, int userId, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (cells.Count == 0)
        {
            return new Dictionary<int, int>();
        }

        var rows = await db.Database
            .SqlQueryRaw<MarkedCount>(
                KeepHumanCellsSql,
                CellsParameter(cells),
                AllVersionsParameter(),
                new SqlParameter("@reason", SqlDbType.NVarChar, 1000) { Value = reason },
                new SqlParameter("@user", SqlDbType.Int) { Value = userId },
                new SqlParameter("@at", SqlDbType.DateTime2) { Value = at },
                ScopeParameters(projectId, renamed)[0],
                ScopeParameters(projectId, renamed)[1])
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.BindingId, r => r.Cells);
    }

    /// <summary>The setting that keeps the "months in columns" tables of every version once a year.</summary>
    private SqlParameter AllVersionsParameter()
        => new("@allVersions", SqlDbType.Bit) { Value = months?.AllVersions ?? false };

    private static SqlParameter[] ScopeParameters(int? projectId, string renamed) =>
    [
        new("@projectId", SqlDbType.Int) { Value = (object?)projectId ?? DBNull.Value },
        new("@renamed", SqlDbType.NVarChar, -1) { Value = renamed },
    ];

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
