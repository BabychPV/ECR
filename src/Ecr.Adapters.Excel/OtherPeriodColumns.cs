using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Columns whose cells are kept in the row of another period than the one of the workbook: the row version of the workbook
/// says nothing about them.
/// </summary>
internal static class OtherPeriodColumns
{
    private static readonly HashSet<int> None = [];

    /// <summary>Such columns by table; a table without them is not in the answer.</summary>
    /// <param name="router">Who owns the cells of a column; <c>null</c> - every cell lies in its own row.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Period of the workbook.</param>
    /// <param name="tables">Tables of the workbook.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyDictionary<int, HashSet<int>>> ByTableAsync(
        IMonthColumnRouter? router, long documentId, PeriodKey period, IEnumerable<TableDef> tables, CancellationToken ct)
    {
        var found = new Dictionary<int, HashSet<int>>();
        if (router is not { Enabled: true }
            || await router.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is not { } document)
        {
            return found;
        }

        foreach (var table in tables.DistinctBy(t => t.Id))
        {
            var columns = await router.ForeignColumnsAsync(document, table, period, ct).ConfigureAwait(false);
            if (columns.Count > 0)
            {
                found[table.Id] = [.. columns.Select(c => c.Column.Id)];
            }
        }

        return found;
    }

    /// <summary>Such columns of one table instance; a sheet copy keeps all its cells in its own rows.</summary>
    public static IReadOnlySet<int> Of(IReadOnlyDictionary<int, HashSet<int>> byTable, int tableDefId, long? sheetCopyId)
        => sheetCopyId is null && byTable.TryGetValue(tableDefId, out var columns) ? columns : None;
}
