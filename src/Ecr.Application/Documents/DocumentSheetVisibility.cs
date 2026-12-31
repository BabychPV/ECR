using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// Що з аркушів документа бачить читач: перелік, картка і зведення не відкривають код, назву,
/// стан і лічильники аркуша, схованого від нього (<c>Deny</c> на аркуш/таблицю/колонку або
/// звуження призначення ролі аркушами, D-214).
/// </summary>
/// <remarks>
/// ⛔ Фільтр стоїть у ОБРОБНИКУ, після сховища: сховище віддає повний склад (його читають і
/// шляхи запису), а межу видимості приймає <see cref="DocumentReadScope"/> — те саме правило, що
/// й у <c>GET /documents/{id}/validation</c> (<c>HiddenValidationIssues.CanSee</c>).
///
/// ⚠ <c>ErrorCount</c>/<c>WarningCount</c> збережено по ВСЬОМУ документу, тож для читача з
/// обмеженням вони <c>null</c> («—»): перерахунок по видимому — це окремий запит на документ.
/// Роль без обмежень (немає жодної заборони/гранта нижче проєкту, жодного звуження) проходить
/// як є й нічого не коштує: <see cref="HasRestrictions"/> — чиста функція над профілем.
/// </remarks>
public static class DocumentSheetVisibility
{
    private static readonly string[] BelowProject =
    [
        $"{ResourceKind.Sheet}:", $"{ResourceKind.Table}:", $"{ResourceKind.Column}:",
    ];

    /// <summary>Чи має профіль хоч одне обмеження нижче рівня проєкту (дешево, без бази).</summary>
    /// <param name="profile">Профіль прав.</param>
    /// <remarks>
    /// ⛔ D-443: учасник документа (<see cref="AccessProfile.HasDocumentParticipations"/>) — ЗАВЖДИ з обмеженням:
    /// документ, відкритий наданням, видно лише в області надання, і пропустити його як «читача без обмежень»
    /// означало б віддати всі аркуші документа.
    /// </remarks>
    public static bool HasRestrictions(AccessProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return !profile.IsIntegrationWriter
               && (profile.HasDocumentParticipations
                   // ✎ P-1129-ACCESS: у проєкті режиму власника межі залежать від власника документа — без обмежень не буває.
                   || profile.OwnerScopedProjectIds.Count > 0
                   || HasRoleRestrictions(profile));
    }

