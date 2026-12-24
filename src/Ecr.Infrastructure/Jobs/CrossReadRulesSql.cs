// src/Ecr.Infrastructure/Jobs/CrossReadRulesSql.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The statement <c>ecr:cross-read-rules</c> behind <c>CrossReadRulesAsync</c>: the dependencies of the formulas of template versions that
/// can cross months, each different one once.
/// </summary>
/// <remarks>
/// <para>
/// Only what the versions depend on is read. <c>cfg.ColumnDef</c> has the rows of all templates and no index with the month and the type,
/// so the ids are found first, through narrow indexes, and the rows then by ranges of ids: the columns of a template are written together
/// and lie together. As one query all columns of all templates were read two or three times (or, on a newer server, one row at a time).
/// </para>
/// <para>
/// A range may hold rows of others: deleted formulas and formulas of other versions, columns of other tables. While ranges are found they
/// only widen what is read; the last part takes the formulas of the versions alone, and joins columns by id and by table, every table that
/// is asked for being in the ranges whole. So the width of a range changes only what is read, never the answer: a wide one costs pages
/// where the ids are scattered, a narrow one costs a seek for each range.
/// <c>cfg.FormulaDef</c> has no index by table: it is read once.
/// </para>
/// <para>
/// The joins are written in their order and kind, because a range has no estimate the server could choose by. All ranges are in one table
/// variable: each one costs near 170 pages of the system tables of <c>tempdb</c>. The parts are statements of one batch; a version that a
/// document uses is published, so its formulas and columns do not change between them.
/// </para>
/// </remarks>
internal static class CrossReadRulesSql
{
    /// <summary>Ids in one range: some pages of a table, a few times the cost of the seek to them.</summary>
    private const int RangeWidth = 256;

    /// <summary>The dependencies of the given versions, each different one once.</summary>
    /// <param name="db">Context.</param>
    /// <param name="versionIds">Template versions.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<List<RecalculationJob.CrossReadDependency>> ReadAsync(EcrDbContext db, IReadOnlyCollection<int> versionIds, CancellationToken ct)
        => db.Database.SqlQuery<RecalculationJob.CrossReadDependency>(For(versionIds)).ToListAsync(ct);

