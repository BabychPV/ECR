using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Moves the manual marks (<c>doc.CellFormulaOverride</c>) that were left at the opened month to the month the value is kept
/// in (year layout). The second run finds nothing to move.
/// </summary>
/// <remarks>
/// <para>
/// Before the first job that could meet such a mark, in every process that runs jobs: the start of the application, the start
/// of a worker (the two start side by side), and the return of a year from the archive, before its project is opened.
/// </para>
/// <para>
/// ⛔ Only where the owner's value is STILL manual, and that is asked again under the locks a recalculation takes in the same
/// order: first the owner's mark (a range lock on the missing key), then the cell. A recalculation in flight either commits
/// first, and its number is seen here as computed, or waits and then finds the mark. A mark put next to a computed number
/// would freeze that number as if a person had typed it.
/// </para>
/// <para>
/// Marks whose value has been overwritten stay as they are (nothing reads them);
/// <c>tools/diagnostics/override-marks-lost-values.sql</c> lists them with the lost value for a person to decide. No value is
/// changed here, so an approved month keeps its numbers.
/// </para>
/// </remarks>
/// <param name="db">Context.</param>
/// <param name="logger">Log; <c>null</c> - none.</param>
public sealed partial class OverrideMarkOwnerRepair(EcrDbContext db, ILogger? logger = null)
{
    /// <summary>Marks at a month that does not own their column, with the owner's cell. The diagnostics script asks the same.</summary>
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
        SELECT @moved = COUNT(*) FROM @misplaced WHERE StillManual = 1;
        IF @moved > 0
        BEGIN
            DECLARE @locked int;
            BEGIN TRANSACTION;
            SELECT @locked = COUNT(*)
              FROM @misplaced AS m
              INNER LOOP JOIN doc.CellFormulaOverride AS o WITH (UPDLOCK, HOLDLOCK)
                 ON o.PeriodKey = m.OwnerPeriod AND o.TableRowId = m.OwnerRowId AND o.ColumnDefId = m.ColumnDefId
             WHERE m.StillManual = 1;
            UPDATE m SET StillManual = CASE WHEN v.IsCalculated = 0 AND v.IsEmpty = 0 THEN 1 ELSE 0 END
              FROM @misplaced AS m
              LEFT LOOP JOIN doc.CellValue AS v WITH (UPDLOCK, HOLDLOCK)
                ON v.PeriodKey = m.OwnerPeriod AND v.TableRowId = m.OwnerRowId AND v.ColumnDefId = m.ColumnDefId
             WHERE m.StillManual = 1;
            SELECT @moved = COUNT(*) FROM @misplaced WHERE StillManual = 1;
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
        SELECT @left = COUNT(*) FROM @misplaced WHERE StillManual = 0;
        """;

    /// <summary>What is still to move, for the log; every line carries the whole number.</summary>
    private const string Waiting = $"SELECT TOP (@shown) DocumentId, RowKey, ColumnDefId, OwnerPeriod, OpenedPeriod, COUNT(*) OVER () AS Total FROM ({Misplaced}) AS m WHERE StillManual = 1 ORDER BY DocumentId, OwnerPeriod, RowKey, ColumnDefId";

    private const string WaitingCount = $"SELECT COUNT(*) AS Value FROM ({Misplaced}) AS m WHERE StillManual = 1";

    /// <summary>How many cells the log names; the rest is a number.</summary>
    internal int ShownMarks { get; init; } = 20;

    /// <summary>Pauses between the attempts: a deadlock or a busy table passes, a longer trouble is for a person.</summary>
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(9)];

    /// <summary>Tests only: runs after the first reading, before the locks (a recalculation that writes in between).</summary>
    internal string BeforeLocks { get; init; } = string.Empty;

    /// <summary>Tests only: replaces the pauses between the attempts.</summary>
    internal IReadOnlyList<TimeSpan> AttemptPauses { get; init; } = Pauses;

    /// <summary>Moves the marks, one command when there is nothing to move; an error is thrown after the last attempt.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Marks moved, and marks left because their value is a computed one.</returns>
    public async Task<(int Moved, int Left)> MoveAsync(CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var moved = new SqlParameter("@moved", SqlDbType.Int) { Direction = ParameterDirection.Output };
                var left = new SqlParameter("@left", SqlDbType.Int) { Direction = ParameterDirection.Output };
                await db.Database.ExecuteSqlRawAsync(
                        BeforeLocks.Length == 0 ? Move : Move.Replace("BEGIN TRANSACTION;", BeforeLocks + "BEGIN TRANSACTION;", StringComparison.Ordinal),
                        [moved, left], ct)
                    .ConfigureAwait(false);

                var result = ((int)moved.Value, (int)left.Value);
                if (logger is not null && result != (0, 0))
                {
                    LogRepaired(logger, result.Item1, result.Item2);
                }

                return result;
            }
            catch (Exception ex) when (IsDatabase(ex) && attempt < AttemptPauses.Count)
            {
                await Task.Delay(AttemptPauses[attempt], ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The same for a start: a failure is logged with the marks and does not stop the start.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>null</c> - done; otherwise the error.</returns>
    public async Task<string?> TryMoveAsync(CancellationToken ct)
    {
        try
        {
            await MoveAsync(ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (IsDatabase(ex))
        {
            if (logger is not null)
            {
                LogFailed(logger, ex.Message, await WaitingTextAsync(ct).ConfigureAwait(false));
            }

            return ex.Message;
        }
    }

    /// <summary>How many marks still wait to be moved.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<int> CountWaitingAsync(CancellationToken ct) => db.Database.SqlQueryRaw<int>(WaitingCount).SingleAsync(ct);

    private async Task<string> WaitingTextAsync(CancellationToken ct)
    {
        try
        {
            var marks = await db.Database.SqlQueryRaw<WaitingMark>(Waiting, new SqlParameter("@shown", ShownMarks))
                .ToListAsync(ct).ConfigureAwait(false);
            var text = string.Join("; ", marks.Select(m =>
                $"document {m.DocumentId}, row {m.RowKey}, column {m.ColumnDefId}, month {m.OwnerPeriod} (typed in {m.OpenedPeriod})"));
            return marks.Count > 0 && marks[0].Total > marks.Count ? $"{text}; {marks.Count} of {marks[0].Total} shown" : text;
        }
        catch (Exception ex) when (IsDatabase(ex))
        {
            return "could not be read";
        }
    }

    private static bool IsDatabase(Exception ex)
        => ex is System.Data.Common.DbException or Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException;

    private sealed record WaitingMark(long DocumentId, string RowKey, int ColumnDefId, int OwnerPeriod, int OpenedPeriod, int Total);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Manual marks moved to the month of their value: {Moved}. Marks whose value is a computed one, to be checked by a person: {Left} (tools/diagnostics/override-marks-lost-values.sql).")]
    private static partial void LogRepaired(ILogger logger, int moved, int left);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Manual marks were NOT moved to the month of their value ({Error}): recalculation waits, or it would overwrite these manual values: {Marks}. Remove the cause; the move is repeated before every recalculation, and none runs until it is done.")]
    private static partial void LogFailed(ILogger logger, string error, string marks);
}
