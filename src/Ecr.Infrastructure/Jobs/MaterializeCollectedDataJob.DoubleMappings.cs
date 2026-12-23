// src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.DoubleMappings.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Nothing forbids two mappings on one cell. Both used to be written one after another, so the last one stayed; now one value is
/// written, that of the mapping with the higher number, and the journal names them all so that somebody can remove the extra one.
/// </summary>
public sealed partial class MaterializeCollectedDataJob
{
    private async Task NameDoubleMappingsAsync(MaterializeTask task, IReadOnlyList<DoubleMapped> doubles, CancellationToken ct)
    {
        if (doubles.Count == 0)
        {
            return;
        }

        var columnIds = doubles.Select(d => d.ColumnDefId).Distinct().ToList();
        var codes = (await db.ColumnDefs.AsNoTracking()
                .Where(c => columnIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Code })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(c => c.Id, c => c.Code.ToString());

        await coverage
            .RecordManyAsync(
                [.. doubles.Select(d => new CoverageEvent(
                    task.SourceEntityId, new PeriodKey(task.PeriodKey), CollectionCoverage.SkippedWriteConflict,
                    CoverageDetails.DoubleMapping(
                        $"{d.RowKey}:{codes.GetValueOrDefault(d.ColumnDefId) ?? d.ColumnDefId.ToString(CultureInfo.InvariantCulture)}",
                        string.Join(", ", d.Maps.Select(Named)),
                        Named(d.Maps[^1]))))],
                ct)
            .ConfigureAwait(false);
    }

    private static string Named((int Id, string Field) map)
        => $"{map.Field} (№{map.Id.ToString(CultureInfo.InvariantCulture)})";

    /// <summary>A cell with values of several mappings, ordered by the number of the mapping.</summary>
    private sealed record DoubleMapped(string RowKey, int ColumnDefId, IReadOnlyList<(int Id, string Field)> Maps);

    /// <summary>Values of the cells: one per cell, of the mapping with the highest number.</summary>
    private sealed class CellWinners(int capacity)
    {
        private readonly List<IntegrationCellValue> _values = new(capacity);
        private readonly Dictionary<(string RowKey, int ColumnDefId), (int Index, SortedList<int, string> Maps)> _cells = [];

        public IReadOnlyList<IntegrationCellValue> Values => _values;

        public IReadOnlyList<DoubleMapped> Doubles
            => [.. _cells.Where(c => c.Value.Maps.Count > 1)
                .Select(c => new DoubleMapped(c.Key.RowKey, c.Key.ColumnDefId, [.. c.Value.Maps.Select(m => (m.Key, m.Value))]))];

        public void Add(EntityFieldMap map, int columnDefId, decimal? value)
        {
            var cell = new IntegrationCellValue(map.TargetRowKey!, columnDefId, value)
            {
                Waiting = new WaitingValueSource(WaitingValueOrigin.Collection, map.SourceEntityId, map.Id),
            };
            if (!_cells.TryGetValue((cell.RowKey, columnDefId), out var known))
            {
                _cells[(cell.RowKey, columnDefId)] = (_values.Count, new SortedList<int, string> { [map.Id] = map.SourceField });
                _values.Add(cell);
                return;
            }

            known.Maps[map.Id] = map.SourceField;
            if (known.Maps.Keys[^1] == map.Id)
            {
                _values[known.Index] = cell;
            }
        }
    }
}
