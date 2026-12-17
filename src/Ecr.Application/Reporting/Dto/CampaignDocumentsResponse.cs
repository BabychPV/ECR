using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Reporting.Dto;

/// <summary>
/// ✎ campaign-attention (B1): кампанія звітності ПО ДОКУМЕНТАХ усіх проєктів періоду — підсумки, проєкти й сторінка рядків.
/// </summary>
/// <param name="PeriodKey">Період кампанії.</param>
/// <param name="AtRiskDays">Поріг «під ризиком» (<c>Campaign:AtRiskDays</c>) — щоб підписи клієнта називали те саме число.</param>
/// <param name="Totals">Підсумки в обсязі «період ∩ проєкт ∩ пошук» (F-6): фільтр чипа/смуги й сторінка їх не звужують.</param>
/// <param name="NextDeadline">Найближчий ще не минулий останній день подання серед незатверджених документів того самого обсягу; <c>null</c> — немає.</param>
/// <param name="Projects">Усі проєкти періоду за кодом — заголовки секцій і вибір проєкту.</param>
/// <param name="Items">Сторінка рядків за фільтром, «спершу найгірші».</param>
/// <param name="Matching">Скільки документів відповідає фільтру всього (усі сторінки).</param>
/// <param name="NextCursor">Курсор наступної сторінки; <c>null</c> — сторінка остання.</param>
/// <param name="FilterApplied">
/// <c>false</c> — фільтр класів проігноровано: читач має інструменти, що ховають аркуші (R-1), і відбір за класом розкрив
/// би стан прихованого. Пошук і проєкт діють і тоді.
/// </param>
/// <remarks>
/// ⛔ Q15-07 (з розширенням B2, рішення власника 16.12): межі грантів немає — право <c>Report.ViewCampaign</c>. Відповідь
/// несе лише лічильники станів аркушів, строки й імена тих, хто має діяти; значень комірок немає жодного.
/// ⛔ R-1: усе, що залежить від станів аркушів (лічильники, класи, «чому», хто діє, очікування), — <c>null</c> для
/// читача без <c>SheetVisibility.SeesAllSheets</c>; клієнт показує «—», а не нуль.
/// </remarks>
public sealed record CampaignDocumentsResponse(
    int PeriodKey,
    int AtRiskDays,
    CampaignDocumentTotals Totals,
    CampaignNextDeadline? NextDeadline,
    IReadOnlyList<CampaignProjectRow> Projects,
    IReadOnlyList<CampaignDocumentRow> Items,
    int Matching,
    string? NextCursor,
    bool FilterApplied);

/// <summary>Підсумки кампанії по документах (сервер; обсяг — період, вибраний проєкт і пошук).</summary>
/// <param name="Projects">Проєктів у періоді.</param>
/// <param name="Documents">Документів у них.</param>
/// <param name="Draft">Документів, найгірший стан аркушів яких — чернетка.</param>
/// <param name="Submitted">… подано.</param>
/// <param name="Rejected">… відхилено.</param>
/// <param name="Approved">Документів, усі аркуші яких затверджено (або знято з очікування).</param>
/// <param name="SheetsTotal">Аркушів у складі.</param>
/// <param name="SheetsDraft">Аркушів у чернетці (смуга потоку).</param>
/// <param name="SheetsSubmitted">Поданих аркушів.</param>
/// <param name="SheetsRejected">Відхилених аркушів.</param>
/// <param name="SheetsApproved">Затверджених аркушів.</param>
/// <param name="SheetsWaived">Знятих з очікування («не потрібні цього місяця»).</param>
/// <param name="Overdue">Документів, клас яких <see cref="CampaignProgress.Overdue"/>.</param>
/// <param name="AtRisk">… <see cref="CampaignProgress.AtRisk"/>.</param>
/// <param name="InProgress">… <see cref="CampaignProgress.InProgress"/>.</param>
/// <param name="Done">… <see cref="CampaignProgress.Done"/>.</param>
/// <param name="Attention">Потребують уваги: прострочені, під ризиком, з відхиленими чи поверненими аркушами.</param>
/// <param name="Rework">З відхиленими чи поверненими аркушами (документ може бути й у класі строку).</param>
/// <param name="OnTrack">У строку й без доопрацювання (<see cref="CampaignAttention.OnTrack"/>).</param>
public sealed record CampaignDocumentTotals(
    int Projects,
    int Documents,
    int? Draft,
    int? Submitted,
    int? Rejected,
    int? Approved,
    int? SheetsTotal,
    int? SheetsDraft,
    int? SheetsSubmitted,
    int? SheetsRejected,
    int? SheetsApproved,
    int? SheetsWaived,
    int? Overdue,
    int? AtRisk,
    int? InProgress,
    int? Done,
    int? Attention,
    int? Rework,
    int? OnTrack);

