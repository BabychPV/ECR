using Ecr.Application.Documents.Dto;

namespace Ecr.Api.Options;

/// <summary>
/// doc-server-paging (PR 1): page size of a document table, Options <c>Documents:Paging</c>. A page holds about
/// <see cref="CellBudget"/> cells: <c>pageRows = clamp(floor(CellBudget / visible columns), MinRows, MaxRows)</c>.
/// </summary>
public sealed class DocumentPagingOptions
{
    /// <summary>Configuration section.</summary>
    public const string Section = "Documents:Paging";

    /// <summary>Key of <see cref="CellBudget"/>.</summary>
    public const string CellBudgetKey = "Documents:Paging:CellBudget";

    /// <summary>Key of <see cref="MinRows"/>.</summary>
    public const string MinRowsKey = "Documents:Paging:MinRows";

    /// <summary>Key of <see cref="MaxRows"/>.</summary>
    public const string MaxRowsKey = "Documents:Paging:MaxRows";

    /// <summary>Key of <see cref="DistinctCap"/>.</summary>
    public const string DistinctCapKey = "Documents:Paging:DistinctCap";

    /// <summary>Key of <see cref="MaxFilters"/>.</summary>
    public const string MaxFiltersKey = "Documents:Paging:MaxFilters";

    /// <summary>Key of <see cref="MaxSortLevels"/>.</summary>
    public const string MaxSortLevelsKey = "Documents:Paging:MaxSortLevels";

    /// <summary>Key of <see cref="MaxFilterValues"/>.</summary>
    public const string MaxFilterValuesKey = "Documents:Paging:MaxFilterValues";

    /// <summary>Key of <see cref="MaxSearchLength"/>.</summary>
    public const string MaxSearchLengthKey = "Documents:Paging:MaxSearchLength";

    /// <summary>Cells per page.</summary>
    public int CellBudget { get; set; } = 6000;

    /// <summary>Smallest page.</summary>
    public int MinRows { get; set; } = 20;

    /// <summary>Largest page and the most rows one request may ask for (never above the slice handler's limit).</summary>
    public int MaxRows { get; set; } = 2000;

    /// <summary>
    /// doc-server-paging PR 4 (owner decision 21.12): values of a set filter list (<c>…/columns/{code}/distinct</c>);
    /// more distinct values give <c>truncated</c> and the note «showing N of M, refine by search».
    /// </summary>
    public int DistinctCap { get; set; } = 5000;

    /// <summary>Conditions of one server query; more is a 422.</summary>
    public int MaxFilters { get; set; } = 200;

    /// <summary>Sort levels of one server query; more is a 422.</summary>
    public int MaxSortLevels { get; set; } = 20;

    /// <summary>
    /// Values of one set filter; more is a 422. Never below <see cref="DistinctCap"/>: everything the list offers can be ticked.
    /// </summary>
    public int MaxFilterValues { get; set; } = 5000;

    /// <summary>Characters of a search in the set filter list; more is a 422.</summary>
    public int MaxSearchLength { get; set; } = 200;

    /// <summary>Bounds of a server query.</summary>
    /// <returns>The bounds, each at least 1.</returns>
    public Application.Documents.TableQuery.TableQueryLimits QueryLimits()
        => new(Math.Max(1, MaxFilters), Math.Max(1, MaxSortLevels), Math.Max(1, Math.Max(MaxFilterValues, DistinctCap)));

    /// <summary>The settings, bounded, and the page size for a table with <paramref name="visibleColumns"/> columns.</summary>
    /// <param name="visibleColumns">Columns the reader sees.</param>
    /// <returns>The paging block of the frame.</returns>
    public TablePagingDto For(int visibleColumns)
    {
        var max = Math.Clamp(MaxRows, 1, Application.Documents.GetTableSliceHandler.MaxHeadRows);
        var min = Math.Clamp(MinRows, 1, max);
        var budget = Math.Max(1, CellBudget);
        return new TablePagingDto(budget, min, max, Math.Clamp(budget / Math.Max(50, visibleColumns), min, max));
    }
}
