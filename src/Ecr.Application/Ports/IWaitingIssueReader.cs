// src/Ecr.Application/Ports/IWaitingIssueReader.cs
using Ecr.Application.Documents.Waiting;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>Reads the waiting values of a document with what a person needs to decide about them.</summary>
public interface IWaitingIssueReader
{
    /// <summary>Waiting values of the document in the given periods. One command when nothing waits.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Periods of the instances.</param>
    /// <param name="language">Language of the names of registry entries.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<WaitingIssueFacts> ReadAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, string language, CancellationToken ct);
}

/// <summary>What is known about the waiting values of a document; no rights are applied.</summary>
/// <param name="Rows">Values.</param>
/// <param name="States">States of the sheets of the document by sheet, copy and period.</param>
public sealed record WaitingIssueFacts(
    IReadOnlyList<WaitingIssueRow> Rows, IReadOnlyDictionary<(int SheetDefId, long? CopyId, int PeriodKey), WaitingSheetState> States)
{
    /// <summary>Nothing waits.</summary>
    public static WaitingIssueFacts None { get; } = new([], new Dictionary<(int SheetDefId, long? CopyId, int PeriodKey), WaitingSheetState>());
}

/// <summary>A waiting value and its cell.</summary>
/// <param name="Value">The stored value.</param>
/// <param name="SheetDefId">Sheet of the cell.</param>
/// <param name="SheetCopyId">Its copy; <c>null</c> — the original.</param>
/// <param name="TableCode">Table.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="DataType">Type of the column.</param>
/// <param name="Scale">Digits after the point the table shows; <c>null</c> — not a number.</param>
/// <param name="Shared">The value belongs to every period of the year.</param>
/// <param name="RowExists">Whether the row is in the table; <c>false</c> — the source brings a new one.</param>
/// <param name="Approved">What stands in the cell, as text; <c>null</c> — it is empty.</param>
/// <param name="ApprovedText">The same as stored text (<see cref="WaitingValueText"/>), to compare and not to show.</param>
/// <param name="Source">What the source has, as text; <c>null</c> — it clears the cell.</param>
/// <param name="SourceName">Name of the source for a person; <c>null</c> — a permit, or the source is gone.</param>
/// <param name="LeftBy">Who decided to leave the approved value.</param>
public sealed record WaitingIssueRow(
    WaitingCellValue Value,
    int SheetDefId,
    long? SheetCopyId,
    string TableCode,
    string ColumnCode,
    CellDataType DataType,
    byte? Scale,
    bool Shared,
    bool RowExists,
    string? Approved,
    string? ApprovedText,
    string? Source,
    string? SourceName,
    string? LeftBy);
