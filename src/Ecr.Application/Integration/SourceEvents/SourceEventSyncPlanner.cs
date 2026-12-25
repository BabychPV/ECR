// src/Ecr.Application/Integration/SourceEvents/SourceEventSyncPlanner.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Integration.SourceEvents;

/// <summary>Що синхронізація робить з подією в цьому прогоні.</summary>
public enum SourceEventAction
{
    /// <summary>Записати рядок (створити чи оновити).</summary>
    Write,

    /// <summary>Подія ще триває — рядка немає й не буде (§4.7.4, крок 3).</summary>
    Open,

    /// <summary>Екземпляра періоду ще немає чи період не відкрито — повтор наступним прогоном.</summary>
    PeriodNotOpen,

    /// <summary>Період закритий — нуль записів.</summary>
    PeriodClosed,

    /// <summary>Початок прив'язаної події переїхав в інший період; рядок не переноситься.</summary>
    PeriodChanged,

    /// <summary>Нічого не змінювати: рядок є, а подія знову без кінця чи екземпляр недоступний.</summary>
    KeepAsIs,

    /// <summary>
    /// D-464: період відкритий, але аркуш таблиці затверджений — запис пропущено (патчер однаково відмовив
    /// би), зв'язок не змінюється. Подія дійде після повернення / відкликання / перевідкриття аркуша (негайний синк).
    /// </summary>
    SheetLocked,
}

/// <summary>Період, у який потрапляє початок події, і стан його екземпляра таблиці.</summary>
/// <param name="PeriodKey">Ключ періоду.</param>
/// <param name="State">Стан періоду.</param>
/// <param name="TableInstanceId">Екземпляр таблиці мапінгу в цьому періоді; <c>null</c> — його ще немає.</param>
/// <param name="SheetLocked">
/// D-464: аркуш таблиці мапінгу в цьому періоді затверджений — запис рядків заборонено до повернення.
/// </param>
/// <param name="RowsKept">
/// The sheet is submitted for this period: values of its rows are written, a new row waits until the sheet is returned to work.
/// </param>
public sealed record SourceEventPeriodTarget(
    int PeriodKey, PeriodState State, long? TableInstanceId, bool SheetLocked = false, bool RowsKept = false);

/// <summary>Наявний зв'язок «подія ↔ рядок» — те, що синхронізація знає з минулих прогонів.</summary>
/// <param name="SourceEventId">ID події в джерелі, за яким зв'язок зараз ключований.</param>
/// <param name="EventName">Назва події (до 400 знаків, як у сховищі).</param>
/// <param name="StartUtc">Початок події, як його бачив минулий прогін.</param>
/// <param name="Status">Стан зв'язку.</param>
/// <param name="PeriodKey">Період рядка; <c>null</c> — рядка немає.</param>
/// <param name="TableInstanceId">Екземпляр таблиці рядка; <c>null</c> — рядка немає.</param>
/// <param name="RowKey">Ключ рядка; <c>null</c> — рядка немає.</param>
/// <param name="PrimaryElement">Первинний елемент у ключовому вигляді; <c>null</c> — старий зв'язок (M6).</param>
public sealed record SourceEventLinkState(
    string SourceEventId,
    string? EventName,
    DateTime StartUtc,
    SourceEventLinkStatus Status,
    int? PeriodKey,
    long? TableInstanceId,
    string? RowKey,
    string? PrimaryElement = null)
{
    /// <summary>Чи прив'язано рядок документа.</summary>
    public bool HasRow => TableInstanceId is not null;
}

