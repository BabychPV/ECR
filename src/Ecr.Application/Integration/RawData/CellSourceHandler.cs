// src/Ecr.Application/Integration/RawData/CellSourceHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Integration.RawData;

/// <summary>
/// «Звідки це значення» (<c>D-463</c>): для комірки, яку живить мапінг PI, — тег, вікно періоду, правило
/// згортки, сирі точки періоду (сторінками й згорнутим графіком), останній збір і події покриття.
/// Право <c>Document.View</c> у проєкті документа.
/// </summary>
/// <remarks>
/// ⛔ Доступ — РІВНО доступ до комірки, не ширше: видимість документа й право в його проєкті
/// (<see cref="DocumentVisibility.RequireVisibleAsync(IAccessDecisionService, AccessProfile, long, string, CancellationToken)"/>),
/// належність екземпляра документу, Deny на аркуш/таблицю/колонку в періоді екземпляра
/// (<see cref="IAccessDecisionService.ReadScopeAsync"/>), прихована/видалена колонка, маска Q-17 для
/// колонки іншого власника і існування рядка. Будь-яка відмова нижче видимості — ТА САМА
/// <c>404 err.ECR-DOC-0404.document</c>, що й у зрізу (<see cref="DocumentVisibility.DocumentNotFound"/>):
/// окрема відповідь була б оракулом схованих колонок і чужих тегів.
/// <para>
/// ⛔ Сирі точки — лише ВІКНА ПЕРІОДУ цієї комірки і лише тега її мапінгу: комірковий вхід не відкриває історії тега
/// поза тим, що лягло в цю комірку. ✎ D-603: довільний діапазон (<c>from</c>/<c>to</c>) — лише з правом інтеграції
/// (<c>Integration.View</c>/<c>Manage</c>, яке й так відкриває весь ряд тега в «Дані з PI»); без нього — та сама 404.
/// </para>
/// <para>
/// ✎ D-603: прив'язана комірка (<c>ext.CellSourceBinding</c>) показує вікно ПРИВ'ЯЗКИ замість календарного місяця й
/// блок <see cref="CellSourceView.Binding"/> — значення PI, позначку ручного значення.
/// </para>
/// <para>
/// ⚠ Події покриття — лише ВЛАСТИВОСТІ ДАНИХ цього тега за період (<see cref="DataEventStatuses"/>):
/// журнал покриття не знає документа, тож подія «у комірці ручне значення» з чужого документа того самого
/// шаблону читалася б як подія цієї комірки. Стан самої комірки показує її журнал змін.
/// </para>
/// </remarks>
/// <param name="rows">Сховище рядків — належність екземпляра і рядка.</param>
/// <param name="metadata">Знімок структури версії — колонка без звернення до БД.</param>
/// <param name="store">Мапінги, період, події.</param>
/// <param name="reader">Зібрані точки.</param>
/// <param name="units">Довідник одиниць.</param>
/// <param name="access">Рішення доступу.</param>
/// <param name="currentUser">Поточний користувач.</param>
/// <param name="monthRouter">Q-17: власність місячних колонок; <c>null</c> — лише тести.</param>
/// <param name="events">
/// D-465: події PI (Event Frames) — комірка рядка події (<c>EF-…</c>); <c>null</c> — лише тести без подій.
/// </param>
/// <param name="periods">States of the months for the document; <c>null</c> — only tests.</param>
public sealed class CellSourceHandler(
    IRowStore rows,
    IMetadataCache metadata,
    ICellSourceStore store,
    IRawDataReader reader,
    IUnitCatalog units,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IMonthColumnRouter? monthRouter = null,
    ISourceEventViewStore? events = null,
    IPeriodStore? periods = null)
{
    /// <summary>Префікс ключа рядка події джерела (§4.7.4, крок 2) — лише такі рядки питають зв'язки подій.</summary>
    public const string EventRowKeyPrefix = "EF-";

    /// <summary>Стеля зв'язків подій на рядок (у нормі один; братні мапінги — кілька).</summary>
    public const int MaxEventLinks = 5;

    /// <summary>Проєктне право читання комірки.</summary>
    public const string Permission = "Document.View";

    /// <summary>Стеля мапінгів на комірку (у нормі один).</summary>
    public const int MaxMaps = 10;

    /// <summary>Стеля подій покриття на мапінг.</summary>
    public const int MaxEvents = 50;

    /// <summary>
    /// Стеля точок, які «значення за правилом згортки» читає в пам'ять (як стеля перегляду мапінгу, <c>ФВ-13.14</c>);
    /// понад неї — <see cref="CellFoldState.TooManyPoints"/>, а не часткове число.
    /// </summary>
    public const int FoldMaxPoints = 50_000;

    /// <summary>Статуси подій, що є властивістю даних тега за період, а не стану чужої комірки.</summary>
    public static readonly IReadOnlyList<string> DataEventStatuses =
    [
        CollectionCoverage.PartialCoverage,
        CollectionCoverage.SkippedNoData,
        CollectionCoverage.SkippedPointCeiling,
    ];

    /// <summary>
    /// ✎ D-603: найдовший довільний діапазон перегляду з комірки, діб — як найдовше вікно прив'язки
    /// (<see cref="Domain.ValueObjects.CellWindowSpec.MaxLengthDays"/>).
    /// </summary>
    public const int MaxRangeDays = Domain.ValueObjects.CellWindowSpec.MaxLengthDays;

    /// <summary>Мапінги комірки, межі періоду, останній збір, кількість точок і події.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="columnDefId">Колонка.</param>
    /// <param name="fromUtc">✎ D-603: початок довільного діапазону точок — лише з <c>Integration.View</c>/<c>Manage</c>.</param>
    /// <param name="toUtc">✎ D-603: кінець довільного діапазону (виключно).</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="Errors.NotFoundException">
    /// Комірку не видно (уніфіковано з документом) — і так само, коли діапазон названо без права інтеграції.
    /// </exception>
    /// <exception cref="Errors.BusinessRuleException">Діапазон неповний, порожній або довший за <see cref="MaxRangeDays"/>.</exception>
    public async Task<CellSourceView> SummaryAsync(
        long documentId, long tableInstanceId, string? rowKey, int columnDefId, DateTime? fromUtc, DateTime? toUtc,
        CancellationToken ct)
    {
        var cell = await ResolveAsync(documentId, tableInstanceId, rowKey, columnDefId, fromUtc, toUtc, ct).ConfigureAwait(false);

        var items = new List<CellSourceItem>(cell.Maps.Count);
        foreach (var map in cell.Maps.Take(MaxMaps))
        {
            var last = await reader.LastCollectionAsync(map.SourceEntityId, ct).ConfigureAwait(false);
            var events = await store
                .PeriodEventsAsync(map, cell.WindowPeriodKey, MaxEvents + 1, ct)
                .ConfigureAwait(false);

            // The query has the same rule; this one stays its definition.
            events = [.. events.Where(e => Concerns(e, map))];

            long count = 0;
            CellFoldView? fold = null;
            if (cell.Range is { } range)
            {
                count = await reader
                    .CountAsync(new RawSeriesKey(map.SourceEntityId, map.SourcePath, range.StartUtc, range.EndUtc), ct)
                    .ConfigureAwait(false);
            }

            // ⚠ Значення за правилом — завжди за ВІКНОМ комірки, а не за довільним діапазоном: інакше «що записав би синк»
            // залежало б від того, який проміжок людина переглядає.
            if (cell.Window is { } window)
            {
                var key = new RawSeriesKey(map.SourceEntityId, map.SourcePath, window.StartUtc, window.EndUtc);
                var folded = await store.FoldAsync(map, key, FoldMaxPoints, ct).ConfigureAwait(false);
                fold = Compare(folded, cell.Last, cell.Scale);
            }

            items.Add(new CellSourceItem(
                map.MapId, map.SourceEntityId, map.SourceEntityCode, map.SourceEntityName, map.SourcePath,
                map.Aggregation, map.SourceUnitCode, map.TargetUnitCode, map.IsActive, count, last,
                [.. events.Take(MaxEvents)],
                fold)
            {
                EventsPart = ListPart.Open(MaxEvents, events.Count > MaxEvents),
                SourceIsActive = map.SourceIsActive,
            });
        }

        // D-465: рядок події PI — подія, атрибут цієї колонки, прочитане з PI і порівняння з коміркою. Лише для ключа
        // `EF-…`: інші рядки не платять жодного звернення (сталі звернення D-463 не змінюються).
        (IReadOnlyList<CellEventSourceItem> eventSources, var moreEvents) = rowKey!.StartsWith(EventRowKeyPrefix, StringComparison.OrdinalIgnoreCase)
            ? await EventSourcesAsync(documentId, tableInstanceId, rowKey, columnDefId, cell.PeriodKey, ct).ConfigureAwait(false)
            : ([], false);

        return new CellSourceView(
            cell.PeriodKey,
            cell.Window?.StartUtc,
            cell.Window?.EndUtc,
            items,
            cell.WindowPeriodKey,
            cell.Month,
            eventSources)
        {
            RangeFromUtc = cell.Range?.StartUtc,
            RangeToUtc = cell.Range?.EndUtc,
            RangeIsCustom = cell.RangeIsCustom,
            Binding = cell.Binding,
            EmptyWindow = cell.EmptyWindow,
            SourcesPart = ListPart.Open(MaxMaps, cell.Maps.Count > MaxMaps),
            EventSourcesPart = ListPart.Open(eventSources.Count, moreEvents),
        };
    }

    /// <summary>
    /// D-465: події PI, що ведуть рядок комірки, — подія, атрибут колонки, значення за останнім прочитанням синку,
    /// що записав би синк, що в комірці, порівняння й причина. Доступ уже доведено (<see cref="ResolveAsync"/>).
    /// </summary>
    private async Task<(IReadOnlyList<CellEventSourceItem> Items, bool More)> EventSourcesAsync(
        long documentId, long tableInstanceId, string rowKey, int columnDefId, int periodKey, CancellationToken ct)
    {
        if (events is null)
        {
            return ([], false);
        }

        var links = await events.LinksOfRowAsync(tableInstanceId, rowKey, periodKey, MaxEventLinks + 1, ct).ConfigureAwait(false);
        var result = new List<CellEventSourceItem>(links.Count);
        foreach (var link in links.Take(MaxEventLinks))
        {
            var map = await events.MapAsync(link.MapId, ct).ConfigureAwait(false);

            // ⛔ Мапінг чужого документа на той самий екземпляр не буває (екземпляр належить документу), але й не
            // повинен відкривати нічого: лише мапінг цього документа і лише поле ЦІЄЇ колонки.
            if (map is null || map.DocumentId != documentId || map.Fields.All(f => f.ColumnDefId != columnDefId))
            {
                continue;
            }

            var context = await events.ContextAsync(map, ct).ConfigureAwait(false);
            var values = await events.ValuesAsync([link.Id], ct).ConfigureAwait(false);
            var cells = await events
                .CellsAsync([new PiRowAddress(periodKey, tableInstanceId, rowKey, documentId)], [columnDefId], ct)
                .ConfigureAwait(false);
            var tz = SiteTimeZone.Create(map.TimeZoneId).ToTimeZoneInfo();

            var attribute = PiEventComparison
                .Compare(link, context, tz, values, column => cells.FirstOrDefault(c => c.ColumnDefId == column), _ => true)
                .FirstOrDefault(a => a.ColumnDefId == columnDefId);
            if (attribute is null)
            {
                continue;
            }

            var view = PiEventDataHandler.ToView(link, map, context, tz, documentVisible: true, [attribute]);
            result.Add(new CellEventSourceItem(
                map.MapId, map.SourceEntityId, map.SourceEntityCode, map.SourceEntityName, map.IsActive, view, attribute));
        }

        return (result, links.Count > MaxEventLinks);
    }

    /// <summary>
    /// Порівнює значення за правилом згортки з тим, що записано в комірці, — лише те, що відомо з журналу
    /// змін ЦІЄЇ комірки (без журналу покриття, який не знає документа).
    /// </summary>
    /// <param name="fold">Згортка.</param>
    /// <param name="last">Останній запис журналу змін комірки; <c>null</c> — змін не записано.</param>
    /// <param name="scale">Масштаб колонки; числа порівнюються після округлення до нього.</param>
    public static CellFoldView Compare(CellFold fold, CellLastWrite? last, int? scale)
    {
        ArgumentNullException.ThrowIfNull(fold);

        var stored = last?.NewValue;
        CellFoldComparison comparison;
        if (fold.State != CellFoldState.Value || fold.Value is not { } value)
        {
            comparison = CellFoldComparison.NotComparable;
        }
        else if (last is null)
        {
            comparison = CellFoldComparison.NotWritten;
        }
        else if (decimal.TryParse(stored, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var cellValue)
                 && Round(cellValue, scale) == Round(value, scale))
        {
            comparison = CellFoldComparison.Match;
        }
        else
        {
            comparison = Documents.CellChangeOrigins.IsHuman(last.Origin)
                ? CellFoldComparison.ManualEdit
                : CellFoldComparison.NotUpdated;
        }

        return new CellFoldView(
            fold.State.ToString(), fold.Value, fold.PercentGood, stored, last?.Origin, last?.ChangedAt, comparison.ToString());
    }

    /// <summary>The number of the time window comes back into a cell that a person emptied.</summary>
    public const string WindowComesBack = "ComesBack";

    /// <summary>The source has not answered since: the cell stays empty and the source is asked again.</summary>
    public const string WindowStillAsked = "StillAsked";

    /// <summary>What becomes of a cell of a time window that a person emptied; <c>null</c> - nothing is waited for.</summary>
    /// <param name="read">The last reading of the window.</param>
    /// <param name="last">The newest entry in the journal of the cell.</param>
    public static string? EmptyWindowOf(CellWindowRead read, CellLastWrite? last)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (last is null || !Documents.CellChangeOrigins.IsHuman(last.Origin) || !string.IsNullOrEmpty(last.NewValue))
        {
            return null;
        }

        // The answer that came after the clearing is final, also when the source had no data.
        // Cleared after a reading without data: it is asked once more, but there is no number to promise.
        return read.Failed ? WindowStillAsked
            : read.RetrievedAt >= last.ChangedAt ? null
            : read.NoData ? WindowStillAsked : WindowComesBack;
    }

    private static decimal Round(decimal value, int? scale)
        => decimal.Round(value, Math.Clamp(scale ?? 16, 0, 28), MidpointRounding.AwayFromZero);

    /// <summary>Сторінка сирих точок тега мапінгу в межах періоду комірки, новіші першими.</summary>
    /// <exception cref="Errors.NotFoundException">Комірку не видно або мапінг не її.</exception>
    /// <exception cref="Errors.BusinessRuleException">Розмір сторінки поза межами.</exception>
    public async Task<PagedResult<RawPointView>> PointsAsync(
        long documentId, long tableInstanceId, string? rowKey, int columnDefId, int mapId, string? cursor, int limit,
        DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        var size = RawDataQuery.PageSize(limit);
        var key = await KeyAsync(documentId, tableInstanceId, rowKey, columnDefId, mapId, fromUtc, toUtc, ct).ConfigureAwait(false);

        // ⚠ Колонка місяця поза періодом без власника — не комірка цього періоду: точок немає.
        return key is null
            ? new PagedResult<RawPointView>([], null, null)
            : await RawDataQuery.PageAsync(reader, units, key, cursor, size, ct).ConfigureAwait(false);
    }

    /// <summary>Згорнутий ряд тега мапінгу за період комірки.</summary>
    /// <exception cref="Errors.NotFoundException">Комірку не видно або мапінг не її.</exception>
    /// <exception cref="Errors.BusinessRuleException">Кількість кошиків поза межами.</exception>
    public async Task<RawSeriesView> SeriesAsync(
        long documentId, long tableInstanceId, string? rowKey, int columnDefId, int mapId, int buckets,
        DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        var count = RawDataQuery.BucketCount(buckets);
        var key = await KeyAsync(documentId, tableInstanceId, rowKey, columnDefId, mapId, fromUtc, toUtc, ct).ConfigureAwait(false);

        return key is null
            ? new RawSeriesView(DateTime.UnixEpoch, DateTime.UnixEpoch, 1, 0, 0, [])
            : await RawDataQuery.SeriesAsync(reader, key, count, ct).ConfigureAwait(false);
    }

    /// <summary>Чи подія — властивість даних саме цього тега/мапінгу.</summary>
    public static bool Concerns(CellSourceEvent e, CellSourceMap map)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(map);

        if (!DataEventStatuses.Contains(e.Status, StringComparer.Ordinal)
            || !JobProgressMessageCodec.TryDecode(e.Details, out var envelope)
            || envelope.Params is not { } p)
        {
            return false;
        }

        // ⚠ Шлях порівнюється без регістру — так само, як збір зіставляє точку з мапінгом (`CollectionRunner`).
        return (p.TryGetValue("mapId", out var id)
                && string.Equals(id, map.MapId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal))
               || (p.TryGetValue("field", out var field)
                   && string.Equals(field, map.SourcePath, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<RawSeriesKey?> KeyAsync(
        long documentId, long tableInstanceId, string? rowKey, int columnDefId, int mapId, DateTime? fromUtc, DateTime? toUtc,
        CancellationToken ct)
    {
        var cell = await ResolveAsync(documentId, tableInstanceId, rowKey, columnDefId, fromUtc, toUtc, ct).ConfigureAwait(false);

        // ⛔ Мапінг, що не живить цю комірку, — та сама 404: інакше `mapId` став би ключем до точок
        // будь-якого тега системи через будь-яку видиму комірку.
        var map = cell.Maps.FirstOrDefault(m => m.MapId == mapId)
                  ?? throw DocumentVisibility.DocumentNotFound(documentId);

        return cell.Range is { } range
            ? new RawSeriesKey(map.SourceEntityId, map.SourcePath, range.StartUtc, range.EndUtc)
            : null;
    }

    /// <summary>
    /// ✎ D-603: довільний діапазон перегляду з комірки — лише з правом інтеграції (<c>Integration.View</c> або
    /// <c>Integration.Manage</c>, як «Дані з PI»); без нього — та сама 404, що й невидима комірка.
    /// </summary>
    /// <remarks>
    /// ⛔ Право перевіряється ДО меж: інакше відмова «діапазон задовгий» (422) людині без права сказала б, що комірка
    /// видима й параметр прийнято. Без параметрів — вікно комірки, як і до <c>D-603</c> (<c>D-463</c>).
    /// </remarks>
    private static Domain.Entities.Documents.Period.UtcRange? Range(
        AccessProfile profile, long documentId, DateTime? fromUtc, DateTime? toUtc)
    {
        if (!PermissionCheck.IsGranted(profile, RawDataHandler.ViewPermission)
            && !PermissionCheck.IsGranted(profile, RawDataHandler.ManagePermission))
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        if (RawDataQuery.Utc(fromUtc) is not { } from || RawDataQuery.Utc(toUtc) is not { } to)
        {
            throw RawDataQuery.Invalid(
                "err.ECR-REQ-0422.cellSourceRangeBounds", "A cell view range needs both bounds: from and to.");
        }

        if (from >= to)
        {
            throw RawDataQuery.Invalid(
                "err.ECR-REQ-0422.rawDataRange",
                $"Вікно порожнє: початок {from:O} не раніший за кінець {to:O}.",
                ("fromUtc", from.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
                ("toUtc", to.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        }

        if (to - from > TimeSpan.FromDays(MaxRangeDays))
        {
            throw RawDataQuery.Invalid(
                "err.ECR-REQ-0422.rawDataRangeTooLong",
                $"Вікно довше за {MaxRangeDays} діб.",
                ("maxDays", MaxRangeDays.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        return new Domain.Entities.Documents.Period.UtcRange(from, to);
    }

    /// <summary>
    /// ✎ D-603: вікно прив'язки; рядок, змінений в обхід домену (<c>ECR-INT-0422</c>), — календарний місяць, а не
    /// відмова перегляду: «Звідки це значення» мусить відкриватися саме тоді, коли щось не так.
    /// </summary>
    private static Domain.ValueObjects.CellWindowSpec SpecOf(CellBindingState binding)
    {
        if (binding.WindowKind == Domain.ValueObjects.CellWindowKind.CalendarMonth)
        {
            return Domain.ValueObjects.CellWindowSpec.CalendarMonth;
        }

        try
        {
            return Domain.ValueObjects.CellWindowSpec.Custom(
                binding.StartMonthOffset, binding.StartDay, binding.StartHour,
                binding.EndMonthOffset, binding.EndDay, binding.EndHour);
        }
        catch (Domain.Abstractions.DomainException)
        {
            return Domain.ValueObjects.CellWindowSpec.CalendarMonth;
        }
    }

    /// <summary>The window of a binding for a month of a project by months.</summary>
    private static Domain.Entities.Documents.Period.UtcRange? WindowIn(
        int year, int month, Domain.ValueObjects.CellWindowSpec spec, TimeZoneInfo zone)
        => Domain.Services.CellWindowRule.Resolve(new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), month, spec, zone);

    /// <summary>The month that gave a number of the whole year, by the window it was read for; <c>null</c> - nothing was read yet.</summary>
    private static int? MonthOf(CellSourceValueState? value, int year, Domain.ValueObjects.CellWindowSpec spec, TimeZoneInfo zone)
    {
        for (var month = 12; value is not null && month > 0; month--)
        {
            if (WindowIn(year, month, spec, zone) is { } range && range.StartUtc == value.WindowStartUtc)
            {
                return month;
            }
        }

        return null;
    }

    /// <summary>✎ D-603: блок прив'язки у відповіді — вікно в поясі проєкту й UTC, значення PI, позначка ручного значення.</summary>
    private static CellBindingView BindingView(
        CellBindingState binding,
        Domain.ValueObjects.CellWindowSpec spec,
        Domain.Entities.Documents.Period.UtcRange? window,
        SiteTimeZone zone)
    {
        var tz = zone.ToTimeZoneInfo();
        string? Local(DateTime utc) => TimeZoneInfo
            .ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz)
            .ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        var value = binding.Value;
        return new CellBindingView(
            binding.BindingId,
            binding.Aggregation,
            binding.IsStep,
            CellWindowDto.From(spec),
            window is { } w ? Local(w.StartUtc) : null,
            window is { } e ? Local(e.EndUtc) : null,
            window?.StartUtc,
            window?.EndUtc,
            zone.Id,
            binding.AllowManualOverride,
            value?.Value,
            value?.PercentGood,
            value?.PointCount,
            value?.FoldedAt,
            binding.CellValue,
            binding.Override);
    }

    /// <summary>Доводить, що користувач читає комірку, і повертає її мапінги з межами періоду.</summary>
    private async Task<ResolvedCell> ResolveAsync(
        long documentId, long tableInstanceId, string? rowKey, int columnDefId, DateTime? fromUtc, DateTime? toUtc,
        CancellationToken ct)
    {
        // 1. Право хоч у якомусь проєкті — і (у тому ж методі) у проєкті документа разом із видимістю.
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);
        await DocumentVisibility
            .RequireVisibleAsync(access, profile, documentId, Permission, ct)
            .ConfigureAwait(false);

        // 2. Екземпляр належить документу з маршруту (чужий/відсутній — та сама 404).
        var instance = await DocumentVisibility
            .ResolveInDocumentAsync(rows, documentId, tableInstanceId, ct)
            .ConfigureAwait(false);

        if (string.IsNullOrEmpty(rowKey) || rowKey.Length > 100)
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // 3. Deny на аркуш/таблицю/колонку — у періоді екземпляра, як у зрізі.
        var period = new PeriodKey(instance.PeriodKey);
        var anyPeriod = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = anyPeriod.InPeriod(period);
        if (!readable.CanReadTable(instance.TableDefId) || !readable.CanReadColumn(columnDefId))
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // 4. Колонка належить таблиці екземпляра, не видалена й не прихована (зріз їх не віддає).
        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == instance.TableDefId);
        var column = table?.Columns.FirstOrDefault(c => c.Id == columnDefId);
        if (table is null || column is null || column.IsDeleted || column.IsHidden)
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // 5. Q-17: колонка іншого власника, чий період поза областю ролі читача, у зрізі замаскована;
        //    видима — згортається в періоді-ВЛАСНИКУ.
        var owner = await OwnerPeriodAsync(documentId, table, period, columnDefId, ct).ConfigureAwait(false);
        if (owner is { } ownerKey && !anyPeriod.InPeriod(ownerKey).CanReadColumn(columnDefId))
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // 6. Рядок існує в екземплярі.
        var rowIds = await rows.GetRowIdsAsync(tableInstanceId, period, ct).ConfigureAwait(false);
        if (!rowIds.ContainsKey(rowKey))
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        var maps = await store.MapsAsync(columnDefId, rowKey, MaxMaps + 1, ct).ConfigureAwait(false);

        // 7. Вікно — ТЕ САМЕ правило, що в матеріалізації (`Period.FoldBounds`, D-462): колонка місяця річного
        //    періоду — лише свій місяць; місяць поза періодом екземпляра — у періоді-власнику (Q-17).
        var month = column.IsMonthColumn && column.MonthNumber is { } m ? (int?)m : null;
        var own = await store.PeriodAsync(documentId, instance.PeriodKey, ct).ConfigureAwait(false)
                  ?? throw DocumentVisibility.DocumentNotFound(documentId);
        var windowPeriod = instance.PeriodKey;
        var window = Domain.Entities.Documents.Period.FoldBounds(
            own.PeriodStart, own.PeriodEnd, month, SiteTimeZone.Create(own.TimeZoneId).ToTimeZoneInfo());

        var other = owner is { } ownerPeriod
            ? await store.PeriodAsync(documentId, ownerPeriod.Value, ct).ConfigureAwait(false)
            : null;
        if (window is null && owner is { } foldedIn && other is not null)
        {
            windowPeriod = foldedIn.Value;
            window = Domain.Entities.Documents.Period.FoldBounds(
                other.PeriodStart, other.PeriodEnd, month, SiteTimeZone.Create(other.TimeZoneId).ToTimeZoneInfo());
        }

        // 7a. ✎ D-603: прив'язка комірки до PI — вікно ПРИВ'ЯЗКИ (те саме `CellWindowRule.Resolve`, що в синку), а мапінг-якір —
        //     джерело комірки зі згорткою прив'язки. Як у синку: лише оригінал (копія аркуша прив'язок не має), лише місячна
        //     колонка. Один запит на прив'язку, значення PI й позначку (без N+1). A cell of another month: all of it lies in that
        //     month, so its instance is asked for first (one more command; no instance yet - no value and no mark).
        //     pi-binding-year: a year table also has bound cells without a month column; their month is that of the row, or the one that
        //     gave the number of the year.
        CellBindingView? bindingView = null;
        var keptIn = other ?? own;
        var keptKey = other is null ? instance.PeriodKey : owner!.Value.Value;
        var ofYear = !column.IsMonthColumn && !column.IsComputed && monthRouter is { Enabled: true } && monthRouter.AppliesToTable(table);
        if (instance.SheetCopyId is null && (month is not null || ofYear)
            && await store
                .BindingAsync(
                    other is null
                        ? tableInstanceId
                        : await store.OwnerInstanceAsync(documentId, instance.TableDefId, keptKey, ct).ConfigureAwait(false) ?? 0,
                    keptKey, instance.TableDefId, columnDefId, rowKey, ct)
                .ConfigureAwait(false) is { } binding)
        {
            var zone = SiteTimeZone.Create(keptIn.TimeZoneId);
            var spec = SpecOf(binding);
            windowPeriod = keptKey;
            var tz = zone.ToTimeZoneInfo();
            int? closedMonth = null;
            month ??= ofYear ? Domain.Entities.Configuration.RowMonths.Of(snapshot, table.Id, rowKey) : null;
            if (ofYear && await monthRouter!.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is not null)
            {
                closedMonth = month is null
                    ? await ClosedMonthAsync(documentId, keptKey, binding, column.Scale, ct).ConfigureAwait(false)
                    : null;
                month ??= MonthOf(binding.Value, period.Year, spec, tz);
                windowPeriod = month is { } read ? (period.Year * 100) + read : windowPeriod;
                window = month is null ? window : WindowIn(period.Year, month.Value, spec, tz);
            }
            else
            {
                window = Domain.Services.CellWindowRule.Resolve(keptIn.PeriodStart, keptIn.PeriodEnd, month, spec, tz);
            }

            if (maps.All(map => map.MapId != binding.Map.MapId))
            {
                maps = [.. maps, binding.Map];
            }

            bindingView = BindingView(binding, spec, window, zone) with { ClosedMonth = closedMonth };
        }

        // 7b. F145: a number of a time window of its row. Asked only for a cell that nothing else fills: one command, two when it is there.
        string? emptyWindow = null;
        if (maps.Count == 0 && bindingView is null && instance.SheetCopyId is null
            && column.DataType is CellDataType.Decimal or CellDataType.Int
            && await store.WindowReadAsync(tableInstanceId, instance.PeriodKey, columnDefId, rowKey, ct).ConfigureAwait(false) is { } windowRead)
        {
            var written = await store
                .LastWriteAsync(
                    documentId, instance.TableDefId, rowKey, columnDefId,
                    await MonthsOfNumberAsync(documentId, table, column, period, owner, ct).ConfigureAwait(false), ct)
                .ConfigureAwait(false);
            emptyWindow = EmptyWindowOf(windowRead, written);
        }

        // 8. Що записано в комірці: останній запис журналу змін — в екземплярі й (Q-17) у періоді-власнику.
        var last = maps.Count == 0
            ? null
            : await store
                .LastWriteAsync(
                    documentId, instance.TableDefId, rowKey, columnDefId,
                    // A copy of a sheet is never kept once a year (GetTableSliceHandler): each of its months has a number of its own.
                    instance.SheetCopyId is null
                        ? await MonthsOfNumberAsync(documentId, table, column, period, owner, ct).ConfigureAwait(false)
                        : [instance.PeriodKey],
                    ct, instance.SheetCopyId)
                .ConfigureAwait(false);

        Domain.Entities.Documents.Period.UtcRange? utc = window is { } w
            ? new Domain.Entities.Documents.Period.UtcRange(
                DateTime.SpecifyKind(w.StartUtc, DateTimeKind.Utc), DateTime.SpecifyKind(w.EndUtc, DateTimeKind.Utc))
            : null;

        // 9. ✎ D-603: діапазон точок — вікно комірки або (з правом інтеграції) довільний.
        var custom = fromUtc is not null || toUtc is not null;
        var range = custom ? Range(profile, documentId, fromUtc, toUtc) : utc;

        return new ResolvedCell(instance.PeriodKey, windowPeriod, month, utc, maps, last, column.Scale)
        {
            Range = range,
            RangeIsCustom = custom,
            Binding = bindingView,
            EmptyWindow = emptyWindow,
        };
    }

    /// <summary>
    /// The closed month that keeps a number of the whole year while the cell does not show the number of PI (D-462: a closed month is not
    /// written into); <c>null</c> - the cell is right, a person holds it, or the month is not closed. Asked only when they differ.
    /// </summary>
    private async Task<int?> ClosedMonthAsync(long documentId, int keptIn, CellBindingState binding, int? scale, CancellationToken ct)
    {
        if (periods is null || binding.Override is not null || binding.Value?.Value is not { } ofPi
            || (binding.CellValue is { } inCell && Round(inCell, scale) == Round(ofPi, scale)))
        {
            return null;
        }

        return await periods.FindPeriodStateAsync(documentId, keptIn, ct).ConfigureAwait(false) == PeriodState.Closed ? keptIn : null;
    }

    /// <summary>Q-17: період-власник колонки, якщо таблиця маршрутизована й колонка чужа; інакше <c>null</c>.</summary>
    private async Task<PeriodKey?> OwnerPeriodAsync(
        long documentId, Domain.Entities.Configuration.TableDef table, PeriodKey period, int columnDefId, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true } || !monthRouter.AppliesToTable(table))
        {
            return null;
        }

        var document = await monthRouter.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        var foreign = (await monthRouter.ForeignColumnsAsync(document, table, period, ct).ConfigureAwait(false))
            .FirstOrDefault(f => f.Column.Id == columnDefId);

        return foreign?.OwnerPeriod;
    }

    /// <summary>
    /// F232: the months whose journal may know who wrote the number of the cell; the one that keeps it is the last. A column all months of the year share has
    /// one number, and before the table was kept so each month had its copy: it may have come from any of them. Any other cell has only its own month.
    /// </summary>
    /// <remarks>No command of its own: the document and the calendar of the year are those the owner was found by.</remarks>
    private async Task<IReadOnlyList<int>> MonthsOfNumberAsync(
        long documentId, Domain.Entities.Configuration.TableDef table, Domain.Entities.Configuration.ColumnDef column, PeriodKey period, PeriodKey? owner,
        CancellationToken ct)
    {
        var keeps = owner ?? period;
        if (column.IsMonthColumn || monthRouter is not { Enabled: true } || !monthRouter.AppliesToTable(table)
            || await monthRouter.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false) is not { } document)
        {
            return [keeps.Value];
        }

        // A calculated column may still have a number in each month: then another month is its own keeper. The opened one says nothing, it may keep both kinds.
        var year = await monthRouter.YearPeriodKeysAsync(document.ProjectId, period.Year, ct).ConfigureAwait(false);
        var another = year.FirstOrDefault(month => month != period.Value);
        return another != 0 && year.Contains(period.Value)
               && await monthRouter.OwnerPeriodAsync(document, table, column, new PeriodKey(another), ct).ConfigureAwait(false) == keeps
            ? [.. year.Where(month => month != keeps.Value), keeps.Value]
            : [keeps.Value];
    }

    private sealed record ResolvedCell(
        int PeriodKey,
        int WindowPeriodKey,
        int? Month,
        Domain.Entities.Documents.Period.UtcRange? Window,
        IReadOnlyList<CellSourceMap> Maps,
        CellLastWrite? Last,
        byte? Scale)
    {
        /// <summary>Діапазон точок: вікно комірки або довільний (з правом інтеграції).</summary>
        public Domain.Entities.Documents.Period.UtcRange? Range { get; init; }

        /// <summary>Діапазон названо запитом.</summary>
        public bool RangeIsCustom { get; init; }

        /// <summary>✎ D-603: прив'язка комірки; <c>null</c> — немає.</summary>
        public CellBindingView? Binding { get; init; }

        /// <summary>As <see cref="CellSourceView.EmptyWindow"/>.</summary>
        public string? EmptyWindow { get; init; }
    }
}

