// src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.WithoutFormula.cs
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Point 61: the numbers of formulas that the new version does not have (<see cref="ColumnsWithoutFormula"/>).</summary>
public sealed partial class DocumentVersionMigrationStore
{
    /// <summary>
    /// The columns, N is their place in the list; and the rows of each. Id is the column of the cells, CellTableDefId and SheetDefId are of its version: the
    /// numbers, their parts by permit and the approvals have been moved when they are taken, and before the move (@moved = 0) the approvals are those of the
    /// source. The tables of the months change version later, so theirs is always the table of the source column. @closed: closed for the document, also by the
    /// rule of its template alone.
    /// </summary>
    private const string WithoutFormulaColumnsSql = """
        DECLARE @column TABLE (N int NOT NULL PRIMARY KEY, SourceId int NOT NULL, Id int NOT NULL, TableDefId int NOT NULL,
                               CellTableDefId int NOT NULL, SheetDefId int NOT NULL, Mon int NOT NULL, OnceForYear bit NOT NULL, AllRows bit NOT NULL);
        INSERT INTO @column (N, SourceId, Id, TableDefId, CellTableDefId, SheetDefId, Mon, OnceForYear, AllRows)
        SELECT j.n, j.s, j.c, s.TableDefId, c.TableDefId, t.SheetDefId, j.m, j.o, j.a
          FROM OPENJSON(@columns) WITH (n int, s int, c int, m int, o bit, a bit) AS j
          JOIN cfg.ColumnDef AS s ON s.Id = j.s
          JOIN cfg.ColumnDef AS c ON c.Id = j.c
          JOIN cfg.TableDef AS t ON t.Id = CASE WHEN @moved = 1 THEN c.TableDefId ELSE s.TableDefId END;
        DECLARE @row TABLE (N int NOT NULL, RowKey nvarchar(100) NOT NULL, PRIMARY KEY (N, RowKey));
        INSERT INTO @row (N, RowKey) SELECT r.n, r.k FROM OPENJSON(@rows) WITH (n int, k nvarchar(100)) AS r;
        DECLARE @closed TABLE (DocumentId bigint NOT NULL, PeriodKey int NOT NULL, PRIMARY KEY (DocumentId, PeriodKey));
        INSERT INTO @closed (DocumentId, PeriodKey) SELECT x.d, x.p FROM OPENJSON(@closedMonths) WITH (d bigint, p int) AS x;
        """;

    /// <summary>
    /// The numbers: calculated, not typed by a person. Held: a submitted, approved or closed month keeps its own; a number that a year sheet keeps once is shown
    /// in all months, so one such month of the year keeps it. The same text before the move, for the preview, after it, and for a calculation of one month of one
    /// document (@documentId).
    /// </summary>
    /// <remarks>
    /// ⛔ The marks (<c>doc.CellFormulaOverride</c>) are sought by the whole key of the cell: left to choose, the server went through all marks of the month for
    /// each cell while they were few. The name of the index alone is not enough: it then seeks the partition only.
    /// </remarks>
    private const string WithoutFormulaNumbersSql = """
          FROM doc.Document AS d
          JOIN doc.TableInstance AS i ON i.DocumentId = d.Id AND i.PeriodKey >= @fromPeriodKey AND i.PeriodKey <= @toPeriodKey
          JOIN @column AS k ON k.TableDefId = i.TableDefId AND (k.Mon = 0 OR k.Mon = i.PeriodKey % 100)
          JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
          JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = k.Id
         CROSS APPLY (SELECT CAST(CASE
               WHEN @approvals = 1 AND EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                             WHERE a.DocumentId = i.DocumentId AND a.SheetDefId = k.SheetDefId AND a.Status IN (1, 2)
                               AND (a.SheetCopyId = i.SheetCopyId OR (a.SheetCopyId IS NULL AND i.SheetCopyId IS NULL))
                               AND (a.PeriodKey = i.PeriodKey OR (k.OnceForYear = 1 AND a.PeriodKey / 100 = i.PeriodKey / 100)))
                 OR EXISTS (SELECT 1 FROM @closed AS p
                             WHERE p.DocumentId = d.Id
                               AND (p.PeriodKey = i.PeriodKey OR (k.OnceForYear = 1 AND p.PeriodKey / 100 = i.PeriodKey / 100)))
               THEN 1 ELSE 0 END AS bit) AS Held) AS h
         WHERE (@documentId IS NULL OR d.Id = @documentId) AND (@projectId IS NULL OR d.ProjectId = @projectId) AND v.IsCalculated = 1
           AND (@templateId IS NULL OR d.TemplateId = @templateId OR (d.TemplateId IS NULL AND @isPrimary = 1))
           AND k.AllRows = CASE WHEN EXISTS (SELECT 1 FROM @row AS f WHERE f.N = k.N AND f.RowKey = r.RowKey) THEN 0 ELSE 1 END
           AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS o WITH (FORCESEEK (PK_CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId)))
                            WHERE o.PeriodKey = v.PeriodKey AND o.TableRowId = v.TableRowId AND o.ColumnDefId = v.ColumnDefId)
        """;

