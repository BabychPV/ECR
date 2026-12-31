using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Reporting.Dto;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Reporting;

/// <summary>
/// ✎ campaign-attention (B1 + B2 + B4, макет ★ «V1 + смуга V5», рішення власника 16.12): кампанія звітності ПО ДОКУМЕНТАХ
/// усіх проєктів періоду — підсумки, проєкти, сторінка рядків «спершу найгірші» з фільтром і курсором. Право
/// <c>Report.ViewCampaign</c>.
/// </summary>
/// <remarks>
/// ⛔ Q15-07 без змін у головному: межі проєктів НЕМАЄ — керівник кампанії бачить документи всіх проєктів періоду, на які
/// в нього може не бути жодного гранту (окреме небезпечне право, <c>IsDangerous = 1</c>). Значень комірок немає жодного.
/// <para>
/// ⛔ B2 — РОЗШИРЕННЯ Q15-07 (рішення власника 16.12, п. 1): «лише лічильники» доповнено ІМЕНАМИ тих, хто має діяти по
/// документу (введення даних / погоджувачі поточного кроку), і для проєктів без гранту. Без імен питання «кого підганяти»
/// не має відповіді. Лише відображувані імена (<c>D-86</c>): ні id, ні логінів, ні пошти.
/// </para>
/// <para>
/// ⛔ R-1: усе, що залежить від станів аркушів (лічильники, клас, кошик, «чому», хто діє, очікування, фільтр класів), —
/// <c>null</c> для читача без <see cref="SheetVisibility.SeesAllSheets"/>; рядки тоді впорядковані за кодами, а не «спершу
/// найгірші» (порядок теж розкрив би клас).
/// </para>
/// <para>
/// ⛔ Строк документа — за правилом ЙОГО ШАБЛОНУ в проєкті (рішення власника 16.12, п. 2–3): «помісячно зі своїм набором
/// зсувів» і «усе вікно, всі дані» дають власний останній день (<see cref="TemplatePeriodRule.SubmissionDeadlineUtc"/>),
/// решта — проєктний (<c>Period.ComputedGraceAt</c>). Як і стан даних (<c>TemplateRuleFacts</c>), правило діє лише в
/// АКТИВНОМУ проєкті. Нових налаштувань немає: поріг «під ризиком» — наявний <c>Campaign:AtRiskDays</c>, а строку
/// погодження шаблони не задають, тож критерію «чекає погодження задовго» немає (див. <see cref="CampaignAttention"/>).
/// </para>
/// <para>
/// ✎ F-6 (нічний прогін L9, 16.12): ОБСЯГ = період ∩ вибраний проєкт ∩ пошук. Підсумки (<c>totals</c> — вердикт, лічильники
/// чипів, смуга потоку, «не показано») і найближчий останній день (<c>nextDeadline</c>) рахуються по документах ОБСЯГУ, а не
/// всього періоду: інакше при вибраному проєкті чипи й смуга казали про чужі проєкти. Фільтр класу (чип / етап смуги) обсяг
/// НЕ звужує — лічильник чипа — це саме те, що покаже клік по ньому. <c>totals.projects</c> — проєктів в обсязі (з пошуком —
/// лише ті, де є знайдені документи). Перелік <c>projects</c> лишається ПОВНИМ (вибір проєкту в шапці й заголовки секцій,
/// лічильники секції — по всьому проєкту); «у періоді взагалі немає документів» клієнт бачить із суми
/// <c>projects[].documents</c>, а не з <c>totals.documents</c>.
/// </para>
/// </remarks>
public sealed class GetCampaignDocumentsHandler(
    ICampaignDocumentStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    CampaignProgressPolicy policy,
    IProjectWindowResolver windows,
    IProjectWindowDefaults windowDefaults)
{
    /// <summary>Право огляду кампанії по всіх проєктах (рішення людини <c>Q15-07</c>).</summary>
    public const string Permission = "Report.ViewCampaign";

    /// <summary>Типовий розмір сторінки.</summary>
    public const int DefaultLimit = 50;

    /// <summary>Найбільший розмір сторінки.</summary>
    public const int MaxLimit = 100;

    /// <summary>Найдовший рядок пошуку (довший обрізається).</summary>
    public const int MaxSearch = 200;

    /// <summary>Сторінка кампанії.</summary>
    /// <param name="query">Період, фільтр, проєкт, пошук, курсор і розмір.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<CampaignDocumentsResponse> HandleAsync(CampaignDocumentsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        var key = PeriodKey.Parse(query.PeriodKey);
        var limit = query.Limit ?? DefaultLimit;
        if (limit is < 1 or > MaxLimit)
        {
            var max = MaxLimit.ToString(CultureInfo.InvariantCulture);
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Розмір сторінки поза межами 1..{max}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.pageSizeOutOfRange",
                    ["max"] = max,
                });
        }
        var search = query.Search?.Trim() is { Length: > 0 } s ? s[..Math.Min(s.Length, MaxSearch)] : null;

        // ⛔ R-1 / R-8: та сама межа, що в огляді по проєктах.
        var allSheets = SheetVisibility.SeesAllSheets(profile);

        var facts = await store.LoadAsync(key.Value, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var systemOffset = await windowDefaults.GetSystemOffsetDaysAsync(ct).ConfigureAwait(false);
        var yearEndHold = await windowDefaults.GetYearEndAutoReopenAsync(ct).ConfigureAwait(false);

        var projects = facts.Projects.ToDictionary(p => p.ProjectId, p => Project(p, now, systemOffset));
        var rules = facts.Rules
            .GroupBy(r => (r.ProjectId, r.TemplateId))
            .ToDictionary(g => g.Key, g => g.First());

        // Строк — раз на (проєкт, шаблон), а не на документ.
        var deadlines = new Dictionary<(int ProjectId, int? TemplateId), DateTime?>();
        DateTime? Deadline(ProjectContext p, int? templateId)
        {
            if (!deadlines.TryGetValue((p.Fact.ProjectId, templateId), out var deadline))
            {
                deadline = TemplateDeadline(p, templateId is { } t ? rules.GetValueOrDefault((p.Fact.ProjectId, t)) : null,
                    systemOffset, yearEndHold) ?? p.Fact.SubmissionDeadlineUtc;
                deadlines[(p.Fact.ProjectId, templateId)] = deadline;
            }

            return deadline;
        }

        var documents = facts.Documents
            .Where(d => projects.ContainsKey(d.ProjectId))
            .Select(d => Classify(d, projects[d.ProjectId], Deadline(projects[d.ProjectId], d.TemplateId), now))
            .ToList();

        var projectRows = facts.Projects
            .Select(p => ProjectRow(projects[p.ProjectId], documents.Where(d => d.Fact.ProjectId == p.ProjectId).ToList(), allSheets))
            .ToList();

        // ✎ F-6: обсяг — проєкт і пошук (діють завжди, і для R-1); підсумки й найближчий день — по ньому.
        var scope = documents
            .Where(d => query.ProjectId is not { } projectId || d.Fact.ProjectId == projectId)
            .Where(d => search is null || Matches(d, search))
            .ToList();
        var scopeProjects = search is null
            ? facts.Projects.Count(p => query.ProjectId is not { } projectId || p.ProjectId == projectId)
            : scope.Select(d => d.Fact.ProjectId).Distinct().Count();
        var totals = Totals(scopeProjects, scope, allSheets);

        // Фільтр класу — лише коли читач бачить усі аркуші (R-1).
        var matching = scope
            .Where(d => !allSheets || Passes(d, query.Filter))
            .Select(d => (Doc: d, Key: KeyOf(d, allSheets)))
            .OrderBy(x => x.Key)
            .ToList();

        var after = CampaignCursor.Decode(query.Cursor);
        var rest = after is null ? matching : matching.Where(x => x.Key.CompareTo(after) > 0).ToList();
        var page = rest.Take(limit).ToList();
        var nextCursor = rest.Count > limit ? CampaignCursor.Encode(page[^1].Key) : null;

        var pageDocs = page.ConvertAll(x => x.Doc);
        var openable = await OpenableAsync(profile, pageDocs, key.Value, ct).ConfigureAwait(false);

        // ✎ B2: імена — лише для сторінки й лише коли стани аркушів читачеві відкриті (хто діє випливає зі станів, R-1).
        var actingIds = allSheets
            ? pageDocs.Where(d => d.Actor != CampaignActor.None).Select(d => d.Fact.DocumentId).ToList()
            : [];
        var responsible = actingIds.Count == 0
            ? new Dictionary<long, CampaignResponsible>()
            : await store.ResponsibleAsync(key.Value, actingIds, ct).ConfigureAwait(false);

        var items = pageDocs.ConvertAll(d => Row(d, allSheets, openable.Contains(d.Fact.DocumentId), responsible.GetValueOrDefault(d.Fact.DocumentId)));

        return new CampaignDocumentsResponse(
            key.Value,
            policy.AtRiskDays,
            totals,
            NextDeadline(scope, allSheets),
            projectRows,
            items,
            matching.Count,
            nextCursor,
            allSheets);
    }

    /// <summary>Поля проєкту, з яких рахуються строки, і «сьогодні» в його поясі.</summary>
    private ProjectContext Project(CampaignProjectFact fact, DateTime now, int systemOffset)
    {
        var zone = SiteTimeZone.Create(fact.TimeZoneId).ToTimeZoneInfo();
        var facts = new ProjectWindowFacts(fact.ProjectStart, fact.ProjectEnd, fact.WindowOffsetDays, fact.TimeZoneId);
        var window = windows.Resolve(facts, systemOffset);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(now, DateTimeKind.Utc), zone));

        // ✎ F-1 (рішення власника 17.12): проєктний строк — не пізніше кінця вікна проєкту (min(політика, вікно)).
        var clipped = fact.SubmissionDeadlineUtc is { } own ? fact with { SubmissionDeadlineUtc = window.Grace.Clip(own) } : fact;
        return new ProjectContext(clipped, zone, facts, window, today);
    }

    /// <summary>
    /// Строк за правилом шаблону; <c>null</c> — правило його не змінює (тоді діє проєктний).
    /// </summary>
    /// <remarks>
    /// ⚠ Як <c>TemplateRuleFacts.PeriodStateAsync</c>: лише активний проєкт і лише правила, що змінюють дані періоду; вікно
    /// шаблону — <see cref="IProjectWindowResolver.ResolveTemplate"/> (вікно проєкту, звужене зміщенням шаблону).
    /// </remarks>
    private DateTime? TemplateDeadline(ProjectContext p, CampaignTemplateRuleFact? rule, int systemOffset, bool yearEndHold)
    {
        if (rule is null || p.Fact.Status != ProjectStatus.Active || !TemplatePeriodRule.AffectsPeriodData(rule.Kind))
        {
            return null;
        }

        var window = windows.ResolveTemplate(p.WindowFacts, systemOffset, rule.WindowOffsetDays);
        var offsets = rule is { OpenOffsetDays: { } open, GraceOffsetDays: { } grace, HardCloseOffsetDays: { } close }
            ? new PeriodOffsets(open, grace, close)
            : (PeriodOffsets?)null;

        return TemplatePeriodRule.SubmissionDeadlineUtc(
            new TemplateRule(rule.Kind, offsets) { YearEndHold = yearEndHold },
            new TemplateRulePeriod(p.Fact.PeriodStart, p.Fact.PeriodEnd),
            window.Grace,
            p.Zone);
    }

    /// <summary>Клас, кошик, стан і строк одного документа — повністю, без огляду на R-1 (його застосовує вивід).</summary>
    private Classified Classify(CampaignDocumentFact d, ProjectContext p, DateTime? deadline, DateTime now)
    {
        var allApproved = d.Sheets > 0 && d.Approved + d.Waived == d.Sheets;
        var progress = CampaignProgressRule.Classify(allApproved, deadline, p.Zone, now, policy.AtRiskDays);
        var rework = d.Rejected > 0 || d.Returned > 0;

        var attention = progress switch
        {
            CampaignProgress.Overdue => CampaignAttention.Overdue,
            CampaignProgress.AtRisk => CampaignAttention.AtRisk,
            CampaignProgress.Done => CampaignAttention.Done,
            _ => rework ? CampaignAttention.Rework : CampaignAttention.OnTrack,
        };

        // Найгірший стан — те саме правило, що в огляді по проєктах (BE-09): Rejected > Draft > Submitted > Approved.
        var state = d.Rejected > 0 ? DocumentStatus.Rejected
            : d.Draft > 0 || d.Sheets == 0 ? DocumentStatus.Draft
            : d.Submitted > 0 ? DocumentStatus.Submitted
            : DocumentStatus.Approved;

        // Хто діє: спершу введення (є чернетки чи відхилені), інакше — погоджувачі поданих.
        var actor = allApproved ? CampaignActor.None
            : d.Draft + d.Rejected > 0 || d.Sheets == 0 ? CampaignActor.DataEntry
            : CampaignActor.Approver;

        var lastDay = LastDay(deadline, p.Zone);
        var waitingSince = d.OldestSubmittedAtUtc is { } submitted
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(submitted, DateTimeKind.Utc), p.Zone))
            : (DateOnly?)null;

        return new Classified(
            d, p, progress, attention, rework, state, actor, lastDay,
            lastDay is { } day ? day.DayNumber - p.Today.DayNumber : null,
            deadline != p.Fact.SubmissionDeadlineUtc,
            waitingSince,
            waitingSince is { } since ? Math.Max(0, p.Today.DayNumber - since.DayNumber) : null);
    }

    /// <summary>Строк (виключно, опівніч у поясі проєкту) → останній день подання: доба перед ним.</summary>
    private static DateOnly? LastDay(DateTime? deadline, TimeZoneInfo zone)
        => deadline is { } d
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(d, DateTimeKind.Utc), zone)).AddDays(-1)
            : null;

    /// <summary>Чи проходить документ чип.</summary>
    private static bool Passes(Classified d, CampaignDocumentFilter filter) => filter switch
    {
        CampaignDocumentFilter.Attention => d.Attention is CampaignAttention.Overdue or CampaignAttention.AtRisk or CampaignAttention.Rework,
        CampaignDocumentFilter.Overdue => d.Progress == CampaignProgress.Overdue,
        CampaignDocumentFilter.AtRisk => d.Progress == CampaignProgress.AtRisk,
        CampaignDocumentFilter.Rework => d.Rework,
        CampaignDocumentFilter.OnTrack => d.Attention == CampaignAttention.OnTrack,
        CampaignDocumentFilter.Done => d.Progress == CampaignProgress.Done,
        CampaignDocumentFilter.HasDraft => d.Fact.Draft > 0,
        CampaignDocumentFilter.HasSubmitted => d.Fact.Submitted > 0,
        CampaignDocumentFilter.HasRejected => d.Fact.Rejected > 0,
        _ => true,
    };

    /// <summary>Пошук без регістру: код і назва документа (усі мови), назва шаблону, код проєкту.</summary>
    private static bool Matches(Classified d, string search)
    {
        bool In(string? text) => text is not null && text.Contains(search, StringComparison.OrdinalIgnoreCase);
        bool InL10n(LocalizedText? text) => text is not null && text.Values.Values.Any(In);

        return In(d.Fact.BusinessKey) || In(d.Project.Fact.ProjectCode) || InL10n(d.Fact.NameL10n) || InL10n(d.Fact.TemplateNameL10n);
    }

    /// <summary>Підсумки по документах обсягу (період ∩ проєкт ∩ пошук, F-6); залежне від станів — <c>null</c> для R-1.</summary>
    private static CampaignDocumentTotals Totals(int projects, List<Classified> docs, bool allSheets)
    {
        int? Count(Func<Classified, bool> predicate) => allSheets ? docs.Count(predicate) : null;
        int? Sum(Func<CampaignDocumentFact, int> selector) => allSheets ? docs.Sum(d => selector(d.Fact)) : null;

        return new CampaignDocumentTotals(
            projects,
            docs.Count,
            Count(d => d.State == DocumentStatus.Draft),
            Count(d => d.State == DocumentStatus.Submitted),
            Count(d => d.State == DocumentStatus.Rejected),
            Count(d => d.State == DocumentStatus.Approved),
            Sum(d => d.Sheets),
            Sum(d => d.Draft),
            Sum(d => d.Submitted),
            Sum(d => d.Rejected),
            Sum(d => d.Approved),
            Sum(d => d.Waived),
            Count(d => d.Progress == CampaignProgress.Overdue),
            Count(d => d.Progress == CampaignProgress.AtRisk),
            Count(d => d.Progress == CampaignProgress.InProgress),
            Count(d => d.Progress == CampaignProgress.Done),
            Count(d => d.Attention is CampaignAttention.Overdue or CampaignAttention.AtRisk or CampaignAttention.Rework),
            Count(d => d.Rework),
            Count(d => d.Attention == CampaignAttention.OnTrack));
    }

    /// <summary>Заголовок секції проєкту.</summary>
    private static CampaignProjectRow ProjectRow(ProjectContext p, List<Classified> docs, bool allSheets)
    {
        int? Count(Func<Classified, bool> predicate) => allSheets ? docs.Count(predicate) : null;
        var lastDay = LastDay(p.Fact.SubmissionDeadlineUtc, p.Zone);

        return new CampaignProjectRow(
            p.Fact.ProjectId,
            p.Fact.ProjectCode,
            p.Fact.NameL10n,
            docs.Count,
            Count(d => d.Progress == CampaignProgress.Done),
            Count(d => d.Progress == CampaignProgress.Overdue),
            Count(d => d.Progress == CampaignProgress.AtRisk),
            Count(d => d.Attention is CampaignAttention.Overdue or CampaignAttention.AtRisk or CampaignAttention.Rework),
            lastDay,
            lastDay is { } day ? day.DayNumber - p.Today.DayNumber : null,
            p.Window.Grace.LastDay,
            p.Fact.OwnerName);
    }

    /// <summary>
    /// Найближчий ще не минулий останній день серед незатверджених документів обсягу (для R-1 — серед усіх: стан невідомий).
    /// </summary>
    private static CampaignNextDeadline? NextDeadline(List<Classified> docs, bool allSheets)
    {
        var open = docs
            .Where(d => d.LastDay is not null && d.DaysLeft >= 0 && (!allSheets || d.Progress != CampaignProgress.Done))
            .ToList();
        if (open.Count == 0)
        {
            return null;
        }

        var first = open.Min(d => d.LastDay!.Value);
        var due = open.Where(d => d.LastDay == first).ToList();

        return new CampaignNextDeadline(
            first,
            due.Min(d => d.DaysLeft!.Value),
            [.. due.Select(d => d.Project.Fact.ProjectCode).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            due.Count);
    }

    /// <summary>
    /// B4: які документи сторінки читач відкриє — те саме рішення, що картка документа (<c>GetDocumentHandler</c>):
    /// <c>Document.View</c> у проєкті і (видимість за ролями ∨ звужена роль з аркушем області ∨ діюче надання учасника).
    /// </summary>
    /// <remarks>⚠ Пакетом на сторінку: щонайбільше два звернення (область ролі, надання), не на кожен рядок.</remarks>
    private async Task<IReadOnlySet<long>> OpenableAsync(
        AccessProfile profile, List<Classified> page, int periodKey, CancellationToken ct)
    {
        var permitted = page
            .Where(d => PermissionCheck.IsGrantedIn(profile, ListDocumentsHandler.Permission, d.Fact.ProjectId))
            .ToList();
        var open = permitted
            .Where(d => profile.SeesDocument(d.Fact.ProjectId, d.Fact.OwnerUserId, d.Fact.DocumentId))
            .Select(d => d.Fact.DocumentId)
            .ToHashSet();

        var scoped = permitted
            .Where(d => !open.Contains(d.Fact.DocumentId) && profile.HasDocumentRoleScopeIn(d.Fact.ProjectId))
            .Select(d => d.Fact.DocumentId)
            .ToList();
        if (scoped.Count > 0)
        {
            open.UnionWith(await access.DocumentsWithinRoleScopeAsync(profile, scoped, periodKey, ct).ConfigureAwait(false));
        }

        // ✎ D-443: учасник бачить документ і без права в проєкті — з діючим наданням і без заборони проєкту.
        var participations = page
            .Where(d => !open.Contains(d.Fact.DocumentId) && !profile.DeniesProject(d.Fact.ProjectId))
            .Select(d => d.Fact.DocumentId)
            .ToList();
        if (profile.HasDocumentParticipations && participations.Count > 0)
        {
            open.UnionWith(await access.ParticipatedDocumentsAsync(profile, participations, ct).ConfigureAwait(false));
        }

        return open;
    }

    /// <summary>Рядок відповіді; залежне від станів — <c>null</c> для R-1.</summary>
    private static CampaignDocumentRow Row(Classified d, bool allSheets, bool canOpen, CampaignResponsible? responsible)
    {
        var f = d.Fact;
        CampaignNextStep? next = null;
        if (allSheets)
        {
            var names = d.Actor switch
            {
                CampaignActor.DataEntry => responsible?.DataEntry ?? [],
                CampaignActor.Approver => responsible?.Approvers ?? [],
                _ => [],
            };
            next = new CampaignNextStep(d.Actor, names, responsible?.Truncated ?? false);
        }

        return new CampaignDocumentRow(
            f.DocumentId,
            f.BusinessKey,
            f.NameL10n,
            f.TemplateId,
            f.TemplateNameL10n,
            f.ProjectId,
            d.Project.Fact.ProjectCode,
            allSheets ? d.State.ToString() : null,
            allSheets ? f.Draft : null,
            allSheets ? f.Submitted : null,
            allSheets ? f.Rejected : null,
            allSheets ? f.Approved : null,
            allSheets ? f.Waived : null,
            allSheets ? f.Returned : null,
            allSheets ? d.Progress : null,
            allSheets ? d.Attention : null,
            d.LastDay,
            d.DaysLeft,
            d.OwnLastDay,
            allSheets ? d.WaitingSince : null,
            allSheets ? d.WaitingDays : null,
            next,
            canOpen);
    }

    /// <summary>Ключ порядку документа (<see cref="SortKey"/>).</summary>
    private static SortKey KeyOf(Classified d, bool allSheets)
        => allSheets
            ? new SortKey(
                (int)d.Attention, d.DaysLeft ?? int.MaxValue, d.Fact.Rejected, d.WaitingDays ?? 0,
                d.Fact.Draft + d.Fact.Rejected + d.Fact.Submitted, d.Project.Fact.ProjectCode, d.Fact.BusinessKey, d.Fact.DocumentId)
            : new SortKey(0, 0, 0, 0, 0, d.Project.Fact.ProjectCode, d.Fact.BusinessKey, d.Fact.DocumentId);

    /// <summary>Проєкт із поясом, вікном і «сьогодні» в його поясі.</summary>
    private sealed record ProjectContext(
        CampaignProjectFact Fact, TimeZoneInfo Zone, ProjectWindowFacts WindowFacts, ProjectWindow Window, DateOnly Today);

    /// <summary>Документ з усім порахованим.</summary>
    private sealed record Classified(
        CampaignDocumentFact Fact,
        ProjectContext Project,
        CampaignProgress Progress,
        CampaignAttention Attention,
        bool Rework,
        DocumentStatus State,
        CampaignActor Actor,
        DateOnly? LastDay,
        int? DaysLeft,
        bool OwnLastDay,
        DateOnly? WaitingSince,
        int? WaitingDays);

    /// <summary>
    /// Ключ порядку «спершу найгірші» — і позиція курсора: кошик, менше діб до останнього дня, більше відхилених, довше
    /// очікування, більше незатверджених аркушів, далі коди й Id (повний порядок — курсор однозначний).
    /// </summary>
    /// <remarks>⛔ R-1: для читача з прихованими аркушами — лише коди й Id: порядок за класом розкрив би клас.</remarks>
    internal sealed record SortKey(int Rank, int Day, int Rejected, int Waiting, int Open, string Project, string Code, long Id)
        : IComparable<SortKey>
    {
        /// <inheritdoc />
        public int CompareTo(SortKey? other)
            => other is null ? 1
                : Rank != other.Rank ? Rank.CompareTo(other.Rank)
                : Day != other.Day ? Day.CompareTo(other.Day)
                : Rejected != other.Rejected ? other.Rejected.CompareTo(Rejected)
                : Waiting != other.Waiting ? other.Waiting.CompareTo(Waiting)
                : Open != other.Open ? other.Open.CompareTo(Open)
                : string.CompareOrdinal(Project, other.Project) is var p and not 0 ? p
                : string.CompareOrdinal(Code, other.Code) is var c and not 0 ? c
                : Id.CompareTo(other.Id);
    }
}

/// <summary>Курсор сторінки кампанії: ключ порядку останнього виданого рядка (JSON у Base64).</summary>
/// <remarks>⚠ Зіпсований курсор — <c>null</c> (перша сторінка), як у журналі аркуша (<c>ActivityCursor</c>).</remarks>
internal static class CampaignCursor
{
    private const int MaxLength = 1200;

    /// <summary>Кодує ключ.</summary>
    public static string Encode(GetCampaignDocumentsHandler.SortKey key)
        => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new object[] { key.Rank, key.Day, key.Rejected, key.Waiting, key.Open, key.Project, key.Code, key.Id }));

    /// <summary>Декодує; зіпсований — <c>null</c>.</summary>
    public static GetCampaignDocumentsHandler.SortKey? Decode(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > MaxLength)
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(cursor);
            using var json = JsonDocument.Parse(bytes);
            var a = json.RootElement;
            if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != 8)
            {
                return null;
            }

            return new GetCampaignDocumentsHandler.SortKey(
                a[0].GetInt32(), a[1].GetInt32(), a[2].GetInt32(), a[3].GetInt32(), a[4].GetInt32(),
                a[5].GetString() ?? string.Empty, a[6].GetString() ?? string.Empty, a[7].GetInt64());
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
