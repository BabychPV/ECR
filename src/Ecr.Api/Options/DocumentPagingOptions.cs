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

    /// <summary>Cells per page.</summary>
    public int CellBudget { get; set; } = 6000;

    /// <summary>Smallest page.</summary>
    public int MinRows { get; set; } = 20;

    /// <summary>Largest page and the most rows one request may ask for (never above the slice handler's limit).</summary>
    public int MaxRows { get; set; } = 2000;

    /// <summary>The settings, bounded, and the page size for a table with <paramref name="visibleColumns"/> columns.</summary>
    /// <param name="visibleColumns">Columns the reader sees.</param>
    /// <returns>The paging block of the frame.</returns>
    public TablePagingDto For(int visibleColumns)
    {
        var max = Math.Clamp(MaxRows, 1, Application.Documents.GetTableSliceHandler.MaxHeadRows);
        var min = Math.Clamp(MinRows, 1, max);
        var budget = Math.Max(1, CellBudget);
        return new TablePagingDto(budget, min, max, Math.Clamp(budget / Math.Max(1, visibleColumns), min, max));
    }
}
