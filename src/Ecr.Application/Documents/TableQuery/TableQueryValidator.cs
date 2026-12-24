using Ecr.Application.Errors;
using Ecr.Domain.Errors;

namespace Ecr.Application.Documents.TableQuery;

/// <summary>Upper bounds of one «Apply» (Options <c>Documents:Paging</c>).</summary>
/// <param name="MaxFilters">Conditions.</param>
/// <param name="MaxSortLevels">Sort levels.</param>
/// <param name="MaxFilterValues">Values of one set filter.</param>
public sealed record TableQueryLimits(int MaxFilters, int MaxSortLevels, int MaxFilterValues);

/// <summary>
/// Request checks of the server query: a condition the engine would not understand is a 422 with a reason.
/// </summary>
/// <remarks>
/// ⚠ The checks are here and not in <see cref="TableQueryEngine"/>: the engine keeps the client's semantics to the letter
/// (R10), where an unknown operator of a text column falls through to «contains» and a foreign one of a number column does
/// not restrict. The grid never sends either; from any other caller the answer would be a wrong view without a word.
/// </remarks>
public static class TableQueryValidator
{
    private static readonly string[] NumberOps = ["eq", "ne", "lt", "le", "gt", "ge", "between", "empty", "notEmpty"];
    private static readonly string[] TextOps = ["contains", "equals", "startsWith", "empty", "notEmpty"];
    private static readonly string[] DateOps = ["between", "inPeriod", "empty", "notEmpty"];
    private static readonly string[] SetOps = ["in", "empty", "notEmpty"];

    /// <summary>Shape and size of the request; nothing here depends on the table, so it says nothing about it.</summary>
    /// <param name="query">Request.</param>
    /// <param name="limits">Bounds.</param>
    /// <exception cref="BusinessRuleException">422.</exception>
    public static void CheckShape(TableViewQuery query, TableQueryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(limits);

        // ⚠ The annotations say «not null», the JSON may still hold null inside a list.
        if (query.Filters is null || query.Sort is null)
        {
            throw Invalid();
        }

        Bound(query.Filters.Count, limits.MaxFilters);
        Bound(query.Sort.Count, limits.MaxSortLevels);
        foreach (var filter in query.Filters)
        {
            if (filter?.Col is null || filter.Op is null)
            {
                throw Invalid();
            }

            Bound(filter.Vs?.Count ?? 0, limits.MaxFilterValues);
            if (filter.Vs?.Any(v => v is null) == true)
            {
                throw Invalid();
            }
        }

        if (query.Sort.Any(s => s?.Col is null || s.Dir is not ("asc" or "desc")))
        {
            throw Invalid();
        }
    }

    /// <summary>Every operator belongs to the filter kind of its column (the lists the grid offers, <c>operatorsOf</c>).</summary>
    /// <param name="query">Request, its columns are in the reader's view.</param>
    /// <param name="kindOf">Kind the condition is compared as (<see cref="TableQueryEngine.KindForOp"/>).</param>
    /// <exception cref="BusinessRuleException">422.</exception>
    public static void CheckOperators(TableViewQuery query, Func<QueryFilter, string> kindOf)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(kindOf);
        foreach (var filter in query.Filters)
        {
            var allowed = kindOf(filter) switch
            {
                TableQueryEngine.Number => NumberOps,
                TableQueryEngine.Date => DateOps,
                TableQueryEngine.Set or TableQueryEngine.Bool => SetOps,
                _ => TextOps,
            };
            if (!allowed.Contains(filter.Op, StringComparer.Ordinal))
            {
                throw Invalid();
            }
        }
    }

    /// <summary>Length of a search text; the text itself goes into no message.</summary>
    /// <param name="search">Search text.</param>
    /// <param name="max">Longest allowed.</param>
    /// <exception cref="BusinessRuleException">422.</exception>
    public static void CheckSearch(string? search, int max)
    {
        if (search?.Length > max)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"The search text has {search.Length} characters, the limit is {max}.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.tableQuerySearchTooLong", ["max"] = max });
        }
    }

    private static void Bound(int count, int max)
    {
        if (count > max)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"The filter or sort request has {count} items in one list, the limit is {max}.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.tableQueryTooLarge", ["max"] = max });
        }
    }

    private static BusinessRuleException Invalid() => new(
        ErrorCodes.RequestInvalid,
        "The filter or sort request has an empty item, an unknown operator or an unknown direction.",
        new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.tableQueryInvalid" });
}
