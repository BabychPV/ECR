namespace Ecr.Application.Calculations;

/// <summary>F200: why a number of a methodology cannot be divided between permits; <see cref="Nothing"/> - it can.</summary>
public enum ResultWhole : byte
{
    /// <summary>The number is one result.</summary>
    Nothing,

    /// <summary>The cell adds up the results of several substances: a part would belong to none of them.</summary>
    SeveralResults,

    /// <summary>The result was written before the table was stored with it (D-401): a report cannot find its row.</summary>
    PlaceUnknown,
}

/// <summary>F200: the result a number of a <c>Calculated</c> column is.</summary>
/// <param name="MethodologyId">Methodology, whatever its version.</param>
/// <param name="OutputCode">Output.</param>
/// <param name="SubstanceEntryId">Substance; <c>null</c> - the output has none.</param>
/// <param name="Whole">Why the number is not one result.</param>
public sealed record ResultOrigin(int MethodologyId, string OutputCode, long? SubstanceEntryId, ResultWhole Whole = ResultWhole.Nothing);

/// <summary>F200: numbers of <c>Calculated</c> columns by instance, row and column.</summary>
/// <param name="cells">The numbers with their origin.</param>
public sealed class ResultNumbers(
    IReadOnlyDictionary<(long InstanceId, long RowId, int ColumnId), (Domain.ValueObjects.CellValueData Value, ResultOrigin Origin)> cells)
{
    /// <summary>No number.</summary>
    public static ResultNumbers None { get; } =
        new(new Dictionary<(long InstanceId, long RowId, int ColumnId), (Domain.ValueObjects.CellValueData Value, ResultOrigin Origin)>());

    /// <summary>The number of a cell with its origin; <c>null</c> - there is none.</summary>
    /// <param name="instanceId">Table instance.</param>
    /// <param name="rowId">Row.</param>
    /// <param name="columnId">Column.</param>
    public (Domain.ValueObjects.CellValueData Value, ResultOrigin Origin)? Find(long instanceId, long rowId, int columnId)
        => cells.TryGetValue((instanceId, rowId, columnId), out var found) ? found : null;
}

/// <summary>F200: the origin of the number of one cell.</summary>
/// <param name="TableInstanceId">Instance of the viewed month.</param>
/// <param name="TableRowId">Row.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="Origin">Where the number comes from.</param>
public sealed record CellOrigin(long TableInstanceId, long TableRowId, int ColumnDefId, ResultOrigin Origin);
