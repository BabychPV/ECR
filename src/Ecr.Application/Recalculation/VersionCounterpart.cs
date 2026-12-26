// src/Ecr.Application/Recalculation/VersionCounterpart.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Recalculation;

/// <summary>
/// A table of one template version in another one: the months of a document may stand on two versions, and the same table and columns have other ids there.
/// The codes of the sheet, the table and the column decide; a code that changed is found by the kept map of renames.
/// </summary>
/// <param name="TableDefId">The table in the other version.</param>
/// <param name="Columns">Its columns by the ids they have in the first version; one without a counterpart is not here.</param>
public sealed record VersionCounterpart(int TableDefId, IReadOnlyDictionary<int, int> Columns)
{
    private static readonly IReadOnlyDictionary<int, int> NoColumns = new Dictionary<int, int>();

    /// <summary>The renamed columns the moves of the document's project have kept, old to new and new to old.</summary>
    /// <param name="map">The kept map; <c>null</c> - none.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<(IReadOnlyDictionary<int, int> Forward, IReadOnlyDictionary<int, int> Backward)> RenamesAsync(
        IColumnRenameMap? map, long documentId, CancellationToken ct)
        => map is null ? (NoColumns, NoColumns) : await map.GetAsync(documentId, ct).ConfigureAwait(false);

    /// <summary>The counterpart of a table; <c>null</c> - the other version has none.</summary>
    /// <param name="from">The version the table is of.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="to">The other version.</param>
    /// <param name="renames">Renamed columns (<see cref="RenamesAsync"/>).</param>
    public static VersionCounterpart? Of(
        TemplateVersionSnapshot from, int tableDefId, TemplateVersionSnapshot to,
        (IReadOnlyDictionary<int, int> Forward, IReadOnlyDictionary<int, int> Backward) renames)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);

        var (forward, backward) = renames;
        var source = from.Sheets
            .SelectMany(s => s.Tables.Select(t => (Sheet: s, Table: t)))
            .FirstOrDefault(x => x.Table.Id == tableDefId);
        if (source.Table is null)
        {
            return null;
        }

        var target = to.Sheets
            .Where(s => !s.IsDeleted && string.Equals(s.Code, source.Sheet.Code, StringComparison.Ordinal))
            .SelectMany(s => s.Tables)
            .FirstOrDefault(t => !t.IsDeleted && string.Equals(t.Code, source.Table.Code, StringComparison.Ordinal));

        // The move renamed the table: any of its columns in the kept map tells which one it is now.
        target ??= source.Table.Columns
            .Select(c => Kept(c.Id, to.ColumnsById.ContainsKey))
            .Where(n => n is not null)
            .Select(n => to.ColumnsById[n!.Value].TableDefId)
            .Distinct()
            .Select(id => to.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == id && !t.IsDeleted))
            .FirstOrDefault(t => t is not null);
        if (target is null)
        {
            return null;
        }

        var targetByCode = target.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal);
        var map = new Dictionary<int, int>();
        foreach (var column in source.Table.Columns)
        {
            if (targetByCode.TryGetValue(column.Code, out var same))
            {
                map[column.Id] = same;
            }
            else if (Kept(column.Id, id => to.ColumnsById.TryGetValue(id, out var asNew) && asNew.TableDefId == target.Id) is { } renamed)
            {
                map[column.Id] = renamed;
            }
        }

        return new VersionCounterpart(target.Id, map);

        // From version to version, first to the newer ones: there may have been several moves between the two.
        int? Kept(int columnId, Func<int, bool> isThere)
        {
            foreach (var step in new[] { forward, backward })
            {
                var seen = new HashSet<int> { columnId };
                for (var at = columnId; step.TryGetValue(at, out var next) && seen.Add(next); at = next)
                {
                    if (isThere(next))
                    {
                        return next;
                    }
                }
            }

            return null;
        }
    }
}
