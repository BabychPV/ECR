// src/Ecr.Infrastructure/Persistence/CalculationTraceReader.cs
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>✎ D-565 (PERF-03): implementation of <see cref="ICalculationTraceReader"/> over <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⚠ The seek of a row's steps is in the period partition by the run index (<c>IX_CalculationStep_Run</c>), then a filter by document and
/// row key: steps of one run are thousands, of a row - a handful. <c>TraceJson</c> is unpacked by the entity itself (two columns:
/// the old text and the compressed <c>TraceJsonGz</c>).
/// </remarks>
public sealed class CalculationTraceReader(EcrDbContext db) : ICalculationTraceReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<CalculationStepRecord>> ReadRowStepsAsync(
        long calculationRunId, int periodKey, long documentId, long tableInstanceId, string rowKey, int max,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);

        var steps = await db.CalculationSteps
            .AsNoTracking()
            .Where(s => s.PeriodKey == periodKey
                        && s.CalculationRunId == calculationRunId
                        && s.DocumentId == documentId
                        && s.SourceRowKey == rowKey
                        && (s.TableInstanceId == tableInstanceId || s.TableInstanceId == null))
            .OrderBy(s => s.StepOrder)
            .ThenBy(s => s.Id)
            .Take(max + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return steps.ConvertAll(s => new CalculationStepRecord(
            s.Id, s.StepOrder, s.StepCode, s.Expression, s.Value, s.TraceJson, s.Masked, s.SubstanceEntryId, s.ResultId is not null));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, string?>> ReadRunProfilesAsync(
        IReadOnlyCollection<long> calculationRunIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(calculationRunIds);
        if (calculationRunIds.Count == 0)
        {
            return new Dictionary<long, string?>();
        }

        var ids = calculationRunIds.Distinct().ToList();
        // ⚡ b31: only the two needed columns (before - the whole run row with all JSON fields).
        var rows = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => ids.Contains(r.Id))
            .Select(r => new { r.Id, r.ModulesProfileJson })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => r.ModulesProfileJson);
    }
}
