using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Reporting.Dto;

/// <summary>Огляд кампанії звітності за один період (<c>BE-22</c>).</summary>
/// <param name="PeriodKey">Період кампанії — той самий для всіх рядків.</param>
/// <param name="TotalProjects">
/// Скільки проєктів мають цей період УСЬОГО. Більше за довжину
/// <paramref name="Projects"/> — перелік обрізано стелею
/// <see cref="GetCampaignSummaryHandler.MaxProjects"/>, і кампанія бачиться не
/// цілком.
/// </param>
/// <param name="Projects">Проєкти за кодом; лише лічильники, без значень.</param>
/// <remarks>
/// ⛔ Відповідь НЕ обмежена проєктами, на які в користувача є грант — це пряме
/// рішення людини на <c>Q15-07</c>: «окреме право <c>Report.ViewCampaign</c>,
/// видається явно; лише лічильники станів, без значень». Питання «хто затримує
/// кампанію» без чужих проєктів не має відповіді за побудовою.
/// </remarks>
/// <param name="Totals">
/// Підсумки по ВСІХ проєктах періоду, без стелі переліку. ⛔ Не сума
/// <paramref name="Projects"/>: сума по обрізаній підмножині читалася б як
/// стан кампанії й брехала б саме тоді, коли проєктів більше за стелю.
/// </param>
public sealed record CampaignSummaryResponse(
    int PeriodKey,
    int TotalProjects,
    IReadOnlyList<CampaignProjectSummary> Projects,
    CampaignTotals Totals);

/// <summary>Підсумки кампанії по всіх проєктах періоду.</summary>
/// <param name="Projects">Проєктів періоду; дорівнює <c>TotalProjects</c>.</param>
/// <param name="Documents">Документів у цих проєктах.</param>
/// <param name="Draft">Сума <c>Draft</c> по всіх проєктах.</param>
/// <param name="Submitted">Сума <c>Submitted</c>.</param>
/// <param name="Approved">Сума <c>Approved</c>.</param>
/// <param name="Rejected">Сума <c>Rejected</c>.</param>
/// <remarks>
/// ⛔ Чотири лічильники станів (<c>Draft</c>…<c>Rejected</c>) — «найгірший стан серед усіх аркушів» документа, тож
/// зараховують і ПРИХОВАНІ аркуші: різниця між двома читачами була б оракулом стану прихованого (R-1). Тому
/// <c>null</c> для читача без <c>SheetVisibility.SeesAllSheets</c> (так само, як <c>SheetsTotal</c>).
/// ⛔ Те саме для <c>Done</c>/<c>Overdue</c>/<c>AtRisk</c>/<c>InProgress</c> і <c>Progress</c> рядка: клас
/// «усе затверджено» залежить від станів УСІХ аркушів, тож розбиття проєктів на класи розкрило б стан прихованих (R-1).
/// </remarks>
/// <param name="Done">Проєктів у стані <see cref="CampaignProgress.Done"/>.</param>
/// <param name="Overdue">Проєктів у стані <see cref="CampaignProgress.Overdue"/>.</param>
/// <param name="AtRisk">Проєктів у стані <see cref="CampaignProgress.AtRisk"/>.</param>
/// <param name="InProgress">Проєктів у стані <see cref="CampaignProgress.InProgress"/>.</param>
/// <param name="SheetsTotal">
/// Аркушів у складі документів усіх проєктів періоду (UI-33, D2); <c>null</c> — читач має інструменти, що ховають
/// аркуші (явна заборона чи грант рівня <c>None</c>), і число розкрило б приховане (R-8, <c>SheetVisibility</c>).
/// </param>
/// <param name="NotSubmittedSheets">
/// З них — ще не подано (чернетка, без стану чи відхилено); <c>null</c> за тих самих умов, що й
/// <paramref name="SheetsTotal"/>.
/// </param>
/// <param name="WaivedSheets">
/// ✎ project-window (етап 7, §10.2): аркушів, знятих з очікування («не подається»): не входять у
/// <paramref name="NotSubmittedSheets"/> і не роблять проєкт простроченим; <c>null</c> — як у <paramref name="SheetsTotal"/>.
/// </param>
public sealed record CampaignTotals(
    int Projects,
    int Documents,
    int? Draft,
    int? Submitted,
    int? Approved,
    int? Rejected,
    int? Done,
    int? Overdue,
    int? AtRisk,
    int? InProgress,
    int? SheetsTotal = null,
    int? NotSubmittedSheets = null,
    int? WaivedSheets = null);

/// <summary>
/// Де проєкт у кампанії відносно строку подання — відповідь на «хто затримує».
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

/// <summary>Один проєкт у огляді кампанії.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectCode">Код проєкту; ним перелік і впорядковано.</param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
/// <param name="Documents">
/// Скільки документів у проєкті. <c>0</c> означає «кампанія тут ще не
/// починалася» — і це окрема відповідь, а не «все в чернетках».
/// </param>
/// <param name="Draft">Документи, де є аркуш у чернетці (або ще без стану) і жодного відхиленого.</param>
/// <param name="Submitted">Усі аркуші подано або затверджено, і хоч один ще не затверджено.</param>
/// <param name="Approved">Усі аркуші затверджено.</param>
/// <param name="Rejected">Хоч один аркуш відхилено.</param>
/// <remarks>
/// ⚠ Перші чотири лічильники в сумі дають <paramref name="Documents"/>: стан
/// документа — найгірший зі станів його аркушів
/// (<c>Rejected &gt; Draft &gt; Submitted &gt; Approved</c>), той самий
/// агрегат, що й у смузі переліку документів (<c>BE-09</c>).
/// </remarks>
/// <param name="Progress">Класифікація проєкту в кампанії (<see cref="CampaignProgressRule"/>).</param>
/// <param name="SheetsTotal">Аркушів у складі документів проєкту (UI-33, D2); <c>null</c> — див. <see cref="CampaignTotals.SheetsTotal"/>.</param>
/// <param name="NotSubmittedSheets">Аркушів, ще не поданих (чернетка/без стану/відхилено); <c>null</c> — як у <paramref name="SheetsTotal"/>.</param>
/// <param name="SubmissionDeadline">
/// Строк подання в поясі проєкту, ВИКЛЮЧНО: це момент переходу періоду
/// <c>Open → Grace</c> (<c>Period.ComputedGraceAt</c>, опівніч
/// <c>PeriodEnd + GraceOffsetDays</c>), після якого правки позначаються
/// пізніми (<c>D-70</c>). Останній день подання — доба ПЕРЕД цим моментом.
/// <c>null</c> — межі періоду ще не пораховано.
/// </param>
/// <param name="WaivedSheets">Аркушів, знятих з очікування (§10.2); <c>null</c> — як у <paramref name="SheetsTotal"/>.</param>
public sealed record CampaignProjectSummary(
    int ProjectId,
    string ProjectCode,
    LocalizedText NameL10n,
    int Documents,
    int? Draft,
    int? Submitted,
    int? Approved,
    int? Rejected,
    CampaignProgress? Progress,
    DateTimeOffset? SubmissionDeadline,
    int? SheetsTotal = null,
    int? NotSubmittedSheets = null,
    int? WaivedSheets = null);