/// <summary>Звідки комірка отримує значення з PI.</summary>
/// <param name="PeriodKey">Період екземпляра комірки.</param>
/// <param name="PeriodFromUtc">Початок вікна згортки (UTC); <c>null</c> — колонка місяця поза періодом без власника.</param>
/// <param name="PeriodToUtc">Кінець вікна згортки (UTC, виключно).</param>
/// <param name="Sources">Мапінги, що живлять комірку; порожньо — значення не з PI.</param>
/// <param name="WindowPeriodKey">Період, у якому згортається комірка (Q-17 — період-власник колонки).</param>
/// <param name="WindowMonth">Місяць колонки місяця (1..12): вікно — лише цей місяць періоду (D-462); <c>null</c> — увесь період.</param>
/// <param name="EventSources">D-465: події PI, що ведуть рядок комірки (рядок <c>EF-…</c>); порожньо — не рядок події.</param>
public sealed record CellSourceView(
    int PeriodKey,
    DateTime? PeriodFromUtc,
    DateTime? PeriodToUtc,
    IReadOnlyList<CellSourceItem> Sources,
    int WindowPeriodKey,
    int? WindowMonth,
    IReadOnlyList<CellEventSourceItem> EventSources)
{
    /// <summary>✎ D-603: початок діапазону, за яким пораховано точки (<c>pointCount</c>), UTC; без параметрів — вікно комірки.</summary>
    public DateTime? RangeFromUtc { get; init; }

    /// <summary>✎ D-603: кінець діапазону точок (UTC, виключно).</summary>
    public DateTime? RangeToUtc { get; init; }

    /// <summary><c>Sources</c> are a part; <c>null</c> - whole.</summary>
    public ListPart? SourcesPart { get; init; }

    /// <summary><c>EventSources</c> are a part; <c>null</c> - whole.</summary>
    public ListPart? EventSourcesPart { get; init; }

    /// <summary>✎ D-603: діапазон названо запитом (<c>from</c>/<c>to</c>, лише з правом інтеграції).</summary>
    public bool RangeIsCustom { get; init; }

    /// <summary>✎ D-603: прив'язка комірки до PI; <c>null</c> — комірка не прив'язана.</summary>
    public CellBindingView? Binding { get; init; }

    /// <summary>A cell of a row window that a person emptied: <c>ComesBack</c> - the next load writes its number, <c>StillAsked</c> - the source has not answered; else <c>null</c>.</summary>
    public string? EmptyWindow { get; init; }
}

