// src/Ecr.Infrastructure/Jobs/CoverageDetails.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Подробиці події журналу покриття (<c>itg.CollectionCoverage.Details</c>) КОНВЕРТОМ
/// <c>{"k":…,"p":{…}}</c> із ключем <c>coverageEvents.*</c>, а не готовою фразою.
/// </summary>
/// <remarks>
/// ⛔ Мова читача в момент запису невідома, тож готова українська фраза в базі показується
/// українською і в англійському інтерфейсі. Форма та сама, що в <c>CollectionRunner</c>
/// (<c>coverageEvents.sourceDataRefused</c>); клієнт розгортає її в
/// <c>collectionRunMessage.ts</c>. Старі рядки без конверта клієнт показує як є.
///
/// ⚠ Контракт не змінено: <c>Details</c> лишається рядком. Конверт мусить вміститися в
/// <see cref="CollectionCoverage.MaxDetailsLength"/> — обрізаний JSON не читається, тож
/// вільний текст (<c>reason</c>) скорочується ДО кодування, а не після.
/// </remarks>
public static class CoverageDetails
{
    /// <summary>Стеля вільного тексту причини; решта конверта — ключ і короткі параметри.</summary>
    private const int MaxReasonLength = 300;

    /// <summary>Limit of a name or an identifier where an envelope holds several of them.</summary>
    private const int MaxLabelLength = 100;

    public const string PeriodClosedKey = "coverageEvents.periodClosed";
    public const string PeriodMissingKey = "coverageEvents.periodMissing";
    public const string PointCeilingKey = "coverageEvents.pointCeiling";
    public const string KeptManualKey = "coverageEvents.keptManual";
    public const string KeptManualCellsKey = "coverageEvents.keptManualCells";
    public const string WriteConflictKey = "coverageEvents.writeConflict";
    public const string NeedsConfirmationKey = "coverageEvents.needsConfirmation";
    public const string DocumentsNotWrittenKey = "coverageEvents.documentsNotWritten";
    public const string CellRejectedKey = "coverageEvents.cellRejected";
    public const string ApprovedMonthKey = "coverageEvents.approvedMonth";
    public const string DoubleMappingKey = "coverageEvents.doubleMapping";
    public const string PartialCoverageKey = "coverageEvents.partialCoverage";
    public const string NoDataKey = "coverageEvents.noData";
    public const string RowWindowStaleKey = "coverageEvents.rowWindowStale";
    public const string EventWriteFailedKey = "coverageEvents.eventWriteFailed";
    public const string EventWritePartialKey = "coverageEvents.eventWritePartial";
    public const string EventRowNotCreatedKey = "coverageEvents.eventRowNotCreated";

    public const string EventRemovalSourceEmptyKey = "coverageEvents.eventRemovalSourceEmpty";
    public const string EventRemovalKeptManualKey = "coverageEvents.eventRemovalKeptManual";

    public const string EventRemovalLimitKey = "coverageEvents.eventRemovalLimit";
    public const string EventRemovalSheetSubmittedKey = "coverageEvents.eventRemovalSheetSubmitted";

    public const string EventTemplateOverlapKey = "coverageEvents.eventTemplateOverlap";

    public const string EventsTruncatedKey = "coverageEvents.eventsTruncated";

    /// <summary>Two events have the same start on the same equipment: both are written, but can be told apart by their identifiers only.</summary>
    public const string EventsSameStartKey = "coverageEvents.eventsSameStart";

    /// <summary>One event has two rows, made through two mappings of the same table.</summary>
    public const string EventTwoRowsKey = "coverageEvents.eventTwoRows";

    /// <summary>F105: an event with a row that no mapping of the table takes any more.</summary>
    public const string EventNoTemplateTakesKey = "coverageEvents.eventNoTemplateTakes";

    /// <summary>F105: the same for many events of one month: one line with their number.</summary>
    public const string EventsNoTemplateTakesKey = "coverageEvents.eventsNoTemplateTakes";

    /// <summary>Cells named in a line about many.</summary>
    private const int CellsNamed = 3;

    /// <summary>Rows named in a line about many.</summary>
    private const int RowsNamed = 3;

