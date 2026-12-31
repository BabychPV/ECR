using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Documents;

/// <summary>Перелік документів. Право <c>Document.View</c>.</summary>
public sealed class ListDocumentsHandler(
    IDocumentStore documents, IAccessDecisionService access, ICurrentUser currentUser,
    IDocumentListSummaryStore samples, Domain.Abstractions.IClock? clock = null,

    // ✎ F5-R (D-570): позначка «джерело змінено після затвердження» в рядку; `null` (старі тести) — позначки немає.
    ISourceIssueReader? sourceIssues = null)
{
    /// <summary>Право перегляду документів.</summary>
    public const string Permission = "Document.View";

    /// <summary>Повертає сторінку документів, видимих користувачу.</summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі.</param>
    /// <param name="periodKey">Період для зведеного стану; <c>null</c> — без стану.</param>
    /// <param name="state">
    /// Зведений стан (<c>Draft|PartlySubmitted|Submitted|Approved|Rejected</c>, ✎ B147 <c>NoApproval</c> — документи
    /// версії шаблону без подання й затвердження); порожньо — будь-який.
    /// </param>
    /// <param name="mine">Лише документи, де користувач — автор або подавав аркуш.</param>
    /// <param name="hasLateEdits">
    /// Лише документи з (<c>true</c>) або без (<c>false</c>) пізньої правки (<c>BE-09b</c>);
    /// <c>null</c> — без фільтра.
    /// </param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PagedResult<DocumentSummary>> HandleAsync(
        int? projectId, int? periodKey, string? state, bool mine, bool? hasLateEdits,
        CursorRequest page, CancellationToken ct)
        => HandleAsync(projectId, periodKey, state, mine, hasLateEdits, query: null, page, ct);

    /// <summary>Максимальна довжина пошукового запиту; довший обрізається мовчки.</summary>
    public const int MaxQueryLength = 100;

    /// <summary>Те саме, з пошуком <paramref name="query"/> (UI-18) за кодом і назвою документа.</summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі.</param>
    /// <param name="periodKey">Період для зведеного стану; <c>null</c> — без стану.</param>
    /// <param name="state">Зведений стан; порожньо — будь-який.</param>
    /// <param name="mine">Лише документи, де користувач — автор або подавав аркуш.</param>
    /// <param name="hasLateEdits">Фільтр пізніх правок; <c>null</c> — без фільтра.</param>
    /// <param name="query">
    /// Підрядок коду/назви; порожній чи пробіли — без пошуку; довший за
    /// <see cref="MaxQueryLength"/> обрізається. Застосовується ЗАПИТОМ до стелі
    /// сторінки, поруч із межею проєктів, а не постфільтром.
    /// </param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PagedResult<DocumentSummary>> HandleAsync(
        int? projectId, int? periodKey, string? state, bool mine, bool? hasLateEdits,
        string? query, CursorRequest page, CancellationToken ct)
        => HandleAsync(projectId, periodKey, state, mine, hasLateEdits, query, resultsStale: null, staleBy: null, page, ct);

    /// <summary>Допустиме значення <c>staleBy</c>: правки поточного користувача.</summary>
    public const string StaleByMe = "me";

    /// <summary>Те саме, з фільтром застарілих результатів методологій (<c>resultsStale</c>, <c>staleBy=me</c>).</summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі.</param>
    /// <param name="periodKey">Період; для <paramref name="resultsStale"/> обов'язковий.</param>
    /// <param name="state">Зведений стан; порожньо — будь-який.</param>
    /// <param name="mine">Лише документи, де користувач — автор або подавав аркуш.</param>
    /// <param name="hasLateEdits">Фільтр пізніх правок; <c>null</c> — без фільтра.</param>
    /// <param name="query">Пошук за кодом і назвою; порожній — без пошуку.</param>
    /// <param name="resultsStale">
    /// Лише документи зі (<c>true</c>) застарілими або без (<c>false</c>) застарілих результатів; <c>null</c> — без
    /// фільтра. ⛔ Документи проєктів, де читач не бачить хоч щось нижче проєкту, виключаються в обох напрямках;
    /// ✎ D-446 — так само документи-надання учасника, у яких він не бачить хоч щось.
    /// </param>
    /// <param name="staleBy"><c>me</c> — лише застарілі через правки поточного користувача; потребує <paramref name="resultsStale"/> = <c>true</c>.</param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PagedResult<DocumentSummary>> HandleAsync(
        int? projectId, int? periodKey, string? state, bool mine, bool? hasLateEdits,
        string? query, bool? resultsStale, string? staleBy, CursorRequest page, CancellationToken ct)
        => HandleAsync(projectId, periodKey, state, mine, hasLateEdits, query, resultsStale, staleBy, ownerUserId: null, page, ct);

    /// <summary>Те саме, з фільтром за власником документа (✎ D-450, <c>ownerUserId</c>).</summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі.</param>
    /// <param name="periodKey">Період; для <paramref name="resultsStale"/> обов'язковий.</param>
    /// <param name="state">Зведений стан; порожньо — будь-який.</param>
    /// <param name="mine">Лише документи, де користувач — автор або подавав аркуш.</param>
    /// <param name="hasLateEdits">Фільтр пізніх правок; <c>null</c> — без фільтра.</param>
    /// <param name="query">Пошук за кодом і назвою; порожній — без пошуку.</param>
    /// <param name="resultsStale">Фільтр застарілих результатів; <c>null</c> — без фільтра.</param>
    /// <param name="staleBy"><c>me</c> — лише застарілі через правки поточного користувача.</param>
    /// <param name="ownerUserId">
    /// Лише документи цього власника (<c>CreatedByUserId</c>); <c>null</c> — будь-якого. Не більше нуля — 422; разом із
    /// <paramref name="mine"/> — 422 (два різні «чиї» в одному запиті суперечать одне одному, а мовчазний вибір одного
    /// з них показав би не той перелік, який людина просила). ⛔ Документи, де ім'я власника читачеві не віддається
    /// (звужений доступ), у фільтр не потрапляють — інакше він розкривав би власника.
    /// </param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PagedResult<DocumentSummary>> HandleAsync(
        int? projectId, int? periodKey, string? state, bool mine, bool? hasLateEdits,
        string? query, bool? resultsStale, string? staleBy, int? ownerUserId, CursorRequest page, CancellationToken ct)
        => HandleAsync(
            projectId, periodKey, state, mine, hasLateEdits, query, resultsStale, staleBy, ownerUserId,
            sort: null, templateVersions: null, page, ct);

    /// <summary>Допустиме значення <c>sort</c>: за версією шаблону; з префіксом «-» — у зворотному порядку.</summary>
    public const string SortTemplateVersion = "templateVersion";

    /// <summary>Скільки версій приймає фільтр <c>templateVersions</c>.</summary>
    public const int MaxTemplateVersions = 20;

    /// <summary>Довжина однієї версії у фільтрі <c>templateVersions</c> (як у <c>cfg.TemplateVersion.Version</c>).</summary>
    public const int MaxTemplateVersionLength = 20;

    /// <summary>Те саме, з сортуванням і фільтром за версією шаблону (колонка «Version»).</summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі.</param>
    /// <param name="periodKey">Період; версія береться за нього (як у колонці), без періоду — типова версія проєкту.</param>
    /// <param name="state">Зведений стан; порожньо — будь-який.</param>
    /// <param name="mine">Лише документи, де користувач — автор або подавав аркуш.</param>
    /// <param name="hasLateEdits">Фільтр пізніх правок; <c>null</c> — без фільтра.</param>
    /// <param name="query">Пошук за кодом і назвою; порожній — без пошуку.</param>
    /// <param name="resultsStale">Фільтр застарілих результатів; <c>null</c> — без фільтра.</param>
    /// <param name="staleBy"><c>me</c> — лише застарілі через правки поточного користувача.</param>
    /// <param name="ownerUserId">Лише документи цього власника; <c>null</c> — будь-якого.</param>
    /// <param name="sort">
    /// <c>templateVersion</c> або <c>-templateVersion</c> (версії порівнюються «по-людськи»: 2.10 після 2.9; документи без
    /// версії — в кінці в обох напрямках); порожньо — за <c>Id</c>. Інше значення — 422. Другий ключ — завжди <c>Id</c>.
    /// </param>
    /// <param name="templateVersions">
    /// Версії через кому (точний збіг, до <see cref="MaxTemplateVersions"/>); порожньо — без фільтра. Занадто довге чи
    /// надто багато — 422. Невідома версія просто нічого не знаходить.
    /// </param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PagedResult<DocumentSummary>> HandleAsync(
        int? projectId, int? periodKey, string? state, bool mine, bool? hasLateEdits,
        string? query, bool? resultsStale, string? staleBy, int? ownerUserId,
        string? sort, string? templateVersions, CursorRequest page, CancellationToken ct)
        => HandleAsync(
            projectId, periodKey, state, mine, hasLateEdits, query, resultsStale, staleBy, ownerUserId, sort, templateVersions,
            year: null, page, ct);

    /// <summary>Найменший рік смуги станів (`year`).</summary>
    public const int MinYear = 2000;

    /// <summary>Найбільший рік смуги станів (`year`).</summary>
    public const int MaxYear = 2999;

    /// <summary>
    /// ✎ 2026-11-07 Period clarity (п. e2): те саме з роком — кожен документ несе `periodStates` за періоди року, а фільтр
    /// стану без `periodKey` рахується за рік (правило — `02-contracts.md`, «Period clarity»). `year` — рік смуги;
    /// `null` — без смуги; поза `2000..2999` — 422.
    /// </summary>
    /// <inheritdoc cref="HandleAsync(int?, int?, string?, bool, bool?, string?, bool?, string?, int?, string?, string?, CursorRequest, CancellationToken)"/>
    public Task<PagedResult<DocumentSummary>> HandleAsync(
        int? projectId, int? periodKey, string? state, bool mine, bool? hasLateEdits,
        string? query, bool? resultsStale, string? staleBy, int? ownerUserId,
        string? sort, string? templateVersions, int? year, CursorRequest page, CancellationToken ct)
        => HandleAsync(
            projectId, periodKey, state, mine, hasLateEdits, query, resultsStale, staleBy, ownerUserId, sort, templateVersions,
            year, hasReopenedMonths: null, page, ct);

    /// <summary>
    /// ✎ 10.11 (слово людини через координатора): те саме з фільтром «Reopened months» — <paramref name="hasReopenedMonths"/>
    /// <c>true</c>/<c>false</c> лишає документи з / без діючого винятку «закритий місяць відкрито для документа» (за період,
    /// за рік або за будь-який місяць); <c>null</c> — без фільтра. Рядки переліку завжди несуть `reopenedPeriods`.
    /// </summary>
    /// <inheritdoc cref="HandleAsync(int?, int?, string?, bool, bool?, string?, bool?, string?, int?, string?, string?, CursorRequest, CancellationToken)"/>
    public Task<PagedResult<DocumentSummary>> HandleAsync(
        int? projectId, int? periodKey, string? state, bool mine, bool? hasLateEdits,
        string? query, bool? resultsStale, string? staleBy, int? ownerUserId,
        string? sort, string? templateVersions, int? year, bool? hasReopenedMonths, CursorRequest page, CancellationToken ct)
        => HandleAsync(
            projectId, periodKey, state, mine, hasLateEdits, query, resultsStale, staleBy, ownerUserId, sort, templateVersions,
            year, hasReopenedMonths, templateCode: null, page, ct);

    /// <summary>
    /// ✎ B109: те саме з фільтром за кодом шаблону — <paramref name="templateCode"/> лишає документи, чия версія шаблону,
    /// чинна в періоді (без періоду — в році <paramref name="year"/>, без обох — поточна), належить шаблону з цим кодом.
    /// Порожньо — без фільтра; невідомий код — порожній перелік, не помилка. Межа видимості — та сама, що й без фільтра.
    /// </summary>
    /// <inheritdoc cref="HandleAsync(int?, int?, string?, bool, bool?, string?, bool?, string?, int?, string?, string?, CursorRequest, CancellationToken)"/>
    public async Task<PagedResult<DocumentSummary>> HandleAsync(
        int? projectId, int? periodKey, string? state, bool mine, bool? hasLateEdits,
        string? query, bool? resultsStale, string? staleBy, int? ownerUserId,
        string? sort, string? templateVersions, int? year, bool? hasReopenedMonths, string? templateCode,
        CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);

        if (year is < MinYear or > MaxYear)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Рік {year} поза межами {MinYear}..{MaxYear}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.documentYearOutOfRange",
                    ["min"] = MinYear.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["max"] = MaxYear.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // Стан без періоду — за рік, якщо рік задано (`WhereYearState`); без обох — 422, як і раніше.
        var stateScope = periodKey ?? year;

        var profile = await ProfileAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var staleByMe = ParseStaleBy(staleBy, resultsStale, stateScope);
        ValidateOwner(ownerUserId, mine);
        var versionSort = ParseVersionSort(sort);
        var versions = ParseTemplateVersions(templateVersions);
        var partly = IsNamedState(state, StatePartlySubmitted, stateScope);
        var noApproval = IsNamedState(state, StateNoApproval, stateScope);
        var filter = new DocumentListFilter(
            partly || noApproval ? null : ParseState(state, stateScope), mine ? profile.UserId : null, hasLateEdits,
            Query: NormalizeQuery(query),
            ResultsStale: resultsStale, StaleByUserId: staleByMe ? profile.UserId : null, OwnerUserId: ownerUserId,
            TemplateVersions: versions, VersionSort: versionSort, PartlySubmitted: partly, Year: year,
            HasReopenedMonths: hasReopenedMonths,
            TemplateCode: string.IsNullOrWhiteSpace(templateCode) ? null : templateCode.Trim(),
            NoApproval: noApproval);

        // ⛔ Родина REQ, а не CELL (`P-25`, рядок 1): хибний `limit` — це
        // помилка параметра запиту, і показувати її в обробнику помилок
        // комірки означало б говорити про сітку, якої ще ніхто не відкривав.
        if (!page.IsValid)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid, $"Page size is outside 1..{CursorRequest.MaxLimit}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.pageSizeOutOfRange",
                    ["max"] = CursorRequest.MaxLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ⛔ ФВ-6.14: лише проєкти, де є і грант, і саме право перегляду — оператор з областю «A» бачить документи
        // лише A. Перевірка в проєкті — у ТОМУ САМОМУ методі, що й вхідна (сторож `ProjectPermissionCheckTests`).
        var visibleProjects = ListedProjects(profile, Permission);
        (filter, var scopes, var participant, var bounded) =
            await ReaderBoundsAsync(profile, visibleProjects, projectId, periodKey, filter, ct)
            .ConfigureAwait(false);

        var all = await documents
            .ListAsync(projectId, new PeriodKeyFilter(periodKey), filter, page, visibleProjects, ct)
            .ConfigureAwait(false);

        // ⚠ Постфільтр лишається другим рубежем: перелік документів чужого
        // проєкту — це вже відомості про те, які об'єкти звітують і як часто, і
        // помилка в побудові фільтра запиту не має цього відкривати.
        // ✎ D-443: документ поза проєктами з грантом проходить лише з ДІЮЧИМ наданням (один запит на сторінку).
        // ✎ P-1129-ACCESS (3a): у проєкті режиму власника за ролями — лише власний документ або носій ViewAll.
        var byRoles = all.Items
            .Where(d => profile.SeesDocument(d.ProjectId, d.OwnerUserId, d.Id) && PermissionCheck.IsGrantedIn(profile, Permission, d.ProjectId))
            .Select(d => d.Id)
            .ToHashSet();

        // ✎ P-1201-LIMITS (R3): чужий документ звуженої ролі — лише з аркушем області в складі (другий рубіж до `RoleScope`).
        var scopeCandidates = all.Items
            .Where(d => !byRoles.Contains(d.Id)
                        && profile.HasDocumentRoleScopeIn(d.ProjectId)
                        && PermissionCheck.IsGrantedIn(profile, Permission, d.ProjectId))
            .Select(d => d.Id)
            .ToList();
        if (scopeCandidates.Count > 0)
        {
            byRoles.UnionWith(
                await access.DocumentsWithinRoleScopeAsync(profile, scopeCandidates, periodKey, ct).ConfigureAwait(false));
        }
        var others = all.Items.Where(d => !byRoles.Contains(d.Id)).Select(d => d.Id).ToList();
        var participated = participant && others.Count > 0
            ? await access.ParticipatedDocumentsAsync(profile, others, ct).ConfigureAwait(false)
            : new HashSet<long>();
        // ✎ D-446: і лише з ПОРАХОВАНИМИ межами (другий рубіж до `DocumentParticipationFilter.DocumentIds` у запиті):
        // надання, що з'явилось між читанням меж і запитом, видно з наступним запитом, а не з позначками без меж.
        var visible = all.Items
            .Where(d => byRoles.Contains(d.Id)
                        || (participated.Contains(d.Id) && bounded.Contains(d.Id) && !profile.DeniesProject(d.ProjectId)))
            .ToList();

        // ⛔ Аркуші, схована від читача (Deny / звуження ролі аркушами), не називаються ні кодом,
        // ні назвою, ні станом, ні лічильниками: фільтр — у `DocumentSheetVisibility`.
        visible = await DocumentSheetVisibility.ApplyAsync(access, profile, visible, periodKey, scopes, ct, year).ConfigureAwait(false);

        // ⛔ `all.TotalCount` НЕ проводиться далі як є — саме це й було дірою:
        // обробник не може перевірити, що число зі сховища враховує гранти, а
        // «1 з 5000» розкриває, скільки документів у проєктах, до яких доступу
        // немає. Точна кількість віддається лише тоді, коли вона справді відома
        // з цієї сторінки: запит починався з початку послідовності й вона
        // вичерпана. Інакше — `null`, «підрахунок недоступний» (контракт
        // `PagedResult.TotalCount`), а не правдоподібне неправильне число.
        var total = page.Cursor is null && all.NextCursor is null ? visible.Count : (int?)null;

        visible = await MarkSourceChangedAsync(profile, visible, periodKey, ct).ConfigureAwait(false);
        visible = [.. visible.Select(MarkIssuesAtLeast)];

        return new PagedResult<DocumentSummary>(visible, all.NextCursor, total);
    }

    /// <summary>
    /// doc-list-source-issue-kinds: the source changed after an approval (<see cref="DocumentSummary.SourceChangedPeriods"/>) is an issue
    /// of the panel that the number does not include, so the number is «at least» (<see cref="DocumentSummary.IssuesAtLeast"/>).
    /// </summary>
    private static DocumentSummary MarkIssuesAtLeast(DocumentSummary row)
        => row.ErrorCount is null
            ? row with { IssuesAtLeast = null }
            : row.SourceChangedPeriods is { Count: > 0 } ? row with { IssuesAtLeast = true } : row;

    /// <summary>
    /// ✎ F5-R (D-570, рішення людини P-1122-4: «так познач щоб користувач бачив це»): затверджені періоди рядків сторінки,
    /// чиє джерело змінилося після затвердження (<see cref="DocumentSummary.SourceChangedPeriods"/>). Кандидати — без
    /// запитів.
    /// With a period: a document with an approved sheet; with a year: every cell of the strip that can have one. The reader judges per
    /// approved sheet, as the panel does, so a month with other sheets still open is asked about too. The month is marked by the rule of
    /// the panel (<see cref="DocumentSheetVisibility.SeesIssueOfMonth"/>); the limits of all documents are read together.
    /// </summary>
    private async Task<List<DocumentSummary>> MarkSourceChangedAsync(
        AccessProfile profile, List<DocumentSummary> page, int? periodKey, CancellationToken ct)
    {
        if (sourceIssues is null || page.Count == 0)
        {
            return page;
        }

        var approved = new Dictionary<long, IReadOnlyList<int>>();
        foreach (var d in page)
        {
            var periods = new List<int>();
            if (periodKey is { } period
                && d.Sheets is { Count: > 0 } sheets
                && sheets.Any(s => string.Equals(s.State, nameof(DocumentStatus.Approved), StringComparison.Ordinal)))
            {
                periods.Add(period);
            }

            periods.AddRange((d.PeriodStates ?? [])
                .Where(s => s.State is not (nameof(DocumentStatus.Draft) or StateNoApproval))
                .Select(s => s.PeriodKey));
            if (periods.Count > 0)
            {
                approved[d.Id] = [.. periods.Distinct().Order()];
            }
        }

        if (approved.Count == 0)
        {
            return page;
        }

        var changed = await sourceIssues.ListSourceChangedPeriodsAsync(approved, ct).ConfigureAwait(false);
        var scopes = changed.Count > 0 && DocumentSheetVisibility.HasRestrictions(profile)
            ? await access.ReadScopesAsync(profile, [.. changed.Keys.Order()], ct).ConfigureAwait(false)
            : null;
        return [.. page.Select(d => SeenPeriods(d.Id) is { Count: > 0 } periods ? d with { SourceChangedPeriods = periods } : d)];

        List<int> SeenPeriods(long documentId)
            => !changed.TryGetValue(documentId, out var periods) || (scopes is not null && !scopes.ContainsKey(documentId))
                ? []
                :
                [
                    .. periods
                        .Where(p => scopes is null || DocumentSheetVisibility.SeesIssueOfMonth(scopes[documentId], p.PeriodKey, p.ApprovedSheetIds))
                        .Select(p => p.PeriodKey),
                ];
    }

    /// <summary>
    /// Межі читача для запиту переліку: проєкти з грантом і правом, пари схованого (лише за ролями) і D-443 документи-надання
    /// з порахованими межами. ✎ D-450: винесено з переліку, щоб вибір власників (<see cref="HandleOwnersAsync"/>) ішов
    /// РІВНО тим самим шляхом видимості, а не власним, ширшим.
    /// </summary>
    /// <remarks>
    /// <c>visibleProjects</c> — проєкти з грантом і правом (<see cref="ReadableProjects(AccessProfile, string)"/>) —
    /// рахує викликач, у тому самому методі, що й вхідну перевірку (ФВ-6.14).
    /// </remarks>
    private async Task<(DocumentListFilter Filter, IReadOnlyDictionary<DocumentSlice, DocumentReadScope>? Scopes,
        bool Participant, HashSet<long> Bounded)> ReaderBoundsAsync(
        AccessProfile profile, HashSet<int> visibleProjects, int? projectId, int? periodKey, DocumentListFilter filter,
        CancellationToken ct)
    {
        // ⛔ Гранти йдуть у ЗАПИТ, не лише в постфільтр (аудит 2026-09-16, §3.3).
        // Постфільтр сам по собі давав дві діри: `TotalCount` рахувався по ВСІХ
        // проєктах системи — користувач з грантом на один проєкт бачив, скільки
        // документів у чужих, — а сторінка віддавала менше за `page.Limit`
        // видимих елементів, поки `NextCursor` вказував далі в НЕфільтрованій
        // послідовності.
        // ⛔ ФВ-6.14: `visibleProjects` — лише проєкти, де є і грант, і саме право
        // перегляду (рахує викликач).

        // ⛔ Фільтр за станом рахується лише по аркушах, які читач бачить: інакше `state=Rejected`
        // знаходить документ, відхилений схованим аркушем, — оракул (смуга зведення цього не показує).
        // ⛔ Так само позначка і фільтр `hasLateEdits` не враховують пізні правки схованих колонок (R-7)
        // (✎ D-446: у документі-наданні — власних меж учасника, див. нижче).
        // ⛔ N1-01: межі ідуть ПАРАМИ «проєкт, Id» (версія шаблону спільна для кількох проєктів).
        // ⛔ N1-02: межі рахуються лише для `projectId` (якщо задано) і ті самі йдуть в `ApplyAsync` нижче —
        // без другого кола `ReadScopeAsync` по тих самих зрізах «проєкт × шаблон» (P-1201-VERIFY-LIVE).
        // ✎ D-443: межі-фільтри цілого проєкту — лише за РОЛЯМИ: надання учасника відкриває один документ, і
        // його межі не поширюються на інші документи проєкту (інакше фільтр за станом знаходив би їх за аркушем,
        // відкритим лише в документі-наданні).
        var roleProfile = profile.WithoutParticipations();

        // ✎ 10.11 (P2, live): власні документи читача — у фільтрі й виборі власника і за звуженого доступу
        // (дзеркало винятку власника в `DocumentSheetVisibility.For`).
        // ✎ P-1129-ACCESS (3a): проєкти режиму власника, де читач бачить лише власні документи, — у той самий запит
        // (предикат «проєкт ∧ CreatedByUserId = читач»), з межами за ВЛАСНИМ документом (не за першим документом проєкту).
        var owned = OwnedProjects(profile, Permission);
        filter = filter with
        {
            ReaderUserId = profile.UserId,
            OwnedProjectIds = owned.Count > 0 ? [.. owned.Order()] : null,
            RoleScope = RoleScopeOf(profile, visibleProjects, periodKey),
        };
        (filter, var scopes) = await DocumentSheetVisibility
            .HiddenFilterAsync(samples, access, roleProfile, visibleProjects, owned, projectId, periodKey, filter, ct)
            .ConfigureAwait(false);

        // ✎ D-443: документи, відкриті наданням учасника, — у тому самому запиті, поза проєктами із забороною.
        // ✎ D-444 (AN-131): фільтр СТАНУ документи-надання додає — з їхніми власними межами (пари «документ, аркуш»,
        // `DocumentSheetVisibility.ParticipantScopesAsync`), тими самими, що смуга зведення: лічильник стану над
        // таблицею і таблиця під фільтром цього стану не розходяться.
        // ✎ D-446: так само фільтри й позначки пізніх правок і застарілих результатів (раніше документи-надання з
        // ними мовчки не додавались, а позначка пізніх правок була завжди `false`):
        //  • пізні правки — у ВЛАСНИХ межах учасника (пари «документ, аркуш/таблиця/колонка»), тим самим предикатом
        //    сховища (BE-09b), що й для пар проєкту; картка рахує ті самі межі (R-7, `HasVisibleLateEditsAsync`);
        //  • застарілість — по ВСЬОМУ документу: видимий учасникові цілком документ — у фільтрі як звичайний, частково
        //    схований — поза фільтром в обох напрямках (рядок — `null`, `DocumentSheetVisibility.For`).
        //  • поза проєктами з грантом — лише документи з ПОРАХОВАНИМИ межами (`DocumentIds`, закрито за замовчуванням).
        // ✎ D-446: документ проєкту з роллю, що має ще й надання, звужується і парами проєкту (лише роль), і власними —
        // свідомо, як фільтр стану D-444: лише недолік позначки (надання, що відкриває схований роллю аркуш), не витік.
        var participant = profile.HasDocumentsOfOthers && clock is not null;
        HashSet<long> bounded = [];
        if (participant)
        {
            // ⚠ Без періоду — межі без періоду (недійсний ключ 0), як і картка без періоду: позначка пізніх правок
            // тоді — за будь-який період.
            var own = (await DocumentSheetVisibility.ParticipantScopesAsync(access, profile, periodKey ?? 0, ct)
                    .ConfigureAwait(false))
                .OrderBy(s => s.Key)
                .ToList();
            bounded = [.. own.Select(s => s.Key)];

            filter = filter with
            {
                Participation = new DocumentParticipationFilter(
                    profile.UserId, clock!.UtcNow, profile.DeniedProjectIds(),
                    HiddenSheets: new HiddenPairCollection<long>(own.Select(s => (s.Key, s.Value.HiddenSheetIds()))),
                    HiddenTables: new HiddenPairCollection<long>(own.Select(s => (s.Key, s.Value.HiddenTableIds()))),
                    HiddenColumns: new HiddenPairCollection<long>(own.Select(s => (s.Key, s.Value.HiddenColumnIds()))),
                    NarrowedDocumentIds: filter.ResultsStale is null
                        ? null
                        : [.. own.Where(s => DocumentSheetVisibility.IsProjectNarrowed(s.Value)
                                              || DocumentSheetVisibility.HidesInSomeMonth(
                                                  profile, s.Value, periodKey is null ? filter.Year : null))
                            .Select(s => s.Key)],
                    DocumentIds: [.. bounded.Order()],
                    StandInDocumentIds: profile.StandIns.Count == 0
                        ? null
                        : [.. own.Where(s => profile.StandInFor(s.Value.ProjectId, s.Value.OwnerUserId, s.Key) is not null).Select(s => s.Key)]),
            };
        }

        return (filter, scopes, participant, bounded);
    }

    /// <summary>Стеля кількості людей у виборі власника (✎ D-450): далі — пошук за іменем.</summary>
    public const int MaxOwners = 50;

    /// <summary>
    /// ✎ D-450: різні власники документів, які читач бачить, — для вибору у фільтрі «Власник». Право <c>Document.View</c>.
    /// </summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі видимі.</param>
    /// <param name="periodKey">Період, у межах якого рахуються межі читача (як у переліку); <c>null</c> — без періоду.</param>
    /// <param name="query">Підрядок імені; порожній — без пошуку; довший за <see cref="MaxQueryLength"/> обрізається.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Видимість — тим самим шляхом, що й перелік (<see cref="ReaderBoundsAsync"/> + базовий запит сховища): проєкти
    /// з роллю і D-443 документи-надання з порахованими межами. Окремий «простіший» запит назвав би власників документів,
    /// яких читач не бачить, — оракул «хто працює в чужому проєкті». Документи, де читачеві закрито хоч щось, не
    /// рахуються: ім'я власника там не віддається і в рядку переліку.
    /// </remarks>
    public async Task<Dto.DocumentOwnersResponse> HandleOwnersAsync(
        int? projectId, int? periodKey, string? query, CancellationToken ct)
    {
        var profile = await ProfileAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        // ⛔ ФВ-6.14: вхід «хоч у якомусь проєкті» — і тут же перевірка в проєкті: лише проєкти з грантом і правом.
        var visibleProjects = ListedProjects(profile, Permission);
        var (filter, _, _, _) = await ReaderBoundsAsync(profile, visibleProjects, projectId, periodKey, default, ct)
            .ConfigureAwait(false);

        var owners = await documents
            .ListOwnersAsync(projectId, filter, visibleProjects, NormalizeQuery(query), MaxOwners + 1, ct)
            .ConfigureAwait(false);

        return new Dto.DocumentOwnersResponse(
            [.. owners.Take(MaxOwners)], ListPart.Open(MaxOwners, owners.Count > MaxOwners));
    }

    /// <summary>
    /// Усі версії шаблону серед документів, які читач бачить, — для вибору у фільтрі «Version». Право <c>Document.View</c>.
    /// </summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі видимі.</param>
    /// <param name="periodKey">Період, за яким береться версія (як у колонці); <c>null</c> — чинна версія проєкту.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Видимість — тим самим шляхом, що й перелік (<see cref="ReaderBoundsAsync"/> + базовий запит сховища): версія, що є
    /// лише в невидимих документах, не називається.
    /// </remarks>
    public async Task<Dto.DocumentTemplateVersionsResponse> HandleTemplateVersionsAsync(
        int? projectId, int? periodKey, CancellationToken ct)
    {
        var profile = await ProfileAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var visibleProjects = ListedProjects(profile, Permission);
        var (filter, _, _, _) = await ReaderBoundsAsync(profile, visibleProjects, projectId, periodKey, default, ct)
            .ConfigureAwait(false);

        var options = await documents
            .ListTemplateVersionsAsync(projectId, new PeriodKeyFilter(periodKey), filter, visibleProjects, ct)
            .ConfigureAwait(false);

        return new Dto.DocumentTemplateVersionsResponse(options.Items, options.WithoutVersionCount);
    }

    /// <summary>
    /// ✎ b27 documents-years: роки фільтра «Year» — роки документів, які читач бачить у переліку. Право <c>Document.View</c>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Видимість — тим самим шляхом, що й перелік (<see cref="ReaderBoundsAsync"/> + базовий запит сховища): власні
    /// документи й документи-надання без гранту проєкту дають свій рік; рік лише невидимих документів не називається.
    /// </remarks>
    public async Task<Dto.DocumentYearsResponse> HandleYearsAsync(CancellationToken ct)
    {
        var profile = await ProfileAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var visibleProjects = ListedProjects(profile, Permission);
        var (filter, _, _, _) = await ReaderBoundsAsync(profile, visibleProjects, null, null, default, ct)
            .ConfigureAwait(false);

        return new Dto.DocumentYearsResponse(
            await documents.ListYearsAsync(filter, visibleProjects, ReadableProjects(profile, Permission), ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ D-450: <c>ownerUserId</c> — додатне ціле й не разом із <c>mine</c>; інакше 422 тієї самої родини REQ, що й
    /// решта параметрів переліку.
    /// </summary>
    private static void ValidateOwner(int? ownerUserId, bool mine)
    {
        if (ownerUserId is null)
        {
            return;
        }

        if (ownerUserId <= 0)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "ownerUserId має бути додатним цілим.",
                // ⚠ Без ехо значення в деталях: каталог його не підставляє, а людина знає, що надіслала (T1-01,
                // сторож `DenyLeakGuardTests` — Deny-контекст файлу).
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.ownerUserId" });
        }

        if (mine)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "mine і ownerUserId разом не приймаються: оберіть одне.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.ownerWithMine" });
        }
    }

    /// <summary><c>sort</c>: порожньо — без сортування за версією; інше, ніж два допустимі значення, — 422.</summary>
    private static DocumentVersionSort? ParseVersionSort(string? sort)
    {
        var value = sort?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return value switch
        {
            SortTemplateVersion => DocumentVersionSort.Ascending,
            "-" + SortTemplateVersion => DocumentVersionSort.Descending,
            _ => throw MalformedListParameter(),
        };
    }

    /// <summary><c>templateVersions</c>: перелік через кому без порожніх і дублів; завеликий — 422; порожній — <c>null</c>.</summary>
    private static string[]? ParseTemplateVersions(string? templateVersions)
    {
        if (string.IsNullOrWhiteSpace(templateVersions))
        {
            return null;
        }

        var parts = templateVersions.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (parts.Length == 0)
        {
            return null;
        }

        if (parts.Length > MaxTemplateVersions || parts.Any(p => p.Length > MaxTemplateVersionLength))
        {
            throw MalformedListParameter();
        }

        return parts;
    }

    /// <summary>422 тієї самої родини REQ з наявним ключем каталогу (нових кодів і ключів не заводимо).</summary>
    private static BusinessRuleException MalformedListParameter()
        => new(
            ErrorCodes.RequestInvalid,
            "Параметр sort чи templateVersions має недопустиме значення.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.malformedRequest" });

    /// <summary>Обрізає пробіли й довжину; порожній пошук — <c>null</c> (без фільтра).</summary>
    internal static string? NormalizeQuery(string? query)
    {
        var trimmed = query?.Trim();

        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length > MaxQueryLength ? trimmed[..MaxQueryLength] : trimmed;
    }

    /// <summary>
    /// Розбір <c>resultsStale</c>/<c>staleBy</c>: фільтр без періоду й без року, невідоме <c>staleBy</c> і <c>staleBy</c>
    /// без <c>resultsStale=true</c> — 422 (мовчазне «усі» читалося б як «застарілих немає»). ✎ g4 (координатор 08.11): з
    /// роком без періоду фільтр приймається — застарілий хоч в одному періоді року.
    /// </summary>
    /// <param name="staleBy">Значення <c>staleBy</c>.</param>
    /// <param name="resultsStale">Значення <c>resultsStale</c>.</param>
    /// <param name="scope">Період або (без нього) рік запиту; <c>null</c> — ні того, ні іншого.</param>
    /// <returns><c>true</c> — лише правки поточного користувача.</returns>
    private static bool ParseStaleBy(string? staleBy, bool? resultsStale, int? scope)
    {
        if (resultsStale is not null && scope is null)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Фільтр застарілих результатів потребує періоду.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.resultsStaleNeedsPeriod" });
        }

        if (string.IsNullOrWhiteSpace(staleBy))
        {
            return false;
        }

        if (!string.Equals(staleBy.Trim(), StaleByMe, StringComparison.OrdinalIgnoreCase) || resultsStale != true)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"staleBy приймає лише «{StaleByMe}» і разом із resultsStale=true.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.staleBy",
                    ["staleBy"] = staleBy,
                });
        }

        return true;
    }

    /// <summary>Значення фільтра стану «частково подано» (✎ UAT-recalc-ux); не є станом аркуша.</summary>
    public const string StatePartlySubmitted = "PartlySubmitted";

    /// <summary>
    /// ✎ B147 (B75): значення фільтра стану «без погодження» — документи, чия версія шаблону за період без подання й
    /// затвердження (<c>WorkflowMode.None</c>); не є станом аркуша. Те саме ім'я несе клітинка року
    /// (<see cref="DocumentPeriodState.State"/>).
    /// </summary>
    public const string StateNoApproval = "NoApproval";

    /// <summary>
    /// <c>state=PartlySubmitted</c> / <c>state=NoApproval</c> (стани документа, яких немає серед станів аркуша): так —
    /// <c>true</c>; без періоду й року — 422, як і решта станів.
    /// </summary>
    private static bool IsNamedState(string? state, string name, int? periodKey)
    {
        if (!string.Equals(state?.Trim(), name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return periodKey is null
            ? throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Фільтр стану потребує періоду.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.documentStateNeedsPeriod" })
            : true;
    }

    /// <summary>Фільтр стану: порожньо — без фільтра; невідоме ім'я або стан без періоду — 422.</summary>
    /// <remarks>
    /// ⛔ Звірка з ІМЕНАМИ, не <c>Enum.TryParse</c>: той прийняв би «2» і «99».
    /// Невідомий стан — відмова, а не мовчазне «усі»: порожній перелік на
    /// друкарську помилку читався б як «таких документів немає».
    /// </remarks>
    private static DocumentStatus? ParseState(string? state, int? periodKey)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return null;
        }

        var known = Enum.GetValues<DocumentStatus>()
            .Cast<DocumentStatus?>()
            .FirstOrDefault(v => string.Equals(v.ToString(), state.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Стану документа «{state}» не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.documentState",
                    ["state"] = state,
                });

        // Стан документа поза періодом не визначений (`D-93`).
        return periodKey is null
            ? throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Фільтр стану потребує періоду.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.documentStateNeedsPeriod" })
            : known;
    }

    /// <summary>Проєкти, на які є грант читання (ключі <c>Project:{id}</c>).</summary>
    /// <remarks>
    /// Гранти в профілі вже розгорнуті <c>Project → Sheet → Table → Column</c>,
    /// тож набір тут ТОЧНО той самий, що перевіряє
    /// <see cref="AccessProfile.LevelFor"/> — заборони включно: рівень беремо
    /// через <c>LevelFor</c>, а не з <c>Grants</c> напряму.
    /// </remarks>
    internal static HashSet<int> ReadableProjects(AccessProfile profile)
    {
        var prefix = $"{ResourceKind.Project}:";
        var ids = new HashSet<int>();

        foreach (var key in profile.Grants.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)
                || !int.TryParse(
                    key.AsSpan(prefix.Length),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var id))
            {
                continue;
            }

            // ✎ P-1129-ACCESS (3a): проєкт режиму власника — «повний» (усі документи) лише з Document.ViewAll; власні
            // документи в ньому дає OwnedProjects (предикат власника в запиті), чужі — лише надання учасника.
            if (profile.LevelFor(ResourceKind.Project, id) >= GrantLevel.Read
                && (!profile.IsOwnerScoped(id) || profile.SeesDocumentsOf(id)))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>
    /// ✎ P-1129-ACCESS (3a): проєкти режиму власника, де профіль бачить лише ВЛАСНІ документи
    /// (<see cref="AccessProfile.SeesOnlyOwnDocumentsIn"/>) і має право <paramref name="permission"/> — у запит переліку вони
    /// йдуть разом із <see cref="DocumentListFilter.ReaderUserId"/> (<c>CreatedByUserId = читач</c>). Legacy — порожньо.
    /// </summary>
    /// <param name="profile">Профіль.</param>
    /// <param name="permission">Проєктне право (напр. <c>Document.View</c>).</param>
    internal static HashSet<int> OwnedProjects(AccessProfile profile, string permission)
        => [.. profile.OwnerScopedProjectIds
            .Where(p => profile.SeesOnlyOwnDocumentsIn(p) && PermissionCheck.IsGrantedIn(profile, permission, p))];

    /// <summary>
    /// Проєкти з грантом читання, у яких є ще й проєктне право
    /// <paramref name="permission"/> (ФВ-6.14).
    /// </summary>
    /// <param name="profile">Профіль.</param>
    /// <param name="permission">Проєктне право (напр. <c>Document.View</c>).</param>
    /// <remarks>
    /// ⚠ D-214: і проєкти, де документ відкриває лише роль, звужена аркушами
    /// чи періодами (<see cref="AccessProfile.SeesDocumentsOf"/>) — перелік
    /// документів належить рівню документа.
    /// </remarks>
    internal static HashSet<int> ReadableProjects(AccessProfile profile, string permission)
    {
        var ids = VisibleProjects(profile);
        ids.RemoveWhere(id => !PermissionCheck.IsGrantedIn(profile, permission, id));
        return ids;
    }

    /// <summary>
    /// ✎ P-1201-LIMITS: проєкти ПЕРЕЛІКУ документів — <see cref="ReadableProjects(AccessProfile, string)"/> і ті, чиї документи
    /// відкриває звужена роль заступника чи супервізора. ⛔ Лише для переліку, зведення над ним і пошуку: там межі читача рахуються
    /// на документ. Лічильники й довідки «де використано» охоплюють усі аркуші — для такої ролі вони закриті.
    /// </summary>
    /// <param name="profile">Профіль.</param>
    /// <param name="permission">Проєктне право (напр. <c>Document.View</c>).</param>
    internal static HashSet<int> ListedProjects(AccessProfile profile, string permission)
    {
        var ids = ReadableProjects(profile, permission);
        ids.UnionWith(profile.ProjectsSeenWithinScope().Where(id => PermissionCheck.IsGrantedIn(profile, permission, id)));
        return ids;
    }

    /// <summary>
    /// ✎ P-1201-LIMITS (R3): межа <see cref="DocumentRoleScope"/> для проєктів <see cref="ListedProjects"/>, чужі документи яких
    /// відкриває лише звужена роль: документ — лише з аркушем області в складі (у періоді, якщо задано); власні — за
    /// <see cref="OwnedProjects"/>. ⛔ Кожен споживач <see cref="ListedProjects"/> (перелік, зведення, пошук) передає її в запит.
    /// </summary>
    /// <param name="profile">Профіль.</param>
    /// <param name="listed">Проєкти переліку.</param>
    /// <param name="periodKey">Період; <c>null</c> — будь-який період області.</param>
    internal static DocumentRoleScope? RoleScopeOf(AccessProfile profile, IEnumerable<int> listed, int? periodKey)
        => profile.RoleScopeSheets(listed, periodKey is { } key ? new Ecr.Domain.ValueObjects.PeriodKey(key) : null) is { } scope
            ? new DocumentRoleScope(scope.ProjectIds, scope.Sheets, [.. OwnedProjects(profile, Permission).Order()], profile.UserId)
            : null;

    /// <summary>
    /// Проєкти, документи яких профіль БАЧИТЬ (<see cref="AccessProfile.SeesDocumentsOf"/>), без
    /// жодного проєктного права — для шляхів, де видимий документ без права дає <c>403</c> із причиною,
    /// а невидимий відсутній (B-08).
    /// </summary>
    /// <param name="profile">Профіль.</param>
    internal static HashSet<int> VisibleProjects(AccessProfile profile)
    {
        var ids = ReadableProjects(profile);
        ids.UnionWith(profile.Scoped.Keys.Where(profile.SeesDocumentsOf));

        // ✎ P-1129-ACCESS (B1): носій Document.ViewAll у проєкті режиму власника бачить усі документи і без гранта.
        ids.UnionWith(profile.ProjectsSeenWithoutGrant());
        return ids;
    }

    /// <summary>
    /// Профіль користувача з ВХІДНОЮ перевіркою проєктного права — бодай у
    /// якомусь проєкті (ФВ-6.14).
    /// </summary>
    /// <remarks>
    /// ⛔ Викликач зобов'язаний далі перевірити право в проєкті ресурсу
    /// (<see cref="AccessProfile.Has(string, int)"/>) — сторож
    /// <c>ProjectPermissionCheckTests</c> вимагає цього в тому самому методі.
    /// </remarks>
    internal static Task<AccessProfile> ProfileAsync(
        IAccessDecisionService access, ICurrentUser currentUser, string permission, CancellationToken ct)
        => PermissionCheck.RequireInAnyProjectAsync(access, currentUser, permission, ct);
}

