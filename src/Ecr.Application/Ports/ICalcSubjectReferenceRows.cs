// src/Ecr.Application/Ports/ICalcSubjectReferenceRows.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ calc-pi-2b: stored rows of the reference streams of a calculation (<c>calc.CalcSubjectSourceRow</c>) for <c>STREAMVALUE</c> —
/// the script module reads them once per binding, before computing (the expression dialect is synchronous).
/// </summary>
public interface ICalcSubjectReferenceRows
{
    /// <summary>Рядки потоків із кодами <paramref name="streamCodes"/> (без регістру), час яких (<c>RowDate ?? SourceTime</c>) раніший за <paramref name="until"/>.</summary>
    /// <param name="streamCodes">Коди потоків (<c>calc.CalcSubject.Code</c>).</param>
    /// <param name="until">Межа часу, виключно (наступний день після кінця періоду).</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CalcSubjectReferenceRow>> ReadAsync(
        IReadOnlyCollection<string> streamCodes, DateTime until, CancellationToken ct);
}

/// <summary>Збережений рядок довідкового потоку.</summary>
/// <param name="StreamCode">Код потоку (як у конфігурації).</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="SourceTime">Час події (UTC).</param>
/// <param name="RowDate">Дата рядка.</param>
/// <param name="ValuesJson">Значення (<c>CalcSubjectValues</c>).</param>
public sealed record CalcSubjectReferenceRow(
    string StreamCode, string RowKey, DateTime SourceTime, DateTime? RowDate, string ValuesJson);
