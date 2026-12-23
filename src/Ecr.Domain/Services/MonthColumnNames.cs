// src/Ecr.Domain/Services/MonthColumnNames.cs
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Domain.Services;

/// <summary>In this month the name is held by this column (<c>cfg.MonthInputAlias</c>).</summary>
/// <param name="Name">Name of an input or an output.</param>
/// <param name="Month">Month 1..12.</param>
/// <param name="ColumnDefId">Column; the publication of a template lets a link lead only to a month column of that month.</param>
public readonly record struct MonthLink(string Name, int Month, int ColumnDefId);

/// <summary>
/// ms-bindings-month-metadata: the one answer to "which month of which name is this column" for a table. The publication, the
/// calculation, the methodology page and the recalculation ask here, so that what is written, read and woken is the same column.
/// </summary>
/// <remarks>
/// ⛔ The links of the template decide first, and they decide completely: a column with a link holds only the names of its links,
/// whatever its code looks like, and a name with a link is held only by its linked columns. A month without a link stays empty
/// (the methodology page names it). The naming of the installation (<see cref="MonthColumnCodes"/>) is asked only when neither the
/// column nor the name has a link.
/// </remarks>
public sealed class MonthColumnNames
{
    private static readonly ConditionalWeakTable<TemplateVersionSnapshot, ConcurrentDictionary<int, MonthColumnNames>> BySnapshot = new();

    private readonly MonthColumnCodes _codes;
    private readonly Dictionary<int, List<string>> _namesOfColumn = [];
    private readonly Dictionary<string, Dictionary<int, int>> _columnsOfName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names of one table.</summary>
    /// <param name="links">Links of the table that lead to a column that is not deleted; the others say nothing.</param>
    /// <param name="codes">Naming of month columns that the template does not link.</param>
    public MonthColumnNames(IEnumerable<MonthLink> links, MonthColumnCodes codes)
    {
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(codes);
        _codes = codes;
        foreach (var link in links)
        {
            if (!_namesOfColumn.TryGetValue(link.ColumnDefId, out var names))
            {
                _namesOfColumn[link.ColumnDefId] = names = [];
            }

            names.Add(link.Name);
            if (!_columnsOfName.TryGetValue(link.Name, out var columns))
            {
                _columnsOfName[link.Name] = columns = [];
            }

            columns.TryAdd(link.Month, link.ColumnDefId);
        }
    }

    /// <summary>
    /// Names of a table of a cached template version, built once per snapshot object; the columns of the version are not walked.
    /// </summary>
    /// <param name="snapshot">Template version.</param>
    /// <param name="tableDefId">Table.</param>
    public static MonthColumnNames Of(TemplateVersionSnapshot snapshot, int tableDefId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return BySnapshot
            .GetValue(snapshot, static _ => new ConcurrentDictionary<int, MonthColumnNames>())
            .GetOrAdd(
                tableDefId,
                static (id, version) => new MonthColumnNames(
                    Enumerable.Range(1, 12)
                        .SelectMany(month => version.MonthInputAliasesFor(id, month)
                            .Where(a => version.ColumnsById.TryGetValue(a.ColumnDefId, out var column) && !column.IsDeleted)
                            .Select(a => new MonthLink(a.Alias, month, a.ColumnDefId))),
                    version.MonthCodes),
                snapshot);
    }

    /// <summary>Names the column holds in its month; empty when it holds none.</summary>
    /// <param name="column">Column.</param>
    public IReadOnlyList<string> NamesOf(ColumnDef column)
    {
        ArgumentNullException.ThrowIfNull(column);
        return NamesOf(column.Id, column.Code, column.IsMonthColumn ? column.MonthNumber : null);
    }

    /// <summary>Names the column holds in its month; empty when it holds none.</summary>
    /// <param name="columnDefId">Column.</param>
    /// <param name="columnCode">Column code.</param>
    /// <param name="month">Month of a month column; <c>null</c> for another one.</param>
    public IReadOnlyList<string> NamesOf(int columnDefId, string columnCode, int? month)
    {
        if (_namesOfColumn.TryGetValue(columnDefId, out var linked))
        {
            return linked;
        }

        return month is { } number && _codes.NameOf(columnCode, number) is { } name && !IsLinked(name) ? [name] : [];
    }

    /// <summary>Whether the template links the name to a column in at least one month.</summary>
    /// <param name="name">Name.</param>
    public bool IsLinked(string name) => _columnsOfName.ContainsKey(name);

    /// <summary>Whether the template links the column to a name.</summary>
    /// <param name="columnDefId">Column.</param>
    public bool IsLinked(int columnDefId) => _namesOfColumn.ContainsKey(columnDefId);

    /// <summary>The column the template links to the name in the month; <c>null</c> when it links none.</summary>
    /// <param name="name">Name.</param>
    /// <param name="month">Month.</param>
    public int? LinkedColumnOf(string name, int month)
        => _columnsOfName.TryGetValue(name, out var columns) && columns.TryGetValue(month, out var id) ? id : null;

    /// <summary>Code of the column that holds the name in the month by the naming of the installation; <c>null</c> for a linked name.</summary>
    /// <param name="name">Name.</param>
    /// <param name="month">Month.</param>
    public string? UsualCodeOf(string name, int month) => IsLinked(name) ? null : _codes.CodeOf(name, month);
}
