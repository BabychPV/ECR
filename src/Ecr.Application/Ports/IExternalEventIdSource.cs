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
    /// ✎ PERF-3 (аудит calc-perf): текст запиту ЛИШЕ колонки ID подій типової вʼюхи за ті самі межі, що
    /// <see cref="ViewQuery"/> без водяного знаку (<c>@PeriodStart</c> включно, <c>@PeriodEnd</c> виключно за
    /// <paramref name="rangeColumn"/>), — для ID-звірки синку, коли повні рядки потрібні лише з дельти. <c>null</c> — адаптер
    /// проєкції не вміє, звірка читає <see cref="ViewQuery"/> цілком.
    /// </summary>
    /// <remarks>
    /// ⛔ Ті самі рядки, що <see cref="ViewQuery"/> (той самий фільтр, без водяного знаку): інакше подія, якої немає в проєкції,
    /// вважалась би видаленою. Порядок рядків не потрібен.
    /// </remarks>
    /// <param name="view">Ім'я вʼюхи.</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="idColumn">Колонка ID подій потоку.</param>
    public string? IdQuery(string view, string rangeColumn, string idColumn) => null;

    /// <summary>
    /// ✎ integ-pi-read-architecture: текст ПРОБИ змін — лише «ID, час зміни» подій таблиці <paramref name="from"/> (як у власному
    /// запиті потоку) за межами <c>@PeriodStart</c> (включно) і <c>@PeriodEnd</c> (виключно) колонки <paramref name="rangeColumn"/>,
    /// без інших умов. Для вʼюх подій AF це заголовок події без значень атрибутів — на порядки дешевше за повне читання.
    /// <c>null</c> — адаптер проби не вміє, синк читає кожен місяць повністю.
    /// </summary>
    /// <param name="from">Таблиця (ланцюжок імен із запиту, перевірений розбором).</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="idColumn">Колонка ID таблиці.</param>
    /// <param name="modifiedColumn">Колонка часу зміни таблиці.</param>
    public string? ProbeQuery(string from, string rangeColumn, string idColumn, string modifiedColumn) => null;

    /// <summary>
    /// ✎ integ-pi-read-architecture: текст ОДНОГО читання таблиці <paramref name="from"/> для локального виконання гілок власного
    /// запиту — лише колонки <paramref name="columns"/> і межі <c>@PeriodStart</c> (включно) / <c>@PeriodEnd</c> (виключно) колонки
    /// <paramref name="rangeColumn"/>, без інших умов. <c>null</c> — адаптер не вміє, гілки читаються джерелом по одній.
    /// </summary>
    /// <param name="from">Таблиця (ланцюжок імен із запиту, перевірений розбором).</param>
    /// <param name="rangeColumn">Колонка часу.</param>
    /// <param name="columns">Колонки.</param>
    public string? TableQuery(string from, string rangeColumn, IReadOnlyList<string> columns) => null;

    /// <summary>
    /// ✎ integ-calc-streams-live (огляд #1118 LOW-3): чи перевизначено запит ключем налаштувань сервера (для потоку —
    /// <c>Sql:CalcSubject:&lt;код&gt;</c>); тоді адаптер читає його, а не запит із визначення потоку. Типово — ні.
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="queryKey">Ключ налаштувань.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// ✎ integ-pi-sync-own-query: відбиток перевизначеного запиту (<see cref="HasQueryOverrideAsync"/>) для підпису конфігурації
    /// синку — зміна тексту перевизначення змінює відбиток, і синк перечитує діапазон повністю. <c>null</c> — не перевизначено.
    /// Типово — сама ознака перевизначення (адаптер, що знає текст, віддає його хеш; сам текст порт не покидає).
    /// </summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="queryKey">Ключ налаштувань.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<string?> QueryOverrideStampAsync(int dataSourceId, string queryKey, CancellationToken ct)
        => await HasQueryOverrideAsync(dataSourceId, queryKey, ct).ConfigureAwait(false) ? "set" : null;
}
