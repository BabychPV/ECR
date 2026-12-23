// src/Ecr.Application/Documents/RowStatusVisibility.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ R3 F2 (review MED-3): which tables' row statuses a NARROWED reader may see. «Inactive / empty status» is the content of
/// the status column, and «counted by» tells which methodology looked at the row — so the same rule as for methodology numbers
/// (<c>CalculationYearViewBuilder.NarrowingAsync</c>): every result column bound in the table AND every column of the row
/// exclusion rules must be readable; a table without bindings — closed.
/// </summary>
/// <remarks>
/// ⛔ Whole table, not a methodology: hiding one methodology of a row would turn «Partly» into a false «Calculated».
/// </remarks>
public sealed class RowStatusVisibility(IMethodologyStore methodologies, IRowExclusion exclusion)
{
    /// <summary>Columns a reader must read to see the statuses of each table; a table that is absent is closed.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months whose statuses are shown.</param>
    /// <param name="tables">Template version × table.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// R4: an approved month was calculated by the bindings of its approval. The columns of all months together are asked for: more
    /// columns only close more, never open.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyCollection<int>>> RequiredColumnsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys,
        IReadOnlyCollection<(int TemplateVersionId, int TableDefId)> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);
        var distinct = tables.Distinct().ToList();
        var bindings = await ResultBindings
            .ReadAsync(methodologies, documentId, periodKeys, [.. distinct.Select(t => t.TableDefId).Distinct()], ct)
            .ConfigureAwait(false);
        var result = new Dictionary<int, IReadOnlyCollection<int>>();
        foreach (var (templateVersionId, tableDefId) in distinct)
        {
            var own = bindings.OfAnyMonth(tableDefId);
            if (own.Count == 0)
            {
                continue;
            }

            var columns = own.Select(b => b.ColumnDefId).ToHashSet();
            var versions = own
                .SelectMany(b => b.VersionIds.Select(v => new RowExclusionVersion(v, b.MethodologyId)))
                .DistinctBy(v => v.MethodologyVersionId)
                .ToList();
            var rules = await exclusion.ForVersionsAsync(templateVersionId, tableDefId, versions, ct).ConfigureAwait(false);
            columns.UnionWith(rules.Values.SelectMany(r => r.ColumnIds));
            if (await exclusion.TableRuleAsync(templateVersionId, tableDefId, ct).ConfigureAwait(false) is { } table)
            {
                columns.UnionWith(table.ColumnIds);
            }

            result[tableDefId] = columns;
        }

        return result;
    }

    /// <summary>Keeps the status lines the reader may see — a table that is absent from <paramref name="required"/> is closed (fail closed).</summary>
    /// <param name="lines">Status lines of the year.</param>
    /// <param name="required">Result of <see cref="RequiredColumnsAsync"/>.</param>
    /// <param name="scopeOf">Read scope by period key.</param>
    public static IReadOnlyList<RowStatusYearLine> Filter(
        IReadOnlyList<RowStatusYearLine> lines, IReadOnlyDictionary<int, IReadOnlyCollection<int>> required, Func<int, DocumentReadScope> scopeOf)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(scopeOf);
        return [.. lines.Where(l => CanSee(required, scopeOf(l.PeriodKey), l.TableDefId))];
    }

    /// <summary>Whether the reader (scope of the period) sees the statuses of the table.</summary>
    /// <param name="required">Result of <see cref="RequiredColumnsAsync"/>.</param>
    /// <param name="scope">Read scope in the period.</param>
    /// <param name="tableDefId">Table.</param>
    public static bool CanSee(
        IReadOnlyDictionary<int, IReadOnlyCollection<int>> required, DocumentReadScope scope, int tableDefId)
    {
        ArgumentNullException.ThrowIfNull(required);
        ArgumentNullException.ThrowIfNull(scope);
        return scope.CanReadTable(tableDefId)
               && required.TryGetValue(tableDefId, out var columns)
               && columns.All(scope.CanReadColumn);
    }
}
