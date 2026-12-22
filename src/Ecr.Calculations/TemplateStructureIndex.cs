using System.Runtime.CompilerServices;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Calculations;

/// <summary>
/// Tables by id and columns by table of one template version snapshot, built once per snapshot instead of once per methodology binding.
/// </summary>
/// <remarks>
/// The key is the snapshot OBJECT, held weakly: another version, revision or rebuilt draft is another object with its own index, and the
/// index disappears together with the snapshot when the metadata cache drops it. There is no lifetime or invalidation of its own.
/// The index only narrows the search. Deleted columns stay in it, in the order of <see cref="TemplateVersionSnapshot.ColumnsById"/>,
/// so callers keep filtering and comparing codes as before.
/// </remarks>
internal sealed class TemplateStructureIndex
{
    private static readonly ConditionalWeakTable<TemplateVersionSnapshot, TemplateStructureIndex> BySnapshot = new();

    private readonly Lazy<Dictionary<int, TableDef>> _tables;
    private readonly Lazy<ILookup<int, ColumnDef>> _columns;

    private TemplateStructureIndex(TemplateVersionSnapshot snapshot)
    {
        var sheets = snapshot.Sheets;
        var columns = snapshot.ColumnsById;
        _tables = new(() => BuildTables(sheets));
        _columns = new(() => columns.Values.ToLookup(c => c.TableDefId));
    }

    /// <summary>The index of the snapshot; built on first use, once even for parallel branches.</summary>
    /// <param name="snapshot">Template version snapshot.</param>
    public static TemplateStructureIndex For(TemplateVersionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return BySnapshot.GetValue(snapshot, static s => new TemplateStructureIndex(s));
    }

    /// <summary>The table, also a deleted one; <c>null</c> when the version does not have it.</summary>
    /// <param name="tableDefId">Table definition.</param>
    public TableDef? Table(int tableDefId) => _tables.Value.GetValueOrDefault(tableDefId);

    /// <summary>All columns of the table, deleted ones included; empty when there are none.</summary>
    /// <param name="tableDefId">Table definition.</param>
    public IEnumerable<ColumnDef> Columns(int tableDefId) => _columns.Value[tableDefId];

    private static Dictionary<int, TableDef> BuildTables(IReadOnlyList<SheetDef> sheets)
    {
        var tables = new Dictionary<int, TableDef>();
        foreach (var table in sheets.SelectMany(s => s.Tables))
        {
            tables.TryAdd(table.Id, table);
        }

        return tables;
    }
}