/// <summary>✎ D-603: прив'язка комірки до PI у «Звідки це значення».</summary>
/// <param name="BindingId">Прив'язка (<c>ext.CellSourceBinding</c>).</param>
/// <param name="Aggregation">Згортка вікна.</param>
/// <param name="IsStep">Ряд ступінчастий.</param>
/// <param name="Window">Вікно прив'язки (вид і межі).</param>
/// <param name="LocalFrom">Початок вікна цієї комірки в поясі проєкту (<c>yyyy-MM-ddTHH:mm</c>), включно.</param>
/// <param name="LocalTo">Кінець вікна в поясі проєкту, виключно.</param>
/// <param name="FromUtc">Початок вікна, UTC; <c>null</c> — місяць колонки поза періодом.</param>
/// <param name="ToUtc">Кінець вікна, UTC (виключно).</param>
/// <param name="TimeZoneId">Пояс проєкту.</param>
/// <param name="AllowManualOverride">Чи можна замінити значення PI ручним.</param>
/// <param name="PiValue">Останнє значення PI (<c>ext.CellSourceValue</c>); <c>null</c> — немає придатних точок або ще не згорнуто.</param>
/// <param name="PercentGood">Покриття вікна, %.</param>
/// <param name="PointCount">Точок у згортці; <c>null</c> — синк ще не згортав.</param>
/// <param name="FoldedAt">Коли згорнуто (UTC).</param>
/// <param name="CellValue">Число в комірці.</param>
/// <param name="Override">Ручне значення замість PI; <c>null</c> — комірку тримає PI.</param>
public sealed record CellBindingView(
    int BindingId,
    Ecr.Domain.Entities.External.AggregationKind Aggregation,
    bool IsStep,
    CellWindowDto Window,
    string? LocalFrom,
    string? LocalTo,
    DateTime? FromUtc,
    DateTime? ToUtc,
    string TimeZoneId,
    bool AllowManualOverride,
    decimal? PiValue,
    decimal? PercentGood,
    int? PointCount,
    DateTime? FoldedAt,
    decimal? CellValue,
    CellPiOverrideView? Override)
{
    /// <summary>
    /// Month that keeps this number of the whole year and is closed, so the value of PI did not come into the cell; <c>null</c> — nothing holds it back.
    /// </summary>
    public int? ClosedMonth { get; init; }
}

