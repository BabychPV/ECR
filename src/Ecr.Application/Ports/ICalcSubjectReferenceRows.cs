// src/Ecr.Application/Ports/ICalcSubjectReferenceRows.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ calc-pi-2b: stored rows of the reference streams of a calculation (<c>calc.CalcSubjectSourceRow</c>) for <c>STREAMVALUE</c> —
/// the script module reads them once per binding, before computing (the expression dialect is synchronous).
/// </summary>
public interface ICalcSubjectReferenceRows
{
    /// <summary>Rows of streams with codes <paramref name="streamCodes"/> (case-insensitive) whose time (<c>RowDate ?? SourceTime</c>) is earlier than <paramref name="until"/>.</summary>
    /// <param name="streamCodes">Stream codes (<c>calc.CalcSubject.Code</c>).</param>
    /// <param name="until">Time bound, exclusive (the day after the end of the period).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectReferenceRow>> ReadAsync(
        IReadOnlyCollection<string> streamCodes, DateTime until, CancellationToken ct);
}

/// <summary>Stored row of a reference stream.</summary>
/// <param name="StreamCode">Stream code (as in the configuration).</param>
/// <param name="RowKey">Row key.</param>
/// <param name="SourceTime">Event time (UTC).</param>
/// <param name="RowDate">Row date.</param>
/// <param name="ValuesJson">Values (<c>CalcSubjectValues</c>).</param>
public sealed record CalcSubjectReferenceRow(
    string StreamCode, string RowKey, DateTime SourceTime, DateTime? RowDate, string ValuesJson);
