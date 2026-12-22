// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.SharedValues.cs
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-integration-approved-month: a value without a month in a year sheet is ONE cell for all months, while every month folds its
/// own points into it.
/// </summary>
/// <remarks>
/// The writer is the newest open month whose points give a number. Each job decides it by itself from the stored points, so the
/// order of the jobs and the number of workers do not matter: an older month never replaces a newer number, neither after a
/// return, which asks for the whole year again, nor when its data comes late.
/// </remarks>
public sealed partial class MaterializeCollectedDataJob
{
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "MaterializeCollectedDataJob: entity {SourceEntityId}, period {PeriodKey}: {Count} shared values of the year were left to another open month with newer data.")]
    private static partial void LogSharedLeft(ILogger logger, int sourceEntityId, int periodKey, int count);

    /// <summary>Takes out of <paramref name="own"/> the shared values that belong to another open month of the year.</summary>
    /// <param name="task">The job of the month.</param>
    /// <param name="own">What the month folded.</param>
    /// <param name="maps">Mappings of the table.</param>
    /// <param name="targets">Mapping → column in the table of the instance.</param>
    /// <param name="monthColumns">Columns that belong to a month: not shared.</param>
    /// <param name="zone">Time zone of the project.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<Aggregation> LeaveSharedToNewestMonthAsync(
        MaterializeTask task,
        Aggregation own,
        List<EntityFieldMap> maps,
        Dictionary<int, int> targets,
        Dictionary<int, int> monthColumns,
        TimeZoneInfo zone,
        CancellationToken ct)
    {
        var values = own.Values
            .Where(v => !monthColumns.ContainsKey(v.ColumnDefId))
            .ToDictionary(v => (v.RowKey, v.ColumnDefId), v => v.Value);
        if (values.Count == 0)
        {
            return own;
        }

        // The other open months of the year that show the SAME table: a month of another template version has another cell.
        var yearFirst = (task.PeriodKey / 100 * 100) + 1;
        var yearLast = (task.PeriodKey / 100 * 100) + 12;
        var shared = YearSharedTables.Of(db, monthRouter?.AllVersions == true);
        var others = await (
                from i in db.TableInstances.AsNoTracking().OriginalOnly()
                join p in db.Periods.AsNoTracking() on i.PeriodKeyValue equals p.PeriodKeyValue
                where i.DocumentId == task.DocumentId && i.PeriodKeyValue != task.PeriodKey
                      && i.PeriodKeyValue >= yearFirst && i.PeriodKeyValue <= yearLast
                      && p.ProjectId == task.ProjectId && (p.State == PeriodState.Open || p.State == PeriodState.Grace)
                      && shared.Any(t => t.Id == i.TableDefId)
                      && db.TableInstances.Any(mine => mine.Id == task.TableInstanceId && mine.PeriodKeyValue == task.PeriodKey
                                                       && mine.TableDefId == i.TableDefId)
                orderby i.PeriodKeyValue descending
                select new { i.PeriodKeyValue, p.PeriodStart, p.PeriodEnd })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (others.Count == 0)
        {
            return own;
        }

        var ranges = others.ToDictionary(
            o => o.PeriodKeyValue,
            o => Domain.Entities.Documents.Period.FoldBounds(o.PeriodStart, o.PeriodEnd, null, zone));

        // One look for all mappings: which of them have points in the other months at all. A fold over time also takes the points
        // at the edges of a month, so it is always worked out.
        var open = maps.Where(m => values.ContainsKey((m.TargetRowKey!, targets[m.Id]))).ToList();
        var fields = open.Where(m => !CollectedFold.IsTimeFold(m.Aggregation!.Value)).Select(m => m.SourceField).Distinct().ToList();
        var from = ranges.Values.Min(r => r?.StartUtc);
        var to = ranges.Values.Max(r => r?.EndUtc);
        var last = fields.Count == 0
            ? []
            : (await db.RawDataPoints.AsNoTracking()
                .Where(p => p.SourceEntityId == task.SourceEntityId && fields.Contains(p.SourcePath)
                            && p.Timestamp >= from && p.Timestamp < to)
                .GroupBy(p => p.SourcePath)
                .Select(g => new { Field = g.Key, First = g.Min(p => p.Timestamp), Last = g.Max(p => p.Timestamp) })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(x => x.Field, StringComparer.OrdinalIgnoreCase);

        var left = new HashSet<(string RowKey, int ColumnDefId)>();
        foreach (var other in others)
        {
            if (ranges[other.PeriodKeyValue] is not { } range)
            {
                continue;
            }

            // A month whose points were removed (an empty value) also asks the older months: it must not clear their number.
            var asked = open
                .Where(m => !left.Contains((m.TargetRowKey!, targets[m.Id]))
                            && (other.PeriodKeyValue > task.PeriodKey || values[(m.TargetRowKey!, targets[m.Id])] is null)
                            && (CollectedFold.IsTimeFold(m.Aggregation!.Value)
                                || (last.TryGetValue(m.SourceField, out var seen) && seen.First < range.EndUtc && seen.Last >= range.StartUtc)))
                .ToList();
            if (asked.Count == 0)
            {
                continue;
            }

            var found = await AggregateAsync(task, asked, targets, _ => range, now: null, ct).ConfigureAwait(false);
            left.UnionWith(found.Values.Where(v => v.Value is not null).Select(v => (v.RowKey, v.ColumnDefId)));
        }

        if (left.Count == 0)
        {
            return own;
        }

        LogSharedLeft(_logger, task.SourceEntityId, task.PeriodKey, left.Count);
        var leftMaps = open.Where(m => left.Contains((m.TargetRowKey!, targets[m.Id]))).Select(m => m.Id).ToHashSet();
        return own with
        {
            Values = [.. own.Values.Where(v => !left.Contains((v.RowKey, v.ColumnDefId)))],
            Partial = [.. own.Partial.Where(p => !leftMaps.Contains(p.MapId))],
        };
    }
}