/// <summary>✎ D-603: позначка ручного значення замість PI (<c>doc.CellFormulaOverride</c>, вид PI).</summary>
/// <param name="Value">Ручне значення (число в комірці).</param>
/// <param name="Reason">Чинна причина.</param>
/// <param name="SetBy">Хто поставив (ім'я); <c>null</c> — користувача немає.</param>
/// <param name="SetAt">Коли (UTC).</param>
public sealed record CellPiOverrideView(decimal? Value, string Reason, string? SetBy, DateTime SetAt);

/// <summary>Подія PI, що веде рядок комірки (<c>D-465</c>).</summary>
/// <param name="MapId">Мапінг подій.</param>
/// <param name="SourceEntityId">Сутність-шаблон подій.</param>
/// <param name="SourceEntityCode">Код шаблону.</param>
/// <param name="SourceEntityName">Підпис сутності.</param>
/// <param name="MapIsActive">Мапінг діє.</param>
/// <param name="Event">Подія (ідентичність, час, стан зв'язку, останній синк).</param>
/// <param name="Attribute">Атрибут цієї колонки: прочитане з PI, що записав би синк, що в комірці, порівняння.</param>
public sealed record CellEventSourceItem(
    int MapId,
    int SourceEntityId,
    string SourceEntityCode,
    string? SourceEntityName,
    bool MapIsActive,
    PiEventView Event,
    PiEventAttributeView Attribute);