    /// <summary>The statement; the versions go as one JSON parameter, so the text and the plan are the same for any number of them.</summary>
    private static FormattableString For(IReadOnlyCollection<int> versionIds)
    {
        const string Sql = """
            /* ecr:cross-read-rules */
            SET NOCOUNT ON;
            DECLARE @range TABLE (Kind char(1) NOT NULL, Lo int NOT NULL, Hi int NOT NULL);

            -- F: the formulas of the versions.
            INSERT INTO @range (Kind, Lo, Hi)
            SELECT 'F', MIN(f.Id), MAX(f.Id)
              FROM OPENJSON({0}) WITH (Id int '$') AS v
             INNER LOOP JOIN cfg.SheetDef AS sh WITH (FORCESEEK) ON sh.TemplateVersionId = v.Id
             INNER LOOP JOIN cfg.TableDef AS t WITH (FORCESEEK) ON t.SheetDefId = sh.Id
             INNER HASH JOIN cfg.FormulaDef AS f ON f.TableDefId = t.Id
             WHERE f.IsDeleted = 0
             GROUP BY f.Id / {1}
            OPTION (MAXDOP 1);

            -- N: the columns named by a dependency: only to learn their tables.
            INSERT INTO @range (Kind, Lo, Hi)
            SELECT 'N', MIN(d.ColumnDefId), MAX(d.ColumnDefId)
              FROM @range AS f
             INNER LOOP JOIN cfg.FormulaDependency AS d WITH (FORCESEEK (IX_FormulaDependency_Formula (FormulaDefId))) ON d.FormulaDefId BETWEEN f.Lo AND f.Hi
             WHERE f.Kind = 'F' AND d.ColumnDefId IS NOT NULL
             GROUP BY d.ColumnDefId / {1}
            OPTION (MAXDOP 1);

            -- C: all columns of the tables a dependency names, itself or by its column.
            INSERT INTO @range (Kind, Lo, Hi)
            SELECT 'C', MIN(c.Id), MAX(c.Id)
              FROM (SELECT d.TableDefId AS Id
                      FROM @range AS f
                     INNER LOOP JOIN cfg.FormulaDependency AS d WITH (FORCESEEK (IX_FormulaDependency_Formula (FormulaDefId))) ON d.FormulaDefId BETWEEN f.Lo AND f.Hi
                     WHERE f.Kind = 'F' AND d.TableDefId IS NOT NULL
                    UNION
                    SELECT c.TableDefId
                      FROM @range AS r
                     INNER LOOP JOIN cfg.ColumnDef AS c WITH (FORCESEEK) ON c.Id BETWEEN r.Lo AND r.Hi
                     WHERE r.Kind = 'N') AS t
             INNER LOOP JOIN cfg.ColumnDef AS c WITH (FORCESEEK (UQ_ColumnDef_ForFk (TableDefId))) ON c.TableDefId = t.Id
             GROUP BY c.Id / {1}
            OPTION (MAXDOP 1);

            SELECT DISTINCT d.Kind, d.Offset, c.Id AS [Column], ISNULL(c.IsMonthColumn, 0) AS MonthColumn, c.MonthNumber AS [Month],
                   CAST(IIF(rf.HasComputed = 1, 1, 0) AS bit) AS TableHasComputedMonths,
                   CAST(IIF(c.IsMonthColumn = 0 AND rc.TableDefId IS NOT NULL, 1, 0) AS bit) AS AnnualOfRoutedTable
              FROM (SELECT DISTINCT d.DependsOnKind AS Kind, d.PeriodOffset AS Offset, d.TableDefId, d.ColumnDefId
                      FROM (SELECT f.Id
                              FROM OPENJSON({0}) WITH (Id int '$') AS v
                             INNER LOOP JOIN cfg.SheetDef AS sh WITH (FORCESEEK) ON sh.TemplateVersionId = v.Id
                             INNER LOOP JOIN cfg.TableDef AS t WITH (FORCESEEK) ON t.SheetDefId = sh.Id
                             INNER HASH JOIN (SELECT f.Id, f.TableDefId
                                                FROM @range AS r
                                               INNER LOOP JOIN cfg.FormulaDef AS f WITH (FORCESEEK) ON f.Id BETWEEN r.Lo AND r.Hi
                                               WHERE r.Kind = 'F' AND f.IsDeleted = 0) AS f ON f.TableDefId = t.Id) AS f
                     INNER HASH JOIN (SELECT d.FormulaDefId, d.DependsOnKind, d.PeriodOffset, d.TableDefId, d.ColumnDefId
                                        FROM @range AS r
                                       INNER LOOP JOIN cfg.FormulaDependency AS d WITH (FORCESEEK (IX_FormulaDependency_Formula (FormulaDefId)))
                                          ON d.FormulaDefId BETWEEN r.Lo AND r.Hi
                                       WHERE r.Kind = 'F') AS d ON d.FormulaDefId = f.Id) AS d
              LEFT HASH JOIN (SELECT c.Id, c.TableDefId, c.DataType, c.IsMonthColumn, c.MonthNumber
                                FROM @range AS r
                               INNER LOOP JOIN cfg.ColumnDef AS c WITH (FORCESEEK) ON c.Id BETWEEN r.Lo AND r.Hi
                               WHERE r.Kind = 'C') AS c ON c.Id = d.ColumnDefId
              LEFT HASH JOIN (SELECT m.TableDefId, MAX(IIF(m.DataType IN ({2}, {3}), 1, 0)) AS HasComputed
                                FROM @range AS r
                               INNER LOOP JOIN cfg.ColumnDef AS m WITH (FORCESEEK) ON m.Id BETWEEN r.Lo AND r.Hi
                               WHERE r.Kind = 'C' AND m.IsDeleted = 0 AND m.IsMonthColumn = 1
                               GROUP BY m.TableDefId) AS rf ON rf.TableDefId = d.TableDefId
              LEFT HASH JOIN (SELECT m.TableDefId
                                FROM @range AS r
                               INNER LOOP JOIN cfg.ColumnDef AS m WITH (FORCESEEK) ON m.Id BETWEEN r.Lo AND r.Hi
                               WHERE r.Kind = 'C' AND m.IsDeleted = 0 AND m.IsMonthColumn = 1
                               GROUP BY m.TableDefId) AS rc ON rc.TableDefId = c.TableDefId
             WHERE (c.Id IS NULL OR c.DataType IN ({2}, {3}))
               AND (d.Offset <> 0 OR c.IsMonthColumn = 1 OR rc.TableDefId IS NOT NULL OR (c.Id IS NULL AND rf.HasComputed = 1))
            OPTION (MAXDOP 1);
            """;
        return FormattableStringFactory.Create(Sql, JsonSerializer.Serialize(versionIds), RangeWidth, (byte)CellDataType.Formula, (byte)CellDataType.Calculated);
    }
}
