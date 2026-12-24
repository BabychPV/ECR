using System.Text.Json.Serialization;

namespace Ecr.Application.Documents.TableQuery;

/// <summary>
/// One filter condition of the table view (doc-server-paging §2). Same shape and meaning as the client engine's
/// <c>QueryFilter</c> (<c>features/grid/tableQuery.ts</c>, #1415): the golden fixture
/// <c>tests/fixtures/table-query-matrix.json</c> holds both engines to one result.
/// </summary>
/// <param name="Col">Column code.</param>
/// <param name="Op">
/// Operator: <c>eq ne lt le gt ge between contains equals startsWith in inPeriod empty notEmpty</c>.
/// </param>
/// <param name="V">First operand.</param>
/// <param name="V2">Second operand (<c>between</c>).</param>
/// <param name="Vs">Values of <c>in</c> (lookup id / <c>true</c> / <c>false</c> / <c>''</c> for blank).</param>
public sealed record QueryFilter(
    [property: JsonPropertyName("col")] string Col,
    [property: JsonPropertyName("op")] string Op,
    [property: JsonPropertyName("v")] string? V = null,
    [property: JsonPropertyName("v2")] string? V2 = null,
    [property: JsonPropertyName("vs")] IReadOnlyList<string>? Vs = null);

/// <summary>One sort level of the table view.</summary>
/// <param name="Col">Column code.</param>
/// <param name="Dir"><c>asc</c> or <c>desc</c>.</param>
public sealed record QuerySort(
    [property: JsonPropertyName("col")] string Col,
    [property: JsonPropertyName("dir")] string Dir);

/// <summary>Filters and sort levels of one «Apply».</summary>
/// <param name="Filters">Conditions, all must hold.</param>
/// <param name="Sort">Sort levels, first one first.</param>
/// <param name="ManualOnly">
/// Only rows with a manual value the reader sees (<see cref="ManualCellIndex"/>): the other conditions, the sort and the counts are over
/// those rows, as in a table of one page.
/// </param>
public sealed record TableViewQuery(
    [property: JsonPropertyName("filters")] IReadOnlyList<QueryFilter> Filters,
    [property: JsonPropertyName("sort")] IReadOnlyList<QuerySort> Sort,
    [property: JsonPropertyName("manualOnly")] bool ManualOnly = false);

/// <summary>A column as the engine sees it: only what the reader may see (masked columns are not passed).</summary>
/// <param name="Code">Column code.</param>
/// <param name="DataType"><c>CellDataType</c> name, as in <c>ColumnDto.DataType</c>.</param>
/// <param name="Scale">Rounding scale of numbers; <c>null</c> - no rounding.</param>
/// <param name="DefaultValue">Column default of an unfilled cell.</param>
/// <param name="LookupRegistryDefId">Registry of a lookup column (labels for sorting).</param>
public sealed record QueryColumn(
    string Code, string DataType, int? Scale = null, string? DefaultValue = null, int? LookupRegistryDefId = null);

/// <summary>A row as the engine sees it.</summary>
/// <param name="RowKey">Row key.</param>
/// <param name="RowKind">Row kind (<c>Group</c>, <c>Header</c>, <c>Balance</c>, <c>Note</c>, data kinds).</param>
/// <param name="ParentRowKey">Row key of the template parent; <c>null</c> - none.</param>
/// <param name="Cells">
/// Cell values by column code in their client form (<c>JsValues.FromCell</c>): <c>null</c>, string, bool or
/// double. A masked cell is simply absent, as in the page the reader gets.
/// </param>
/// <param name="Defaults">Row defaults by column code (<c>RowDto.Defaults</c>).</param>
public sealed record QueryRow(
    string RowKey,
    string RowKind,
    string? ParentRowKey,
    IReadOnlyDictionary<string, object?> Cells,
    IReadOnlyDictionary<string, string>? Defaults = null);

/// <summary>«k of n» of a group row.</summary>
/// <param name="Shown">Data rows of the subtree that match.</param>
/// <param name="Total">Data rows of the subtree.</param>
public readonly record struct GroupCount(int Shown, int Total);

/// <summary>Result of <see cref="TableQueryEngine.Apply"/>.</summary>
/// <param name="Order">Row keys in display order.</param>
/// <param name="Matched">Shown data rows.</param>
/// <param name="Total">All data rows.</param>
/// <param name="Groups">«k of n» per group row.</param>
/// <param name="Dropped">Column codes of conditions whose column is unknown.</param>
public sealed record QueryOutcome(
    IReadOnlyList<string> Order,
    int Matched,
    int Total,
    IReadOnlyDictionary<string, GroupCount> Groups,
    IReadOnlyList<string> Dropped);

/// <summary>One value of a set filter list with its number of data rows.</summary>
/// <param name="Value">Value as text (<c>''</c> - blank).</param>
/// <param name="Count">Data rows holding it.</param>
public readonly record struct DistinctCount(string Value, int Count);
