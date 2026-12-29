namespace Ecr.Application.Documents.Dto;

/// <summary>F13: new rows that approved months do not take. They count there only after the month is returned to work.</summary>
/// <param name="Months">The approved months the reader may see, named by the kind of the periods of the project; <c>null</c> - he sees none of them.</param>
/// <param name="HiddenMonths">There are others, which he may not see.</param>
/// <param name="RowNames">The first of the rows, as the table shows them: the number of the row, never a technical key.</param>
/// <param name="Rows">How many rows there are.</param>
public sealed record RowsLeftOutDto(string? Months, bool HiddenMonths, IReadOnlyList<string> RowNames, int Rows);
