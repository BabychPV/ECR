using System.Data;
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Persistence;

/// <summary>B85 (tail of B13): bulk write of run results through <see cref="SqlBulkCopy"/>.</summary>
/// <remarks>
/// ⛔ The semantics are the same as in the EF path <see cref="WriteResultsAsync"/>: the same rows (the same entity
/// constructor, the same Ids from <c>calc.CalculationResultSeq</c> in the same order), the same transaction (the EF transaction
/// of the context - <c>SqlBulkCopy</c> runs inside it, not alongside), the same constraints (<c>CheckConstraints</c>: FKs to the run,
/// version and unit are checked, keys stay trusted). There are no triggers or audit on <c>calc.CalculationResult</c>;
/// the displacement of the previous run (<see cref="SwitchCurrentRunAsync"/>) does not depend on the insert method.
/// <para>
/// ⚠ Without <c>TableLock</c> (unlike <see cref="BulkCellLoader"/>): orchestrator branches write the results of the same
/// period in parallel, and a table X lock on the clustered index would serialize them.
/// </para>
/// <para>
/// ⚠ Only in a transaction: outside one the rows would land separately from the trace written by the next <c>SaveChanges</c>.
/// Without a transaction (or not SQL Server) - the EF path, as before B85. <c>CalculationOutputWriter</c> opens a transaction itself for a
/// chunk above <see cref="ICalculationResultStore.BulkWriteThreshold"/>.
/// </para>
/// </remarks>
public sealed partial class CalculationResultStore
{
    /// <summary>
    /// ✎ L1b / D1: rows per <c>insert bulk</c> statement (<see cref="SqlBulkCopy.BatchSize"/>) - in the same transaction.
    /// </summary>
    /// <remarks>
    /// ⛔ Indexes of <c>calc.CalculationResult</c> take only row locks (<c>ALLOW_PAGE_LOCKS = OFF</c>,
    /// <c>07-partition-tables.sql</c>, migration <c>L1bCalcRowLocksOnly</c>): page X locks at branch range boundaries
    /// caused deadlocks between simultaneous writes of the same period (Land stand, 1205). A row lock is one per key of
    /// each index, and a statement from 5000 locks per object tries escalation to X on the whole table, which would serialize the branches.
    /// A batch below the threshold keeps every statement out of it; the transaction and the atomicity of the methodology are the same.
    /// </remarks>
    internal const int BulkCopyBatchRows = 2_000;

    /// <summary>Ids of the results of the last bulk write (the rows are not in the tracker) - for binding the trace steps.</summary>
    private BulkPendingResults? bulkPending;

    private sealed record BulkPendingResults(
        long RunId, Dictionary<(long, long?, string?, int, string, long?), long> Ids);

    /// <summary>Columns of <c>calc.CalculationResult</c>; mapping by names only (see <see cref="BulkCellLoader"/>).</summary>
    private static readonly (string Name, Type Type)[] BulkColumns =
    [
        ("PeriodKey", typeof(int)),
        ("Id", typeof(long)),
        ("CalculationRunId", typeof(long)),
        ("MethodologyVersionId", typeof(int)),
        ("DocumentId", typeof(long)),
        ("SourceRowKey", typeof(string)),
        ("OutputCode", typeof(string)),
        ("Value", typeof(decimal)),
        ("UnitId", typeof(int)),

        // ⛔ Physically int (EF: HasConversion<int?>), like ValueRegistryEntryId in BulkCellLoader.
        ("SubstanceEntryId", typeof(int)),
        ("Kind", typeof(byte)),
        ("TableInstanceId", typeof(long)),

        // ✎ integ-calc-subject: result owner without a document (CK_CRes_Owner).
        ("CalcSubjectId", typeof(int)),
    ];

    private bool UseBulk(int count, int? threshold)
        => count > (threshold ?? ICalculationResultStore.BulkWriteThreshold)
           && db.Database.IsSqlServer()
           && db.Database.CurrentTransaction is not null;