    /// <summary>
    /// The parts by permit of the cells in @gone. F308: they may lie under a month that is no period of the project (<c>rpt.fn_PeriodOfParts</c>). Parts that divide
    /// the numbers of several periods go with the last of them: another one may be approved.
    /// </summary>
    private const string ForgetPermitPartsSql = """
        DELETE p
          FROM @gone AS g
          JOIN doc.CellPermitPart AS p
            ON p.PeriodKey BETWEEN g.PeriodKey / 100 * 100 AND g.PeriodKey / 100 * 100 + 99
               AND p.DocumentId = g.DocumentId AND p.TableDefId = g.TableDefId AND p.RowKey = g.RowKey
               AND p.ColumnDefId = g.ColumnDefId AND (p.SheetCopyId = g.SheetCopyId OR (p.SheetCopyId IS NULL AND g.SheetCopyId IS NULL))
         CROSS APPLY rpt.fn_PeriodOfParts(p.PeriodKey, p.DocumentId, p.SheetCopyId, p.ColumnDefId) AS h
         WHERE (h.IsShared = 0 AND h.PeriodKey = g.PeriodKey)
            OR (h.IsShared = 1 AND NOT EXISTS (
                   SELECT 1
                     FROM doc.TableInstance AS i
                     JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = g.RowKey AND r.IsDeleted = 0
                     JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = g.ColumnDefId AND v.IsEmpty = 0
                    WHERE i.DocumentId = g.DocumentId AND i.PeriodKey BETWEEN g.PeriodKey / 100 * 100 AND g.PeriodKey / 100 * 100 + 99
                      AND i.PeriodKey <> g.PeriodKey AND (i.SheetCopyId = g.SheetCopyId OR (i.SheetCopyId IS NULL AND g.SheetCopyId IS NULL))))
        OPTION (RECOMPILE);
        """;

    /// <summary>The same for the cells a calculation of a month has emptied.</summary>
    internal const string ForgetPermitPartsOfMonthSql = """
        DECLARE @gone TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, DocumentId bigint NOT NULL,
                             TableDefId int NOT NULL, SheetCopyId bigint NULL, RowKey nvarchar(100) NOT NULL,
                             PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId));
        INSERT INTO @gone (PeriodKey, TableRowId, ColumnDefId, DocumentId, TableDefId, SheetCopyId, RowKey)
        SELECT r.PeriodKey, r.Id, j.c, i.DocumentId, i.TableDefId, i.SheetCopyId, r.RowKey
          FROM OPENJSON(@cells) WITH (r bigint, c int) AS j
          JOIN doc.TableRow AS r ON r.PeriodKey = @periodKey AND r.Id = j.r
          JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
        OPTION (RECOMPILE);

        """ + ForgetPermitPartsSql;