    /// <summary>D-464: обрізання сторінками зі стелею й ключем, яким її підняти (замінює <see cref="EventsTruncatedKey"/>).</summary>
    public const string EventsTruncatedCapKey = "coverageEvents.eventsTruncatedCap";

    /// <summary>D-464: аркуш затверджений — записи й видалення подій періоду пропущено (одна подія на період).</summary>
    public const string EventSheetLockedKey = "coverageEvents.eventSheetLocked";

    /// <summary>D-464: подія ще триває, а її період закрито — рядка не буде (одна подія на період за прогін).</summary>
    public const string EventOpenAtPeriodCloseKey = "coverageEvents.eventOpenAtPeriodClose";

    /// <summary>D-464: початок прив'язаної події переїхав в інший період — рядок лишився у старому.</summary>
    public const string EventPeriodChangedKey = "coverageEvents.eventPeriodChanged";

    /// <summary>
    /// D-464: подій у вікні більше, ніж дочитали стелею сторінок: пізніші за <paramref name="after"/> не синхронізовано,
    /// видалення зниклих вимкнено. Повідомлення називає стелю (<paramref name="maxPages"/> × <paramref name="pageSize"/>)
    /// і ключ, яким її підняти.
    /// </summary>
    public static string EventsTruncatedCap(int count, int pages, object after, int maxPages, int pageSize)
        => Encode(
            EventsTruncatedCapKey,
            ("count", Text(count)),
            ("pages", Text(pages)),
            ("after", Text(after)),
            ("maxPages", Text(maxPages)),
            ("pageSize", Text(pageSize)),
            ("cap", Text((long)maxPages * pageSize)));

    /// <summary>
    /// D-464: аркуш періоду затверджений — <paramref name="writes"/> подій не записано і
    /// <paramref name="removals"/> зниклих не видалено; дійдуть після повернення аркуша.
    /// </summary>
    public static string EventSheetLocked(int writes, int removals, object status)
        => Encode(EventSheetLockedKey, ("writes", Text(writes)), ("removals", Text(removals)), ("status", Text(status)));

    /// <summary>D-464: <paramref name="count"/> подій закритого періоду ще тривають у PI — рядків не буде.</summary>
    public static string EventOpenAtPeriodClose(int count)
        => Encode(EventOpenAtPeriodCloseKey, ("count", Text(count)));

    /// <summary>
    /// D-464: початок події <paramref name="eventId"/> тепер у періоді <paramref name="to"/> (<c>null</c> — періоду немає),
    /// рядок <paramref name="rowKey"/> лишився в <paramref name="from"/> і не переноситься.
    /// </summary>
    public static string EventPeriodChanged(object eventId, object rowKey, int from, int? to)
        => Encode(
            EventPeriodChangedKey,
            ("eventId", Text(eventId)),
            ("rowKey", Text(rowKey)),
            ("from", Text(from)),
            ("to", to is { } target ? Text(target) : "—"));

    /// <summary>
    /// Подій у вікні більше, ніж дочитали сторінками (L3-07): пізніші за <paramref name="after"/> цим прогоном не
    /// синхронізовано, видалення зниклих пропущено.
    /// </summary>
    public static string EventsTruncated(int count, int pages, object after)
        => Encode(EventsTruncatedKey, ("count", Text(count)), ("pages", Text(pages)), ("after", Text(after)));

    /// <summary>Масове видалення зниклих подій перевищило ліміт: за мапінгом нічого не видалено до ручного підтвердження.</summary>
    public static string EventRemovalLimit(int candidates, int limit, int linked)
        => Encode(
            EventRemovalLimitKey,
            ("count", Text(candidates)),
            ("limit", Text(limit)),
            ("linked", Text(linked)));

    /// <summary>Події немає в джерелі, але аркуш рядка затверджений: рядок не видалено.</summary>
    public static string EventRemovalSheetSubmitted(object eventId, object rowKey, object status)
        => Encode(
            EventRemovalSheetSubmittedKey,
            ("eventId", Text(eventId)),
            ("rowKey", Text(rowKey)),
            ("status", Text(status)));

