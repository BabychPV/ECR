using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Moves the manual marks (<c>doc.CellFormulaOverride</c>) that were left at the opened month to the month the value is kept
/// in (year layout). Runs at every start; the second run finds nothing to move.
/// </summary>
/// <remarks>
/// Only where the owner's value is STILL manual. ⛔ Where the recalculation has already written the computed number over it, the
/// mark is not moved: it would freeze that number as if a person had typed it. Those marks stay as they are (nothing reads
/// them), and <c>tools/diagnostics/override-marks-lost-values.sql</c> lists them with the lost value for a person to decide.
/// No value is changed here, so an approved month keeps its numbers.
/// </remarks>
/// <param name="db">Context.</param>
/// <param name="logger">Start-up log; <c>null</c> - none.</param>
public sealed partial class OverrideMarkOwnerRepair(EcrDbContext db, ILogger? logger = null)
{
    /// <summary>Marks at a month that does not own their column, with the owner's cell. The diagnostics script has the same text.</summary>
    internal const string Misplaced = """
            SELECT o.PeriodKey AS OpenedPeriod, o.TableRowId AS OpenedRowId, o.ColumnDefId, o.Reason, o.SetByUserId, o.SetAt,
                   ow.PeriodKey AS OwnerPeriod, oi.Id AS OwnerInstanceId, orw.Id AS OwnerRowId,
                   i.DocumentId, i.TableDefId, r.RowKey, v.ValueNumeric, v.ValueString,
                   CAST(CASE WHEN v.IsCalculated = 0 AND v.IsEmpty = 0 THEN 1 ELSE 0 END AS bit) AS StillManual
              FROM doc.CellFormulaOverride AS o
              JOIN cfg.ColumnDef AS c ON c.Id = o.ColumnDefId AND c.DataType IN (6, 8) AND c.IsDeleted = 0
              JOIN cfg.TableDef AS t ON t.Id = c.TableDefId AND t.LayoutKind IN (0, 3) AND t.IsDeleted = 0
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
              JOIN cfg.TemplateVersion AS tv ON tv.Id = s.TemplateVersionId AND tv.Layout = 1
              JOIN doc.TableInstance AS i ON i.PeriodKey = o.PeriodKey AND i.Id = o.TableInstanceId AND i.SheetCopyId IS NULL
              JOIN doc.TableRow AS r ON r.PeriodKey = o.PeriodKey AND r.Id = o.TableRowId
              JOIN doc.Document AS d ON d.Id = i.DocumentId
              JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = 0
             CROSS APPLY (SELECT MIN(k.PeriodKey) AS PeriodKey
                            FROM doc.Period AS k
                           WHERE k.ProjectId = p.Id AND k.PeriodKey / 100 = o.PeriodKey / 100
                             AND (c.IsMonthColumn = 0 OR k.PeriodKey % 100 = c.MonthNumber)) AS ow
              LEFT JOIN doc.TableInstance AS oi ON oi.PeriodKey = ow.PeriodKey AND oi.DocumentId = i.DocumentId
                                               AND oi.TableDefId = i.TableDefId AND oi.SheetCopyId IS NULL
              LEFT JOIN doc.TableRow AS orw ON orw.PeriodKey = ow.PeriodKey AND orw.TableInstanceId = oi.Id
                                           AND orw.RowKey = r.RowKey AND orw.IsDeleted = 0
              LEFT JOIN doc.CellValue AS v ON v.PeriodKey = ow.PeriodKey AND v.TableRowId = orw.Id AND v.ColumnDefId = o.ColumnDefId
             WHERE o.SourceKind = 0 AND ow.PeriodKey IS NOT NULL AND ow.PeriodKey <> o.PeriodKey
               AND EXISTS (SELECT 1 FROM doc.Period AS k WHERE k.ProjectId = p.Id AND k.PeriodKey = o.PeriodKey)
        """;

    private const string Move = $"""
        SET XACT_ABORT, NOCOUNT ON;
        DECLARE @misplaced TABLE (
            OpenedPeriod int NOT NULL, OpenedRowId bigint NOT NULL, ColumnDefId int NOT NULL, Reason nvarchar(1000) NOT NULL,
            SetByUserId int NOT NULL, SetAt datetime2(3) NOT NULL, OwnerPeriod int NOT NULL, OwnerInstanceId bigint NULL,
            OwnerRowId bigint NULL, StillManual bit NOT NULL,
            PRIMARY KEY (OpenedPeriod, OpenedRowId, ColumnDefId));
        INSERT @misplaced
        SELECT m.OpenedPeriod, m.OpenedRowId, m.ColumnDefId, m.Reason, m.SetByUserId, m.SetAt, m.OwnerPeriod, m.OwnerInstanceId,
               m.OwnerRowId, m.StillManual
          FROM ({Misplaced}) AS m;
        SELECT @left = COUNT(*) FROM @misplaced WHERE StillManual = 0;
        SELECT @moved = COUNT(*) FROM @misplaced WHERE StillManual = 1;
        IF @moved > 0
        BEGIN
            BEGIN TRANSACTION;
            -- One cell may have been typed over from several months: the latest reason is the one of the value.
            INSERT INTO doc.CellFormulaOverride
                   (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt, SourceKind, BindingId)
            SELECT m.OwnerPeriod, m.OwnerRowId, m.ColumnDefId, m.OwnerInstanceId, m.Reason, m.SetByUserId, m.SetAt, 0, NULL
              FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY OwnerPeriod, OwnerRowId, ColumnDefId ORDER BY SetAt DESC, OpenedPeriod DESC) AS N
                      FROM @misplaced WHERE StillManual = 1) AS m
             WHERE m.N = 1
               AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS o WITH (UPDLOCK, HOLDLOCK)
                                WHERE o.PeriodKey = m.OwnerPeriod AND o.TableRowId = m.OwnerRowId AND o.ColumnDefId = m.ColumnDefId);
            DELETE o FROM doc.CellFormulaOverride AS o
              JOIN @misplaced AS m ON m.OpenedPeriod = o.PeriodKey AND m.OpenedRowId = o.TableRowId AND m.ColumnDefId = o.ColumnDefId
             WHERE m.StillManual = 1;
            COMMIT;
        END;
        """;

    /// <summary>Moves the marks. A failure is logged and does not stop the start: the next one repeats it.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Marks moved, and marks left because their value has been overwritten.</returns>
    public async Task<(int Moved, int Left)> RunAsync(CancellationToken ct)
    {
        try
        {
            var moved = new SqlParameter("@moved", SqlDbType.Int) { Direction = ParameterDirection.Output };
            var left = new SqlParameter("@left", SqlDbType.Int) { Direction = ParameterDirection.Output };
            await db.Database.ExecuteSqlRawAsync(Move, [moved, left], ct).ConfigureAwait(false);

            var result = ((int)moved.Value, (int)left.Value);
            if (logger is not null && result != (0, 0))
            {
                LogRepaired(logger, result.Item1, result.Item2);
            }

            return result;
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException)
        {
            if (logger is not null)
            {
                LogFailed(logger, ex.Message);
            }

            return (0, 0);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Manual marks moved to the month of their value: {Moved}. Manual values overwritten by the recalculation, to be checked by a person: {Left} (tools/diagnostics/override-marks-lost-values.sql).")]
    private static partial void LogRepaired(ILogger logger, int moved, int left);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Manual marks were not moved to the month of their value ({Error}); the next start repeats it.")]
    private static partial void LogFailed(ILogger logger, string error);
}
