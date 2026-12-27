using Ecr.Application.Projects;
using Ecr.Domain.Enums;

namespace Ecr.Application.Periods.Dto;

/// <summary>Період у календарі проєкту.</summary>
/// <remarks>
/// ⚠ Межі віддаються як <see cref="DateTimeOffset"/>, а не <c>DateTime</c>,
/// і рахуються в <b>поясі майданчика</b>, а не в UTC: «кінець січня» на
/// майданчику і в UTC — різні моменти, і саме на цій різниці ламається
/// закриття періоду опівночі.
/// </remarks>
/// <param name="Id">Ідентифікатор періоду.</param>
/// <param name="PeriodKey"><c>Year*100 + Sequence</c>; він же ключ партиції.</param>
/// <param name="Year">Рік.</param>
/// <param name="Sequence">Порядковий номер у році: <c>1…12</c> для місячних, <c>1…4</c> для квартальних.</param>
/// <param name="State">Стан; обчислює <c>PeriodStateJob</c>, а не запит.</param>
/// <param name="StartsAt">
/// Момент ВІДКРИТТЯ періоду в поясі майданчика — <c>Period.ComputedOpenAt</c>
/// (<c>PeriodStart + OpenOffsetDays</c>), а не календарний початок місяця. Зсув політики вже врахований:
/// клієнт не має додавати <c>OpenOffsetDays</c> удруге (N4-01).
/// </param>
/// <param name="EndsAt">
/// Жорстке закриття (<c>PeriodEnd + HardCloseOffsetDays</c>) у поясі
/// майданчика, виключно: після цього моменту період <c>Closed</c>, і
/// пільгове вікно також скінчилося.
/// </param>
/// <param name="GraceEndsAt">
/// ⚠ Назва історична (`Q-337`, lane 2 UI-аудиту): це НЕ кінець пільгового
/// вікна, а його ПОЧАТОК — момент, коли період переходить з `Open` у
/// `Grace` (<c>PeriodEnd + GraceOffsetDays</c>). До цього моменту зміни
/// звичайні; від нього й до <see cref="EndsAt"/> вони ще дозволені, але
/// позначаються як пізні (<c>IsLateEditWindow</c>). Перейменування поля
/// вийшло б за межі цього виправлення (торкнулося б контракту API й
/// клієнта) — лишено як є, з цим поясненням.
/// </param>
/// <param name="IsCurrent">Чи є періодом за замовчуванням для UI.</param>
/// <param name="ReopenedUntil">Якщо період відкрито повторно — до якого моменту.</param>
/// <param name="PeriodEnd">Останній календарний день періоду, включно: дата чинності темпоральних довідників для документів періоду (ФВ-8.5, D1-02).</param>
/// <param name="NotSubmittedSheets">
/// Скільки аркушів проєкту в цьому періоді ще не подано (чернетка, без стану чи відхилено) — UI-33, D1.
/// <c>null</c> — не запитувано (<c>withSheetCounts=false</c>) АБО читач має інструменти, що ховають аркуші, і число
/// розкрило б приховане (R-8, <c>SheetVisibility</c>). Лічильника пізніх правок немає навмисно: індексу по
/// <c>aud.CellChange.IsLateEdit</c> немає.
/// </param>
/// <param name="PeriodStart">First calendar day of the period: it does not follow from the key in a project of quarters.</param>
public sealed record PeriodDto(
    int Id,
    int PeriodKey,
    int Year,
    int Sequence,
    PeriodState State,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    DateTimeOffset? GraceEndsAt,
    bool IsCurrent,
    DateTimeOffset? ReopenedUntil,
    DateOnly PeriodEnd,
    int? NotSubmittedSheets = null,
    DateOnly? PeriodStart = null);

/// <summary>Календар проєкту.</summary>
/// <remarks>
/// <paramref name="CurrentPeriodMode"/> віддається окремо від
/// <c>IsCurrent</c> у періодах, бо це різні речі: режим каже, <b>як</b>
/// обирається поточний період, а прапорець — <b>який саме</b> обрано.
/// ⚠ Поточний період — підказка UI, а не правило доступу (<c>D-77</c>).
/// </remarks>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="TimeZoneId">
/// Пояс майданчика — ідентифікатор IANA (`Asia/Atyrau`), у якому пораховані
/// межі. Клієнт отримує саме ідентифікатор, а не зсув: зсув чинний лише на
/// момент відповіді і збрехав би на межі переходу на літній час.
/// </param>
/// <param name="PeriodKind">Періодичність.</param>
/// <param name="CurrentPeriodMode">Автоматичний вибір чи закріплений період.</param>
/// <param name="Policy">
/// Політика зсувів проєкту (`Q-337`, lane 2 UI-аудиту): сторінка Periods
/// показувала «Grace until»/«Range» без жодного зв'язку з чотирма цифрами
/// політики (ярлик `+15/45` у формі створення проєкту показує лише два з
/// чотирьох, і НЕ на цій сторінці). Клієнт бере ці числа звідси для
/// тултипів на заголовках колонок — замість вигаданого пояснення.
/// </param>
/// <param name="Periods">Періоди в порядку зростання <c>PeriodKey</c>.</param>
/// <param name="ProjectYearGraceOffsetDays">
/// ✎ policy-calendar (12.12): річне зміщення, яке сервер ЗАСТОСОВУЄ до цього проєкту, — <c>Project.YearGraceOffsetDays</c>,
/// знімок політики на мить створення (клон бере значення джерела). Зміна політики його не рухає, тож
/// <c>Policy.YearGraceOffsetDays</c> може від нього відрізнятися; вікно року, стани періодів і ворота архівації читають саме
/// це значення. Адитивне.
/// </param>
public sealed record PeriodCalendarDto(
    int ProjectId,
    string TimeZoneId,
    PeriodKind PeriodKind,
    CurrentPeriodMode CurrentPeriodMode,
    PeriodPolicyDto Policy,
    IReadOnlyList<PeriodDto> Periods,
    int ProjectYearGraceOffsetDays)
{
    /// <summary>✎ project-window (етап 2): власне зміщення вікна; <c>null</c> — «як у системі».</summary>
    public int? WindowOffsetDays { get; init; }

    /// <summary>✎ project-window (етап 2): звідки чинне зміщення.</summary>
    public Ports.ProjectWindowSource WindowOffsetSource { get; init; }

    /// <summary>✎ project-window (етап 2): чинне зміщення вікна, днів (те саме число, що <see cref="ProjectYearGraceOffsetDays"/>).</summary>
    public int EffectiveWindowOffsetDays { get; init; }

    /// <summary>✎ project-window (етап 2): кінець вікна проєкту (виключно), UTC.</summary>
    public DateTime WindowEndsAtUtc { get; init; }

    /// <summary>
    /// integ-recalc-self-heal: documents of the project whose recalculation could not be queued; <c>null</c> - none, not asked for, or
    /// the reader sees only single documents of the project.
    /// </summary>
    public ProjectRecalculationFailureDto? RecalculationFailure { get; init; }
}

/// <summary>Documents of a project that a failed job left without a recalculation.</summary>
/// <param name="FailedAt">When it failed last (UTC).</param>
/// <param name="Documents">How many documents still have no later recalculation.</param>
/// <param name="ErrorCode">Code of the error; the client shows its text from the catalog.</param>
public sealed record ProjectRecalculationFailureDto(DateTime FailedAt, int Documents, string? ErrorCode);