/// <summary>Документ і стан його аркушів. Право <c>Document.View</c>.</summary>
public sealed class GetDocumentHandler(
    IDocumentStore documents, IAccessDecisionService access, ICurrentUser currentUser,
    StepApproversResolver? stepApprovers = null,
    RowLocks.RowLockCapability? rowLocks = null,
    // ✎ D-577 (Q3): без нього (тести, що збирають обробник вручну) — застарілість картки як доти (будь-який місяць).
    // ✎ P-1204-ISSUES-ONE-SOURCE: застарілі місяці — та сама функція, що в чипі й поданні (SheetMonthState).
    Issues.SheetMonthState? staleMonths = null,
    // ✎ D-577 (огляд L3): розкладка — ВЕРСІЇ ПЕРІОДУ (шкала версій проєкту), а не чинної версії документа; без них — як доти.
    ITemplateLayoutRegistry? layouts = null,
    IProjectVersionTimeline? timeline = null)
{
    /// <summary>Повертає документ; <c>null</c> — не існує або невидимий.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період для стану аркушів.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<DocumentSummary?> HandleAsync(
        long documentId, int? periodKey, CancellationToken ct)
        => HandleAsync(documentId, periodKey, includeStepApprovers: false, ct);

    /// <summary>Повертає документ; <c>null</c> — не існує або невидимий.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період для стану аркушів.</param>
    /// <param name="includeStepApprovers">
    /// AN-59 (D-466): заповнити <c>StepApproverNames</c> — лише для картки одного документа
    /// (<c>GET /documents/{id}</c>); решта споживачів цього обробника (історія, версії, активність) платити не мусять.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="known">C06: the reader's profile the caller has already read in this request; <c>null</c> - it is read here.</param>
    public async Task<DocumentSummary?> HandleAsync(
        long documentId, int? periodKey, bool includeStepApprovers, CancellationToken ct, AccessProfile? known = null)
    {
        var profile = known ?? await ListDocumentsHandler
            .ProfileAsync(access, currentUser, ListDocumentsHandler.Permission, ct)
            .ConfigureAwait(false);

        // perf-doc-card: the staleness is worked out once, by SheetMonthState below. The store worked it out as well, with a query of
        // twelve months, and its answer was replaced. Until then «stale» stands for «not known yet»: a reader from whom something is
        // hidden gets «not determined» in its place (DocumentSheetVisibility), and nothing is worked out for him.
        var document = staleMonths is null
            ? await documents.FindAsync(documentId, new PeriodKeyFilter(periodKey), ct).ConfigureAwait(false)
            : await documents.FindWithoutStalenessAsync(documentId, new PeriodKeyFilter(periodKey), ct).ConfigureAwait(false) is { } found
                ? found with { ResultsStale = periodKey is null ? null : true }
                : null;

        // ⚠ Документ без гранта віддається як «не знайдено», а не «заборонено».
        // Різниця між 403 і 404 тут сама по собі є відомістю: за нею видно,
        // які документи існують у проєктах, доступу до яких немає.
        // ⛔ ФВ-6.14: без права перегляду В ЦЬОМУ проєкті — так само невидимий.
        if (document is null)
        {
            return null;
        }

        // ✎ D-443: без ролі на проєкт документ видно лише з ДІЮЧИМ наданням учасника саме в ньому (і без заборони
        // проєкту) — `RequireInDocumentAsync` робить цю перевірку одним запитом лише для профілю-учасника.
        // ✎ P-1129-ACCESS (3a): у проєкті режиму власника за ролями — власний документ або носій ViewAll (Legacy — як було).
        // ✎ P-1201-LIMITS (R3): звужена роль заступника чи супервізора — лише документ з аркушем області в складі і в
        // періоді картки (без періоду — у будь-якому періоді області); інакше 404.
        if (!PermissionCheck.IsGrantedIn(profile, ListDocumentsHandler.Permission, document.ProjectId)
            || (!profile.SeesDocument(document.ProjectId, document.OwnerUserId, document.Id)
                && !(profile.HasDocumentRoleScopeIn(document.ProjectId)
                     && (await access.DocumentsWithinRoleScopeAsync(profile, [document.Id], periodKey, ct).ConfigureAwait(false))
                        .Contains(document.Id))))
        {
            if (!profile.HasDocumentsOfOthers
                || profile.DeniesProject(document.ProjectId)
                || !await access.ParticipatesAsync(profile, document.Id, ct).ConfigureAwait(false))
            {
                return null;
            }
        }

        // fx-year-card: in the year layout "stale" is about all months, so the limits of the reader are asked for each of them.
        var staleYear = staleMonths is not null && periodKey is { } cardPeriod && CardPeriod(cardPeriod).IsValid
                        && (document.ResultsStale == true
                            || (document.ResultsStale is not null && DocumentSheetVisibility.HasRestrictions(profile)))
            ? await StaleYearOfAsync(document, cardPeriod, ct).ConfigureAwait(false)
            : null;

        // ⛔ Приховані від читача аркуші не потрапляють у склад, стан і лічильники картки.
        var narrowed = (await DocumentSheetVisibility
            .ApplyAsync(access, profile, [document], periodKey, known: null, ct, staleYear: staleYear).ConfigureAwait(false))[0];

        // ⛔ R-7: позначка пізніх правок — лише по тому, що читач бачить.
        // ✎ D-446: для документа-надання `ReadScopeAsync` дає ВЛАСНІ межі учасника — ті самі, з якими перелік рахує
        // позначку й фільтр `hasLateEdits` (`ParticipantScopesAsync`), тож картка й рядок переліку не розходяться.
        if (narrowed.HasLateEdits && DocumentSheetVisibility.HasRestrictions(profile))
        {
            var scope = await DocumentSheetVisibility
                .ScopeAsync(access, profile, document.Id, periodKey, ct).ConfigureAwait(false);

            narrowed = narrowed with
            {
                HasLateEdits = await documents
                    .HasVisibleLateEditsAsync(
                        document.Id, new PeriodKeyFilter(periodKey), DocumentSheetVisibility.HiddenOf(scope, document.ProjectId), ct)
                    .ConfigureAwait(false),
            };
        }

        // In place of the owner: the same questions as in the actions themselves.
        var standIn = profile.IsSimulation || document.ProjectIsReadOnly
            ? null
            : profile.StandInFor(document.ProjectId, document.OwnerUserId, document.Id);

        // EA-C: рішення сервера для пункту меню «Доступ до редагування»; автор береться з сховища, а не з
        // OwnerUserId відповіді (той null для звуженого читача).
        var result = narrowed with
        {
            CanManageEditAccess = EditAssignments.EditAssignmentAccess.CanManage(
                profile, document.ProjectId, document.OwnerUserId ?? 0, document.ProjectIsReadOnly),

            // ✎ P-1129-ACCESS (порція 4): рішення сервера про доступ — клієнт їх показує, а не рахує.
            DocumentAccessMode = (profile.IsOwnerScoped(document.ProjectId)
                ? Domain.Enums.DocumentAccessMode.OwnerScoped
                : Domain.Enums.DocumentAccessMode.Legacy).ToString(),
            MyAccess = AccessBasis(profile, document.ProjectId, document.OwnerUserId, document.Id),
            CanReviewEditAccess = EditAssignments.EditAssignmentAccess.CanReview(
                profile, document.ProjectId, document.OwnerUserId ?? 0, document.ProjectIsReadOnly, document.Id),
            CanApproveSheets = !profile.IsOwnerScoped(document.ProjectId)
                ? null
                : !profile.IsSimulation && !document.ProjectIsReadOnly && !profile.DeniesProject(document.ProjectId)
                  && ((document.OwnerUserId == profile.UserId && profile.MayOwnDocumentsIn(document.ProjectId))
                      || standIn is { MayApprove: true }
                      || profile.ApprovesSomewhereIn(document.ProjectId, CardPeriod(periodKey))),
            CanDelete = !document.ProjectIsReadOnly
                && MayDelete(profile, document.ProjectId, document.OwnerUserId),
            AdministersAll = !profile.IsSimulation && profile.AdministersAll,

            // ✎ P-1201-DEPUTY: заповнює й подає замість власника.
            // ✎ P-1201-LIMITS: звужений заступник — у періоді картки; у ВЛАСНОМУ документі діє власний доступ (AC-2).
            ActsAsDeputy = !profile.IsSimulation && !document.ProjectIsReadOnly
                && (profile.ActsAsDeputyIn(document.ProjectId)
                    || standIn is not null
                    || (document.OwnerUserId != profile.UserId
                        && profile.ActsAsDeputySomewhereIn(document.ProjectId, CardPeriod(periodKey)))),
            InPlaceOf = standIn is null
                ? null
                : new DocumentInPlaceOf(standIn.Id, document.OwnerDisplayName ?? string.Empty, standIn.LastDay, standIn.MayApprove),
            CanReopenSheets = !profile.IsOwnerScoped(document.ProjectId)
                ? null
                : !profile.IsSimulation && !document.ProjectIsReadOnly && !profile.DeniesProject(document.ProjectId)
                  && ((document.OwnerUserId == profile.UserId && profile.MayOwnDocumentsIn(document.ProjectId))
                      || standIn is not null
                      || (profile.ApprovesSomewhereIn(document.ProjectId, CardPeriod(periodKey))
                          && PermissionCheck.IsGrantedIn(profile, "Document.Reopen", document.ProjectId))),
        };

        // ✎ B143 (D-538): «можна блокувати рядки» — лише картка з періодом (решта споживачів обробника не платять). Документ
        // уже визнано видимим вище; рішення — те саме, що в POST …/row-locks (`RowLockRules.LockDenial`).
        if (includeStepApprovers && rowLocks is not null && periodKey is { } lockPeriod)
        {
            result = result with
            {
                CanLockRows = await rowLocks.CanLockRowsAsync(profile, document.Id, lockPeriod, ct).ConfigureAwait(false),
            };
        }

        // ✎ D-577 (Q3, рішення людини 26.11; BUG-2 UX-огляду): «застаріло» — лише місяці, які перерахунок перерахує. Закритий,
        // ще не відкритий, затверджений місяць чи архівований проєкт — довідка в `GET …/calc-status`, а не банер: інакше
        // після успішного «Перерахувати» річного документа банер лишався назавжди.
        if (staleMonths is not null && result.ResultsStale == true && periodKey is { } stalePeriod)
        {
            var recalculable = (await staleMonths
                    .CalcStaleMonthsAsync(
                        document.Id, stalePeriod, staleYear,
                        profile.AdministersAll, ct, profile)
                    .ConfigureAwait(false))
                .Where(m => m.Recalculable)
                .ToList();
            result = result with
            {
                ResultsStale = recalculable.Count > 0,
                ResultsStaleSince = recalculable.Count > 0 ? recalculable.Min(m => m.Since) : null,
            };
        }

        // ✎ AN-59 (D-466): «хто може діяти на поточному кроці» — лише картка, лише з періодом і лише коли є поданий аркуш
        // (або копія) у НЕЗВУЖЕНОМУ документі. ⛔ Звужений читач (та сама умова, що ховає автора) — null: імена людей
        // не віддаємо там, де документ показано частково; склад кроку не рахується взагалі (ні запитів, ні витоку).
        if (!includeStepApprovers || stepApprovers is null || periodKey is not { } period
            || !(document.Sheets ?? []).Any(s => string.Equals(s.State, nameof(DocumentStatus.Submitted), StringComparison.Ordinal)))
        {
            return result;
        }

        if (DocumentSheetVisibility.HasRestrictions(profile))
        {
            var scope = await DocumentSheetVisibility
                .ScopeAsync(access, profile, document.Id, periodKey, ct).ConfigureAwait(false);
            if (DocumentSheetVisibility.IsNarrowedFor(document, scope))
            {
                return result;
            }
        }

        var (names, truncated) = await stepApprovers.ResolveAsync(document.Id, period, ct).ConfigureAwait(false);

        return result with { StepApproverNames = names, StepApproverNamesTruncated = truncated };
    }

    /// <summary>
    /// The year the stale results of the card are about; <c>null</c> - only its month. The layout is that of the version of the PERIOD, as
    /// in "Recalculate" (<see cref="RecalculateDocumentHandler"/>): a document moved to a new version keeps the old layout in old periods.
    /// </summary>
    private async Task<int?> StaleYearOfAsync(DocumentSummary document, int periodKey, CancellationToken ct)
    {
        var yearLayout = layouts is { HasAny: true } && timeline is not null
            ? layouts.IsYearVersion(
                await timeline.VersionOfAsync(document.ProjectId, document.TemplateId, periodKey, ct).ConfigureAwait(false))
            : string.Equals(document.TemplateLayout, nameof(TemplateLayout.YearWithMonthColumns), StringComparison.Ordinal);

        return yearLayout && string.Equals(document.PeriodKind, nameof(PeriodKind.Monthly), StringComparison.Ordinal)
            ? periodKey / 100
            : null;
    }

    /// <summary>
    /// ✎ P-1129-ACCESS: чи дозволяє видалення ПРАВО (без стану документа) — ті самі умови, що в
    /// <see cref="DeleteDocumentHandler"/>: рівень за правилом власника і <c>Document.Delete</c>, або власник режиму
    /// власника з <c>Document.Create</c>.
    /// </summary>
    private static bool MayDelete(AccessProfile profile, int projectId, int? ownerUserId)
        => !profile.IsSimulation
           && profile.ProjectLevelForDocument(projectId, ownerUserId) >= GrantLevel.Write
           && (PermissionCheck.IsGrantedIn(profile, DeleteDocumentHandler.Permission, projectId)
               || (profile.IsOwnerScoped(projectId)
                   && ownerUserId == profile.UserId
                   && PermissionCheck.IsGrantedIn(profile, DeleteDocumentHandler.CreatePermission, projectId)));

    /// <summary>✎ P-1129-ACCESS: за що читач бачить документ (<c>DocumentSummary.MyAccess</c>); документ уже видимий.</summary>
    private static string AccessBasis(AccessProfile profile, int projectId, int? ownerUserId, long documentId)
        => !profile.IsOwnerScoped(projectId)
            ? (profile.SeesDocumentsOf(projectId) ? "Role" : "Participant")
            : ownerUserId == profile.UserId && profile.MayOwnDocumentsIn(projectId)
                ? "Owner"
                : profile.SeesDocumentsOf(projectId) || profile.HasDocumentRoleScopeIn(projectId) ? "ViewAll"
                : profile.StandInFor(projectId, ownerUserId, documentId) is not null ? "StandIn" : "Participant";

    /// <summary>Період картки для ознак звуженої ролі; без періоду — ключ 0: роль, звужена періодами, ознак не дає (закрито).</summary>
    private static Ecr.Domain.ValueObjects.PeriodKey CardPeriod(int? periodKey) => new(periodKey ?? 0);
}
