// src/Ecr.Calculations/StepDependencies.cs
namespace Ecr.Calculations;

/// <summary>
/// The tables and columns a value rests on. A step records them, so that whoever shows it can follow the rights of the reader.
/// </summary>
internal sealed class StepDependencies
{
    /// <summary>Columns one step records; a step with more says that its record is not complete.</summary>
    internal const int MaxColumns = 300;

    private readonly Dictionary<long, HashSet<string>> _tables = [];

    // Something that is not a column of this document.
    private bool _incomplete;

    /// <summary>A table was read.</summary>
    /// <param name="table">Table of the document.</param>
    public void Add(long table) => ColumnsOf(table);

    /// <summary>A column was read.</summary>
    /// <param name="table">Table of the document.</param>
    /// <param name="column">Code of the column.</param>
    public void Add(long table, string column) => ColumnsOf(table).Add(column);

    /// <summary>All that another value rests on.</summary>
    /// <param name="other">Dependencies of that value.</param>
    public void Add(StepDependencies other)
    {
        _incomplete |= other._incomplete;
        foreach (var (table, columns) in other._tables)
        {
            ColumnsOf(table).UnionWith(columns);
        }
    }

    /// <summary>Something was read that has no column here.</summary>
    public void MarkIncomplete() => _incomplete = true;

    /// <summary>The next step starts.</summary>
    public void Clear()
    {
        _tables.Clear();
        _incomplete = false;
    }

    /// <summary>For the record of a step.</summary>
    /// <returns>Tables with their columns; without a list - the record is not complete.</returns>
    public TraceDependencies ToRecord()
        => _incomplete || _tables.Values.Sum(c => c.Count) > MaxColumns
            ? new TraceDependencies(null)
            : new TraceDependencies(
                [.. _tables.OrderBy(t => t.Key).Select(t => new TraceDependency(t.Key, [.. t.Value.Order(StringComparer.OrdinalIgnoreCase)]))]);

    private HashSet<string> ColumnsOf(long table)
    {
        if (!_tables.TryGetValue(table, out var columns))
        {
            _tables[table] = columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return columns;
    }
}