    /// <summary>
    /// ✎ b25: <see cref="HasRestrictions"/> для ДОКУМЕНТА, чиї проєкт і власник уже відомі (без бази): режим власника
    /// звужує лише там, де рольові гранти в цьому документі не діють (<see cref="AccessProfile.RoleGrantsApplyIn"/>).
    /// </summary>
    /// <remarks>
    /// ⚠ Гарячий шлях PATCH: за ознакою профілю кожен запис у кожному проєкті платив зайвим читанням меж, щойно в базі
    /// з'являвся один проєкт режиму власника (<c>PatchCellsQueryCountTests</c>).
    /// </remarks>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="ownerUserId">Власник документа; <c>null</c> — невідомий (у режимі власника — звуження).</param>
    public static bool HasRestrictionsIn(AccessProfile profile, int projectId, int? ownerUserId)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return !profile.IsIntegrationWriter
               && (!profile.RoleGrantsApplyIn(projectId, ownerUserId) || HasRestrictionsWhereGrantsApply(profile));
    }

    /// <summary>✎ b25: <see cref="HasRestrictions"/> без режиму власника — для документів, де рольові гранти діють.</summary>
    /// <param name="profile">Профіль прав.</param>
    public static bool HasRestrictionsWhereGrantsApply(AccessProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return !profile.IsIntegrationWriter && (profile.HasDocumentParticipations || HasRoleRestrictions(profile));
    }

    /// <summary>Обмеження нижче проєкту від самих ролей (без режиму власника й надань).</summary>
    private static bool HasRoleRestrictions(AccessProfile profile)
        // ✎ b25a L5 (слово людини: «Роль адміністратора може буквально все»): адміністратора всього (AdministersAll) роль не
        // обмежує — додатковий грант чи звуження нижче проєкту нічого не ховає, тож «обмеження ролі» для нього немає.
        => !profile.AdministersAll
           && (AnyBelowProject(profile.Denies) || AnyBelowProject(profile.Grants.Keys)
               // ✎ P-1201-LIMITS (R3): КОЖЕН звужений шар — обмеження, і шар ролі заступника чи супервізора теж (закрито для
               // будь-якого розгортання): швидкий шлях «без меж» (експорт, кроки розрахунку, аркуш) його не пропускає.
               || profile.Scoped.Values.Any(s => s.Narrowed.Count > 0
                                                || AnyBelowProject(s.Denies) || AnyBelowProject(s.Grants.Keys)));

    /// <summary>
    /// ✎ b25: межі читача, які справді ЗВУЖУЮТЬ цей документ; <c>null</c> — документ (період) видно цілком, і стан, що
    /// рахується по всьому документу (свіжість результатів, рядки без категорії), віддається.
    /// </summary>
    /// <remarks>
    /// ⛔ <see cref="HasRestrictions"/> — ознака ПРОФІЛЮ («межі треба порахувати»), не документа: досить одного проєкту
    /// режиму власника, і вона істинна для всіх, зокрема для власника у своєму документі, читача Legacy й адміністратора.
    /// Хто за нею ХОВАВ стан, ховав «результат застарів» від усіх. Обмеження самих ролей — як і раніше, звуження без меж.
    /// </remarks>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль читача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період; недійсний — межі без періоду.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="values">
    /// Шлях показує значення входів розрахунку, а вони бувають і з інших документів: у режимі власника — лише тому, хто
    /// бачить усі документи проєкту.
    /// </param>
    public static async Task<DocumentReadScope?> RestrictingScopeAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, int periodKey, CancellationToken ct,
        bool values = false)
    {
        ArgumentNullException.ThrowIfNull(access);

        if (!HasRestrictions(profile))
        {
            return null;
        }

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var key = new PeriodKey(periodKey);
        if (key.IsValid)
        {
            scope = scope.InPeriod(key);
        }

        return Restricts(profile, scope) || (values && !profile.SeesDocumentsOf(scope.ProjectId)) ? scope : null;
    }

    /// <summary>Чи звужено читача в документі (період) — <see cref="RestrictingScopeAsync"/> без самих меж: обмеження ролей видно без бази.</summary>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль читача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період; недійсний — межі без періоду.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="values">Шлях показує значення входів розрахунку (<see cref="RestrictingScopeAsync"/>).</param>
    public static async Task<bool> IsRestrictedInAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, int periodKey, CancellationToken ct,
        bool values = false)
        => HasRestrictions(profile)
           && (HasRoleRestrictions(profile)
               || await RestrictingScopeAsync(access, profile, documentId, periodKey, ct, values).ConfigureAwait(false) is not null);

    /// <summary>Чи звужують межі читача документ (період) — правило <see cref="RestrictingScopeAsync"/> для готових меж.</summary>
    /// <param name="profile">Профіль читача.</param>
    /// <param name="scope">Межі читання документа в періоді.</param>
    public static bool Restricts(AccessProfile profile, DocumentReadScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        return HasRestrictions(profile)
               && (HasRoleRestrictions(profile) || scope.HasParticipation || IsProjectNarrowed(scope));
    }

    private static bool AnyBelowProject(IEnumerable<string> keys)
        => keys.Any(k => BelowProject.Any(p => k.StartsWith(p, StringComparison.Ordinal)));

    /// <summary>Межі читання документа в періоді запиту.</summary>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль читача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період запиту; <c>null</c> — без періоду.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<DocumentReadScope> ScopeAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, int? periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        return periodKey is { } value && new PeriodKey(value).IsValid ? scope.InPeriod(new PeriodKey(value)) : scope;
    }

    /// <summary>
    /// D-444 (AN-131): межі КОЖНОГО документа, відкритого читачеві наданням учасника (з наданнями саме в ньому), у
    /// періоді — для зведення переліку й фільтра стану (✎ D-446: і для позначки/фільтра пізніх правок та фільтра й
    /// лічильника застарілих результатів). Межі документа-надання власні: ділити їх між документами
    /// проєкту не можна (<c>DocumentReadScope.ForParticipant</c>).
    /// </summary>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль читача.</param>
    /// <param name="periodKey">Період; недійсний — межі без періоду.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Документ → межі; порожньо — надань немає.</returns>
    /// <remarks>
    /// ⚠ Без ознаки <see cref="AccessProfile.HasDocumentParticipations"/> (чи для інтеграції) — порожньо БЕЗ бази;
    /// учасник — сталу кількість звернень (надання, документи, факти), а не на документ. ⛔ Документи проєктів із
    /// забороною ролі тут лишаються (межі в них закриті): відкидає їх запит викликача за <c>DeniedProjectIds</c>.
    /// </remarks>
    public static async Task<IReadOnlyDictionary<long, DocumentReadScope>> ParticipantScopesAsync(
        IAccessDecisionService access, AccessProfile profile, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.HasDocumentsOfOthers || profile.IsIntegrationWriter)
        {
            return new Dictionary<long, DocumentReadScope>();
        }

        var documents = await OfOthersAsync(access, profile, ct).ConfigureAwait(false);
        if (documents.Count == 0)
        {
            return new Dictionary<long, DocumentReadScope>();
        }

        var scopes = await access.ReadScopesAsync(profile, documents, ct).ConfigureAwait(false);
        var period = new PeriodKey(periodKey);
        return period.IsValid
            ? scopes.ToDictionary(s => s.Key, s => s.Value.InPeriod(period))
            : scopes;
    }

    /// <summary>
    /// Single documents of other people that are open to the reader: handed over to them, or theirs today in place of the owner. Without either no command.
    /// </summary>
    /// <param name="access">Access service.</param>
    /// <param name="profile">Rights of the reader.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyCollection<long>> OfOthersAsync(
        IAccessDecisionService access, AccessProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        IEnumerable<long> handedOver = profile.HasDocumentParticipations
            ? (await access.ActiveParticipationsAsync(profile, ct).ConfigureAwait(false)).Keys
            : [];
        IEnumerable<long> inPlace = profile.StandIns.Count > 0
            ? (await access.StandInDocumentsAsync(profile, ct).ConfigureAwait(false)).Keys
            : [];
        return [.. handedOver.Union(inPlace)];
    }

    /// <summary>
    /// Фільтр переліку з тим, чого читач не бачить: аркуші, таблиці й колонки (R-7: пізня правка схованого
    /// не дає позначки) — ПАРАМИ «проєкт, ідентифікатор» (N1-01). Читач без обмежень — <paramref name="filter"/>
    /// без змін, без запитів.
    /// </summary>
    /// <param name="samples">Порт, що дає по одному документу проєкту для побудови меж.</param>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль читача.</param>
    /// <param name="projects">Проєкти, документи яких перелічуються.</param>
    /// <param name="ownedProjects">
    /// ✎ P-1129-ACCESS (3a): проєкти режиму власника «лише власні документи» — межі за ВЛАСНИМ документом читача (B2).
    /// </param>
    /// <param name="projectId">Фільтр запиту за проєктом: межі рахуються лише для нього (N1-02); <c>null</c> — усі <paramref name="projects"/>.</param>
    /// <param name="periodKey">Період запиту; <c>null</c> — без періоду.</param>
    /// <param name="filter">Фільтр, який доповнюється.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>
    /// Доповнений фільтр і межі, пораховані дорогою: їх варто передати в <see cref="ApplyAsync"/>, щоб не
    /// будувати вдруге (<c>null</c> — читач без обмежень, нічого не рахувалось).
    /// </returns>
    /// <remarks>
    /// ⛔ N1-01. Ідентифікатор аркуша належить ВЕРСІЇ шаблону, а версія спільна для кількох проєктів, тож
    /// плаский перелік Id з меж усіх проєктів ховав би аркуш у документах B лише через <c>Deny Sheet</c> в A
    /// (і навпаки — фільтр <c>state</c> брав би стан аркуша, схованого лише в A). Пара діє лише на документи
    /// свого проєкту — як <c>SummaryRestrictions.HiddenSheets</c> зведення.
    /// </remarks>
    public static async Task<(DocumentListFilter Filter, IReadOnlyDictionary<DocumentSlice, DocumentReadScope>? Scopes)>
        HiddenFilterAsync(
            IDocumentListSummaryStore samples, IAccessDecisionService access, AccessProfile profile,
            IReadOnlyCollection<int> projects, IReadOnlyCollection<int> ownedProjects, int? projectId, int? periodKey,
            DocumentListFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(ownedProjects);

        if (!HasRestrictions(profile))
        {
            return (filter, null);
        }

        var scopes = await ProjectScopesAsync(samples, access, profile, projects, ownedProjects, projectId, periodKey, ct)
            .ConfigureAwait(false);

        var narrowedFilter = filter with
        {
            HiddenSheetDefIds = Pairs(scopes, s => s.HiddenSheetIds()),
            HiddenTableDefIds = Pairs(scopes, s => s.HiddenTableIds()),
            HiddenColumnDefIds = Pairs(scopes, s => s.HiddenColumnIds()),
            WideHiddenSlices =
            [
                .. Ordered(scopes).Where(s => s.Value.HiddenTableIds().Count > 0 || s.Value.HiddenColumnIds().Count > 0).Select(s => s.Key),
            ],

            // ⛔ Фільтр resultsStale не бачить зрізів зі звуженням (та сама межа, що й у зведенні): список
            // потрібен лише йому, тож решту запитів фільтр не обтяжує і не змінює.
            NarrowedSlices = filter.ResultsStale is null
                ? filter.NarrowedSlices
                : [.. Ordered(scopes)
                    .Where(s => IsProjectNarrowed(s.Value) || HidesInSomeMonth(profile, s.Value, periodKey is null ? filter.Year : null))
                    .Select(s => s.Key)],
        };

        return (narrowedFilter, scopes);
    }

    /// <summary>
    /// Сховане парами «проєкт, Id» з УСІХ зрізів проєкту. Ідентифікатори належать версії шаблону, тож об'єднання шаблонів
    /// одного проєкту не ховає нічого зайвого; ключ — проєкт (N1-01: одна версія буває в кількох проєктах).
    /// </summary>
    private static HiddenPairCollection<int> Pairs(
        Dictionary<DocumentSlice, DocumentReadScope> scopes, Func<DocumentReadScope, IReadOnlyList<int>> hidden)
        => new(scopes
            .GroupBy(s => s.Key.ProjectId)
            .OrderBy(g => g.Key)
            .Select(g => g.Count() == 1
                ? (g.Key, hidden(g.First().Value))
                : (g.Key, (IReadOnlyList<int>)[.. g.SelectMany(s => hidden(s.Value)).Distinct().Order()])));

    private static IEnumerable<KeyValuePair<DocumentSlice, DocumentReadScope>> Ordered(
        Dictionary<DocumentSlice, DocumentReadScope> scopes)
        => scopes.OrderBy(s => s.Key.ProjectId).ThenBy(s => s.Key.TemplateId);

    /// <summary>
    /// Межі ролі для кожного ЗРІЗУ «проєкт × шаблон» переліку (по одному зразку документа на зріз) — «повні» проєкти за
    /// будь-яким документом зрізу, проєкти режиму власника «лише власні документи» — за ВЛАСНИМ документом читача (B2,
    /// P-1129-ACCESS 3a). Усі зразки — одним викликом: кількість звернень не залежить ні від документів, ні від проєктів.
    /// </summary>
    /// <param name="samples">Порт зразків.</param>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль читача (лише ролі).</param>
    /// <param name="projects">«Повні» проєкти.</param>
    /// <param name="ownedProjects">Проєкти «лише власні документи»; порожньо — Legacy, без запиту.</param>
    /// <param name="projectId">Фільтр запиту за проєктом (N1-02).</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ B2: межі проєкту за ПЕРШИМ документом проєкту в режиму власника були б межами чужого документа (закриті) або,
    /// гірше, документа з іншими наданнями. Зразок для такого проєкту — лише власний документ читача; немає власного —
    /// меж немає, і документів цього проєкту в переліку теж немає (предикат власника).
    /// ⛔ P-1201-VERIFY-LIVE: зразок — на ЗРІЗ, не на проєкт. Межі HSE401, застосовані до Land того самого проєкту, ховали
    /// власника, стани й лічильники від усіх (у режимі власника межі рахуються кожному), а заборону аркуша Land — не ховали.
    /// </remarks>
    public static async Task<Dictionary<DocumentSlice, DocumentReadScope>> ProjectScopesAsync(
        IDocumentListSummaryStore samples, IAccessDecisionService access, AccessProfile profile,
        IReadOnlyCollection<int> projects, IReadOnlyCollection<int> ownedProjects, int? projectId, int? periodKey,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(ownedProjects);

        // ⛔ N1-02: запит звужений до одного проєкту — межі інших проєктів не потрібні ні фільтру, ні сторінці.
        IReadOnlyCollection<int> scoped = projectId is { } only ? [.. projects.Where(p => p == only)] : projects;
        var sample = new Dictionary<DocumentSlice, long>(await samples.SampleDocumentPerSliceAsync(scoped, ct).ConfigureAwait(false));

        IReadOnlyCollection<int> owned = projectId is { } single
            ? [.. ownedProjects.Where(p => p == single)]
            : ownedProjects;
        if (owned.Count > 0)
        {
            foreach (var (slice, document) in await samples
                         .SampleOwnDocumentPerSliceAsync(owned, profile.UserId, ct).ConfigureAwait(false))
            {
                sample[slice] = document;
            }
        }

        if (sample.Count == 0)
        {
            return [];
        }

        var byDocument = await access.ReadScopesAsync(profile, [.. sample.Values.Order()], ct).ConfigureAwait(false);
        var period = periodKey is { } value ? new PeriodKey(value) : default;
        return sample
            .Where(s => byDocument.ContainsKey(s.Value))
            .ToDictionary(
                s => s.Key,
                s =>
                {
                    // ✎ P-1201-LIMITS: у проєкті, де чужі документи відкриває лише звужена роль, зразком може бути ВЛАСНИЙ документ
                    // читача, а він видно ширше. Межі фільтра — чужого документа (закрито); рядки власних рахує `ApplyAsync`.
                    var scope = SeenWithinScopeOnly(profile, s.Key.ProjectId)
                        ? byDocument[s.Value].ForOtherOwner()
                        : byDocument[s.Value];
                    return period.IsValid ? scope.InPeriod(period) : scope;
                });
    }

    /// <summary>
    /// Чи читач не бачить у проєкті хоч щось (аркуш, таблицю чи колонку) — тоді «результати застаріли» не
    /// віддається ні в рядку, ні у фільтрі, ні в лічильнику (оракул про схований вхід).
    /// </summary>
    /// <param name="scope">Межі читання проєкту.</param>
    public static bool IsProjectNarrowed(DocumentReadScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);

        return scope.HidesAnything();
    }

    /// <summary>
    /// fx-doc-list-year-issue-counts: whether the reader does not see something in SOME month of the year. Limits without a period do not
    /// apply a role layer that is limited to months, so a sheet it denies for a part of the year would be in a number of the whole year.
    /// </summary>
    /// <param name="profile">Reader.</param>
    /// <param name="scope">Limits of the reader, without a period.</param>
    /// <param name="year">Year of the request; <c>null</c> — the request is for a month (its limits already apply) or without a year.</param>
    public static bool HidesInSomeMonth(AccessProfile profile, DocumentReadScope scope, int? year)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(scope);

        return year is { } y
               && !profile.IsIntegrationWriter
               && scope.HasRolesOfPeriods
               && NarrowedInYear(scope, y);
    }

    /// <summary>
    /// Whether the reader does not see something in at least one month of the year. The one rule for an answer about the whole year of a
    /// year-layout document: the calculation chip and the card (fx-year-card).
    /// </summary>
    /// <param name="scope">Limits of the reader; of any period, the months are asked here.</param>
    /// <param name="year">Year.</param>
    public static bool NarrowedInYear(DocumentReadScope scope, int year)
    {
        ArgumentNullException.ThrowIfNull(scope);

        return scope.LimitsOfYear(year).Any(IsProjectNarrowed);
    }

    /// <summary>
    /// Whether the reader does not see something of the document in a month its last change or its last approval may be about: both are
    /// those of all its months, whatever month the request is for.
    /// </summary>
    /// <param name="document">Document as the store gives it.</param>
    /// <param name="scope">Limits of the reader; of any period, the months are asked here.</param>
    /// <param name="year">Year of the document; <c>null</c> - not known, then every month a role is limited to counts.</param>
    public static bool HidesPartOfAnyMonth(DocumentSummary document, DocumentReadScope scope, int? year)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(scope);
        if (!scope.DependsOnPeriod)
        {
            return false;
        }

        var included = IncludedCodes(document);
        return year is { } y
            ? scope.LimitsOfYear(y).Any(month => IsNarrowed(month, included))
            : scope.MonthSpans().Any(s => IsNarrowed(s.Scope, included));
    }

    /// <summary>
    /// Whether the reader sees anything of the document in the month: the one rule for naming a month (opened for the document, its state,
    /// a job or a failure of it) in an answer about more than one. Asked of the limits, whatever kind of role they come from.
    /// </summary>
    /// <param name="scope">Limits of the reader; of any period.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetCodes">Sheets of the document; none known - any sheet of the template.</param>
    public static bool SeesMonth(DocumentReadScope scope, int periodKey, IReadOnlyCollection<string>? sheetCodes)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var period = new PeriodKey(periodKey);
        if (!period.IsValid)
        {
            return false;
        }

        var month = scope.InPeriod(period);
        return sheetCodes is { Count: > 0 } ? sheetCodes.Any(month.CanReadSheetCode) : month.SeesAnySheet();
    }

    /// <summary>
    /// Whether an issue of a month that is about some of its sheets is for the reader: he sees at least one table of the document in the
    /// month and at least one of the sheets. One rule for the panel of a document and for the document list.
    /// </summary>
    /// <param name="scope">Read limits of the document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetDefIds">Sheets the issue is about; <c>null</c> - the month as a whole.</param>
    public static bool SeesIssueOfMonth(DocumentReadScope scope, int periodKey, IEnumerable<int>? sheetDefIds)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var month = scope.InPeriod(new PeriodKey(periodKey));
        return month.TableIds().Any(month.CanReadTable) && (sheetDefIds is null || sheetDefIds.Any(month.CanReadSheet));
    }

    /// <summary>Межі читача як фільтр «що схованo» для одного документа (позначка пізніх правок картки).</summary>
    /// <param name="scope">Межі читання проєкту документа.</param>
    /// <param name="projectId">Проєкт документа (пари «проєкт, Id», N1-01).</param>
    public static DocumentListFilter HiddenOf(DocumentReadScope scope, int projectId)
    {
        ArgumentNullException.ThrowIfNull(scope);

        return new DocumentListFilter(
            null, null, null,
            new HiddenPairCollection<int>([(projectId, scope.HiddenSheetIds())]),
            new HiddenPairCollection<int>([(projectId, scope.HiddenTableIds())]),
            new HiddenPairCollection<int>([(projectId, scope.HiddenColumnIds())]));
    }

    /// <summary>
    /// Стани аркушів документа, яких читач не бачить, — для відмов (видалення, зміна ключа), що інакше
    /// називали б код і стан схованого аркуша. Читач без обмежень — порожньо й без запитів.
    /// </summary>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль читача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="states">Стани аркуш × період документа.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<IReadOnlyList<Ecr.Domain.Entities.Workflow.ApprovalState>> HiddenStatesAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId,
        IReadOnlyCollection<Ecr.Domain.Entities.Workflow.ApprovalState> states, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(states);

        if (states.Count == 0 || !HasRestrictions(profile))
        {
            return [];
        }

        return HiddenStates(await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false), states);
    }

    /// <summary>The same with the limits read already.</summary>
    /// <param name="scope">Limits of the reader in the document; <c>null</c> - he has none.</param>
    /// <param name="states">States of sheets by month.</param>
    public static IReadOnlyList<Ecr.Domain.Entities.Workflow.ApprovalState> HiddenStates(
        DocumentReadScope? scope, IReadOnlyCollection<Ecr.Domain.Entities.Workflow.ApprovalState> states)
    {
        ArgumentNullException.ThrowIfNull(states);

        return scope is null
            ? []
            : [.. states.Where(s =>
                !(new PeriodKey(s.PeriodKey).IsValid ? scope.InPeriod(new PeriodKey(s.PeriodKey)) : scope).CanReadSheet(s.SheetDefId))];
    }

    /// <summary>Чи є в структурі версії шаблону щось, чого межі читача не відкривають.</summary>
    /// <param name="scope">Межі читання проєкту.</param>
    /// <param name="sheetCodes">Коди аркушів структури, що перевіряються.</param>
    public static bool IsNarrowed(DocumentReadScope scope, IEnumerable<string> sheetCodes)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(sheetCodes);

        return scope.HidesTableOrColumn()
               || sheetCodes.Any(c => !scope.CanReadSheetCode(c));
    }

    /// <summary>
    /// RS: коди аркушів складу документа; ключ копії в `Sheets`/`SheetStates` — «КОД#sheetCopyId», а межі читача діють за
    /// КОДОМ аркуша шаблону.
    /// </summary>
    private static IReadOnlyList<string> IncludedCodes(DocumentSummary document)
        => document.IncludedSheetCodes
           ?? [.. (document.Sheets ?? []).Select(s => SheetCopyNaming.CodeOfStateKey(s.Code))];

    /// <summary>
    /// Чи читач ЗВУЖЕНИЙ для цього документа — та сама умова, що обнуляє автора й «хто затвердив» у <see cref="For"/>
    /// (AN-59: за нею ж ховаються імена погоджувачів кроку).
    /// </summary>
    /// <param name="document">Документ зі сховища (до звуження).</param>
    /// <param name="scope">Межі читання його проєкту (або надання учасника).</param>
    public static bool IsNarrowedFor(DocumentSummary document, DocumentReadScope scope)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(scope);

        return IsNarrowed(scope, IncludedCodes(document));
    }

    /// <summary>Залишає читачеві лише видимі аркуші; лічильники звуженого читача — <c>null</c>.</summary>
    /// <param name="document">Документ зі сховища.</param>
    /// <param name="scope">Межі читання його проєкту.</param>
    /// <param name="readerUserId">
    /// Хто читає. ✎ 10.11 (P2, live): власник документа бачить СЕБЕ власником і за звуженого доступу — власне ім'я
    /// нічого не розкриває; решта, що ховає R-7 (хто правив, хто затвердив, лічильники, застарілість), — так само null.
    /// </param>
    /// <param name="hidesInSomeMonth">
    /// <see cref="HidesInSomeMonth"/>: the numbers of a whole year (issues, stale results) are not given.
    /// </param>
    /// <param name="staleOfHiddenMonths">
    /// Stale results are those of a whole year with a month the reader may not see (<see cref="NarrowedInYear"/>): only they are not given.
    /// </param>
    /// <param name="hidesPartOfAnyMonth"><see cref="HidesPartOfAnyMonth"/>: who changed or approved last, and when, is not given.</param>
    public static DocumentSummary For(
        DocumentSummary document, DocumentReadScope scope, int readerUserId, bool hidesInSomeMonth = false,
        bool staleOfHiddenMonths = false, bool hidesPartOfAnyMonth = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(scope);

        var included = IncludedCodes(document);
        var visibleSheets = (document.Sheets ?? [])
            .Where(s => scope.CanReadSheetCode(SheetCopyNaming.CodeOfStateKey(s.Code)))
            .Select(s => s.InputClosedMarks is null ? s : s with { InputClosedMarks = MarksOfMonths(s, scope, included) })
            .ToList();
        var visibleCodes = included.Count(scope.CanReadSheetCode);
        var narrowed = IsNarrowed(scope, included);
        var staleHidden = narrowed || hidesInSomeMonth || staleOfHiddenMonths || IsProjectNarrowed(scope);
        var lastHidden = narrowed || hidesPartOfAnyMonth;
        var ownerHidden = narrowed && document.OwnerUserId != readerUserId;

        return document with
        {
            SheetCount = visibleCodes,
            SheetStates = visibleSheets.ToDictionary(s => s.Code, s => s.State, StringComparer.Ordinal),
            Sheets = document.Sheets is null ? null : visibleSheets,
            ErrorCount = narrowed || hidesInSomeMonth ? null : document.ErrorCount,
            WarningCount = narrowed || hidesInSomeMonth ? null : document.WarningCount,

            // ⛔ R-7: «хто й коли правив документ» — по ВСЬОМУ документу, тож розкриває редактора схованого
            // аркуша; для звуженого читача — null («—»), як і лічильники.
            ModifiedAt = lastHidden ? null : document.ModifiedAt,
            ModifiedByDisplayName = lastHidden ? null : document.ModifiedByDisplayName,
            // ✎ 10.11: крім самого власника (ownerHidden) — своє ім'я йому не секрет.
            OwnerDisplayName = ownerHidden ? null : document.OwnerDisplayName,
            OwnerUserId = ownerHidden ? null : document.OwnerUserId,
            ApproverDisplayName = lastHidden ? null : document.ApproverDisplayName,

            // ⛔ Застарілість рахується по ВСІХ входах документа, а видимий вихід може від схованого не залежати:
            // для читача зі звуженням у проєкті - null (і поза фільтром/лічильником), а не здогад «за видимим».
            ResultsStale = staleHidden ? null : document.ResultsStale,
            PeriodStates = document.PeriodStates is null
                ? null
                : [.. document.PeriodStates.Where(s => SeesMonth(scope, s.PeriodKey, included))],
            ReopenedPeriods = document.ReopenedPeriods is null
                ? null
                : [.. document.ReopenedPeriods.Where(r => SeesMonth(scope, r.PeriodKey, included))],
            ResultsStaleSince = staleHidden ? null : document.ResultsStaleSince,

            // ✎ D-446: причина того самого null — щоб клієнт пояснив «частину документа вам не відкрито», а не мовчав.
            // Лише коли застарілість порахована (є період): без періоду null — це «немає періоду», не прихованість.
            // Обидва шляхи сюди — документ-надання учасника зі схованими частинами і читач зі звуженням у проєкті.
            ResultsStaleUndetermined = hidesInSomeMonth || (staleHidden && document.ResultsStale is not null)
                ? ResultsStaleUndeterminedReason.PartiallyHidden
                : document.ResultsStaleUndetermined,
        };
    }

    /// <summary>The marks of a sheet for the months of the card; <c>null</c>: none.</summary>
    private static List<InputClosedMark>? MarksOfMonths(DocumentSheetState sheet, DocumentReadScope scope, IReadOnlyCollection<string> included)
    {
        var code = SheetCopyNaming.CodeOfStateKey(sheet.Code);
        List<InputClosedMark> marks =
        [
            .. sheet.InputClosedMarks!
                .Where(m => SeesMonth(scope, m.PeriodKey, [code]))
                .Select(m => m.CausePeriodKey is { } cause && !SeesMonth(scope, cause, included) ? m with { CausePeriodKey = null } : m),
        ];
        return marks.Count == 0 ? null : marks;
    }

    /// <summary>Застосовує межі до документів сторінки; роль без обмежень — без змін і без запитів.</summary>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль читача.</param>
    /// <param name="documents">Документи зі сховища.</param>
    /// <param name="periodKey">Період запиту.</param>
    /// <param name="known">
    /// Межі, вже пораховані <see cref="HiddenFilterAsync"/> (N1-02): зрізи з них не будуються вдруге;
    /// зріз, якого там нема, добудовується як звичайно. <c>null</c> — нічого не відомо.
    /// </param>
    /// <param name="ct">Скасування.</param>
    /// <param name="year">Year of a request without a period (<see cref="HidesInSomeMonth"/>).</param>
    /// <param name="staleYear">Year the stale results of the documents are about, when it is more than <paramref name="periodKey"/>.</param>
    public static async Task<List<DocumentSummary>> ApplyAsync(
        IAccessDecisionService access, AccessProfile profile, IReadOnlyList<DocumentSummary> documents,
        int? periodKey, IReadOnlyDictionary<DocumentSlice, DocumentReadScope>? known, CancellationToken ct, int? year = null,
        int? staleYear = null)
    {
        ArgumentNullException.ThrowIfNull(documents);

        if (documents.Count == 0 || !HasRestrictions(profile))
        {
            return [.. documents];
        }

        var wholeYear = periodKey is null ? year : null;
        var documentYear = periodKey is { } asked && new PeriodKey(asked).IsValid ? asked / 100 : year;
        DocumentSummary Limited(DocumentSummary document, DocumentReadScope scope)
            => For(
                document, scope, profile.UserId, HidesInSomeMonth(profile, scope, wholeYear),
                staleYear is { } months && NarrowedInYear(scope, months),
                HidesPartOfAnyMonth(document, scope, documentYear));

        // ⛔ D-443: у профілю-учасника межі — ПО ДОКУМЕНТУ (надання діє в одному документі), одним викликом на сторінку.
        if (profile.HasDocumentsOfOthers)
        {
            var own = await access.ReadScopesAsync(profile, [.. documents.Select(d => d.Id)], ct).ConfigureAwait(false);
            if (periodKey is { } value && new PeriodKey(value).IsValid)
            {
                own = own.ToDictionary(p => p.Key, p => p.Value.InPeriod(new PeriodKey(value)));
            }

            return [.. documents.Where(d => own.ContainsKey(d.Id)).Select(d => Limited(d, own[d.Id]))];
        }

        // ⛔ B2 (P-1129-ACCESS 3a): межі діляться на зріз «проєкт × шаблон» лише там, де діють рольові гранти (Legacy, ViewAll, власний
        // документ) — тоді вони однакові для всіх документів зрізу. Документ, де гранти не діють, — власні межі
        // (ключ — документ), без кешу зрізу: межі чужого документа не дістаються іншому, і навпаки.
        var perDocument = documents
            .Where(d => !profile.RoleGrantsApplyIn(d.ProjectId, d.OwnerUserId) || SeenWithinScopeOnly(profile, d.ProjectId))
            .Select(d => d.Id)
            .ToHashSet();
        IReadOnlyDictionary<long, DocumentReadScope> ownScopes = perDocument.Count == 0
            ? new Dictionary<long, DocumentReadScope>()
            : await access.ReadScopesAsync(profile, [.. perDocument.Order()], ct).ConfigureAwait(false);
        if (ownScopes.Count > 0 && periodKey is { } ownPeriod && new PeriodKey(ownPeriod).IsValid)
        {
            ownScopes = ownScopes.ToDictionary(p => p.Key, p => p.Value.InPeriod(new PeriodKey(ownPeriod)));
        }

        var scopes = known is null
            ? new Dictionary<DocumentSlice, DocumentReadScope>()
            : new Dictionary<DocumentSlice, DocumentReadScope>(known);
        foreach (var document in documents.Where(d => !perDocument.Contains(d.Id)))
        {
            if (!scopes.ContainsKey(SliceOf(document)))
            {
                scopes[SliceOf(document)] = await ScopeAsync(access, profile, document.Id, periodKey, ct).ConfigureAwait(false);
            }
        }

        // Документ, межі якого служба не дала (невидимий), — поза сторінкою (закрито).
        return
        [
            .. documents
                .Where(d => !perDocument.Contains(d.Id) || ownScopes.ContainsKey(d.Id))
                .Select(d => Limited(d, perDocument.Contains(d.Id) ? ownScopes[d.Id] : scopes[SliceOf(d)])),
        ];
    }

    /// <summary>Чужі документи проєкту читачеві відкриває лише звужена роль заступника чи супервізора (P-1201-LIMITS).</summary>
    private static bool SeenWithinScopeOnly(AccessProfile profile, int projectId)
        => !profile.SeesDocumentsOf(projectId) && profile.HasDocumentRoleScopeIn(projectId);

    private static DocumentSlice SliceOf(DocumentSummary document) => new(document.ProjectId, document.TemplateId);
}