/// <summary>Найближчий останній день подання.</summary>
/// <param name="LastDay">Останній день (календарна дата в поясі проєкту).</param>
/// <param name="DaysLeft">Скільки діб до нього (0 — сьогодні).</param>
/// <param name="ProjectCodes">Проєкти, у яких цей день — останній для незатверджених документів, за кодом.</param>
/// <param name="Documents">
/// Скільки документів мають цей останній день і ще не затверджені; для читача з прихованими аркушами (R-1) — усі
/// документи з цим днем (стан не враховано).
/// </param>
public sealed record CampaignNextDeadline(DateOnly LastDay, int DaysLeft, IReadOnlyList<string> ProjectCodes, int Documents);

/// <summary>Проєкт кампанії — заголовок секції.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код.</param>
/// <param name="NameL10n">Назва.</param>
/// <param name="Documents">Документів.</param>
/// <param name="Approved">Затверджених документів; <c>null</c> — R-1.</param>
/// <param name="Overdue">Прострочених; <c>null</c> — R-1.</param>
/// <param name="AtRisk">Під ризиком; <c>null</c> — R-1.</param>
/// <param name="Attention">Потребують уваги; <c>null</c> — R-1.</param>
/// <param name="LastDay">Останній день подання ПРОЄКТУ (<c>Period.ComputedGraceAt</c> − доба); <c>null</c> — не пораховано.</param>
/// <param name="DaysLeft">Діб до нього (від'ємне — минув); <c>null</c> — як <paramref name="LastDay"/>.</param>
/// <param name="WindowLastDay">Останній день вікна проєкту (B3, <c>IProjectWindowResolver</c>).</param>
/// <param name="OwnerName">Власник проєкту — кому писати по доступ.</param>
public sealed record CampaignProjectRow(
    int ProjectId,
    string ProjectCode,
    LocalizedText NameL10n,
    int Documents,
    int? Approved,
    int? Overdue,
    int? AtRisk,
    int? Attention,
    DateOnly? LastDay,
    int? DaysLeft,
    DateOnly WindowLastDay,
    string? OwnerName);

/// <summary>Рядок кампанії — один документ.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="DocumentCode">Бізнес-ключ документа.</param>
/// <param name="NameL10n">Назва документа; <c>null</c> — не задано (клієнт показує код).</param>
/// <param name="TemplateId">Шаблон (вид звіту); групування «за шаблоном».</param>
/// <param name="TemplateNameL10n">Назва шаблону.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту.</param>
/// <param name="State">
/// Найгірший стан аркушів (<c>Rejected &gt; Draft &gt; Submitted &gt; Approved</c>) — ім'я <see cref="DocumentStatus"/> рядком (ті самі
/// слова, що бейдж стану аркуша); рядок, а не перелік, щоб <c>null</c> (R-1) не робив спільну схему <c>DocumentStatus</c>
/// допускаючою <c>null</c> для всіх інших відповідей. <c>null</c> — R-1.
/// </param>
/// <param name="Draft">Аркушів у чернетці; <c>null</c> — R-1.</param>
/// <param name="Submitted">Поданих; <c>null</c> — R-1.</param>
/// <param name="Rejected">Відхилених; <c>null</c> — R-1.</param>
/// <param name="Approved">Затверджених; <c>null</c> — R-1.</param>
/// <param name="Waived">Знятих з очікування; <c>null</c> — R-1.</param>
/// <param name="Returned">Повернутих у чернетку після подання; <c>null</c> — R-1.</param>
/// <param name="Progress">Клас за строком (<see cref="CampaignProgressRule"/>); <c>null</c> — R-1.</param>
/// <param name="Attention">Причина уваги / кошик (порядок «спершу найгірші»); <c>null</c> — R-1.</param>
/// <param name="LastDay">Останній день подання документа — за правилом ШАБЛОНУ, інакше проєктний; <c>null</c> — не пораховано.</param>
/// <param name="DaysLeft">Діб до останнього дня (від'ємне — минув).</param>
/// <param name="OwnLastDay">Останній день документа відрізняється від проєктного (правило шаблону).</param>
/// <param name="WaitingSince">Найдавніше подання серед аркушів, що чекають погодження (дата в поясі проєкту); <c>null</c> — немає / R-1.</param>
/// <param name="WaitingDays">Скільки діб чекає найдавніший поданий аркуш; <c>null</c> — як <paramref name="WaitingSince"/>.</param>
/// <param name="NextStep">Хто має діяти (B2); <c>null</c> — R-1.</param>
/// <param name="CanOpen">
/// B4: чи відкриє читач цей документ (те саме рішення, що картка документа: право <c>Document.View</c> у проєкті й
/// видимість документа, звужена роль, надання учасника). <c>false</c> — клієнт показує «No access» замість переходу на 403.
/// </param>
public sealed record CampaignDocumentRow(
    long DocumentId,
    string DocumentCode,
    LocalizedText? NameL10n,
    int? TemplateId,
    LocalizedText? TemplateNameL10n,
    int ProjectId,
    string ProjectCode,
    string? State,
    int? Draft,
    int? Submitted,
    int? Rejected,
    int? Approved,
    int? Waived,
    int? Returned,
    CampaignProgress? Progress,
    CampaignAttention? Attention,
    DateOnly? LastDay,
    int? DaysLeft,
    bool OwnLastDay,
    DateOnly? WaitingSince,
    int? WaitingDays,
    CampaignNextStep? NextStep,
    bool CanOpen);

