using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ campaign-attention (B1): кампанія звітності ПО ДОКУМЕНТАХ — факти всіх документів усіх проєктів періоду.
/// </summary>
/// <remarks>
/// ⛔ Межі грантів тут немає навмисно — рішення людини <c>Q15-07</c> (як і в <see cref="ICampaignSummaryStore"/>): огляд
/// відкриває окреме право <c>Report.ViewCampaign</c>. Сховище віддає ЛИШЕ лічильники станів аркушів і метадані
/// (коди, назви, строки) — жодного значення комірки.
/// <para>
/// ⚠ Класифікацію (строк у поясі проєкту, правило шаблону), фільтр, порядок і сторінку робить обробник: клас залежить від
/// поточного моменту й поясу, і друга копія правила в SQL розійшлася б із <c>CampaignProgressRule</c>. Звернень до бази —
/// стала кількість на запит (проєкти, правила шаблонів, документи одним агрегатом; імена — лише для сторінки).
/// </para>
/// </remarks>
public interface ICampaignDocumentStore
{
    /// <summary>Проєкти періоду, правила їхніх шаблонів і факти кожного документа — три запити без N+1.</summary>
    /// <param name="periodKey">Період кампанії.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<CampaignPeriodFacts> LoadAsync(int periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ B2 (рішення власника 16.12): хто має діяти по кожному документу СТОРІНКИ — імена введення даних і погоджувачів.
    /// </summary>
    /// <param name="periodKey">Період.</param>
    /// <param name="documentIds">Документи сторінки (не більше розміру сторінки).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ A constant number of round-trips regardless of the page size: states, routes, holders of step roles, names.
    /// A document without submitted/rejected sheets and without drafts may be absent from the dictionary (no names).
    /// </remarks>
    public Task<IReadOnlyDictionary<long, CampaignResponsible>> ResponsibleAsync(
        int periodKey, IReadOnlyCollection<long> documentIds, CancellationToken ct);
}

/// <summary>Усе про кампанію періоду, з чого обробник рахує рядки, підсумки й класи.</summary>
/// <param name="Projects">Проєкти, у яких цей період є, за кодом.</param>
/// <param name="Rules">Правила шаблонів цих проєктів (<c>doc.ProjectTemplate</c>).</param>
/// <param name="Documents">Документи цих проєктів із лічильниками аркушів за період.</param>
public sealed record CampaignPeriodFacts(
    IReadOnlyList<CampaignProjectFact> Projects,
    IReadOnlyList<CampaignTemplateRuleFact> Rules,
    IReadOnlyList<CampaignDocumentFact> Documents);

/// <summary>Проєкт кампанії: поля вікна, строк періоду й власник.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код.</param>
/// <param name="NameL10n">Назва.</param>
/// <param name="TimeZoneId">Пояс майданчика.</param>
/// <param name="Status">Стан проєкту: правила шаблонів діють лише в активному (<c>A7-25</c>).</param>
/// <param name="ProjectStart">Перший день проєкту.</param>
/// <param name="ProjectEnd">Останній день проєкту.</param>
/// <param name="WindowOffsetDays">Власне зміщення вікна; <c>null</c> — системне.</param>
/// <param name="PeriodStart">Перший день періоду.</param>
/// <param name="PeriodEnd">Останній день періоду.</param>
/// <param name="SubmissionDeadlineUtc">Строк подання проєкту (<c>Period.ComputedGraceAt</c>); <c>null</c> — не пораховано.</param>
/// <param name="OwnerName">Відображуване ім'я власника проєкту (кому писати по доступ); <c>null</c> — не задано.</param>
public sealed record CampaignProjectFact(
    int ProjectId,
    string ProjectCode,
    LocalizedText NameL10n,
    string TimeZoneId,
    ProjectStatus Status,
    DateOnly ProjectStart,
    DateOnly ProjectEnd,
    int? WindowOffsetDays,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    DateTime? SubmissionDeadlineUtc,
    string? OwnerName);

/// <summary>Правило шаблону в проєкті (<see cref="ProjectTemplate"/>) з набором зсувів помісячного правила.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="TemplateId">Шаблон.</param>
/// <param name="Kind">Вид правила.</param>
/// <param name="WindowOffsetDays">Зміщення вікна шаблону; <c>null</c> — як у проєкті.</param>
/// <param name="OpenOffsetDays">Зсув відкриття набору (лише помісячне).</param>
/// <param name="GraceOffsetDays">Зсув «пізніх правок» набору (лише помісячне).</param>
/// <param name="HardCloseOffsetDays">Зсув закриття набору (лише помісячне).</param>
public sealed record CampaignTemplateRuleFact(
    int ProjectId,
    int TemplateId,
    ProjectTemplateRuleKind Kind,
    int? WindowOffsetDays,
    int? OpenOffsetDays,
    int? GraceOffsetDays,
    int? HardCloseOffsetDays);

/// <summary>Документ кампанії: лічильники аркушів складу за період (ті самі правила, що в <see cref="ICampaignSummaryStore"/>).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="TemplateId">Шаблон документа: власний або шаблон версії періоду; <c>null</c> — не визначено.</param>
/// <param name="TemplateNameL10n">Назва шаблону (вид звіту).</param>
/// <param name="BusinessKey">Бізнес-ключ (код документа в проєкті).</param>
/// <param name="NameL10n">Назва документа; <c>null</c> — не задано.</param>
/// <param name="OwnerUserId">Автор документа (<c>CreatedByUserId</c>).</param>
/// <param name="Sheets">Аркушів у складі за період.</param>
/// <param name="Draft">Чернетка або без стану (не знятий з очікування).</param>
/// <param name="Submitted">Подано, чекає погодження.</param>
/// <param name="Approved">Затверджено (і аркуші версії без погодження, <c>B144</c>).</param>
/// <param name="Rejected">Відхилено (не знятий з очікування).</param>
/// <param name="Waived">Знято з очікування («не подається», §10.2).</param>
/// <param name="Returned">З них чернеток, повернутих після подання (<c>ApprovalState.ReopenedAt</c> задано).</param>
/// <param name="OldestSubmittedAtUtc">Найдавніше подання серед аркушів, що чекають погодження; <c>null</c> — таких немає.</param>
public sealed record CampaignDocumentFact(
    long DocumentId,
    int ProjectId,
    int? TemplateId,
    LocalizedText? TemplateNameL10n,
    string BusinessKey,
    LocalizedText? NameL10n,
    int OwnerUserId,
    int Sheets,
    int Draft,
    int Submitted,
    int Approved,
    int Rejected,
    int Waived,
    int Returned,
    DateTime? OldestSubmittedAtUtc);

/// <summary>Хто має діяти по документу (B2): імена введення даних і погоджувачів поточного кроку.</summary>
/// <param name="DataEntry">Введення даних: хто подавав відхилені аркуші, і автор документа, коли є чернетки; за іменем.</param>
/// <param name="Approvers">Погоджувачі поточного кроку поданих аркушів (передфільтр, див. сховище); за іменем.</param>
/// <param name="Truncated">Імен було більше за стелю — список обрізано.</param>
public sealed record CampaignResponsible(
    IReadOnlyList<string> DataEntry,
    IReadOnlyList<string> Approvers,
    bool Truncated);