    /// <summary>Одна подія в двох братніх шаблонах з різними значеннями атрибутів; береться перший за порядком.</summary>
    public static string EventTemplateOverlap(object eventId, object template, object otherTemplate)
        => Encode(
            EventTemplateOverlapKey,
            ("eventId", Text(eventId)),
            ("template", Text(template)),
            ("other", Text(otherTemplate)));

    /// <summary>Джерело віддало нуль подій при N прив'язаних у БД: видалення пропущено (гард «повної звірки»).</summary>
    public static string EventRemovalSourceEmpty(int linked)
        => Encode(EventRemovalSourceEmptyKey, ("count", Text(linked)));

    /// <summary>Події немає в джерелі, але рядок має правку людини: рядок не видалено.</summary>
    public static string EventRemovalKeptManual(object eventId, object rowKey)
        => Encode(EventRemovalKeptManualKey, ("eventId", Text(eventId)), ("rowKey", Text(rowKey)));

    /// <summary>Період не відкритий для запису (або невідомий — <c>null</c>).</summary>
    public static string PeriodNotOpen(object? state)
        => state is null
            ? Encode(PeriodMissingKey)
            : Encode(PeriodClosedKey, ("state", Text(state)));

    /// <summary>D-462 (Q-17): комірку колонки закритого періоду-власника не записано.</summary>
    public static string OwnerPeriodClosed(string cell)
    {
        // `rowKey:columnCode@periodKey` — від патчера (D-462); ключ той самий, що «період закритий».
        var at = cell.LastIndexOf('@');
        return at < 0
            ? Encode(PeriodClosedKey, ("state", Text(Domain.Enums.PeriodState.Closed)), ("cell", Text(cell)))
            : Encode(
                PeriodClosedKey,
                ("state", Text(Domain.Enums.PeriodState.Closed)),
                ("cell", Text(cell[..at])),
                ("period", Text(cell[(at + 1)..])));
    }

    /// <summary>Поле має більше точок за період, ніж стеля згортки.</summary>
    public static string PointCeiling(object field, int limit)
        => Encode(PointCeilingKey, ("field", Text(field)), ("limit", Text(limit)));

    /// <summary>Згортка за часом скінченого періоду покрила менше порогу — число записано, але неповне (D2-02).</summary>
    /// <remarks>Частка — з двома знаками після коми, інваріантно: це параметр рядка, а не число для обчислень.</remarks>
    public static string PartialCoverage(object field, int mapId, decimal percentGood, decimal minPercentGood)
        => Encode(
            PartialCoverageKey,
            ("field", Text(field)),
            ("mapId", Text(mapId)),
            ("percentGood", Math.Round(percentGood, 2, MidpointRounding.ToZero).ToString("0.##", CultureInfo.InvariantCulture)),
            ("min", minPercentGood.ToString("0.##", CultureInfo.InvariantCulture)));

    /// <summary>У скінченому періоді немає придатних точок поля — комірку не оновлено (D2-02).</summary>
    public static string NoData(object field, int mapId)
        => Encode(NoDataKey, ("field", Text(field)), ("mapId", Text(mapId)));

    /// <summary>
    /// Вікно чи джерело рядка змінилося, а нового значення немає (<paramref name="status"/>): у комірці лишилося
    /// число попереднього вікна чи джерела (аудит I1-03).
    /// </summary>
    public static string RowWindowStale(object rowKey, int mapId, object status)
        => Encode(RowWindowStaleKey, ("rowKey", Text(rowKey)), ("mapId", Text(mapId)), ("status", Text(status)));

    /// <summary>Комірка має правку людини.</summary>
    public static string KeptManual(object cell) => Encode(KeptManualKey, ("cell", Text(cell)));

    /// <summary>F109: cells a person holds, one line for a table: how many, and the first of them. One cell keeps the text that names it.</summary>
    /// <param name="cells">Row and column of each.</param>
    public static string KeptManual(IReadOnlyList<string> cells)
    {
        ArgumentNullException.ThrowIfNull(cells);

        return cells.Count == 1
            ? KeptManual((object)cells[0])
            : Encode(
                KeptManualCellsKey,
                ("count", Text(cells.Count)),
                ("cells", JobProgressMessageCodec.Shorten(string.Join(", ", cells.Take(CellsNamed)), MaxReasonLength)));
    }