/// <summary>Один мапінг, що живить комірку.</summary>
/// <param name="MapId">Мапінг — ключ для точок і графіка.</param>
/// <param name="SourceEntityId">Сутність збору.</param>
/// <param name="SourceEntityCode">Код сутності.</param>
/// <param name="SourceEntityName">Підпис сутності.</param>
/// <param name="SourcePath">Тег.</param>
/// <param name="Aggregation">Згортка періоду.</param>
/// <param name="SourceUnitCode">Одиниця джерела.</param>
/// <param name="TargetUnitCode">Одиниця документа.</param>
/// <param name="IsActive">Мапінг діє.</param>
/// <param name="PointCount">Зібраних точок тега за вікно.</param>
/// <param name="LastCollection">Останній прогін сутності й останній успіх.</param>
/// <param name="Events">Події покриття даних тега за період, новіші першими.</param>
/// <param name="Fold">Значення за правилом згортки й порівняння з коміркою; <c>null</c> — вікна немає.</param>
public sealed record CellSourceItem(
    int MapId,
    int SourceEntityId,
    string SourceEntityCode,
    string? SourceEntityName,
    string SourcePath,
    string? Aggregation,
    string? SourceUnitCode,
    string? TargetUnitCode,
    bool IsActive,
    long PointCount,
    RawCollectionStatus LastCollection,
    IReadOnlyList<CellSourceEvent> Events,
    CellFoldView? Fold)
{
    /// <summary><c>false</c> - the source is switched off, itself or its connection: nobody asks it for a number.</summary>
    public bool SourceIsActive { get; init; }

    /// <summary><c>Events</c> are a part; <c>null</c> - whole.</summary>
    public ListPart? EventsPart { get; init; }
}

