namespace Ecr.Application.Documents.TableQuery;

/// <summary>C# port of the client table filter engine (<c>features/grid/tableQuery.ts</c>) - not implemented yet.</summary>
public static class TableQueryEngine
{
    /// <summary>Applies the query.</summary>
    /// <param name="columns">Readable columns.</param>
    /// <param name="rows">All rows in natural order.</param>
    /// <param name="query">Filters and sort.</param>
    /// <param name="locale">UI language of the reader.</param>
    /// <param name="labelOf">Display label of a lookup value.</param>
    /// <returns>The view.</returns>
    public static QueryOutcome Apply(
        IReadOnlyList<QueryColumn> columns,
        IReadOnlyList<QueryRow> rows,
        TableViewQuery query,
        string? locale,
        Func<QueryColumn, string, string?>? labelOf = null)
        => throw new NotImplementedException();

    /// <summary>Values of a column with their number of data rows.</summary>
    /// <param name="rows">All rows.</param>
    /// <param name="column">Column.</param>
    /// <returns>Distinct values.</returns>
    public static IReadOnlyList<DistinctCount> Distinct(IReadOnlyList<QueryRow> rows, QueryColumn column)
        => throw new NotImplementedException();
}
