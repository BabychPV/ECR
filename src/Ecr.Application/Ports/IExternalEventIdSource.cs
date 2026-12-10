// src/Ecr.Application/Ports/IExternalEventIdSource.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §1, §3): ID подій вʼюхи джерела за вікно часу — для ID-звірки потоку
/// (еталон legacy <c>*_ID_Get</c>), і типовий текст запиту рядків вʼюхи (<see cref="IExternalTableSource"/>).
/// </summary>
/// <remarks>⛔ Лише ЧИТАННЯ (<c>D-44</c>): адаптер виконує тільки <c>SELECT</c>.</remarks>
public interface IExternalEventIdSource
{
    /// <summary>Транспорт, який реалізує адаптер.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>Колонка часу, за якою типово фільтрується вʼюха, коли потік не назвав власної.</summary>
    public string DefaultRangeColumn { get; }

    /// <summary>
    /// ID подій вʼюхи <paramref name="view"/>, чий час <paramref name="rangeColumn"/> у [<paramref name="fromUtc"/>;
    /// <paramref name="toUtc"/>).
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="view">Ім'я вʼюхи.</param>
    /// <param name="idColumn">Колонка ID події.</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="fromUtc">Початок (включно).</param>
    /// <param name="toUtc">Кінець (виключно).</param>
    /// <param name="maxIds">Стеля; більше — <see cref="ExternalEventIds.Truncated"/>.</param>
    /// <param name="ct">Скасування.</param>
    public Task<ExternalEventIds> ReadEventIdsAsync(
        int dataSourceId, string view, string idColumn, string rangeColumn, DateTime fromUtc, DateTime toUtc, int maxIds,
        CancellationToken ct);

    /// <summary>
    /// Текст запиту рядків вʼюхи для <see cref="IExternalTableSource"/>: межі — <c>@PeriodStart</c> (включно) і
    /// <c>@PeriodEnd</c> (виключно) за <paramref name="rangeColumn"/>; з <paramref name="modifiedColumn"/> — ще
    /// <c>@Modified</c> (лише змінені після водяного знаку).
    /// </summary>
    /// <param name="view">Ім'я вʼюхи.</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="modifiedColumn">Колонка водяного знаку; <c>null</c> — без фільтра зміни.</param>
    public string ViewQuery(string view, string rangeColumn, string? modifiedColumn);
}

/// <summary>ID подій вікна.</summary>
/// <param name="Ids">Ідентифікатори (без повторів).</param>
/// <param name="Truncated">За стелею лишилися ще: перелік НЕПОВНИЙ — видаляти за ним не можна.</param>
public sealed record ExternalEventIds(IReadOnlyCollection<string> Ids, bool Truncated);
