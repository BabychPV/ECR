// src/Ecr.Infrastructure/Persistence/CalculationIssueRunCleanup.cs
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ P-1124: ONE place where calculation issues (<c>calc.CalculationIssue</c>) go together with their run.
/// ✎ R3 F2: likewise the row statuses of a run (<c>calc.CalculationRowStatus</c>, AC-8/AC-9).
/// </summary>
/// <remarks>
/// ⛔ <c>calc.CalculationRun</c> is referenced by <c>FK_CIssue_Run</c> (NO ACTION; cascade forbidden by FV-7.6): every path that
/// deletes a run row FIRST removes its issues with this helper (EF paths) or <see cref="DeleteForRunSql"/>
/// (raw SQL of the D-560 cleanup). A path that forgets fails with 547 instead of leaving an orphan (as it was before the FK: 323 rows on a copy of
/// live after the Land rebuilds and the D-560/D-575 cleanup).
/// <para>
/// Current issues of tables that were not recalculated have already moved to the new run before the old run is deleted
/// (<see cref="CalculationIssueStore.CarryOverAsync"/>), so only the dead ones disappear here: issues of a run that is no longer
/// in the current chain, and of tables that are no longer in the document.
/// </para>
/// </remarks>
internal static class CalculationIssueRunCleanup
{
    /// <summary>How many keys in one <c>IN</c> (the SQL Server parameter ceiling is 2100).</summary>
    private const int ChunkSize = 1_000;

    /// <summary>
    /// A raw SQL fragment: issues of run <c>@run</c> if <paramref name="runCondition"/> still holds (the same
    /// condition as in the <c>DELETE</c> of the run row - atomic with it in meaning: a current run is not touched).
    /// </summary>
    /// <param name="runCondition">Condition over the alias <c>ru</c> (<c>calc.CalculationRun</c>).</param>
    /// <returns>A <c>DELETE</c> statement with a semicolon.</returns>
    internal static string DeleteForRunSql(string runCondition) => $"""
        DELETE i FROM calc.CalculationIssue AS i
         WHERE i.CalculationRunId = @run
           AND EXISTS (SELECT 1 FROM calc.CalculationRun AS ru WHERE ru.Id = @run AND {runCondition});
        DELETE s FROM calc.CalculationRowStatus AS s
         WHERE s.CalculationRunId = @run
           AND EXISTS (SELECT 1 FROM calc.CalculationRun AS ru WHERE ru.Id = @run AND {runCondition});
        """;

    /// <summary>Deletes the issues of these runs (in the caller's transaction, immediately).</summary>
    /// <param name="db">Context.</param>
    /// <param name="runIds">Runs whose rows the caller will delete next.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many issues were deleted.</returns>
    internal static async Task<int> DeleteForRunsAsync(EcrDbContext db, IEnumerable<long> runIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(runIds);

        var total = 0;
        foreach (var chunk in runIds.Distinct().Chunk(ChunkSize))
        {
            total += await db.CalculationIssues
                .Where(i => chunk.Contains(i.CalculationRunId))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);

            // ✎ R3 F2 (AC-8/AC-9): row statuses of the run share its lifecycle (FK_CRowStatus_Run, NO ACTION); not counted.
            _ = await db.CalculationRowStatuses
                .Where(s => chunk.Contains(s.CalculationRunId))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        return total;
    }
}
