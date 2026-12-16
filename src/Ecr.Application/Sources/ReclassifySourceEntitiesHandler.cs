// src/Ecr.Application/Sources/ReclassifySourceEntitiesHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Sources;

/// <summary>
/// Перенесення наявних сутностей збору на види <c>D-597</c> (DESIGN-PI-FLOW §1 «Перенесення наявних», AC-R).
/// Право <c>Integration.Manage</c>. Типово — пробний прогін: звіт без змін; <c>apply</c> — запис однією транзакцією
/// з журналом структурних змін на кожен перекласифікований рядок.
/// </summary>
/// <remarks>
/// ⛔ Чіпає лише рядки з <see cref="SourceEntityKind.Element"/> (типовий вид наявних рядків після міграції); уже
/// класифіковані рядки не змінюються ніколи. Нових рядків-власників не створює (паритет кількості рядків).
/// <para>Правила, по черзі:</para>
/// <list type="number">
/// <item>рядок у <c>ext.SourceEventMap</c> → <see cref="SourceEntityKind.EventTemplate"/>;</item>
/// <item>PiSqlClient і код <c>x|y</c>: <c>x</c> — шаблон елементів у корені каталогу →
/// <see cref="SourceEntityKind.TemplateAttribute"/> (власник — наявний рядок шаблону <c>x</c> або <c>null</c>);
/// інакше → <see cref="SourceEntityKind.Attribute"/> (власник — наявний елемент <c>x</c> або <c>null</c>);
/// каталог не прочитався — рядок лишається, причина <see cref="ReasonCatalogUnavailable"/>;</item>
/// <item>PiSqlClient і код без <c>|</c>, що є вʼюхою кореня каталогу (не шаблоном і не елементом) →
/// <see cref="SourceEntityKind.TemplateView"/> без власника, причина <see cref="ReasonView"/>; спосіб читання не задається —
/// його задає крок колонок майстра (<c>ConfigureColumns</c>); каталог не прочитався — <see cref="ReasonCatalogUnavailable"/>;</item>
/// <item>PI Web API <c>\\…|attr</c>, Sql та решта → лишається <see cref="SourceEntityKind.Element"/>.</item>
/// </list>
/// Цільова пара (вид, код) уже зайнята в з'єднанні (<c>UQ_SourceEntity</c>) — рядок пропускається з
/// причиною <see cref="ReasonConflict"/>.
/// <para>
/// ✎ L-рев'ю #1092: зворотний хід (<c>revert</c>) — кожен рядок з'єднання, що не <see cref="SourceEntityKind.Element"/> і
/// змінений саме перекласифікацією (остання структурна зміна — <see cref="AuditOperation"/>), повертається в <see cref="SourceEntityKind.Element"/> без власника (причина <see cref="ReasonRevert"/>); пара
/// (<c>Element</c>, код) уже зайнята — рядок лишається, причина <see cref="ReasonConflict"/>. Так само пробний прогін,
/// доки не <c>apply</c>.
/// </para>
/// <para>
/// ✎ debts-1216 (огляд #1274): (1) перегляд і запис — один шлях і одна функція рішення (<c>Decide</c>); каталог читається
/// під однією межею очікування, і відповідь, отримана вже після межі (зокрема порожня від читача, що проковтнув
/// скасування), не використовується — рядок лишається з <see cref="ReasonCatalogUnavailable"/>. Запис може дати «не знаємо»
/// там, де перегляд дав відповідь, але ніколи — іншу класифікацію. (2) Імена порівнюються без урахування регістру
/// (<see cref="StringComparer.OrdinalIgnoreCase"/>), як у PI і в метаданих ODBC каталогу. (3) Драйвер не перелічує вʼюх
/// (<see cref="IViewListingSourceCatalogReader"/>) — рядок без <c>|</c>, не знайдений вʼюхою, отримує
/// <see cref="ReasonCatalogUnavailable"/>, а не <see cref="ReasonStaysElement"/>.
/// </para>
/// </remarks>
public sealed class ReclassifySourceEntitiesHandler(
    ICollectionStore sources,
    IDataSourceStore dataSources,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    ISourceCatalogReader catalog,
    SourceCatalogPolicy catalogPolicy)
{
    /// <summary>Операція в журналі структурних змін (<c>ФВ-12.10</c>).</summary>
    public const string AuditOperation = "ReclassifySourceEntity";

    /// <summary>Ключ причини в журналі структурних змін.</summary>
    public const string AuditReasonKey = "integrationAudit.sourceEntityReclassified";

    /// <summary>Причина: рядок використано в <c>ext.SourceEventMap</c>.</summary>
    public const string ReasonEventMap = "eventMap";

    /// <summary>Причина: <c>x</c> у <c>x|y</c> — шаблон елементів каталогу.</summary>
    public const string ReasonElementTemplate = "elementTemplate";

    /// <summary>Причина: <c>x</c> у <c>x|y</c> — не шаблон, отже елемент.</summary>
    public const string ReasonElementAttribute = "elementAttribute";

    /// <summary>Причина: правила не стосуються — рядок лишається елементом.</summary>
    public const string ReasonStaysElement = "staysElement";

    /// <summary>Причина: каталог джерела не прочитався — рядок не змінено.</summary>
    public const string ReasonCatalogUnavailable = "catalogUnavailable";

    /// <summary>Причина: цільова пара (вид, код) уже зайнята — рядок не змінено.</summary>
    public const string ReasonConflict = "conflict";

    /// <summary>Причина: зворотний хід — рядок повертається у вид <c>Element</c> без власника.</summary>
    public const string ReasonRevert = "revert";

    /// <summary>
    /// Причина: код рядка — вʼюха кореня каталогу PI SQL Client (той самий корінь, що показує майстер «+ Add PI data»),
    /// а не елемент і не шаблон → <see cref="SourceEntityKind.TemplateView"/> (fx-reclassify-detect-views, рішення людини 16.12).
    /// </summary>
    public const string ReasonView = "view";

    /// <summary>✎ debts-1216: імена джерела PI нечутливі до регістру — одне правило для всіх порівнянь кодів тут.</summary>
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    /// <summary>Пара (вид, код) — код за правилом <see cref="Names"/>.</summary>
    private static readonly IEqualityComparer<(SourceEntityKind Kind, string Code)> KindCode =
        EqualityComparer<(SourceEntityKind Kind, string Code)>.Create(
            (a, b) => a.Kind == b.Kind && Names.Equals(a.Code, b.Code),
            x => HashCode.Combine(x.Kind, Names.GetHashCode(x.Code)));

    /// <summary>Будує звіт і, якщо <paramref name="apply"/>, записує перекласифікацію.</summary>
    /// <param name="dataSourceId">З'єднання.</param>
    /// <param name="apply"><c>false</c> — лише звіт; <c>true</c> — запис.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="Errors.NotFoundException">З'єднання немає.</exception>
    public Task<SourceEntityReclassifyReport> HandleAsync(int dataSourceId, bool apply, CancellationToken ct)
        => HandleAsync(dataSourceId, apply, revert: false, ct);

    /// <summary>
    /// Будує звіт перекласифікації або (<paramref name="revert"/>) зворотного ходу і, якщо <paramref name="apply"/>,
    /// записує його.
    /// </summary>
    /// <param name="dataSourceId">З'єднання.</param>
    /// <param name="apply"><c>false</c> — лише звіт; <c>true</c> — запис.</param>
    /// <param name="revert"><c>true</c> — повернути всі рядки не-<c>Element</c> у <c>Element</c> без власника.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="Errors.NotFoundException">З'єднання немає.</exception>
    public async Task<SourceEntityReclassifyReport> HandleAsync(
        int dataSourceId, bool apply, bool revert, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAsync(access, currentUser, CreateSourceEntityHandler.Permission, ct)
            .ConfigureAwait(false);

        var dataSource = await ListDataSourcesHandler.FindAsync(dataSources, dataSourceId, ct).ConfigureAwait(false);

        var all = await sources.ListSourceEntitiesForReclassifyAsync(dataSource.Id, ct).ConfigureAwait(false);

        if (revert)
        {
            // ✎ fx-low-followups-1312 (огляд #1092 LOW): повертаємо лише рядки, змінені самою перекласифікацією (остання
            // структурна зміна рядка), а не всі не-Element: TemplateAttribute з нового інтерфейсу лишається.
            var reclassified = (await sources
                    .ListEntityIdsLastChangedByOperationAsync(dataSource.Id, AuditOperation, ct).ConfigureAwait(false))
                .ToHashSet();
            var (revertItems, revertChanges) = PlanRevert(all, reclassified);
            await WriteAsync(dataSource, apply, revertChanges, ct).ConfigureAwait(false);

            return new SourceEntityReclassifyReport(dataSource.Id, apply && revertChanges.Count > 0, revertItems);
        }
        var eventMapped = (await sources.ListEventMappedSourceEntityIdsAsync(dataSource.Id, ct).ConfigureAwait(false))
            .ToHashSet();

        var candidates = all.Where(e => e.Kind == SourceEntityKind.Element).ToList();

        // ✎ fx-reclassify-detect-views: каталог потрібен і рядкам без `|` — чи не вʼюха це кореня (рішення людини 16.12).
        var catalogCandidates = candidates.Where(e => !eventMapped.Contains(e.Id)).ToList();
        var owners = catalogCandidates.Select(e => OwnerCode(e.Code)).OfType<string>().ToHashSet(Names);
        var plainCodes = catalogCandidates.Where(e => OwnerCode(e.Code) is null).Select(e => e.Code).ToHashSet(Names);
        var needsCatalog = dataSource.Transport == ExternalTransport.PiSqlClient && catalogCandidates.Count > 0;
        var facts = needsCatalog
            ? await CatalogAsync(dataSource.Id, owners, plainCodes, ct).ConfigureAwait(false)
            : null;

        // Зайняті пари (вид, код) — з усіх рядків з'єднання, далі поповнюються цілями цього ж прогону.
        var taken = all.Select(e => (e.Kind, e.Code)).ToHashSet(KindCode);

        var plan = new List<(SourceEntity Entity, SourceEntityKind To, string Reason)>();
        foreach (var entity in candidates)
        {
            var (to, reason) = Decide(entity, dataSource.Transport, eventMapped, facts);
            plan.Add((entity, to, reason));
        }

        // Елементи, що лишаються елементами, — можливі власники атрибутів; шаблони — наявні рядки шаблонів.
        var elementOwners = plan
            .Where(p => p.To == SourceEntityKind.Element)
            .GroupBy(p => p.Entity.Code, Names)
            .ToDictionary(g => g.Key, g => g.First().Entity.Id, Names);
        var templateOwners = all
            .Where(e => e.Kind == SourceEntityKind.ElementTemplate)
            .GroupBy(e => e.Code, Names)
            .ToDictionary(g => g.Key, g => g.First().Id, Names);

        var items = new List<SourceEntityReclassifyItem>(plan.Count);
        var changes = new List<(SourceEntity Entity, SourceEntityKind To, int? Owner)>();
        foreach (var (entity, to, reason) in plan)
        {
            if (to == SourceEntityKind.Element)
            {
                items.Add(new(entity.Id, entity.Code, entity.Kind, entity.Kind, entity.OwnerEntityId, reason));
                continue;
            }

            if (!taken.Add((to, entity.Code)))
            {
                items.Add(new(entity.Id, entity.Code, entity.Kind, entity.Kind, entity.OwnerEntityId, ReasonConflict));
                continue;
            }

            var ownerCode = OwnerCode(entity.Code);
            int? owner = to switch
            {
                SourceEntityKind.TemplateAttribute when ownerCode is not null
                    && templateOwners.TryGetValue(ownerCode, out var t) => t,
                SourceEntityKind.Attribute when ownerCode is not null
                    && elementOwners.TryGetValue(ownerCode, out var el) => el,
                _ => null,
            };

            items.Add(new(entity.Id, entity.Code, entity.Kind, to, owner, reason));
            changes.Add((entity, to, owner));
        }

        await WriteAsync(dataSource, apply, changes, ct).ConfigureAwait(false);

        return new SourceEntityReclassifyReport(dataSource.Id, apply && changes.Count > 0, items);
    }

    /// <summary>
    /// План зворотного ходу: кожен рядок не-<c>Element</c> → <c>Element</c> без власника; пара (<c>Element</c>, код)
    /// уже зайнята (наявним рядком чи ціллю цього ж прогону) — <see cref="ReasonConflict"/>, рядок не змінюється.
    /// </summary>
    /// <param name="all">Усі рядки з'єднання.</param>
    /// <param name="reclassified">Рядки, чия остання структурна зміна — перекласифікація.</param>
    private static (List<SourceEntityReclassifyItem> Items, List<(SourceEntity Entity, SourceEntityKind To, int? Owner)> Changes)
        PlanRevert(IReadOnlyList<SourceEntity> all, HashSet<int> reclassified)
    {
        var takenElements = all
            .Where(e => e.Kind == SourceEntityKind.Element)
            .Select(e => e.Code)
            .ToHashSet(Names);

        var items = new List<SourceEntityReclassifyItem>();
        var changes = new List<(SourceEntity Entity, SourceEntityKind To, int? Owner)>();
        foreach (var entity in all.Where(e => e.Kind != SourceEntityKind.Element && reclassified.Contains(e.Id)).OrderBy(e => e.Id))
        {
            if (!takenElements.Add(entity.Code))
            {
                items.Add(new(entity.Id, entity.Code, entity.Kind, entity.Kind, entity.OwnerEntityId, ReasonConflict));
                continue;
            }

            items.Add(new(entity.Id, entity.Code, entity.Kind, SourceEntityKind.Element, null, ReasonRevert));
            changes.Add((entity, SourceEntityKind.Element, null));
        }

        return (items, changes);
    }

    /// <summary>Записує зміни однією транзакцією з журналом (лише коли <paramref name="apply"/> і є що писати).</summary>
    private async Task WriteAsync(
        DataSource dataSource,
        bool apply,
        List<(SourceEntity Entity, SourceEntityKind To, int? Owner)> changes,
        CancellationToken ct)
    {
        if (apply && changes.Count > 0)
        {
            // ФВ-12.10: кожен перекласифікований рядок — запис ДО/ПІСЛЯ в журналі, в одній транзакції зі зміною.
            await uow.ExecuteInTransactionAsync(async innerCt =>
            {
                foreach (var (entity, to, owner) in changes)
                {
                    var before = IntegrationConfigAudit.Snapshot(entity);
                    var from = entity.Kind;
                    entity.Classify(to, owner);
                    await sources.SaveSourceEntityAsync(entity, innerCt).ConfigureAwait(false);

                    await IntegrationConfigAudit.WriteAsync(
                            audit, clock, currentUser, IntegrationConfigAudit.SourceEntityType, entity.Id, AuditOperation,
                            before, IntegrationConfigAudit.Snapshot(entity),
                            IntegrationConfigAudit.Reason(
                                AuditReasonKey, ("entity", entity.Code), ("from", from.ToString()), ("to", to.ToString()),
                                ("connection", dataSource.Code)),
                            innerCt)
                        .ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Вид-ціль і причина для рядка <see cref="SourceEntityKind.Element"/>.</summary>
    private static (SourceEntityKind To, string Reason) Decide(
        SourceEntity entity,
        ExternalTransport transport,
        HashSet<int> eventMapped,
        CatalogFacts? facts)
    {
        if (eventMapped.Contains(entity.Id))
        {
            return (SourceEntityKind.EventTemplate, ReasonEventMap);
        }

        if (transport != ExternalTransport.PiSqlClient)
        {
            return (SourceEntityKind.Element, ReasonStaysElement);
        }

        if (facts is null)
        {
            return (SourceEntityKind.Element, ReasonCatalogUnavailable);
        }

        if (OwnerCode(entity.Code) is not { } owner)
        {
            // ✎ fx-reclassify-detect-views: лише за каталогом (вʼюха кореня), без правила імені.
            return facts.Views.TryGetValue(entity.Code, out var verdict)
                ? (verdict == ReasonView ? SourceEntityKind.TemplateView : SourceEntityKind.Element, verdict)
                : (SourceEntityKind.Element, ReasonStaysElement);
        }

        // ⛔ Самоогляд #1092: є і шаблон, і елемент з іменем `x` (напр. `Constant_El_V`) — `x|y` міг означати атрибут
        // ОДНОГО елемента; атрибут шаблону розгорнувся б на всі його елементи. Не вгадуємо — лишаємо як є.
        if (facts.Ambiguous.Contains(owner))
        {
            return (SourceEntityKind.Element, ReasonConflict);
        }

        return facts.Templates.Contains(owner)
            ? (SourceEntityKind.TemplateAttribute, ReasonElementTemplate)
            : (SourceEntityKind.Attribute, ReasonElementAttribute);
    }

    /// <summary><c>x</c> у коді <c>x|y</c> (обидві частини непорожні); інакше <c>null</c>.</summary>
    private static string? OwnerCode(string code)
    {
        var bar = code.IndexOf('|', StringComparison.Ordinal);

        return bar > 0 && bar < code.Length - 1 ? code[..bar] : null;
    }

    /// <summary>Що каталог сказав про кандидатів.</summary>
    /// <param name="Templates">Імена шаблонів елементів кореня.</param>
    /// <param name="Ambiguous">Імена, що є і шаблоном, і елементом.</param>
    /// <param name="Views">
    /// Коди рядків без <c>|</c>, що є вʼюхами кореня: вердикт <see cref="ReasonView"/>, <see cref="ReasonConflict"/> (ім'я
    /// є ще й елементом чи шаблоном) або <see cref="ReasonCatalogUnavailable"/> (перевірка не вдалася). Немає коду — не вʼюха.
    /// </param>
    private sealed record CatalogFacts(
        HashSet<string> Templates, HashSet<string> Ambiguous, Dictionary<string, string> Views);

    /// <summary>
    /// Імена шаблонів елементів і вʼюх у корені каталогу; <c>null</c> — каталог не прочитався (відмова, межа очікування
    /// або порожній корінь — «не знаємо», а не «шаблонів немає»: інакше кожен <c>x|y</c> став би атрибутом елемента).
    /// </summary>
    private async Task<CatalogFacts?> CatalogAsync(
        int dataSourceId, HashSet<string> owners, HashSet<string> plainCodes, CancellationToken ct)
    {
        using var deadline = catalogPolicy.StartDeadline();
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        try
        {
            var root = await catalog.BrowseAsync(dataSourceId, null, bounded.Token).ConfigureAwait(false);

            // ✎ debts-1216: відповідь після межі — «не знаємо», хоч би що в ній було (читач міг проковтнути скасування).
            if (root.Count == 0 || bounded.IsCancellationRequested)
            {
                return null;
            }

            var templates = root
                .Where(i => string.Equals(i.Kind, SourceCatalogKinds.ElementTemplate, StringComparison.Ordinal))
                .Select(i => i.Code)
                .ToHashSet(Names);
            var ambiguous = root
                .Where(i => (i.Kind is null || string.Equals(i.Kind, SourceCatalogKinds.Element, StringComparison.Ordinal))
                            && templates.Contains(i.Code))
                .Select(i => i.Code)
                .ToHashSet(Names);

            // ✎ fx-low-followups-1312 (огляд #1092 LOW): корінь PI SQL Client елементів не містить — елемент з іменем шаблону
            // шукається наявним запитом «атрибути елемента за іменем»; знайшовся (чи не вдалося спитати) — не вгадуємо.
            foreach (var owner in owners.Where(templates.Contains).Where(o => !ambiguous.Contains(o)))
            {
                try
                {
                    if ((await catalog.AttributesAsync(dataSourceId, owner, bounded.Token).ConfigureAwait(false)).Count > 0
                        || bounded.IsCancellationRequested)
                    {
                        ambiguous.Add(owner);
                    }
                }
#pragma warning disable CA1031 // Відмова чужої системи — «не знаємо», а не збій команди: імʼя лишається неоднозначним.
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    ambiguous.Add(owner);
                }
            }

            var viewsListed = await ListsViewsAsync(dataSourceId, bounded.Token, ct).ConfigureAwait(false);
            var views = await ViewsAsync(dataSourceId, root, templates, plainCodes, viewsListed, bounded.Token, ct).ConfigureAwait(false);

            return new CatalogFacts(templates, ambiguous, views);
        }

        // ⚠ Будь-яка відмова читання — «каталог недоступний»; скасування самого запиту не ковтається.
#pragma warning disable CA1031 // Відмова чужої системи — це причина в звіті, а не збій команди.
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// ✎ fx-reclassify-detect-views (рішення людини 16.12): які коди без <c>|</c> — вʼюхи кореня каталогу (той самий корінь
    /// і ті самі метадані ODBC <c>[Master].[Category]</c>, що показує майстер «+ Add PI data»). Без правила імені (суфікс
    /// <c>_V</c> нічого не означає). Корінь обрізано — точний збіг шукається пошуком на боці джерела. Ім'я, що є і вʼюхою, і
    /// шаблоном чи елементом (корінь або запит атрибутів елемента за іменем), — <see cref="ReasonConflict"/>: не вгадуємо.
    /// </summary>
    private async Task<Dictionary<string, string>> ViewsAsync(
        int dataSourceId,
        IReadOnlyList<SourceEntityDescriptor> root,
        HashSet<string> templates,
        HashSet<string> plainCodes,
        bool viewsListed,
        CancellationToken bounded,
        CancellationToken ct)
    {
        var rootViews = root
            .Where(i => string.Equals(i.Kind, SourceCatalogKinds.TemplateView, StringComparison.Ordinal))
            .Select(i => i.Code)
            .ToHashSet(Names);
        var rootElements = root
            .Where(i => i.Kind is null || string.Equals(i.Kind, SourceCatalogKinds.Element, StringComparison.Ordinal))
            .Select(i => i.Code)
            .ToHashSet(Names);
        var truncated = root.Any(i => string.Equals(i.Kind, SourceCatalogKinds.Truncated, StringComparison.Ordinal));

        var verdicts = new Dictionary<string, string>(Names);
        foreach (var code in plainCodes.Order(StringComparer.Ordinal))
        {
            try
            {
                var isView = rootViews.Contains(code);
                if (!isView && truncated && catalog is ISearchableSourceCatalogReader searchable)
                {
                    isView = (await searchable.BrowseAsync(dataSourceId, null, code, bounded).ConfigureAwait(false))
                        .Any(i => string.Equals(i.Kind, SourceCatalogKinds.TemplateView, StringComparison.Ordinal)
                                  && Names.Equals(i.Code, code));
                }

                if (!isView)
                {
                    // ✎ debts-1216: драйвер вʼюх не перелічує (чи пошук відповів після межі) — «не знаємо», а не «не вʼюха».
                    if (!viewsListed || bounded.IsCancellationRequested)
                    {
                        verdicts[code] = ReasonCatalogUnavailable;
                    }

                    continue;
                }

                var verdict = templates.Contains(code) || rootElements.Contains(code)
                              || (await catalog.AttributesAsync(dataSourceId, code, bounded).ConfigureAwait(false)).Count > 0
                    ? ReasonConflict
                    : ReasonView;

                // ✎ debts-1216: відповідь після межі не рішення — інакше запис міг би дати іншу класифікацію, ніж перегляд.
                verdicts[code] = bounded.IsCancellationRequested ? ReasonCatalogUnavailable : verdict;
            }
#pragma warning disable CA1031 // Відмова чужої системи — «не знаємо»: рядок лишається елементом із причиною каталогу.
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                verdicts[code] = ReasonCatalogUnavailable;
            }
        }

        return verdicts;
    }

    /// <summary>
    /// ✎ debts-1216 (огляд #1274 LOW): чи каталог перелічує вʼюхи кореня. Читач без цієї здатності — так (як і раніше);
    /// відмова чи відповідь після межі — ні («не знаємо»).
    /// </summary>
    private async Task<bool> ListsViewsAsync(int dataSourceId, CancellationToken bounded, CancellationToken ct)
    {
        if (catalog is not IViewListingSourceCatalogReader probe)
        {
            return true;
        }

        try
        {
            return await probe.ListsViewsAsync(dataSourceId, bounded).ConfigureAwait(false) && !bounded.IsCancellationRequested;
        }
#pragma warning disable CA1031 // Відмова чужої системи — «вʼюхи невідомі», а не збій команди.
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return false;
        }
    }
}

/// <summary>Звіт перекласифікації сутностей збору (AC-R).</summary>
/// <param name="DataSourceId">З'єднання.</param>
/// <param name="Applied"><c>true</c> — зміни записано; <c>false</c> — пробний прогін або змінювати нічого.</param>
/// <param name="Items">
/// Кожен рядок виду <c>Element</c> (зворотний хід — кожен рядок не-<c>Element</c>): що з ним стало б (чи стало).
/// </param>
public sealed record SourceEntityReclassifyReport(
    int DataSourceId, bool Applied, IReadOnlyList<SourceEntityReclassifyItem> Items);

/// <summary>Рядок звіту перекласифікації.</summary>
/// <param name="Id">Сутність збору.</param>
/// <param name="Code">Код у джерелі.</param>
/// <param name="FromKind">Вид до.</param>
/// <param name="ToKind">Вид після (дорівнює <paramref name="FromKind"/> — рядок не змінюється).</param>
/// <param name="OwnerEntityId">Власник після; <c>null</c> — без власника.</param>
/// <param name="Reason">
/// <c>eventMap</c>, <c>elementTemplate</c>, <c>elementAttribute</c>, <c>staysElement</c>, <c>catalogUnavailable</c>,
/// <c>conflict</c>, <c>revert</c>, <c>view</c>.
/// </param>
public sealed record SourceEntityReclassifyItem(
    int Id, string Code, SourceEntityKind FromKind, SourceEntityKind ToKind, int? OwnerEntityId, string Reason);