    /// <summary>Рядок змінювали під час запису, повтори вичерпано.</summary>
    public static string WriteConflict(object cell) => Encode(WriteConflictKey, ("cell", Text(cell)));

    /// <summary>Правило періоду вимагає підтвердження людини.</summary>
    public static string NeedsConfirmation(object cell) => Encode(NeedsConfirmationKey, ("cell", Text(cell)));

    /// <summary>
    /// Значення комірки збору відхилив обробник запису (F1-03: коміркове правило <c>Error</c> тощо);
    /// решту полів записано. <paramref name="code"/> — код каталогу, без тексту відмови.
    /// </summary>
    public static string CellRejected(object cell, string code)
        => Encode(CellRejectedKey, ("cell", Text(cell)), ("code", Text(code)));

    /// <summary>
    /// A value that waits because an approved month shows the cell: which cell, which value, which month to return.
    /// </summary>
    public static string ApprovedMonth(ApprovedMonthSkip skip)
    {
        ArgumentNullException.ThrowIfNull(skip);

        return Encode(
            ApprovedMonthKey,
            ("cell", skip.Cell),
            ("value", skip.Value switch
            {
                null => "—",

                // As a person writes it: the source gives a decimal at the storage scale, 12.0000000000000000.
                decimal number => number.ToString("0.############################", CultureInfo.InvariantCulture),
                var other => JobProgressMessageCodec.Shorten(Text(other), MaxReasonLength),
            }),
            ("months", JobProgressMessageCodec.Shorten(skip.Months, MaxReasonLength)));
    }

    /// <summary>Several mappings write one cell: which ones, and whose value is used.</summary>
    /// <param name="cell">Row and column.</param>
    /// <param name="mappings">The mappings, with their fields and numbers.</param>
    /// <param name="used">The one whose value is written.</param>
    public static string DoubleMapping(string cell, string mappings, string used)
        => Encode(DoubleMappingKey, ("cell", cell), ("mappings", JobProgressMessageCodec.Shorten(mappings, MaxReasonLength)), ("used", used));

    /// <summary>Подію не записано; <paramref name="reason"/> — текст відмови (дані, не наше формулювання).</summary>
    public static string EventWriteFailed(object eventId, string reason)
        => Encode(
            EventWriteFailedKey,
            ("eventId", Text(eventId)),
            ("reason", JobProgressMessageCodec.Shorten(reason, MaxReasonLength)));

    /// <summary>Подію записано не повністю: конфлікт запису чи підтвердження людини.</summary>
    public static string EventWritePartial(object eventId, object rowKey)
        => Encode(EventWritePartialKey, ("eventId", Text(eventId)), ("rowKey", Text(rowKey)));

    /// <summary>Рядок події не створено, значення відхилено.</summary>
    public static string EventRowNotCreated(object eventId, object rowKey)
        => Encode(EventRowNotCreatedKey, ("eventId", Text(eventId)), ("rowKey", Text(rowKey)));

    /// <summary>Documents the collected values could not be written into: the first of them, how many, and the code.</summary>
    public static string DocumentsNotWritten(DocumentsNotWrittenException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return Encode(
            DocumentsNotWrittenKey,
            [.. failure.Details!.Where(d => d.Key != "messageKey").Select(d => (d.Key, Text(d.Value)))]);
    }

    /// <summary>Two events with the same start on the same equipment.</summary>
    /// <param name="moved">Name and identifier of the event whose start has changed.</param>
    /// <param name="other">Name and identifier of the event that was there before.</param>
    /// <param name="start">The start they share, UTC.</param>
    /// <param name="element">The equipment they share.</param>
    public static string EventsSameStart(
        (string? Name, string Id) moved, (string? Name, string Id) other, string start, string element)
        => Encode(
            EventsSameStartKey,
            ("event", Label(moved.Name)),
            ("eventId", Label(moved.Id)),
            ("other", Label(other.Name)),
            ("otherId", Label(other.Id)),
            ("start", start),
            ("element", Label(element)));

