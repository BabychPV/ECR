using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// What a run that did not calculate the whole month takes over from the run before it: a partial run never vouches for the rest of the
/// month. A full run starts these values anew.
/// </summary>
/// <remarks>
/// A partial run takes the known moment of the previous one, or the assumed one if it is unknown: with <c>NULL</c> the first partial run
/// after the column would hide a change made since the previous run. If the previous run carried older results over
/// (<c>InputsAsOfUtc</c>), the older of the two moments wins: a mark must not be missed. One comparison is enough: without
/// <c>FullAsOfUtc</c> the assumed moment is already the older one, because <c>InputsAsOfUtc</c> is never later than the start.
/// <para>
/// One statement for all such columns: the next one is one more line of its <c>SET</c>. The reader of <c>FullAsOfUtc</c> is
/// <see cref="FullCalculation"/>.
/// </para>
/// </remarks>
internal static class PartialRunInheritance
{
    /// <summary>Fills the columns of a run before it becomes the current one.</summary>
    /// <param name="db">Context of the job.</param>
    /// <param name="runId">The run.</param>
    /// <param name="previousRunId">
    /// Current run of the same document and month before it; <c>null</c> - none: then the one of its whole project counts, and without that too a partial
    /// run stays unknown.
    /// </param>
    /// <param name="partial">The run did not calculate everything in the month.</param>
    /// <param name="inputsWatermark">Bound of the cell log, already worked out for a partial run.</param>
    /// <param name="sourceState">State of the sources, already worked out for a partial run; <c>null</c> - unknown, the column stays.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task ApplyAsync(
        EcrDbContext db, long runId, long? previousRunId, bool partial, long? inputsWatermark, string? sourceState,
        CancellationToken ct)
    {
        await db.Database
            .ExecuteSqlAsync(
                FormattableStringFactory.Create(
                    $$"""
                    -- The run before by its key: asked for inside the join, it was looked for in all runs.
                    DECLARE @before bigint = {2};
                    IF @before IS NULL
                        SELECT @before = MAX(w.Id)
                          FROM calc.CalculationRun AS r
                          JOIN calc.CalculationRun AS w WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                            ON w.ProjectId = r.ProjectId AND w.PeriodKey = r.PeriodKey AND w.DocumentId IS NULL AND w.Status = N'Current'
                         WHERE r.Id = {3};
                    UPDATE r
                       SET InputsCellChangeWatermark = COALESCE({0}, r.InputsCellChangeWatermark),
                           SourceStateJson = COALESCE({4}, r.SourceStateJson),
                           FullAsOfUtc = CASE WHEN {1} = CAST(0 AS bit) THEN r.StartedAt
                                              WHEN p.InputsAsOfUtc < p.FullAsOfUtc THEN p.InputsAsOfUtc
                                              ELSE {{FullCalculation.SinceOrAssumed("p")}} END
                      FROM calc.CalculationRun AS r
                      LEFT JOIN calc.CalculationRun AS p
                        ON p.Id = @before
                     WHERE r.Id = {3}
                    """,
                    inputsWatermark, partial, previousRunId, runId, sourceState),
                ct)
            .ConfigureAwait(false);
    }
}