/// <summary>Значення за правилом згортки поруч зі значенням комірки.</summary>
/// <param name="State">Стан згортки (<see cref="CellFoldState"/>).</param>
/// <param name="Value">Значення в одиниці документа — те, що записала б матеріалізація.</param>
/// <param name="PercentGood">Частка придатних точок / покритого часу.</param>
/// <param name="StoredValue">Значення в комірці за останнім записом журналу змін; <c>null</c> — записів немає.</param>
/// <param name="StoredOrigin">Хто записав (<c>Integration</c>, <c>UserEdit</c>, <c>Import</c>…).</param>
/// <param name="StoredAt">Коли (UTC).</param>
/// <param name="Comparison">
/// <see cref="CellFoldComparison"/>: <c>Match</c>; <c>ManualEdit</c> — інше значення, останній запис людини;
/// <c>NotUpdated</c> — інше значення, останній запис машини (точки змінилися після запису); <c>NotWritten</c> —
/// записів у комірку не було (значення збору не записано); <c>NotComparable</c> — числа за правилом немає.
/// </param>
public sealed record CellFoldView(
    string State,
    decimal? Value,
    decimal? PercentGood,
    string? StoredValue,
    string? StoredOrigin,
    DateTime? StoredAt,
    string Comparison);

/// <summary>Порівняння значення за правилом згортки з коміркою.</summary>
public enum CellFoldComparison
{
    /// <summary>Збігається.</summary>
    Match,

    /// <summary>У комірці інше значення; останній запис — людини.</summary>
    ManualEdit,

    /// <summary>У комірці інше значення; останній запис — машини (не оновлено після нових точок).</summary>
    NotUpdated,

    /// <summary>Записів у комірку не було — значення збору не записано.</summary>
    NotWritten,

    /// <summary>Числа за правилом немає — порівнювати нема з чим.</summary>
    NotComparable,
}