/// <summary>Вхід планувальника: прочитані події, наявні зв'язки й правило «початок → період».</summary>
/// <param name="FromUtc">Початок вікна прогону, включно.</param>
/// <param name="ToUtc">Кінець вікна прогону, виключно.</param>
/// <param name="Events">Події, які повернуло джерело.</param>
/// <param name="Truncated">Читання обрізано стелею подій: вікно прочитано НЕ повністю.</param>
/// <param name="ErrorCode">Код часткової відмови джерела; <c>null</c> — відмов не було.</param>
/// <param name="Links">Усі зв'язки цього мапінгу.</param>
/// <param name="PeriodOf">Початок події (UTC) → період і екземпляр; <c>null</c> — періоду немає.</param>
/// <param name="FilterAttribute">Звуження мапінгу: атрибут; <c>null</c> — без звуження.</param>
/// <param name="FilterScope">Звуження мапінгу: де лежить атрибут.</param>
/// <param name="FilterValue">Звуження мапінгу: значення.</param>
/// <param name="OtherTemplateIds">
/// ID подій, які в ЦЬОМУ прогоні прочитано з братніх шаблонів (Auto/Auto_Day/Manual/Manual_Day) тієї самої таблиці:
/// подія могла лише переїхати в інший шаблон, тож зв'язок із таким ID не «зниклий» (не <c>Missing</c>, не <c>Gone</c>),
/// а переданий (<c>HandedOff</c>).
/// </param>
public sealed record SourceEventSyncInput(
    DateTime FromUtc,
    DateTime ToUtc,
    IReadOnlyList<SourceEvent> Events,
    bool Truncated,
    string? ErrorCode,
    IReadOnlyList<SourceEventLinkState> Links,
    Func<DateTime, SourceEventPeriodTarget?> PeriodOf,
    string? FilterAttribute = null,
    SourceEventAttributeScope? FilterScope = null,
    string? FilterValue = null,
    IReadOnlySet<string>? OtherTemplateIds = null);

/// <summary>Одна подія плану.</summary>
/// <param name="Event">Подія, як її дало джерело; кінець уже нормалізовано (незакрита — <c>null</c>).</param>
/// <param name="Action">Що з нею робити.</param>
/// <param name="Link">Наявний зв'язок (за ID чи за природним ключем); <c>null</c> — подію бачимо вперше.</param>
/// <param name="RowKey">Ключ рядка: наявного зв'язку, інакше <c>EF-…</c> від ID події.</param>
/// <param name="Target">
/// Період початку події; <c>null</c> — його немає. D-464: для незакритої події (<see cref="SourceEventAction.Open"/>)
/// теж заповнений — так видно подію, що лишилась відкритою, коли її період уже закрили (рядка не буде ніколи).
/// </param>
/// <param name="ElementToStore">
/// Ключовий вигляд первинного елемента, який зв'язок має записати (M6); <c>null</c> — джерело його не дало
/// чи ключ «початок + елемент» неоднозначний (інша подія чи зв'язок несе той самий) — тоді не пишемо.
/// </param>
public sealed record SourceEventPlanItem(
    SourceEvent Event,
    SourceEventAction Action,
    SourceEventLinkState? Link,
    string RowKey,
    SourceEventPeriodTarget? Target,
    string? ElementToStore = null)
{
    /// <summary>Чи створюється новий рядок (а не оновлюється наявний).</summary>
    public bool IsCreate => Action == SourceEventAction.Write && Link is not { HasRow: true };

    /// <summary>
    /// Чи зв'язок знайдено за природним ключем при ІНШОМУ ID події: ID у джерелі змінився
    /// (подію перестворили), і зв'язок треба перекласти на новий ID.
    /// </summary>
    public bool IsRekey
        => Link is not null && !string.Equals(Link.SourceEventId, Event.EventId, StringComparison.OrdinalIgnoreCase);
}

/// <summary>План прогону за одним мапінгом.</summary>
/// <param name="Items">Події для дії, у порядку джерела.</param>
/// <param name="Missing">Зв'язки з рядком, чиєї події джерело при ПОВНОМУ читанні не повернуло.</param>
/// <param name="SkippedNonRoot">Скільки подій відкинуто як не кореневі.</param>
/// <param name="Filtered">Скільки подій відкинуто звуженням мапінгу.</param>
/// <param name="MissingSuppressed">Позначку «зникла» не ставили, бо читання обрізане чи з відмовою.</param>
/// <param name="Gone">
/// «Повна звірка за період»: зв'язки вікна, чиєї події в ПОВНІЙ відповіді немає (і чий ID не переклали на
/// новий за природним ключем) — кандидати на видалення разом із рядком. Порожньо при обрізаному чи відмовному
/// читанні. Включає й уже позначені <c>Missing</c>.
/// </param>
/// <param name="HandedOff">
/// Links whose event was read from a sibling template (it moved there, or is in both): the row STAYS, the link goes as soon as the
/// sibling mapping has a link of its own.
/// </param>
/// <param name="SourceEmpty">
/// Джерело при повному читанні повернуло НУЛЬ подій ВЛАСНОГО шаблону мапінгу (і без братніх, або з кандидатами на
/// видалення): підозріло (збій, а не «усе видалено») — видаляти не можна.
/// </param>
/// <param name="Unjudged">
/// Ids of events that are in the source but not among <paramref name="Items"/>: the attribute of the filter was not read, or the event came
/// from a sibling template. Nothing may take them for deleted; the same exceptions as those of <paramref name="Gone"/>.
/// </param>
public sealed record SourceEventSyncPlan(
    IReadOnlyList<SourceEventPlanItem> Items,
    IReadOnlyList<SourceEventLinkState> Missing,
    int SkippedNonRoot,
    int Filtered,
    bool MissingSuppressed,
    IReadOnlyList<SourceEventLinkState>? Gone = null,
    bool SourceEmpty = false,
    IReadOnlyList<SourceEventLinkState>? HandedOff = null,
    IReadOnlySet<string>? Unjudged = null);

