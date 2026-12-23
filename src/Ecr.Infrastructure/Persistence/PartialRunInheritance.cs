using System.Runtime.CompilerServices;
using System.Text.Json;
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
    /// <param name="previousRunId">Current run of the same document and month before it; <c>null</c> - none, a partial run stays unknown.</param>
    /// <param name="partial">The run did not calculate everything in the month.</param>
    /// <param name="inputsWatermark">Bound of the cell log, already worked out for a partial run.</param>
    /// <param name="sourceState">State of the sources, already worked out for a partial run; <c>null</c> - unknown, the column stays.</param>
    /// <param name="ct">Cancellation.</param>
    public static Task ApplyAsync(
        EcrDbContext db, long runId, long? previousRunId, bool partial, long? inputsWatermark, string? sourceState,
        CancellationToken ct)
        => ApplyAsync(db, runId, previousRunId, partial, inputsWatermark, sourceState, onlySheet: null, leftOut: null, ct);

    /// <summary>The same, and the mark of newer numbers read (<see cref="ReaderMonthMarks"/>) for the sheets the run did not calculate.</summary>
    /// <param name="db">Context of the job.</param>
    /// <param name="runId">The run.</param>
    /// <param name="previousRunId">As above.</param>
    /// <param name="partial">As above.</param>
    /// <param name="inputsWatermark">As above.</param>
    /// <param name="sourceState">As above.</param>
    /// <param name="onlySheet">The one sheet it calculated; <c>null</c> - all but the approved ones.</param>
    /// <param name="leftOut">Approved sheets it left out.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task ApplyAsync(
        EcrDbContext db, long runId, long? previousRunId, bool partial, long? inputsWatermark, string? sourceState,
        int? onlySheet, IReadOnlyCollection<int>? leftOut, CancellationToken ct)
    {
        if (partial && previousRunId is null && inputsWatermark is null && sourceState is null)
        {
            return;
        }

        await db.Database
            .ExecuteSqlAsync(
                FormattableStringFactory.Create(
                    $$"""
                    UPDATE r
                       SET InputsCellChangeWatermark = COALESCE({0}, r.InputsCellChangeWatermark),
                           SourceStateJson = COALESCE({4}, r.SourceStateJson),
                           FullAsOfUtc = CASE WHEN {1} = CAST(0 AS bit) THEN r.StartedAt
                                              WHEN p.InputsAsOfUtc < p.FullAsOfUtc THEN p.InputsAsOfUtc
                                              ELSE {{FullCalculation.SinceOrAssumed("p")}} END,
                           ReadNumbersChangedAtUtc = CASE WHEN kept.Sheets IS NOT NULL THEN p.ReadNumbersChangedAtUtc END,
                           ReadNumbersChangedSheets = kept.Sheets
                      FROM calc.CalculationRun AS r
                      LEFT JOIN calc.CalculationRun AS p ON p.Id = {2}
                     OUTER APPLY (SELECT CASE WHEN COUNT(*) > 0
                                              THEN CONCAT(N'[', STRING_AGG(CAST(s.value AS nvarchar(max)), N','), N']') END AS Sheets
                                    FROM OPENJSON(p.ReadNumbersChangedSheets) AS s
                                   WHERE {1} = CAST(1 AS bit)
                                     AND (CAST(s.value AS int) <> {5}
                                          OR CAST(s.value AS int) IN (SELECT CAST(o.value AS int) FROM OPENJSON({6}) AS o))) AS kept
                     WHERE r.Id = {3}
                    """,
                    inputsWatermark, partial, previousRunId, runId, sourceState, onlySheet, JsonSerializer.Serialize(leftOut ?? [])),
                ct)
            .ConfigureAwait(false);
    }
}