    /// <summary>One portion of the numbers, with the parts by permit that divided them.</summary>
    internal const string TakeNumbersWithoutFormulaSql = WithoutFormulaColumnsSql + """

        DECLARE @gone TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, DocumentId bigint NOT NULL,
                             TableDefId int NOT NULL, SheetCopyId bigint NULL, RowKey nvarchar(100) NOT NULL, ValueNumeric decimal(34, 16) NULL,
                             ValueString nvarchar(max) NULL, PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId));
        INSERT INTO @gone (PeriodKey, TableRowId, ColumnDefId, DocumentId, TableDefId, SheetCopyId, RowKey, ValueNumeric, ValueString)
        SELECT TOP (@batch) v.PeriodKey, v.TableRowId, v.ColumnDefId, i.DocumentId, k.CellTableDefId, i.SheetCopyId, r.RowKey, v.ValueNumeric, v.ValueString

        """ + WithoutFormulaNumbersSql + """

           AND h.Held = 0
        OPTION (RECOMPILE);
        DELETE v
          FROM @gone AS g
          JOIN doc.CellValue AS v ON v.PeriodKey = g.PeriodKey AND v.TableRowId = g.TableRowId AND v.ColumnDefId = g.ColumnDefId
        OPTION (RECOMPILE);

        """ + ForgetPermitPartsSql + """

        SELECT PeriodKey, TableRowId, ColumnDefId, DocumentId, RowKey, ValueNumeric, ValueString FROM @gone;
        """;

    /// <summary>How many a person sees now, by column of the source version and month. A cell stands in one of the columns the list names for it.</summary>
    internal const string CountNumbersWithoutFormulaSql = WithoutFormulaColumnsSql + """

        SELECT k.SourceId AS SourceColumnDefId, i.PeriodKey, h.Held, COUNT_BIG(*) AS Numbers

        """ + WithoutFormulaNumbersSql + """

           AND r.IsDeleted = 0 AND v.IsEmpty = 0
         GROUP BY k.SourceId, i.PeriodKey, h.Held
        OPTION (RECOMPILE);
        """;

    /// <summary>Those of one month of a document that hold something.</summary>
    internal const string ReadNumbersWithoutFormulaSql = WithoutFormulaColumnsSql + """

        SELECT v.PeriodKey, v.TableRowId, v.ColumnDefId, i.DocumentId, r.RowKey, v.ValueNumeric, v.ValueString

        """ + WithoutFormulaNumbersSql + """

           AND h.Held = 0 AND r.IsDeleted = 0 AND v.IsEmpty = 0
        OPTION (RECOMPILE);
        """;

    /// <summary>
    /// The sheets that hold such a number in one of the opened months, or for a number of the year in the first month of it, when no month holds it any longer. The
    /// period is locked meanwhile, so no other month is read, and a table is left at its first number.
    /// </summary>
    internal const string SheetsWithoutFormulaSql = WithoutFormulaColumnsSql + """

        DECLARE @asked TABLE (PeriodKey int NOT NULL PRIMARY KEY, IsOpened bit NOT NULL);
        INSERT INTO @asked (PeriodKey, IsOpened) SELECT j.p, j.o FROM OPENJSON(@askedMonths) WITH (p int, o bit) AS j;
        SELECT DISTINCT t.DocumentId, t.PeriodKey, q.SheetDefId, q.OnceForYear
          FROM @asked AS n
          JOIN doc.TableInstance AS t ON t.PeriodKey = n.PeriodKey
          JOIN doc.Document AS o ON o.Id = t.DocumentId AND o.ProjectId = @projectId AND (@documentId IS NULL OR o.Id = @documentId)
          JOIN @column AS q ON q.TableDefId = t.TableDefId AND (n.IsOpened = 1 OR q.OnceForYear = 1)
         CROSS APPLY (SELECT TOP (1) 1 AS Found

        """ + WithoutFormulaNumbersSql + """

           AND h.Held = 0 AND r.IsDeleted = 0 AND v.IsEmpty = 0
           AND i.PeriodKey = t.PeriodKey AND i.Id = t.Id AND d.Id = t.DocumentId AND k.N = q.N) AS x
        OPTION (RECOMPILE);
        """;