    /// <summary>One event with two rows: which row is not updated any more, and which one is.</summary>
    /// <param name="name">Name of the event.</param>
    /// <param name="eventId">Its identifier.</param>
    /// <param name="left">Row that is not updated any more.</param>
    /// <param name="kept">Row that is updated from now on.</param>
    public static string EventTwoRows(string? name, string eventId, string left, string kept)
        => Encode(EventTwoRowsKey, ("event", Label(name)), ("eventId", Label(eventId)), ("rowKey", left), ("otherRowKey", kept));

    /// <summary>
    /// No mapping of the table takes the event any more: its row keeps the last values and still counts. The text is the same as long as the
    /// templates and their filters are the same, that is how a note that was made already is recognised.
    /// </summary>
    /// <param name="name">Name of the event.</param>
    /// <param name="eventId">Its identifier.</param>
    /// <param name="templates">Templates that have the event now, with the filters of their mappings of this table.</param>
    /// <param name="rowKey">Row that is not updated any more.</param>
    /// <param name="table">Code of the table.</param>
    /// <param name="document">Business key of the document.</param>
    public static string EventNoTemplateTakes(
        string? name, string eventId, string templates, string rowKey, string? table, string? document)
        => Encode(
            EventNoTemplateTakesKey,
            ("event", Label(name)),
            ("eventId", Label(eventId)),
            ("templates", JobProgressMessageCodec.Shorten(templates, MaxReasonLength)),
            ("rowKey", rowKey),
            ("table", Label(table)),
            ("document", Label(document)));

    /// <summary>One line about the events of a month that no mapping of the table takes any more.</summary>
    /// <param name="count">How many events with a row.</param>
    /// <param name="templates">Templates that have them now, with the filters of their mappings of this table.</param>
    /// <param name="rowKeys">Their rows; the first ones are named.</param>
    /// <param name="table">Code of the table.</param>
    /// <param name="document">Business key of the document.</param>
    public static string EventsNoTemplateTakes(
        int count, string templates, IReadOnlyList<string> rowKeys, string? table, string? document)
    {
        ArgumentNullException.ThrowIfNull(rowKeys);

        return Encode(
            EventsNoTemplateTakesKey,
            ("count", Text(count)),
            ("templates", JobProgressMessageCodec.Shorten(templates, MaxReasonLength)),
            ("rows", JobProgressMessageCodec.Shorten(string.Join(", ", rowKeys.Take(RowsNamed)), MaxReasonLength)),
            ("table", Label(table)),
            ("document", Label(document)));
    }

    /// <summary>The number of events in a line of <see cref="EventsNoTemplateTakes"/> about the same templates, table and document.</summary>
    /// <param name="details">Text from the journal.</param>
    /// <param name="templates">Templates.</param>
    /// <param name="table">Code of the table.</param>
    /// <param name="document">Business key of the document.</param>
    /// <returns>The number; 0: another text.</returns>
    public static int CountNoTemplateTakes(string details, string templates, string? table, string? document)
        => JobProgressMessageCodec.TryDecode(details, out var line)
           && line.Key == EventsNoTemplateTakesKey
           && line.Params is { } values
           && values.GetValueOrDefault("templates") == JobProgressMessageCodec.Shorten(templates, MaxReasonLength)
           && values.GetValueOrDefault("table") == Label(table)
           && values.GetValueOrDefault("document") == Label(document)
           && int.TryParse(values.GetValueOrDefault("count"), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count
            : 0;

    /// <summary>Names and identifiers of a source have no useful limit of length, the envelope has one.</summary>
    private static string Label(string? text) => JobProgressMessageCodec.Shorten(text ?? "-", MaxLabelLength);

    private static string Encode(string key, params (string Name, string Value)[] parameters)
    {
        var envelope = new JobProgressMessageEnvelope(
            key,
            parameters.Length == 0
                ? null
                : parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal));

        return JobProgressMessageCodec.Encode(envelope);
    }

    private static string Text(object? value)
        => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
}