/// <summary>Хто має діяти по документу (B2).</summary>
/// <param name="Actor">Роль: введення даних (є чернетки чи відхилені аркуші) або погоджувач (усе подано).</param>
/// <param name="Names">Імена (<c>D-86</c>), за алфавітом; порожньо — нікого не знайдено (група «Nobody»).</param>
/// <param name="NamesTruncated">Імен більше за стелю — список обрізано.</param>
public sealed record CampaignNextStep(CampaignActor Actor, IReadOnlyList<string> Names, bool NamesTruncated);

/// <summary>
/// Де документ відносно строку подання.
/// Правило — <see cref="CampaignProgressRule"/>.
/// </summary>
public enum CampaignProgress
{
    /// <summary>Не готово, до строку більше ніж <c>Campaign:AtRiskDays</c> днів (або строку ще не пораховано).</summary>
    InProgress = 0,

    /// <summary>Не готово, і до останнього дня подання лишилося не більше <c>Campaign:AtRiskDays</c> днів.</summary>
    AtRisk = 1,

    /// <summary>Не готово, а строк подання вже минув.</summary>
    Overdue = 2,

    /// <summary>Усі документи затверджено (✎ P-1124-3: умову «є поточний зріз звітності» прибрано разом зі зрізами).</summary>
    Done = 3,
}

/// <summary>Хто має діяти по документу.</summary>
public enum CampaignActor
{
    /// <summary>Нікому: документ повністю затверджено.</summary>
    None = 0,

    /// <summary>Введення даних: доповнити, виправити й подати.</summary>
    DataEntry = 1,

    /// <summary>Погоджувач поточного кроку: розглянути подані аркуші.</summary>
    Approver = 2,
}

/// <summary>
/// Кошик документа в кампанії — відповідь «чому він тут» і порядок «спершу найгірші».
/// </summary>
/// <remarks>
/// ⚠ Кошик очікування погодження («waiting &gt; N days») свідомо ВІДСУТНІЙ: строку погодження ні шаблон, ні проєкт не
/// задають (рішення власника 16.12, п. 2: жодних нових налаштувань), тож порогу немає з чого взяти. Скільки чекає поданий
/// аркуш, рядок усе одно каже (<see cref="CampaignDocumentRow.WaitingDays"/>) — як факт, а не як критерій.
/// </remarks>
public enum CampaignAttention
{
    /// <summary>Останній день подання минув, не все затверджено.</summary>
    Overdue = 0,

    /// <summary>До останнього дня не більше <c>Campaign:AtRiskDays</c> діб, не все затверджено.</summary>
    AtRisk = 1,

    /// <summary>У строку, але є відхилені чи повернуті на доопрацювання аркуші.</summary>
    Rework = 2,

    /// <summary>У строку, без доопрацювання.</summary>
    OnTrack = 3,

    /// <summary>Усі аркуші затверджено (або знято з очікування).</summary>
    Done = 4,
}

/// <summary>Фільтр рядків кампанії (чипи-лічильники).</summary>
public enum CampaignDocumentFilter
{
    /// <summary>Потребують уваги: <see cref="CampaignAttention.Overdue"/>, <see cref="CampaignAttention.AtRisk"/>, <see cref="CampaignAttention.Rework"/>.</summary>
    Attention = 0,

    /// <summary>Клас <see cref="CampaignProgress.Overdue"/>.</summary>
    Overdue = 1,

    /// <summary>Клас <see cref="CampaignProgress.AtRisk"/>.</summary>
    AtRisk = 2,

    /// <summary>Є відхилені чи повернуті аркуші (незалежно від строку).</summary>
    Rework = 3,

    /// <summary>Кошик <see cref="CampaignAttention.OnTrack"/>.</summary>
    OnTrack = 4,

    /// <summary>Клас <see cref="CampaignProgress.Done"/>.</summary>
    Done = 5,

    /// <summary>Усі документи періоду.</summary>
    All = 6,

    /// <summary>Є аркуші в чернетці (смуга потоку: «Draft» — чекають введення даних).</summary>
    HasDraft = 7,

    /// <summary>Є подані аркуші, що чекають погодження (смуга потоку: «Submitted»).</summary>
    HasSubmitted = 8,

    /// <summary>Є відхилені аркуші (смуга потоку: «Rejected»).</summary>
    HasRejected = 9,
}

/// <summary>Запит сторінки кампанії.</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="Filter">Чип; типово «потребують уваги».</param>
/// <param name="ProjectId">Лише цей проєкт; <c>null</c> — усі.</param>
/// <param name="Search">Пошук у коді й назві документа, шаблоні й коді проєкту (без регістру).</param>
/// <param name="Cursor">Курсор з попередньої сторінки; <c>null</c> — перша.</param>
/// <param name="Limit">Розмір сторінки; <c>null</c> — типовий.</param>
public sealed record CampaignDocumentsQuery(
    int PeriodKey,
    CampaignDocumentFilter Filter = CampaignDocumentFilter.Attention,
    int? ProjectId = null,
    string? Search = null,
    string? Cursor = null,
    int? Limit = null);
