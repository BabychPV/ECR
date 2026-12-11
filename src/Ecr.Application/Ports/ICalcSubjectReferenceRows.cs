// src/Ecr.Application/Ports/ICalcSubjectReferenceRows.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ calc-pi-2b: збережені рядки довідкових потоків розрахунку (<c>calc.CalcSubjectSourceRow</c>) для <c>STREAMVALUE</c> —
/// модуль скрипта читає їх раз на прив'язку, до обчислення (діалект виразів синхронний).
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
