// src/Ecr.Application/Ports/IExternalEventIdSource.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §1, §3): типовий текст запиту рядків вʼюхи потоку (<see cref="IExternalTableSource"/>)
/// і її типова колонка часу. ✎ fx-calc-streams-live-ready (AC-2): окремого читання ID сирої вʼюхи більше немає — ID-звірка
/// йде тим самим запитом потоку, що й читання рядків (<c>CalcSubjectSyncHandler</c>).
/// </summary>
/// <remarks>⛔ Лише ЧИТАННЯ (<c>D-44</c>): адаптер виконує тільки <c>SELECT</c>.</remarks>
public interface IExternalEventIdSource
{
    /// <summary>Транспорт, який реалізує адаптер.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>Колонка часу, за якою типово фільтрується вʼюха, коли потік не назвав власної.</summary>
    public string DefaultRangeColumn { get; }

    /// <summary>
    /// Текст запиту рядків вʼюхи для <see cref="IExternalTableSource"/>: межі — <c>@PeriodStart</c> (включно) і
    /// <c>@PeriodEnd</c> (виключно) за <paramref name="rangeColumn"/>; з <paramref name="modifiedColumn"/> — ще
    /// <c>@Modified</c> (лише змінені після водяного знаку).
    /// </summary>
    /// <param name="view">Ім'я вʼюхи.</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="modifiedColumn">Колонка водяного знаку; <c>null</c> — без фільтра зміни.</param>
    public string ViewQuery(string view, string rangeColumn, string? modifiedColumn);

    /// <summary>
    /// ✎ integ-calc-streams-live (огляд #1118 LOW-3): чи перевизначено запит ключем налаштувань сервера (для потоку —
    /// <c>Sql:CalcSubject:&lt;код&gt;</c>); тоді адаптер читає його, а не запит із визначення потоку. Типово — ні.
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="queryKey">Ключ налаштувань.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct) => Task.FromResult(false);
}
