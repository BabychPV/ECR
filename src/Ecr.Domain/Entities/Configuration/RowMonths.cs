using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>
/// The month a row of a template belongs to: its own <see cref="RowDef.MonthNumber"/>, else that of the nearest row above it that has one.
/// </summary>
/// <remarks>
/// A year sheet may hold its months in rows. Such a table is kept once for the year, and an approved month protects the rows of that month
/// only: where a cell is KEPT and who LOCKS it are two questions, and this answers the second. A row without a month belongs to every month.
/// </remarks>
public static class RowMonths
{
    private static readonly FrozenDictionary<(int TableDefId, string RowKey), byte> None =
        FrozenDictionary<(int, string), byte>.Empty;

    /// <summary>One map per snapshot of a version: the snapshot never changes.</summary>
    private static readonly ConditionalWeakTable<
        IReadOnlyDictionary<(int TableDefId, string RowKey), RowDef>, FrozenDictionary<(int TableDefId, string RowKey), byte>> Maps = [];

    /// <summary>Whether the table holds its months in rows.</summary>
    /// <param name="table">Table with its rows.</param>
    public static bool Has(TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.LayoutKind == Enums.TableLayoutKind.PerPeriodInstance && table.Rows.Any(r => !r.IsDeleted && r.MonthNumber is not null);
    }

    /// <summary>The month of a row; <c>null</c> - it belongs to every month.</summary>
    /// <param name="snapshot">Version.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="rowKey">Row.</param>
    public static byte? Of(TemplateVersionSnapshot snapshot, int tableDefId, string rowKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Maps.GetValue(snapshot.RowsByKey, static rows => Resolve(rows.Values)).TryGetValue((tableDefId, rowKey), out var month)
            ? month
            : null;
    }

    /// <summary>The months of the rows of one version, rows without a month left out.</summary>
    /// <param name="rows">Rows of the version, or of whole tables of it.</param>
    public static FrozenDictionary<(int TableDefId, string RowKey), byte> Resolve(IEnumerable<RowDef> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var live = rows.Where(r => !r.IsDeleted).ToList();
        if (!live.Exists(r => r.MonthNumber is not null))
        {
            return None;
        }

        // Rows a test builds without saving have no identity; they have no parents by it either.
        var byId = live.Where(r => r.Id != 0).ToDictionary(r => r.Id);
        var months = new Dictionary<(int, string), byte>();
        foreach (var row in live)
        {
            var above = row;
            for (var steps = 0; above is not null && steps <= live.Count; steps++)
            {
                if (above.MonthNumber is { } month)
                {
                    months[(row.TableDefId, row.RowKeyValue)] = month;
                    break;
                }

                above = above.ParentRowDefId is { } parent ? byId.GetValueOrDefault(parent) : null;
            }
        }

        return months.ToFrozenDictionary();
    }
}
