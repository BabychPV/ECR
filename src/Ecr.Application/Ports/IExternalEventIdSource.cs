// src/Ecr.Application/Ports/IExternalEventIdSource.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §1, §3): типовий текст запиту рядків вʼюхи потоку (<see cref="IExternalTableSource"/>)
/// і її типова колонка часу. ✎ fx-calc-streams-live-ready (AC-2): окремого читання ID сирої вʼюхи більше немає — ID-звірка
/// йде тим самим запитом потоку, що й читання рядків (<c>CalcSubjectSyncHandler</c>).
/// </summary>
/// <remarks>⛔ READ only (<c>D-44</c>): the adapter executes only <c>SELECT</c>.</remarks>
public interface IExternalEventIdSource
{
    /// <summary>Transport implemented by the adapter.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>Колонка часу, за якою типово фільтрується вʼюха, коли потік не назвав власної.</summary>
    public string DefaultRangeColumn { get; }

    /// <summary>
    /// Text of the view-row query for <see cref="IExternalTableSource"/>: bounds — <c>@PeriodStart</c> (inclusive) and
    /// <c>@PeriodEnd</c> (exclusive) by <paramref name="rangeColumn"/>; with <paramref name="modifiedColumn"/> — also
    /// <c>@Modified</c> (only those changed after the watermark).
    /// </summary>
    /// <param name="view">View name.</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="modifiedColumn">Watermark column; <c>null</c> — without a change filter.</param>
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
    /// <param name="view">View name.</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="idColumn">Stream event ID column.</param>
    public string? IdQuery(string view, string rangeColumn, string idColumn) => null;

    /// <summary>
    /// ✎ integ-pi-read-architecture: текст ПРОБИ змін — лише «ID, час зміни» подій таблиці <paramref name="from"/> (як у власному
    /// запиті потоку) за межами <c>@PeriodStart</c> (включно) і <c>@PeriodEnd</c> (виключно) колонки <paramref name="rangeColumn"/>,
    /// без інших умов. Для вʼюх подій AF це заголовок події без значень атрибутів — на порядки дешевше за повне читання.
    /// <c>null</c> — адаптер проби не вміє, синк читає кожен місяць повністю.
    /// </summary>
    /// <param name="from">Table (name chain from the query, verified by parsing).</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="idColumn">Table ID column.</param>
    /// <param name="modifiedColumn">Table change time column.</param>
    public string? ProbeQuery(string from, string rangeColumn, string idColumn, string modifiedColumn) => null;

    /// <summary>
    /// ✎ integ-pi-read-architecture: текст ОДНОГО читання таблиці <paramref name="from"/> для локального виконання гілок власного
    /// запиту — лише колонки <paramref name="columns"/> і межі <c>@PeriodStart</c> (включно) / <c>@PeriodEnd</c> (виключно) колонки
    /// <paramref name="rangeColumn"/>, без інших умов. <c>null</c> — адаптер не вміє, гілки читаються джерелом по одній.
    /// </summary>
    /// <param name="from">Table (name chain from the query, verified by parsing).</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="columns">Columns.</param>
    public string? TableQuery(string from, string rangeColumn, IReadOnlyList<string> columns) => null;

    /// <summary>
    /// ✎ integ-calc-streams-live (review #1118 LOW-3): whether the query is overridden by a server settings key (for a stream —
    /// <c>Sql:CalcSubject:&lt;code&gt;</c>); then the adapter reads it rather than the query from the stream definition. By default — no.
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