    private async Task BulkInsertResultsAsync(long calculationRunId, List<CalculationResult> rows, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        using var table = new DataTable();
        foreach (var (name, type) in BulkColumns)
        {
            table.Columns.Add(name, type);
        }

        var ids = new Dictionary<(long, long?, string?, int, string, long?), long>(rows.Count);
        foreach (var r in rows)
        {
            table.Rows.Add(
                r.PeriodKey,
                r.Id,
                r.CalculationRunId,
                r.MethodologyVersionId,
                (object?)r.DocumentId ?? DBNull.Value,
                (object?)r.SourceRowKey ?? DBNull.Value,
                r.OutputCode,
                r.Value,
                r.UnitId,
                (object?)(int?)r.SubstanceEntryId ?? DBNull.Value,
                (byte)r.Kind,
                (object?)r.TableInstanceId ?? DBNull.Value,
                (object?)r.CalcSubjectId ?? DBNull.Value);

            ids.TryAdd(
                (r.DocumentId ?? 0, r.TableInstanceId, r.SourceRowKey, r.MethodologyVersionId,
                 r.OutputCode.ToUpperInvariant(), r.SubstanceEntryId),
                r.Id);
        }

        var connection = (SqlConnection)db.Database.GetDbConnection();
        var transaction = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        using var copy = new SqlBulkCopy(connection, SqlBulkCopyOptions.CheckConstraints, transaction)
        {
            DestinationTableName = "calc.CalculationResult",
            BulkCopyTimeout = db.Database.GetCommandTimeout() ?? 30,
            BatchSize = BulkCopyBatchRows,
        };

        foreach (var (name, _) in BulkColumns)
        {
            copy.ColumnMappings.Add(name, name);
        }

        await copy.WriteToServerAsync(table, ct).ConfigureAwait(false);
        bulkPending = new BulkPendingResults(calculationRunId, ids);

        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        LogBulkWritten(logger ?? NullLogger<CalculationResultStore>.Instance, calculationRunId, rows.Count, elapsedMs);
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "B85: прогін {RunId} — {Rows} результатів записано SqlBulkCopy за {ElapsedMs} мс.")]
    private static partial void LogBulkWritten(ILogger logger, long runId, int rows, double elapsedMs);

    /// <summary>
    /// ✎ D-565 (PERF-03): columns of <c>calc.CalculationStep</c> for the bulk write; mapping by names only.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>TraceJson</c> (uncompressed step text before D-565) is not written - it stays <c>NULL</c>; the detail goes
    /// compressed in <c>TraceJsonGz</c> (<see cref="TraceJsonCompression"/>), and the reader takes it transparently
    /// (<see cref="CalculationStep.TraceJson"/>).
    /// </remarks>
    private static readonly (string Name, Type Type)[] StepBulkColumns =
    [
        ("PeriodKey", typeof(int)),
        ("Id", typeof(long)),
        ("CalculationRunId", typeof(long)),
        ("ResultId", typeof(long)),
        ("StepOrder", typeof(int)),
        ("StepCode", typeof(string)),
        ("Expression", typeof(string)),
        ("Value", typeof(decimal)),
        ("TraceJsonGz", typeof(byte[])),
        ("MaskedZero", typeof(byte)),
        ("DocumentId", typeof(long)),
        ("SourceRowKey", typeof(string)),

        // ⛔ Physically int (EF: HasConversion<int?>), as in the result.
        ("SubstanceEntryId", typeof(int)),
        ("TableInstanceId", typeof(long)),
    ];

    /// <summary>Steps in bulk: SQL Server, the writer's transaction and more than <c>stepBulkThreshold</c> steps (default - any number).</summary>
    private bool UseStepBulk(int count)
        => count > (stepBulkThreshold ?? 0)
           && db.Database.IsSqlServer()
           && db.Database.CurrentTransaction is not null;

    /// <summary>
    /// ✎ D-565 (PERF-03): trace steps with one <see cref="SqlBulkCopy"/> in the writer's transaction - instead of EF batches of
    /// MERGE (~715 server round trips per run on the Land stand, audit query 2511).
    /// </summary>
    /// <remarks>
    /// ⛔ The same rows as the EF path (<see cref="WriteStepsAsync"/>): the same Ids from the range, step address, binding to the
    /// result (<see cref="ResultIdOf"/>), trimmed expression (<see cref="CalculationStep.TrimExpression"/>), address
    /// check (a row/substance without a document is a refusal, as in <see cref="CalculationStep.SetAddress"/>), FK to the run
    /// (<c>CheckConstraints</c>). Without <c>TableLock</c> - for the same reason as with the results (parallel branches).
    /// </remarks>
    private async Task BulkInsertStepsAsync(
        long calculationRunId,
        int periodKey,
        List<(CalculationOutput Output, CalculationTraceStep Step)> steps,
        long firstId,
        Dictionary<(long, long?, string?, int, string, long?), long> results,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        using var table = new DataTable();
        foreach (var (name, type) in StepBulkColumns)
        {
            table.Columns.Add(name, type);
        }

        var nextId = firstId;
        foreach (var (output, step) in steps)
        {
            // The same checks as the step constructor; the address is the output document (always present), row and substance.
            ArgumentException.ThrowIfNullOrWhiteSpace(step.StepCode);
            table.Rows.Add(
                periodKey,
                nextId++,
                calculationRunId,
                (object?)ResultIdOf(results, output, step) ?? DBNull.Value,
                step.StepOrder,
                step.StepCode,
                (object?)CalculationStep.TrimExpression(step.Expression) ?? DBNull.Value,
                (object?)step.Value ?? DBNull.Value,
                (object?)TraceJsonCompression.Compress(step.Detail ?? step.TraceJson) ?? DBNull.Value,
                (byte)step.Masked,
                output.DocumentId,
                (object?)output.SourceRowKey ?? DBNull.Value,
                (object?)(int?)step.SubstanceEntryId ?? DBNull.Value,
                (object?)output.TableInstanceId ?? DBNull.Value);
        }

        var connection = (SqlConnection)db.Database.GetDbConnection();
        var transaction = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        using var copy = new SqlBulkCopy(connection, SqlBulkCopyOptions.CheckConstraints, transaction)
        {
            DestinationTableName = SupersededResultsPurger.StepTable,
            BulkCopyTimeout = db.Database.GetCommandTimeout() ?? 30,
            BatchSize = BulkCopyBatchRows,
        };

        foreach (var (name, _) in StepBulkColumns)
        {
            copy.ColumnMappings.Add(name, name);
        }

        await copy.WriteToServerAsync(table, ct).ConfigureAwait(false);

        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        LogStepsBulkWritten(logger ?? NullLogger<CalculationResultStore>.Instance, calculationRunId, steps.Count, elapsedMs);
    }

    /// <remarks>
    /// ⚠ Without the word "SqlBulkCopy" in the text: the counter of bulk RESULT writes in the B85 tests searches for exactly it.
    /// </remarks>
    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "D-565: прогін {RunId} — {Rows} кроків трейсу записано масово (bulk copy) за {ElapsedMs} мс.")]
    private static partial void LogStepsBulkWritten(ILogger logger, long runId, int rows, double elapsedMs);
}
