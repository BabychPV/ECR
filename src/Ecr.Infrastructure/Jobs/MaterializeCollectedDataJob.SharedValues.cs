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
/// The newest month of the year that has data decides, open or not. Each job works it out by itself from the stored points, so the
/// order of the jobs and the number of workers do not matter: an older month never replaces a newer number, neither after it was
/// reopened or returned nor when its data comes late. A month that has not started yet has shown nothing and does not count.
/// </remarks>
public sealed partial class MaterializeCollectedDataJob
{
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "MaterializeCollectedDataJob: entity {SourceEntityId}, period {PeriodKey}: {Count} shared values of the year were left to a newer month with data.")]
    private static partial void LogSharedLeft(ILogger logger, int sourceEntityId, int periodKey, int count);

    /// <summary>
    /// The values of the month for the documents of the job. The points and the fold are the same for all of them; which months a
    /// document shows is not: one that has no newer month keeps the shared value the others leave to it.
    /// </summary>
    /// <remarks>
    /// Worked out once per set of months, and the documents of a project mostly have the same one. One command finds the months of
    /// all documents.
    /// </remarks>
    private async Task<List<(IReadOnlyList<BoundInstance> Instances, Aggregation Folded)>> SharedByDocumentAsync(
        MaterializeTask task,
        IReadOnlyList<BoundInstance> instances,
        Aggregation own,
        List<EntityFieldMap> maps,
        Dictionary<int, int> targets,
        Dictionary<int, int> monthColumns,
        TimeZoneInfo zone,
        CancellationToken ct)
    {
        if (own.Values.All(v => monthColumns.ContainsKey(v.ColumnDefId)))
        {
            return [(instances, own)];
        }

        // The other months of the year that show the SAME table: a month of another template version has another cell.
        var yearFirst = (task.PeriodKey / 100 * 100) + 1;
        var yearLast = (task.PeriodKey / 100 * 100) + 12;
        var shared = YearSharedTables.Of(db, monthRouter?.AllVersions == true);
        var single = instances.Count == 1 ? instances[0].DocumentId : (long?)null;
        var months = await (
                from i in db.TableInstances.AsNoTracking().OriginalOnly()
                join p in db.Periods.AsNoTracking() on i.PeriodKeyValue equals p.PeriodKeyValue
                where i.PeriodKeyValue != task.PeriodKey && i.PeriodKeyValue >= yearFirst && i.PeriodKeyValue <= yearLast
                      && (single == null
                          ? db.Documents.Any(d => d.Id == i.DocumentId && d.ProjectId == task.ProjectId)
                          : i.DocumentId == single)
                      && p.ProjectId == task.ProjectId && p.State != PeriodState.Scheduled
                      && shared.Any(t => t.Id == i.TableDefId)
                      && db.TableInstances.Any(mine => mine.Id == task.TableInstanceId && mine.PeriodKeyValue == task.PeriodKey
                                                       && mine.TableDefId == i.TableDefId)
                select new { i.DocumentId, i.PeriodKeyValue, p.PeriodStart, p.PeriodEnd })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var ofDocument = months.ToLookup(m => m.DocumentId, m => new OtherMonth(m.PeriodKeyValue, m.PeriodStart, m.PeriodEnd));
        var result = new List<(IReadOnlyList<BoundInstance> Instances, Aggregation Folded)>();
        foreach (var same in instances.GroupBy(i => string.Join(',', ofDocument[i.DocumentId].Select(m => m.PeriodKey).Order())))
        {
            IReadOnlyList<OtherMonth> others = [.. ofDocument[same.First().DocumentId].OrderByDescending(m => m.PeriodKey)];
            result.Add((
                [.. same],
                await LeaveSharedToNewestMonthAsync(task, own, maps, targets, monthColumns, others, zone, ct).ConfigureAwait(false)));
        }

        return result;
    }

    /// <summary>Another month of the year in which a document shows the table.</summary>
    private sealed record OtherMonth(int PeriodKey, DateOnly PeriodStart, DateOnly PeriodEnd);

    /// <summary>
    /// Takes out of <paramref name="own"/> the shared values that belong to a newer month. A month that has lost its points gives
    /// the cell the number of the next month with data: the job of that month is not queued for it.
    /// </summary>
    /// <param name="task">The job of the month.</param>
    /// <param name="own">What the month folded.</param>
    /// <param name="maps">Mappings of the table.</param>
    /// <param name="targets">Mapping → column in the table of the instance.</param>
    /// <param name="monthColumns">Columns that belong to a month: not shared.</param>
    /// <param name="others">The other months of the year that show the table, the newest first.</param>
    /// <param name="zone">Time zone of the project.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<Aggregation> LeaveSharedToNewestMonthAsync(
        MaterializeTask task,
        Aggregation own,
        List<EntityFieldMap> maps,
        Dictionary<int, int> targets,
        Dictionary<int, int> monthColumns,
        IReadOnlyList<OtherMonth> others,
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

        if (others.Count == 0)
        {
            return own;
        }

        var ranges = others.ToDictionary(
            o => o.PeriodKey,
            o => Domain.Entities.Documents.Period.FoldBounds(o.PeriodStart, o.PeriodEnd, null, zone));

        // One question for all mappings: which months have a usable point of the field at all. A fold over time also takes the points
        // at the edges of a month, so it is always worked out.
        var open = maps.Where(m => values.ContainsKey((m.TargetRowKey!, targets[m.Id]))).ToList();
        var withData = await MonthsWithDataAsync(
                task.SourceEntityId,
                [.. open.Where(m => !CollectedFold.IsTimeFold(m.Aggregation!.Value)).Select(m => m.SourceField).Distinct()],
                ranges,
                ct)
            .ConfigureAwait(false);

        var left = new HashSet<(string RowKey, int ColumnDefId)>();
        var taken = new Dictionary<(string RowKey, int ColumnDefId), decimal?>();
        foreach (var other in others.Select(o => o.PeriodKey))
        {
            if (ranges[other] is not { } range)
            {
                continue;
            }

            var newer = other > task.PeriodKey;
            var asked = new List<EntityFieldMap>();
            foreach (var map in open)
            {
                var cell = (map.TargetRowKey!, targets[map.Id]);
                if (left.Contains(cell) || taken.ContainsKey(cell) || (!newer && values[cell] is not null))
                {
                    continue;
                }

                if (CollectedFold.IsTimeFold(map.Aggregation!.Value))
                {
                    asked.Add(map);
                }
                else if (withData.Contains((map.SourceField.ToUpperInvariant(), other)))
                {
                    if (newer)
                    {
                        left.Add(cell);
                    }
                    else
                    {
                        asked.Add(map);
                    }
                }
            }

            if (asked.Count == 0)
            {
                continue;
            }

            var found = await AggregateAsync(task, asked, targets, _ => range, now: null, ct).ConfigureAwait(false);
            foreach (var value in found.Values.Where(v => v.Value is not null))
            {
                if (newer)
                {
                    left.Add((value.RowKey, value.ColumnDefId));
                }
                else
                {
                    taken[(value.RowKey, value.ColumnDefId)] = value.Value;
                }
            }
        }

        if (left.Count == 0 && taken.Count == 0)
        {
            return own;
        }

        if (left.Count > 0)
        {
            LogSharedLeft(_logger, task.SourceEntityId, task.PeriodKey, left.Count);
        }

        var leftMaps = open.Where(m => left.Contains((m.TargetRowKey!, targets[m.Id]))).Select(m => m.Id).ToHashSet();
        return own with
        {
            Values =
            [
                .. own.Values
                    .Where(v => !left.Contains((v.RowKey, v.ColumnDefId)))
                    .Select(v => taken.TryGetValue((v.RowKey, v.ColumnDefId), out var older) ? v with { Value = older } : v),
            ],
            Partial = [.. own.Partial.Where(p => !leftMaps.Contains(p.MapId))],
        };
    }

    /// <summary>Fields and months with at least one usable point (<see cref="Application.Sources.WindowFold.IsGood"/>).</summary>
    /// <remarks>One seek per field and month, so the cost does not grow with the number of points.</remarks>
    private async Task<HashSet<(string Field, int PeriodKey)>> MonthsWithDataAsync(
        int sourceEntityId,
        List<string> fields,
        IReadOnlyDictionary<int, Domain.Entities.Documents.Period.UtcRange?> ranges,
        CancellationToken ct)
    {
        if (fields.Count == 0)
        {
            return [];
        }

        var fieldsJson = System.Text.Json.JsonSerializer.Serialize(fields);
        var monthsJson = System.Text.Json.JsonSerializer.Serialize(
            ranges.Where(r => r.Value is not null).Select(r => new { k = r.Key, f = r.Value!.Value.StartUtc, t = r.Value.Value.EndUtc }));
        var found = await db.Database
            .SqlQuery<FieldMonth>(
                $"""
                SELECT f.Field, m.PeriodKey
                  FROM OPENJSON({fieldsJson}) WITH (Field nvarchar(400) '$') AS f
                 CROSS JOIN OPENJSON({monthsJson}) WITH (PeriodKey int '$.k', FromUtc datetime2(3) '$.f', ToUtc datetime2(3) '$.t') AS m
                 WHERE EXISTS (SELECT 1 FROM ext.RawDataPoint AS p WITH (FORCESEEK)
                                WHERE p.SourceEntityId = {sourceEntityId} AND p.SourcePath = f.Field
                                  AND p.[Timestamp] >= m.FromUtc AND p.[Timestamp] < m.ToUtc
                                  AND p.ValueNumeric IS NOT NULL AND (p.Quality IS NULL OR p.Quality = N'Good'))
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. found.Select(x => (x.Field.ToUpperInvariant(), x.PeriodKey))];
    }

    private sealed record FieldMonth(string Field, int PeriodKey);
}