    /// <summary>Whether months that were opened again have something to empty (<see cref="SheetsWithoutFormulaSql"/>).</summary>
    internal static async Task<IReadOnlyList<SheetWithoutFormula>> SheetsWithoutFormulaAsync(
        EcrDbContext db, int projectId, long? documentId, IReadOnlyCollection<int> opened, IReadOnlyCollection<int> asked, bool approvals,
        IReadOnlyList<ColumnWithoutFormula> columns,
        IReadOnlyCollection<CalculationTarget> closed, CancellationToken ct)
        => await db.Database
            .SqlQueryRaw<SheetWithoutFormula>(
                SheetsWithoutFormulaSql,
                [
                    .. ColumnParameters([.. columns.Select(c => (c, c.TargetColumnDefId))], closed, moved: true),
                    new SqlParameter("@approvals", approvals),
                    new SqlParameter("@documentId", System.Data.SqlDbType.BigInt) { Value = (object?)documentId ?? DBNull.Value },
                    new SqlParameter("@projectId", projectId),
                    new SqlParameter("@fromPeriodKey", asked.Min()),
                    new SqlParameter("@toPeriodKey", asked.Max()),
                    new SqlParameter("@templateId", System.Data.SqlDbType.Int) { Value = DBNull.Value },
                    new SqlParameter("@isPrimary", false),
                    new SqlParameter("@askedMonths", System.Data.SqlDbType.NVarChar, -1)
                    {
                        Value = JsonSerializer.Serialize(asked.Select(p => new { p, o = opened.Contains(p) })),
                    },
                ])
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>A sheet of a month that holds a number nothing gives any more.</summary>
    internal sealed record SheetWithoutFormula(long DocumentId, int PeriodKey, int SheetDefId, bool OnceForYear);

    /// <inheritdoc />
    public Task<ColumnFillers> ReadFillersAsync(IReadOnlyCollection<int> columnDefIds, CancellationToken ct) => FillersAsync(db, columnDefIds, ct);