/// <summary>
/// Планує синхронізацію подій за одним мапінгом (FEATURE-HSE301-VIEW §4.7.4): що створити,
/// що оновити, що лише позначити. Чиста функція: ні бази, ні джерела, ні годинника.
/// </summary>
/// <remarks>
/// ⛔ Правила, кожне — про те, щоб не записати й не втратити мовчки:
/// <list type="bullet">
/// <item>Лише <b>кореневі</b> події (<c>ParentId</c> порожній): дочірні EF — не звітні (рішення людини
/// 2026-09-30); <c>ParentId</c> лишається сирим полем події, а не перетворюється на ієрархію.</item>
/// <item>Незакрита подія (кінець <c>null</c> чи ≥ <c>9999-01-01</c>) не рахується: без кінця немає ні
/// тривалості, ні вікна об'єму. Її перечитує наступний прогін — вона знову в вікні перетину.</item>
/// <item>EFID — лише кеш. Природний ключ — шаблон (сутність мапінгу), початок і назва: подія, яку
/// перестворили з новим ID, лягає в СВІЙ рядок, а не подвоює викиди. Зіставлення — лише один-до-одного:
/// дві однакові за ключем події не зіставляються з жодною, щоб не злити різні.</item>
/// <item><c>Missing</c> — лише прив'язаним подіям із початком у вікні й лише при повному читанні
/// (<c>Truncated = false</c>, без <c>ErrorCode</c>): усічене читання не доводить зникнення.</item>
/// <item>Закритий період — нуль записів; рядок прив'язаної події, чий початок переїхав в інший період,
/// не переноситься.</item>
/// <item>D-464: затверджений аркуш періоду — нуль записів (<see cref="SourceEventAction.SheetLocked"/>),
/// зв'язок не змінюється.</item>
/// </list>
/// </remarks>
public static class SourceEventSyncPlanner
{
    /// <summary>
    /// Кінець, починаючи з якого подія вважається незакритою (сторожова дата PI AF). Дзеркало
    /// <c>SourceEventFolder.OpenEndSentinel</c>: планувальник не залежить від адаптера, а тестові
    /// й інші транспорти можуть віддати сторожову дату як є.
    /// </summary>
    public static readonly DateTime OpenEndSentinel = new(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private const int MaxEventNameLength = 400;

    /// <summary>Будує план.</summary>
    /// <param name="input">Вхід.</param>
    /// <returns>План.</returns>
    public static SourceEventSyncPlan Plan(SourceEventSyncInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var (roots, nonRoot, filtered, undecided) = Select(input);

        var byId = new Dictionary<string, SourceEventLinkState>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in input.Links)
        {
            byId.TryAdd(link.SourceEventId, link);
        }

        var returned = roots.Select(e => e.EventId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var other = input.OtherTemplateIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rekeyed = MatchByNaturalKey(roots, byId, returned, other);

        var items = new List<SourceEventPlanItem>(roots.Count);
        foreach (var ev in roots)
        {
            var link = byId.GetValueOrDefault(ev.EventId) ?? rekeyed.GetValueOrDefault(ev.EventId);
            var decided = Decide(ev, link, input.PeriodOf);
            items.Add(decided with { ElementToStore = ElementToStore(ev, link, roots, input.Links) });
        }

        var claimed = rekeyed.Values.Select(l => l.SourceEventId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var suppressed = input.Truncated || input.ErrorCode is not null;

        // Подія, прочитана з братнього шаблону: не зникла, а переїхала/дублюється — зв'язок передається.
        var handedOff = suppressed
            ? []
            : input.Links
                .Where(l => other.Contains(l.SourceEventId)
                            && !returned.Contains(l.SourceEventId)
                            && !claimed.Contains(l.SourceEventId))
                .ToList();
        var missing = suppressed
            ? []
            : input.Links
                .Where(l => l.HasRow
                            && l.Status != SourceEventLinkStatus.Missing
                            && !returned.Contains(l.SourceEventId)
                            && !undecided.Contains(l.SourceEventId)
                            && !claimed.Contains(l.SourceEventId)
                            && !other.Contains(l.SourceEventId)
                            && l.StartUtc >= input.FromUtc
                            && l.StartUtc < input.ToUtc)
                .ToList();

        // Повна звірка: усі зв'язки вікна без події у відповіді. Зв'язок без рядка в закритому періоді
        // (PeriodClosed) — історія, а не кандидат.
        var gone = suppressed
            ? []
            : input.Links
                .Where(l => !returned.Contains(l.SourceEventId)
                            && !undecided.Contains(l.SourceEventId)
                            && !claimed.Contains(l.SourceEventId)
                            && !other.Contains(l.SourceEventId)
                            && l.StartUtc >= input.FromUtc
                            && l.StartUtc < input.ToUtc
                            && (l.HasRow
                                || l.Status is SourceEventLinkStatus.Open or SourceEventLinkStatus.PeriodNotOpen
                                    or SourceEventLinkStatus.RowLimit))
                .ToList();

        // ✎ Аудит 31.10 (G2): «джерело порожнє» — за ВЛАСНИМ шаблоном мапінгу. Доти досить було, щоб братній шаблон
        // повернув хоч щось, — і нуль власних подій при прив'язаних рядках вікна йшов у видалення (малий мапінг —
        // повністю, без підтвердження). Власних подій нуль, а кандидати на видалення є — та сама ознака збою читання.
        var sourceEmpty = !suppressed && input.Events.Count == 0 && (other.Count == 0 || gone.Count > 0);

        return new SourceEventSyncPlan(
            items, missing, nonRoot, filtered, suppressed, gone, sourceEmpty, handedOff,
            undecided.Concat(other).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Кінець події: <c>NULL</c> чи сторожова дата — подія ще триває.</summary>
    /// <param name="end">Кінець із джерела.</param>
    public static DateTime? OpenEnd(DateTime? end)
        => end is { } value && value >= OpenEndSentinel ? null : end;

    /// <summary>Мілісекундна точність <c>datetime2(3)</c> сховища: пряме порівняння тиків розійшлося б із базою.</summary>
    /// <param name="value">Момент.</param>
    public static DateTime RoundToMillisecond(DateTime value)
        => new((value.Ticks + (TimeSpan.TicksPerMillisecond / 2)) / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    /// <summary>Identifiers of the events a mapping writes: root events that pass its filter, as <see cref="Plan"/> selects them.</summary>
    /// <param name="events">Events read.</param>
    /// <param name="filterAttribute">Attribute of the filter; <c>null</c>: no filter.</param>
    /// <param name="filterScope">Where the attribute lies.</param>
    /// <param name="filterValue">Value of the filter.</param>
    /// <returns>Identifiers, compared without case.</returns>
    public static IReadOnlySet<string> AcceptedIds(
        IReadOnlyCollection<SourceEvent> events, string? filterAttribute, SourceEventAttributeScope? filterScope, string? filterValue)
        => IdsWith(events, filterAttribute, filterScope, filterValue, FilterOutcome.Pass);

    /// <summary>
    /// Identifiers of the root events the filter of a mapping rejects. An event whose filter attribute was not read is neither here nor in
    /// <see cref="AcceptedIds"/>: nobody knows.
    /// </summary>
    /// <param name="events">Events read.</param>
    /// <param name="filterAttribute">Attribute of the filter; <c>null</c>: no filter, nothing is rejected.</param>
    /// <param name="filterScope">Where the attribute lies.</param>
    /// <param name="filterValue">Value of the filter.</param>
    /// <returns>Identifiers, compared without case.</returns>
    public static IReadOnlySet<string> RejectedIds(
        IReadOnlyCollection<SourceEvent> events, string? filterAttribute, SourceEventAttributeScope? filterScope, string? filterValue)
        => IdsWith(events, filterAttribute, filterScope, filterValue, FilterOutcome.Fail);

    private static HashSet<string> IdsWith(
        IReadOnlyCollection<SourceEvent> events, string? filterAttribute, SourceEventAttributeScope? filterScope, string? filterValue,
        FilterOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(events);

        return events
            .Where(e => string.IsNullOrWhiteSpace(e.ParentId)
                        && PassesFilter(e, filterAttribute, filterScope, filterValue) == outcome)
            .Select(e => e.EventId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static (List<SourceEvent> Roots, int NonRoot, int Filtered, HashSet<string> Undecided) Select(
        SourceEventSyncInput input)
    {
        var roots = new List<SourceEvent>();
        var undecided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonRoot = 0;
        var filtered = 0;

        foreach (var raw in input.Events)
        {
            // Повтор ID в одній відповіді — те саме джерельне поле двічі; перший виграє.
            if (!seen.Add(raw.EventId))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(raw.ParentId))
            {
                nonRoot++;
                continue;
            }

            var outcome = PassesFilter(raw, input.FilterAttribute, input.FilterScope, input.FilterValue);
            if (outcome != FilterOutcome.Pass)
            {
                // ⛔ L3-12: «невідомо» (атрибута звуження немає чи він NULL — у PI атрибут EF, прив'язаний
                // до точки, тимчасово не обчислився) — не «не проходить». Подія не пишеться, а її зв'язок
                // не стає ні Missing, ні Gone: інакше рядок жорстко видалявся б (D-259) і створювався знову.
                if (outcome == FilterOutcome.Unknown)
                {
                    undecided.Add(raw.EventId);
                }

                filtered++;
                continue;
            }

            roots.Add(raw with { EndUtc = OpenEnd(raw.EndUtc) });
        }

        return (roots, nonRoot, filtered, undecided);
    }

    private enum FilterOutcome
    {
        Pass,
        Fail,
        Unknown,
    }

    private static FilterOutcome PassesFilter(
        SourceEvent ev, string? attribute, SourceEventAttributeScope? scope, string? value)
    {
        if (attribute is null || scope is null || value is null)
        {
            return FilterOutcome.Pass;
        }

        var found = ev.Attributes.FirstOrDefault(a => a.Scope == scope
                                                      && string.Equals(a.Name, attribute, StringComparison.OrdinalIgnoreCase));
        if (found is null || (found.ValueString is null && found.ValueNumeric is null))
        {
            return FilterOutcome.Unknown;
        }

        var wanted = value.Trim();
        if (found.ValueString is { } text)
        {
            return string.Equals(text.Trim(), wanted, StringComparison.OrdinalIgnoreCase)
                ? FilterOutcome.Pass
                : FilterOutcome.Fail;
        }

        var number = found.ValueNumeric!.Value;
        return string.Equals(number.ToString(CultureInfo.InvariantCulture), wanted, StringComparison.Ordinal)
               || (decimal.TryParse(wanted, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                   && parsed == number)
            ? FilterOutcome.Pass
            : FilterOutcome.Fail;
    }

    /// <summary>
    /// Нові за ID події ↔ зв'язки, яких джерело за ID не повернуло, з однаковим природним ключем
    /// (початок до мілісекунди + назва без регістру) — лише пара «один до одного».
    /// </summary>
    /// <remarks>
    /// A link whose event a sibling template returns is not free: the event lives there, and its link waits to be taken over. A new event
    /// that took it would share one row with that event.
    /// </remarks>
    private static Dictionary<string, SourceEventLinkState> MatchByNaturalKey(
        List<SourceEvent> roots, Dictionary<string, SourceEventLinkState> byId, HashSet<string> returned, IReadOnlySet<string> other)
    {
        var fresh = roots.Where(e => !byId.ContainsKey(e.EventId)).ToList();
        var orphans = byId.Values.Where(l => !returned.Contains(l.SourceEventId) && !other.Contains(l.SourceEventId)).ToList();
        var result = new Dictionary<string, SourceEventLinkState>(StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<SourceEventLinkState>();

        // Крок 1 — ПОВНИЙ ключ: початок до мс + первинний елемент (шаблон — сам мапінг). Лише пара
        // «один до одного» з обох боків; подія без елемента чи зв'язок без елемента в ньому не беруть участі.
        var freshFull = fresh
            .Where(e => ElementKey(e) is not null)
            .GroupBy(e => (RoundToMillisecond(e.StartUtc).Ticks, ElementKey(e)))
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());
        var orphanFull = orphans
            .Where(l => l.PrimaryElement is not null)
            .GroupBy(l => (RoundToMillisecond(l.StartUtc).Ticks, (string?)l.PrimaryElement))
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());
        foreach (var (key, ev) in freshFull)
        {
            if (orphanFull.TryGetValue(key, out var link) && taken.Add(link))
            {
                result[ev.EventId] = link;
            }
        }

        // Крок 2 — слабкий ключ (початок до мс + назва без регістру) для решти: зв'язки, записані до M6
        // (елемент NULL), і події без елемента. Зв'язок із ІНШИМ елементом сюди не потрапляє.
        var freshWeak = fresh
            .Where(e => !result.ContainsKey(e.EventId))
            .GroupBy(e => NaturalKey(e.StartUtc, e.Name))
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single());
        var orphanWeak = orphans.Where(l => !taken.Contains(l)).GroupBy(l => NaturalKey(l.StartUtc, l.EventName));
        foreach (var group in orphanWeak)
        {
            if (!freshWeak.TryGetValue(group.Key, out var ev))
            {
                continue;
            }

            var candidates = group
                .Where(l => l.PrimaryElement is null || ElementKey(ev) is null)
                .ToList();
            if (candidates.Count == 1)
            {
                result[ev.EventId] = candidates[0];
            }
        }

        return result;
    }

    private static string? ElementKey(SourceEvent ev) => SourceEventLink.NormalizeElement(ev.PrimaryElementPath);

    /// <summary>
    /// Елемент, який зв'язок запише (заповнення старих рядків м'яко, через синк): лише коли ключ
    /// «початок + елемент» однозначний серед подій прогону й серед інших зв'язків мапінгу —
    /// унікальний індекс <c>UX_SEL_NaturalKey</c> не має право впасти посеред збереження прогону.
    /// </summary>
    private static string? ElementToStore(
        SourceEvent ev, SourceEventLinkState? link, List<SourceEvent> roots, IReadOnlyList<SourceEventLinkState> links)
    {
        var element = ElementKey(ev);
        if (element is null)
        {
            return null;
        }

        var start = RoundToMillisecond(ev.StartUtc);
        var sameInRun = roots.Count(r => RoundToMillisecond(r.StartUtc) == start
                                         && string.Equals(ElementKey(r), element, StringComparison.Ordinal));
        var heldByOther = links.Any(l => !ReferenceEquals(l, link)
                                         && string.Equals(l.PrimaryElement, element, StringComparison.Ordinal)
                                         && RoundToMillisecond(l.StartUtc) == start);
        return sameInRun == 1 && !heldByOther ? element : null;
    }

    private static (long Start, string Name) NaturalKey(DateTime startUtc, string? name)
    {
        var trimmed = name is null ? string.Empty : name.Length > MaxEventNameLength ? name[..MaxEventNameLength] : name;
        return (RoundToMillisecond(startUtc).Ticks, trimmed.Trim().ToUpperInvariant());
    }

    private static SourceEventPlanItem Decide(
        SourceEvent ev, SourceEventLinkState? link, Func<DateTime, SourceEventPeriodTarget?> periodOf)
    {
        var rowKey = link?.RowKey ?? IntegrationRowUpsert.EventRowKey(ev.EventId);
        var hasRow = link is { HasRow: true };

        if (ev.EndUtc is null)
        {
            // Рядок є, а PI знову показує подію відкритою: «знову триває» синхронізація виразити
            // не може (Missing → Open заборонено) — рядок і зв'язок лишаються як є.
            // D-464: період незакритої події — лише для звіту «відкрита на момент закриття періоду».
            return hasRow
                ? new SourceEventPlanItem(ev, SourceEventAction.KeepAsIs, link, rowKey, null)
                : new SourceEventPlanItem(ev, SourceEventAction.Open, link, rowKey, periodOf(ev.StartUtc));
        }

        var target = periodOf(ev.StartUtc);

        if (hasRow && (target is null || target.PeriodKey != link!.PeriodKey))
        {
            return new SourceEventPlanItem(ev, SourceEventAction.PeriodChanged, link, rowKey, target);
        }

        if (target is null || target.TableInstanceId is null || target.State == PeriodState.Scheduled)
        {
            return new SourceEventPlanItem(
                ev, hasRow ? SourceEventAction.KeepAsIs : SourceEventAction.PeriodNotOpen, link, rowKey, target);
        }

        if (target.State is not (PeriodState.Open or PeriodState.Grace))
        {
            return new SourceEventPlanItem(ev, SourceEventAction.PeriodClosed, link, rowKey, target);
        }

        // ⛔ D-464: затверджений аркуш — без запису (раніше кожен прогін слав патчеру кожну подію року й
        // писав по події покриття на кожну відмову). Зв'язок не чіпаємо: після повернення аркуша подія запишеться.
        return target.SheetLocked || (target.RowsKept && !hasRow)
            ? new SourceEventPlanItem(ev, SourceEventAction.SheetLocked, link, rowKey, target)
            : new SourceEventPlanItem(ev, SourceEventAction.Write, link, rowKey, target);
    }
}
