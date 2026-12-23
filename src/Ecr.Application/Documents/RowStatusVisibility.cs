// src/Ecr.Application/Documents/RowStatusVisibility.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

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
/// <param name="methodologies">Result columns of the tables.</param>
/// <param name="exclusion">Row exclusion rules.</param>
/// <param name="monthRouter">Whose month a column belongs to; <c>null</c> - every column belongs to the opened month.</param>
/// <param name="metadata">Template versions, for the columns of other months.</param>
public sealed class RowStatusVisibility(
    IMethodologyStore methodologies, IRowExclusion exclusion, IMonthColumnRouter? monthRouter = null, IMetadataCache? metadata = null)
{
    /// <summary>The read limits of the status columns in each of the periods (Q-17: by the month the column belongs to).</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Periods.</param>
    /// <param name="anyPeriod">Read limits of the document without a period.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<IReadOnlyDictionary<int, DocumentReadScope>> StatusScopesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, DocumentReadScope anyPeriod, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        ArgumentNullException.ThrowIfNull(anyPeriod);
        if (monthRouter is { Enabled: true } && anyPeriod.DependsOnPeriod)
        {
            await monthRouter.PrimeDocumentsAsync(documentId, periodKeys, ct).ConfigureAwait(false);
        }

        var scopes = new Dictionary<int, DocumentReadScope>();
        foreach (var period in periodKeys)
        {
            scopes[period] = await MonthOwnerReadScope
                .InPeriodAsync(monthRouter, metadata, documentId, new PeriodKey(period), anyPeriod, ct).ConfigureAwait(false);
        }

        return scopes;
    }

    /// <summary>Columns a reader must read to see the statuses of each table; a table that is absent is closed.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months whose statuses are shown.</param>
    /// <param name="tables">Template version × table.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// R4: an approved month was calculated by the bindings of its approval. The columns of all months together are asked for: more
    /// columns only close more, never open.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, RowStatusColumns>> RequiredColumnsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys,
        IReadOnlyCollection<(int TemplateVersionId, int TableDefId)> tables, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tables);
        var distinct = tables.Distinct().ToList();
        var bindings = await ResultBindings
            .ReadAsync(methodologies, documentId, periodKeys, [.. distinct.Select(t => t.TableDefId).Distinct()], ct)
            .ConfigureAwait(false);
        var result = new Dictionary<int, RowStatusColumns>();
        foreach (var (templateVersionId, tableDefId) in distinct)
        {
            var own = bindings.OfAnyMonth(tableDefId);
            if (own.Count == 0)
            {
                continue;
            }

            var status = new HashSet<int>();
            var versions = own
                .SelectMany(b => b.VersionIds.Select(v => new RowExclusionVersion(v, b.MethodologyId)))
                .DistinctBy(v => v.MethodologyVersionId)
                .ToList();
            var rules = await exclusion.ForVersionsAsync(templateVersionId, tableDefId, versions, ct).ConfigureAwait(false);
            status.UnionWith(rules.Values.SelectMany(r => r.ColumnIds));
            if (await exclusion.TableRuleAsync(templateVersionId, tableDefId, ct).ConfigureAwait(false) is { } table)
            {
                status.UnionWith(table.ColumnIds);
            }

            result[tableDefId] = new RowStatusColumns(own.Select(b => b.ColumnDefId).ToHashSet(), status);
        }

        return result;
    }

    /// <summary>Keeps the status lines the reader may see — a table that is absent from <paramref name="required"/> is closed (fail closed).</summary>
    /// <param name="lines">Status lines of the year.</param>
    /// <param name="required">Result of <see cref="RequiredColumnsAsync"/>.</param>
    /// <param name="scopeOf">Read scope by period key.</param>
    /// <param name="statusScopeOf">Read scope of the status columns by period key (<see cref="StatusScopesAsync"/>).</param>
    public static IReadOnlyList<RowStatusYearLine> Filter(
        IReadOnlyList<RowStatusYearLine> lines, IReadOnlyDictionary<int, RowStatusColumns> required, Func<int, DocumentReadScope> scopeOf,
        Func<int, DocumentReadScope> statusScopeOf)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(scopeOf);
        ArgumentNullException.ThrowIfNull(statusScopeOf);
        return [.. lines.Where(l => CanSee(required, scopeOf(l.PeriodKey), statusScopeOf(l.PeriodKey), l.TableDefId))];
    }

    /// <summary>Whether the reader (scope of the period) sees the statuses of the table.</summary>
    /// <param name="required">Result of <see cref="RequiredColumnsAsync"/>.</param>
    /// <param name="scope">Read scope in the period: the table and its result columns.</param>
    /// <param name="statusScope">Read scope of the status columns (<see cref="StatusScopesAsync"/>).</param>
    /// <param name="tableDefId">Table.</param>
    public static bool CanSee(
        IReadOnlyDictionary<int, RowStatusColumns> required, DocumentReadScope scope, DocumentReadScope statusScope, int tableDefId)
    {
        ArgumentNullException.ThrowIfNull(required);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(statusScope);
        return scope.CanReadTable(tableDefId)
               && required.TryGetValue(tableDefId, out var columns)
               && columns.Results.All(scope.CanReadColumn)
               && columns.Status.All(statusScope.CanReadColumn);
    }
}

/// <summary>Columns a reader must read to see the row statuses of a table.</summary>
/// <param name="Results">Result columns bound in the table.</param>
/// <param name="Status">Columns of the row exclusion rules: what the status is made of.</param>
public sealed record RowStatusColumns(IReadOnlySet<int> Results, IReadOnlySet<int> Status);