    /// <summary><see cref="ReadFillersAsync"/>, also for a calculation.</summary>
    internal static async Task<ColumnFillers> FillersAsync(EcrDbContext db, IReadOnlyCollection<int> columnDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        if (columnDefIds.Count == 0)
        {
            return ColumnFillers.None;
        }

        // As one parameter: a version may have thousands of columns.
        var ids = JsonSerializer.Serialize(columnDefIds.Distinct());
        var bound = await db.Database.SqlQuery<int>(
                $"""
                SELECT DISTINCT b.ColumnDefId AS Value
                  FROM OPENJSON({ids}) AS j JOIN cfg.CalculationBinding AS b ON b.ColumnDefId = CAST(j.[value] AS int) AND b.IsActive = 1
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var rollups = await db.Database.SqlQuery<RollupInto>(
                $"""
                SELECT c.Id AS ColumnDefId, c.Code, r.MapJson
                  FROM OPENJSON({ids}) AS j
                  JOIN cfg.ColumnDef AS c ON c.Id = CAST(j.[value] AS int)
                  JOIN cfg.TableRelationDef AS r ON r.TargetTableDefId = c.TableDefId AND r.IsActive = 1 AND r.RelationKind = {(byte)TableRelationKind.Rollup}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var targets = rollups.Select(r => r.MapJson ?? string.Empty).Distinct(StringComparer.Ordinal).ToDictionary(
            m => m, m => RelationSpecParser.ParseRollup(m) is { IsOk: true, Value: { } spec } ? spec.TargetColumn : null, StringComparer.Ordinal);
        return new ColumnFillers(
            rollups.Where(r => string.Equals(targets[r.MapJson ?? string.Empty], r.Code, StringComparison.Ordinal)).Select(r => r.ColumnDefId).ToHashSet(),
            bound.ToHashSet());
    }

    /// <summary>The numbers of one month of a document that nothing gives any more; the month is not closed.</summary>
    internal static async Task<IReadOnlyList<NumberWithoutFormula>> NumbersWithoutFormulaOfMonthAsync(
        EcrDbContext db, long documentId, int periodKey, bool approvals, IReadOnlyList<ColumnWithoutFormula> columns, CancellationToken ct)
        => await db.Database
            .SqlQueryRaw<NumberWithoutFormula>(
                ReadNumbersWithoutFormulaSql,
                [
                    .. ColumnParameters([.. columns.Select(c => (c, c.TargetColumnDefId))], closed: [], moved: true),
                    new SqlParameter("@approvals", approvals),
                    new SqlParameter("@documentId", documentId),
                    new SqlParameter("@projectId", System.Data.SqlDbType.Int) { Value = DBNull.Value },
                    new SqlParameter("@fromPeriodKey", periodKey),
                    new SqlParameter("@toPeriodKey", periodKey),
                    new SqlParameter("@templateId", System.Data.SqlDbType.Int) { Value = DBNull.Value },
                    new SqlParameter("@isPrimary", false),
                ])
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>The parts by permit of the cells a calculation has emptied.</summary>
    internal static Task<int> ForgetPermitPartsAsync(EcrDbContext db, int periodKey, IReadOnlyCollection<CellAddress> cells, CancellationToken ct)
        => cells.Count == 0
            ? Task.FromResult(0)
            : db.Database.ExecuteSqlRawAsync(
                ForgetPermitPartsOfMonthSql,
                [
                    new SqlParameter("@periodKey", periodKey),
                    new SqlParameter("@cells", System.Data.SqlDbType.NVarChar, -1)
                    {
                        Value = JsonSerializer.Serialize(cells.Select(c => new { r = c.TableRowId, c = c.ColumnDefId })),
                    },
                ],
                ct);

    private sealed record RollupInto(int ColumnDefId, string Code, string? MapJson);

    /// <inheritdoc />
    public async Task<IReadOnlyList<NumberWithoutFormula>> TakeNumbersWithoutFormulaAsync(
        int projectId, int fromPeriodKey, IReadOnlyList<ColumnWithoutFormula> columns, IReadOnlyCollection<CalculationTarget> closed, int batch,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columns);
        using var timeout = ExtendTimeout();
        return await db.Database
            .SqlQueryRaw<NumberWithoutFormula>(
                TakeNumbersWithoutFormulaSql,
                [
                    .. WithoutFormulaParameters(projectId, fromPeriodKey, [.. columns.Select(c => (c, c.TargetColumnDefId))], closed, moved: true),
                    new SqlParameter("@batch", batch),
                ])
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NumbersWithoutFormulaCount>> CountNumbersWithoutFormulaAsync(
        int projectId, int fromPeriodKey, IReadOnlyList<ColumnWithoutFormula> columns, IReadOnlyCollection<CalculationTarget> closed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columns);

        // After a move that was stopped a part of the numbers stands in the new columns already.
        List<(ColumnWithoutFormula Column, int Id)> places =
        [
            .. columns.Select(c => (c, c.TargetColumnDefId)),
            .. columns.Where(c => c.SourceColumnDefId != c.TargetColumnDefId).Select(c => (c, c.SourceColumnDefId)),
        ];
        using var timeout = ExtendTimeout();
        return await db.Database
            .SqlQueryRaw<NumbersWithoutFormulaCount>(
                CountNumbersWithoutFormulaSql,
                WithoutFormulaParameters(projectId, fromPeriodKey, places, closed, moved: false))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    private object[] WithoutFormulaParameters(
        int projectId, int fromPeriodKey, IReadOnlyList<(ColumnWithoutFormula Column, int Id)> columns, IReadOnlyCollection<CalculationTarget> closed, bool moved)
        =>
        [
            .. ColumnParameters(columns, closed, moved),
            new SqlParameter("@approvals", true),
            new SqlParameter("@documentId", System.Data.SqlDbType.BigInt) { Value = DBNull.Value },
            new SqlParameter("@projectId", projectId),
            new SqlParameter("@fromPeriodKey", fromPeriodKey),
            new SqlParameter("@toPeriodKey", int.MaxValue),
            TemplateParameter(),
            PrimaryParameter(),
        ];

    /// <summary>After the move a column of a month holds that month alone, so the month is asked only before it.</summary>
    private static object[] ColumnParameters(
        IReadOnlyList<(ColumnWithoutFormula Column, int Id)> columns, IReadOnlyCollection<CalculationTarget> closed, bool moved)
        =>
        [
            new SqlParameter("@columns", System.Data.SqlDbType.NVarChar, -1)
            {
                Value = JsonSerializer.Serialize(
                    columns.Select((c, n) => new
                    {
                        n, s = c.Column.SourceColumnDefId, c = c.Id, m = moved ? 0 : c.Column.Month, o = c.Column.OnceForYear, a = c.Column.AllRows,
                    })),
            },
            new SqlParameter("@rows", System.Data.SqlDbType.NVarChar, -1)
            {
                Value = JsonSerializer.Serialize(columns.SelectMany((c, n) => c.Column.Rows.Select(k => new { n, k }))),
            },
            new SqlParameter("@closedMonths", System.Data.SqlDbType.NVarChar, -1)
            {
                Value = JsonSerializer.Serialize(closed.Select(t => new { d = t.DocumentId, p = t.PeriodKey.Value })),
            },
            new SqlParameter("@moved", moved),
        ];
}
