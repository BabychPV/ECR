// src/Ecr.Application/Security/AccessProfile.cs

using System.Collections.Concurrent;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>
/// Ефективні права користувача, обчислені <b>раз на сесію</b> (ФВ-6.10).
/// Резолвити права на кожну комірку — гарантована смерть продуктивності:
/// бюджет відкриття таблиці 500×60 дає на права 50 мс на весь запит.
/// </summary>
public sealed class AccessProfile
{
    /// <summary>Ключ кешу: змінюється при зміні ролей або пароля.</summary>
    public required string CacheKey { get; init; }

    public required int UserId { get; init; }
    public required string SecurityStamp { get; init; }

    /// <summary>Функціональні права (<c>sec.Permission.Code</c>).</summary>
    public required IReadOnlySet<string> Permissions { get; init; }

    /// <summary>
    /// Ресурсні гранти: ключ — <c>"{ResourceKind}:{ResourceId}"</c>.
    /// Успадкування <c>Project → Sheet → Table → Column</c> уже розгорнуте.
    /// </summary>
    public required IReadOnlyDictionary<string, GrantLevel> Grants { get; init; }

    /// <summary>Явні заборони. <c>IsDeny</c> виграє завжди, на будь-якому рівні (ФВ-6.6).</summary>
    /// <remarks>
    /// ✎ AC-45 (P-1130-ADMIN-LITERAL): для адміністратора всього (<see cref="AdministersAll"/>) — порожньо: заборона його не
    /// обмежує ніде, бо кожен споживач читає саме цю властивість. Оголошене — <see cref="DeclaredDenies"/> (аудит обходу й
    /// КОПІЇ профілю: копія з іншими правами не має успадкувати порожнечу).
    /// </remarks>
    public required IReadOnlySet<string> Denies
    {
        get => AdministersAll ? NoDenies : DeclaredDenies;
        init => DeclaredDenies = value;
    }

    /// <summary>Заборони, як їх оголошено ролями, — і для адміністратора всього (аудит обходу, копії профілю).</summary>
    public IReadOnlySet<string> DeclaredDenies { get; private init; } = NoDenies;

    private static readonly IReadOnlySet<string> NoDenies = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Ролі користувача. Потрібні правилам доступу до періоду, обмеженим
    /// роллю (<c>ФВ-2.15</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>required</c>, а не порожній набір за замовчуванням. «Забув
    /// заповнити» тут означає «правило, обмежене роллю, не спрацювало», а не
    /// спрацювало воно — це ДОЗВІЛ. Тихий дозвіл у моделі доступу коштує
    /// дорожче за помилку складання.
    /// </remarks>
    public required IReadOnlySet<int> RoleIds { get; init; }

    /// <summary>
    /// Ролі з призначень БЕЗ області дії (ФВ-6.14); <c>null</c> — областей у
    /// користувача немає, і це те саме, що <see cref="RoleIds"/>.
    /// </summary>
    public IReadOnlySet<int>? UnscopedRoleIds { get; init; }

    /// <summary>
    /// Те, що ролі з ОБЛАСТЮ дії дають у конкретному проєкті: ключ —
    /// <c>ProjectId</c> (ФВ-6.14).
    /// </summary>
    /// <remarks>
    /// ⛔ Гранти на аркуш, таблицю й колонку ролі з областю НЕ потрапляють у
    /// <see cref="Grants"/>: ідентифікатори аркушів спільні для всіх проєктів
    /// шаблону, тож у спільній мапі «аркуш S у проєкті A» діяв би й у
    /// проєкті B. Грант на сам проєкт області — навпаки, у <see cref="Grants"/>
    /// (ключ і так називає проєкт); на проєкт поза областю — нікуди.
    ///
    /// ⚠ Порожньо за замовчуванням — безпечний бік: профіль, складений без
    /// цього поля, просто не має прав з областю.
    /// </remarks>
    /// <remarks>✎ AC-45: адміністратор усього — без заборон (<see cref="ScopedProjectAccess.WithoutDenies"/>), як <see cref="Denies"/>.</remarks>
    public IReadOnlyDictionary<int, ScopedProjectAccess> Scoped
    {
        get => AdministersAll
            ? _scopedWithoutDenies ??= DeclaredScoped.ToDictionary(p => p.Key, p => p.Value.WithoutDenies())
            : DeclaredScoped;
        init => DeclaredScoped = value;
    }

    /// <summary>Області, як їх оголошено призначеннями, із заборонами (аудит обходу, копії профілю).</summary>
    public IReadOnlyDictionary<int, ScopedProjectAccess> DeclaredScoped { get; private init; } = NoScoped;

    private IReadOnlyDictionary<int, ScopedProjectAccess>? _scopedWithoutDenies;

    private static readonly IReadOnlyDictionary<int, ScopedProjectAccess> NoScoped
        = new Dictionary<int, ScopedProjectAccess>();

    /// <summary>
    /// Ролі, чинні в проєкті: без області — скрізь, з областю — лише в ній.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <remarks>
    /// ⛔ Для рішень у межах проєкту (роль кроку маршруту, правила періоду,
    /// обмежені роллю) — саме цей метод, а не <see cref="RoleIds"/>: там ролі
    /// з областю в УСІХ проєктах.
    /// </remarks>
    public IReadOnlySet<int> RoleIdsIn(int projectId)
        => Scoped.TryGetValue(projectId, out var scoped) ? scoped.RoleIds : UnscopedRoleIds ?? RoleIds;

    /// <summary>
    /// Ролі, чинні на аркуші в періоді проєкту: <see cref="RoleIdsIn"/> плюс
    /// ролі, звужені аркушами чи періодами (D-214), чия область їх містить.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="sheetCode">Код аркуша; <c>null</c> — невідомий (звужені аркушами не діють).</param>
    /// <param name="period">Період; <c>null</c> — невідомий (звужені періодами не діють).</param>
    public IReadOnlySet<int> RoleIdsAt(int projectId, string? sheetCode, PeriodKey? period)
    {
        var roles = RoleIdsIn(projectId);
        if (!Scoped.TryGetValue(projectId, out var scoped) || scoped.Narrowed.Count == 0)
        {
            return roles;
        }

        var result = roles.ToHashSet();
        foreach (var layer in scoped.Narrowed.Where(l => l.AppliesTo(sheetCode, period)))
        {
            result.UnionWith(layer.RoleIds);
        }

        return result;
    }

    /// <summary>
    /// Чи бачить профіль документи проєкту — рівень документа (перелік,
    /// відкриття, шапка на читання).
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <remarks>
    /// ⛔ D-214: роль, звужена аркушами чи періодами, ВІДКРИВАЄ документ (грант
    /// ≥ <c>Read</c> на сам проєкт області), але не більше: рівень проєкту в
    /// <see cref="LevelFor"/> вона не піднімає, тож дії над документом цілком
    /// (видалення, шапка, створення) і над проєктом (звіти, розрахунки,
    /// керування) лишаються за ролями без звуження. Усе нижче рівня документа —
    /// через <see cref="EditRules.Effective"/> з аркушем і періодом.
    /// </remarks>
    /// <remarks>
    /// ✎ P-1129-ACCESS (режим власника): зміст — «бачить УСІ документи проєкту». У проєкті
    /// <see cref="IsOwnerScoped"/> це лише носій <see cref="ViewAllPermission"/> без заборони проєкту (гранта не треба,
    /// B1); решта — <c>false</c> (закрито для всіх прямих викликачів). Власні документи — <see cref="SeesDocument"/>.
    /// </remarks>
    public bool SeesDocumentsOf(int projectId)
        => IsOwnerScoped(projectId)
            ? (Has(ViewAllPermission, projectId) && !DeniesProject(projectId)) || AdministersAll
            : MayOwnDocumentsIn(projectId);

    /// <summary>
    /// Чи бачить профіль КОНКРЕТНИЙ документ проєкту за ролями (без надань учасника, D-443): Legacy — як
    /// <see cref="SeesDocumentsOf"/>; режим власника — носій <see cref="ViewAllPermission"/> або власник документа з
    /// роллю на проєкт (<see cref="MayOwnDocumentsIn"/>).
    /// </summary>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="ownerUserId">Власник документа; <c>null</c> — невідомий (у режимі власника — закрито).</param>
    /// <param name="documentId">The document itself; <c>null</c> - not known. A right given for single documents is asked by it.</param>
    /// <remarks>
    /// ✎ P-1201-LIMITS (R3): чужого документа роль заступника чи супервізора, звужена аркушами чи періодами, тут НЕ відкриває —
    /// для неї потрібен склад документа: <see cref="SeesWithinRoleScope"/> (аркуш області в складі) або
    /// <see cref="SeesDocumentAt"/> (рішення про конкретний аркуш і період). Викликач без цих фактів — закрито.
    /// </remarks>
    public bool SeesDocument(int projectId, int? ownerUserId, long? documentId)
    {
        // F384: first and always, also where another right is enough: the write that follows asks for this answer (FirstStandInFor).
        var inPlace = StandInFor(projectId, ownerUserId, documentId) is not null;
        return SeesDocumentsOf(projectId)
               || (IsOwnerScoped(projectId) && ownerUserId is { } owner && owner == UserId && MayOwnDocumentsIn(projectId))
               || inPlace;
    }

    /// <summary>
    /// ✎ P-1201-LIMITS (R3): чужий документ, який відкриває звужена роль заступника чи супервізора: у складі документа є хоч один
    /// аркуш області, і період (якщо відомий) у проміжку області. Проміжок області з періодами проєкту (а отже й документа)
    /// перетинається за побудовою шару (<c>NarrowedLayersAsync</c>): шару без перетину немає.
    /// </summary>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="documentSheetCodes">Коди аркушів СКЛАДУ документа (включені, не видалені).</param>
    /// <param name="period">Період запиту; <c>null</c> — будь-який період області.</param>
    public bool SeesWithinRoleScope(int projectId, IReadOnlyCollection<string> documentSheetCodes, PeriodKey? period)
    {
        ArgumentNullException.ThrowIfNull(documentSheetCodes);
        return documentSheetCodes.Count > 0
               && DocumentRoleLayers(projectId).Any(l => (period is null || l.CoversPeriod(period))
                                                         && (l.SheetCodes is null || documentSheetCodes.Any(l.SheetCodes.Contains)));
    }

    /// <summary>
    /// ✎ P-1201-LIMITS (R3): видимість документа для рішення про КОНКРЕТНИЙ аркуш і період (подання, погодження, комірка):
    /// <see cref="SeesDocument"/> або звужена роль, область якої містить цей аркуш і період (аркуш — зі складу документа).
    /// </summary>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="ownerUserId">Власник документа.</param>
    /// <param name="documentId">The document itself; <c>null</c> - not known. A right given for single documents is asked by it.</param>
    /// <param name="sheetCode">Код аркуша рішення; <c>null</c> — невідомий (закрито).</param>
    /// <param name="period">Період рішення; <c>null</c> — невідомий (звуження періодами — закрито).</param>
    public bool SeesDocumentAt(int projectId, int? ownerUserId, long? documentId, string? sheetCode, PeriodKey? period)
        => SeesDocument(projectId, ownerUserId, documentId)
           || (sheetCode is not null && DocumentRoleLayers(projectId).Any(l => l.AppliesTo(sheetCode, period)));

    /// <summary>
    /// ✎ P-1201-LIMITS (R3): межа переліку, зведення й пошуку для проєктів, чужі документи яких відкриває лише звужена роль
    /// заступника чи супервізора: пари «проєкт, код аркуша» (<c>null</c> — будь-який аркуш складу) шарів, що діють у періоді.
    /// Проєкт без жодного такого шару в періоді — у <c>ProjectIds</c> без пар (чужі документи закриті).
    /// </summary>
    /// <param name="projectIds">Проєкти переліку.</param>
    /// <param name="period">Період; <c>null</c> — будь-який період області.</param>
    /// <returns><c>null</c> — таких проєктів немає (запит без змін).</returns>
    public (IReadOnlyCollection<int> ProjectIds, IReadOnlyCollection<(int ProjectId, string? SheetCode)> Sheets)? RoleScopeSheets(
        IEnumerable<int> projectIds, PeriodKey? period)
    {
        ArgumentNullException.ThrowIfNull(projectIds);
        var projects = projectIds.Where(p => HasDocumentRoleScopeIn(p) && !SeesDocumentsOf(p)).Distinct().Order().ToList();
        if (projects.Count == 0)
        {
            return null;
        }

        var sheets = new HashSet<(int, string?)>();
        foreach (var projectId in projects)
        {
            foreach (var layer in DocumentRoleLayers(projectId).Where(l => period is null || l.CoversPeriod(period)))
            {
                if (layer.SheetCodes is null)
                {
                    sheets.Add((projectId, null));
                }
                else
                {
                    sheets.UnionWith(layer.SheetCodes.Select(c => (projectId, (string?)c)));
                }
            }
        }

        return (projects, [.. sheets]);
    }

    /// <summary>
    /// Колишній зміст <see cref="SeesDocumentsOf"/>: роль дає перегляд документів проєкту (грант ≥ <c>Read</c> на сам
    /// проєкт, зокрема від ролі, звуженої аркушами/періодами). У режимі власника — умова бачити ВЛАСНІ документи і
    /// створювати їх; чужих вона не відкриває.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    public bool MayOwnDocumentsIn(int projectId)
    {
        if (LevelFor(ResourceKind.Project, projectId) >= GrantLevel.Read)
        {
            return true;
        }

        var key = $"{ResourceKind.Project}:{projectId}";
        return !Denies.Contains(key)
               && Scoped.TryGetValue(projectId, out var scoped)
               && scoped.Narrowed.Any(l => !l.Denies.Contains(key)
                                           && l.Grants.TryGetValue(key, out var level)
                                           && level >= GrantLevel.Read);
    }

    /// <summary>
    /// D-443: користувач — виконавець хоча б однієї передачі (учасник якогось документа). Ознака кешованого
    /// профілю: САМІ надання читаються з бази на кожне рішення (<c>IAccessDecisionService</c>), а ця ознака лише
    /// вмикає для профілю шлях «доступ через надання» — межі читання документа (<c>DocumentSheetVisibility</c>
    /// не пропускає такого читача як «без обмежень»), вхід у перелік документів.
    /// </summary>
    /// <remarks>
    /// ⛔ Закрито за замовчуванням: застаріла ознака <c>false</c> (профіль у кеші до видачі надання) лише ХОВАЄ
    /// документ до перебудови профілю — служба відмовляє наданням без ознаки; застаріла <c>true</c> коштує лише
    /// зайвого обчислення меж.
    /// ✎ D-443 debt: застарілою ознака в кеші не буває — її значення читається разом зі штампом безпеки на КОЖЕН
    /// запит і входить у ключ кешу профілю (<c>AccessDecisionService.BuildProfileAsync</c>), тож видача на одному
    /// вузлі діє на наступному запиті на будь-якому. Скидання видачею (<c>InvalidateProfileAsync</c>) — лише
    /// прибирання старого запису в пам'яті свого процесу.
    /// </remarks>
    public bool HasDocumentParticipations { get; init; }

    /// <summary>
    /// ✎ P-1129-ACCESS: проєкти в режимі власника документа (<c>doc.Project.DocumentAccessMode = OwnerScoped</c>):
    /// рольові гранти діють лише у власних документах або з <see cref="ViewAllPermission"/>; чужі документи —
    /// лише через надання учасника (D-443).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>required</c>, як <see cref="RoleIds"/>: профіль, складений без цього поля, не компілюється — «забув
    /// заповнити» означало б Legacy, тобто ДОЗВІЛ у проєкті власника. Порожньо — усі проєкти Legacy.
    /// </remarks>
    public required IReadOnlySet<int> OwnerScopedProjectIds { get; init; }

    /// <summary>
    /// Entries in force today by which this person works in documents of other owners in their place. Put over the cached profile for
    /// every request (<see cref="WithStandIns"/>); empty for everybody else.
    /// </summary>
    public IReadOnlyList<StandInRight> StandIns { get; private init; } = [];

    /// <summary>
    /// Whether single documents of other people are open to this person: as an executor or participant, or in place of their owner.
    /// Without it no list asks the database for such documents.
    /// </summary>
    public bool HasDocumentsOfOthers => HasDocumentParticipations || StandIns.Count > 0;

    /// <summary>Whether the person works in place of an owner in the project: then they know the project itself (its calendar, its versions).</summary>
    /// <param name="projectId">Project.</param>
    public bool StandsInWithin(int projectId)
        => !IsIntegrationWriter && IsOwnerScoped(projectId) && !DeniesProject(projectId)
           && StandIns.Any(s => s.ProjectId == projectId && s.Owner.MayOwnDocumentsIn(projectId));

    /// <summary>
    /// The owner whose choice in registries this person has in one document (<see cref="WithChoiceOf"/>), beside the own one; <c>null</c> - only the own.
    /// </summary>
    public AccessProfile? AlsoChoosesAs { get; private init; }

    /// <summary>
    /// ⛔ The one question whether this person works in the document in place of its owner. No, where the owner does not decide, where the
    /// owner or the document is not known, where a role of the person closes the project, and where the owner has no access to own
    /// documents any more.
    /// </summary>
    /// <param name="projectId">Project of the document.</param>
    /// <param name="ownerUserId">Owner of the document; <c>null</c> - not known.</param>
    /// <param name="documentId">The document; <c>null</c> - not known.</param>
    /// <returns>The entry; <c>null</c> - there is none.</returns>
    public StandInRight? StandInFor(int projectId, int? ownerUserId, long? documentId)
    {
        if (StandIns.Count == 0)
        {
            return null;
        }

        var right = IsIntegrationWriter || !IsOwnerScoped(projectId) || DeniesProject(projectId)
            ? null
            : StandIns.FirstOrDefault(s => s.Covers(projectId, ownerUserId, documentId) && s.Owner.MayOwnDocumentsIn(projectId));
        if (documentId is { } id)
        {
            _firstStandIns.TryAdd(id, right);
        }

        return right;
    }

    /// <summary>
    /// The first answer of <see cref="StandInFor"/> about each document. It is kept here, where the question is, and not by the callers: no way to a write
    /// can forget it. Shared by the copies of the profile within one request; the cached profile has no entries and keeps nothing.
    /// </summary>
    private ConcurrentDictionary<long, StandInRight?> _firstStandIns = new();

    /// <summary>By which entry the document was open to the person when that was first asked in this request.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="right">The entry; <c>null</c> - by none.</param>
    /// <returns><c>false</c> - nobody has asked about the document.</returns>
    public bool FirstStandInFor(long documentId, out StandInRight? right) => _firstStandIns.TryGetValue(documentId, out right);

    /// <summary>
    /// The roles limited to sheets or periods that have a say in this document: those of the person and, where the person works in
    /// place of the owner, those of the owner.
    /// </summary>
    /// <param name="projectId">Project of the document.</param>
    /// <param name="ownerUserId">Owner of the document.</param>
    /// <param name="documentId">The document.</param>
    public IReadOnlyList<NarrowedAccess> NarrowedLayersFor(int projectId, int? ownerUserId, long? documentId)
    {
        IReadOnlyList<NarrowedAccess> own = Scoped.TryGetValue(projectId, out var scoped) ? scoped.Narrowed : [];
        return StandInFor(projectId, ownerUserId, documentId)?.Owner.NarrowedLayersFor(projectId, ownerUserId, documentId) is { Count: > 0 } owners
            ? [.. own, .. owners]
            : own;
    }

    /// <summary>Право «бачити всі документи проєкту» (діє лише в режимі власника; у Legacy нічого не змінює).</summary>
    public const string ViewAllPermission = "Document.ViewAll";

    /// <summary>
    /// Право суперкористувача погодження (AC-11): затверджує/повертає подане й валідовує передачі БУДЬ-ЯКОГО
    /// документа проєкту поряд із власником. Діє лише разом із <see cref="ViewAllPermission"/> у режимі власника.
    /// </summary>
    public const string ApproveAnyPermission = "Document.ApproveAny";

    /// <summary>
    /// ✎ P-1201-DEPUTY: право заступника власника — у проєкті режиму власника заповнює й подає БУДЬ-ЯКИЙ документ, як його
    /// власник. Діє лише разом із <see cref="ViewAllPermission"/>; у Legacy нічого не змінює.
    /// </summary>
    public const string ActAsDeputyPermission = "Document.ActAsDeputy";

    /// <summary>Чи проєкт у режимі власника документа.</summary>
    /// <param name="projectId">Проєкт.</param>
    public bool IsOwnerScoped(int projectId) => OwnerScopedProjectIds.Contains(projectId);

    /// <summary>
    /// ЄДИНЕ правило режиму власника: чи діють рольові гранти профілю в документі проєкту з цим власником —
    /// Legacy, або <see cref="ViewAllPermission"/> у проєкті, або власник — сам користувач.
    /// </summary>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="ownerUserId">Власник (<c>Document.CreatedByUserId</c>); <c>null</c> — невідомий ⇒ у режимі власника НЕ діють.</param>
    public bool RoleGrantsApplyIn(int projectId, int? ownerUserId)
        => !IsOwnerScoped(projectId)
           || Has(ViewAllPermission, projectId)
           || AdministersAll
           || (ownerUserId is { } owner && owner == UserId);

    /// <summary>
    /// ✎ P-1129-ACCESS (порція 3b, AC-14): рівень РОЛІ на проєкт для дії над КОНКРЕТНИМ документом — єдине правило
    /// власника для обробників документа. Legacy — рівно <see cref="LevelFor"/> проєкту; режим власника — той самий
    /// рівень лише там, де діють рольові гранти (<see cref="RoleGrantsApplyIn"/>: власник або
    /// <see cref="ViewAllPermission"/>), інакше <c>None</c> (закрито; невідомий власник — теж).
    /// </summary>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="ownerUserId">Власник документа (<c>Document.CreatedByUserId</c>); <c>null</c> — невідомий.</param>
    public GrantLevel ProjectLevelForDocument(int projectId, int? ownerUserId)
        => RoleGrantsApplyIn(projectId, ownerUserId) ? LevelFor(ResourceKind.Project, projectId) : GrantLevel.None;

    /// <summary>
    /// ✎ P-1129-ACCESS (порція 3a): проєкт режиму власника, у якому профіль бачить лише ВЛАСНІ документи (немає
    /// <see cref="ViewAllPermission"/>, але роль на проєкт є — <see cref="MayOwnDocumentsIn"/>). Legacy — <c>false</c>.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    public bool SeesOnlyOwnDocumentsIn(int projectId)
        => IsOwnerScoped(projectId) && !SeesDocumentsOf(projectId) && MayOwnDocumentsIn(projectId);

    /// <summary>Носій суперкористувача погодження в проєкті режиму власника: <c>ApproveAny</c> ∧ <c>ViewAll</c>.</summary>
    /// <param name="projectId">Проєкт.</param>
    public bool ApprovesAnyIn(int projectId)
        => IsOwnerScoped(projectId)
           && (AdministersAll || (Has(ApproveAnyPermission, projectId) && Has(ViewAllPermission, projectId)));

    /// <summary>
    /// ✎ P-1201-DEPUTY: ЄДИНЕ правило заступника власника: проєкт режиму власника, <see cref="ActAsDeputyPermission"/> ∧
    /// <see cref="ViewAllPermission"/> у ньому, проєкт не заборонено. Дає рівень <c>Submit</c> на ЗАПОВНЕННЯ документів
    /// (<see cref="EditRules.Effective"/>, <see cref="FillLevelForDocument"/>), але не рівень проєкту.
    /// </summary>
    /// <remarks>
    /// ⛔ Навмисно НЕ грант проєкту (<see cref="LevelFor"/> і <see cref="ProjectLevelForDocument"/> не змінюються): рівень
    /// проєкту вмикає створення, видалення, зміну ключа, склад, передачу власності й перерахунок проєкту — цього
    /// заступник не має. Право не звужуване (<see cref="Domain.Entities.Security.PermissionScopes.Narrowable"/>):
    /// призначення на окремі аркуші чи періоди його не дає ніде (закрито).
    /// </remarks>
    /// <param name="projectId">Проєкт.</param>
    public bool ActsAsDeputyIn(int projectId)
        => IsOwnerScoped(projectId)
           && !IsIntegrationWriter
           && !AdministersAll // ✎ b25a: адміністратор — не заступник (сід '%' дає йому ActAsDeputy/ViewAll): обхід власної роботи лишає слід, ексклюзивний зріз виконавця тримає замок
           && Has(ActAsDeputyPermission, projectId)
           && Has(ViewAllPermission, projectId)
           && !DeniesProject(projectId);

    /// <summary>
    /// ✎ P-1201-LIMITS (область аркушів і місяців): шари ролі заступника чи супервізора, звуженої аркушами чи періодами, у
    /// проєкті режиму власника. Поза режимом власника, для інтеграції, адміністратора всього й забороненого проєкту — порожньо.
    /// </summary>
    /// <remarks>
    /// ⛔ Це НЕ <see cref="SeesDocumentsOf"/> і НЕ <see cref="RoleGrantsApplyIn"/>: звужена роль не робить людину тим, хто бачить
    /// усі документи, і не вмикає її ВЛАСНИХ рольових грантів у чужих документах (AC-2) — вона лише додає свій рівень у своїй
    /// області (<see cref="DocumentRoleLevelAt"/>). Усе, що питає проєкт цілком, лишається закритим.
    /// </remarks>
    /// <param name="projectId">Проєкт.</param>
    private IEnumerable<NarrowedAccess> DocumentRoleLayers(int projectId)
        => IsOwnerScoped(projectId)
           && !IsIntegrationWriter
           && !AdministersAll
           && Scoped.TryGetValue(projectId, out var scoped)
           && !DeniesProject(projectId)
            ? scoped.Narrowed.Where(l => l.IsDocumentRole)
            : [];

    /// <summary>Чи має профіль у проєкті роль заступника чи супервізора, звужену аркушами чи періодами.</summary>
    /// <param name="projectId">Проєкт.</param>
    public bool HasDocumentRoleScopeIn(int projectId) => DocumentRoleLayers(projectId).Any();

    /// <summary>Проєкти, документи яких відкриває звужена роль заступника чи супервізора (без інших підстав).</summary>
    public IEnumerable<int> ProjectsSeenWithinScope()
        => Scoped.Keys.Where(HasDocumentRoleScopeIn);

    /// <summary>По одному періоду з проміжку кожного шару, звуженого періодами (що шар відкриває ХОЧ КОЛИСЬ: цілі Lookup).</summary>
    /// <param name="projectId">Проєкт.</param>
    internal IEnumerable<PeriodKey> DocumentRolePeriods(int projectId)
        => DocumentRoleLayers(projectId).Select(l => l.PeriodFrom ?? l.PeriodTo).OfType<PeriodKey>().Distinct();

    /// <summary>
    /// Рівень, який звужені ролі заступника й супервізора дають у ЦІЙ області будь-якого документа проєкту режиму власника:
    /// заступник — <c>Submit</c>, супервізор — <c>Read</c>, поза областю — <c>None</c>.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="sheetCode">Код аркуша; <c>null</c> — невідомий (звуження аркушами — поза областю).</param>
    /// <param name="period">Період; <c>null</c> — невідомий (звуження періодами — поза областю).</param>
    /// <param name="columnMonth">Місяць МІСЯЧНОЇ колонки; <c>null</c> — колонка не місячна або рішення не про колонку.</param>
    /// <param name="ownRightsOnly">Рішення про власні права (передача іншому): заступник не враховується.</param>
    /// <param name="keys">Ключі ресурсів від найдрібнішого: дрібніший грант САМОЇ ролі точково звужує її рівень.</param>
    internal GrantLevel DocumentRoleLevelAt(
        int projectId, string? sheetCode, PeriodKey? period, byte? columnMonth, bool ownRightsOnly, IReadOnlyList<string> keys)
    {
        var level = GrantLevel.None;
        foreach (var layer in DocumentRoleLayers(projectId).Where(l => l.AppliesToColumn(sheetCode, period, columnMonth)))
        {
            var own = layer.ActsAsDeputy && !ownRightsOnly ? GrantLevel.Submit : GrantLevel.Read;
            foreach (var key in keys)
            {
                if (layer.Grants.TryGetValue(key, out var declared))
                {
                    own = declared < own ? declared : own;
                    break;
                }
            }

            level = own > level ? own : level;
        }

        return level;
    }

    /// <summary><see cref="ActsAsDeputyIn"/> або роль заступника, звужена так, що ця область у неї входить.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <param name="period">Період.</param>
    /// <param name="columnMonth">Місяць місячної колонки; <c>null</c> — рішення не про неї.</param>
    public bool ActsAsDeputyAt(int projectId, string? sheetCode, PeriodKey? period, byte? columnMonth = null)
        => ActsAsDeputyIn(projectId)
           || DocumentRoleLayers(projectId).Any(l => l.ActsAsDeputy && l.AppliesToColumn(sheetCode, period, columnMonth));

    /// <summary>Whether an exclusive handover to somebody else does not stop the person, as it does not stop the owner.</summary>
    /// <param name="place">The document and the place in it.</param>
    /// <param name="sheetCode">Code of the sheet.</param>
    /// <param name="period">Period.</param>
    /// <param name="columnMonth">Month of a column that is a month.</param>
    /// <remarks>⛔ F384: in place of the owner only where the owner may fill in now: where they only read, the entry gives nothing to write with.</remarks>
    public bool PassesExclusiveAt(ExclusivePlace place, string? sheetCode, PeriodKey? period, byte? columnMonth = null)
        => ActsAsDeputyAt(place.Document.ProjectId, sheetCode, period, columnMonth)
           || StandInFor(place.Document.ProjectId, place.Document.OwnerUserId, place.Document.DocumentId)?.LevelAt(new CellAccessContext
           {
               ProjectId = place.Document.ProjectId, DocumentId = place.Document.DocumentId, DocumentOwnerUserId = place.Document.OwnerUserId,
               SheetDefId = place.SheetDefId, TableDefId = place.TableDefId, ColumnDefId = place.ColumnDefId,
               SheetCode = sheetCode, Period = period, ColumnMonth = columnMonth,
           }) >= GrantLevel.Write;

    /// <summary><see cref="ApprovesAnyIn"/> або роль погодження, звужена так, що аркуш і період у неї входять.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <param name="period">Період.</param>
    public bool ApprovesAt(int projectId, string? sheetCode, PeriodKey? period)
        => ApprovesAnyIn(projectId)
           || DocumentRoleLayers(projectId).Any(l => l.ApprovesAny && l.AppliesTo(sheetCode, period));

    /// <summary>Чи погоджує профіль хоч щось у чужих документах проєкту (вхід у чергу; рішення — <see cref="ApprovesAt"/>).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="period">Період, якщо відомий; <c>null</c> — будь-який.</param>
    public bool ApprovesSomewhereIn(int projectId, PeriodKey? period = null)
        => ApprovesAnyIn(projectId)
           || DocumentRoleLayers(projectId).Any(l => l.ApprovesAny && (period is null || l.CoversPeriod(period)));

    /// <summary>Чи заступає профіль хоч на якомусь аркуші проєкту в періоді (ознака картки; рішення — <see cref="ActsAsDeputyAt"/>).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="period">Період картки; <c>null</c> — невідомий (звуження періодами не діє).</param>
    public bool ActsAsDeputySomewhereIn(int projectId, PeriodKey? period)
        => ActsAsDeputyIn(projectId)
           || DocumentRoleLayers(projectId).Any(l => l.ActsAsDeputy && l.CoversPeriod(period));

    /// <summary>
    /// Рівень на ЗАПОВНЕННЯ документа цілком (шапка): <see cref="ProjectLevelForDocument"/>, а заступникові власника — щонайменше
    /// <c>Submit</c>. ⛔ Лише для введення даних; дії над документом (видалення, ключ, склад) — <see cref="ProjectLevelForDocument"/>.
    /// </summary>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="ownerUserId">Власник документа; <c>null</c> — невідомий.</param>
    /// <param name="documentId">The document itself; <c>null</c> - not known. A right given for single documents is asked by it.</param>
    public GrantLevel FillLevelForDocument(int projectId, int? ownerUserId, long? documentId)
    {
        var level = ProjectLevelForDocument(projectId, ownerUserId);
        if (level < GrantLevel.Submit && ActsAsDeputyIn(projectId))
        {
            return GrantLevel.Submit;
        }

        // In place of the owner: what the owner may fill in as a whole, at most Submit.
        if (level < GrantLevel.Submit
            && StandInFor(projectId, ownerUserId, documentId)?.Owner.FillLevelForDocument(projectId, ownerUserId, documentId) is { } owners
            && owners > level)
        {
            return owners > GrantLevel.Submit ? GrantLevel.Submit : owners;
        }

        return level;
    }

    /// <summary>
    /// ✎ P-1130-ADMIN-ALL (AC-44) + P-1130-ADMIN-LITERAL (AC-45): глобальне небезпечне право «адміністратор усього» — будь-яка
    /// дія з будь-яким документом будь-якого проєкту без гранта (Legacy і режим власника). Сід дає його лише <c>SystemAdministrator</c>; роль з областю — ніколи
    /// (<see cref="Domain.Entities.Security.PermissionScopes.Global"/>).
    /// </summary>
    public const string AdministerAllPermission = "Document.AdministerAll";

    /// <summary>
    /// ✎ b48 (слово людини 06.12: «Адміністратор може все в системі без обмежень»): ЄДИНЕ правило «область призначення
    /// цієї ролі не діє» — роль несе <see cref="AdministerAllPermission"/>. Ним користуються профіль
    /// (<c>AccessDecisionService.AssembleProfileAsync</c>), лічильник адміністраторів і вимкнення bootstrap
    /// (<c>UserStore</c>), екран «чому такий доступ» (<c>EffectiveAccessStore</c> → <c>EffectiveAccess</c>) і відмова
    /// <c>RoleAssignmentScopeRules.RefuseForAdministrator</c>.
    /// </summary>
    /// <param name="rolePermissions">Функціональні права ролі.</param>
    /// <returns><c>true</c> — збережена область призначення ігнорується, роль діє як безобласна.</returns>
    public static bool RoleIgnoresScope(IEnumerable<string> rolePermissions)
    {
        ArgumentNullException.ThrowIfNull(rolePermissions);

        return rolePermissions.Contains(AdministerAllPermission, StringComparer.Ordinal);
    }

    /// <summary>
    /// ЄДИНЕ правило адміністратора (AC-44, AC-45): право <see cref="AdministerAllPermission"/>. Звідси виводиться решта: рівень проєкту — <c>Manage</c> (<see cref="LevelFor"/>, <c>EditRules.Effective</c>),
    /// рольові права в кожному документі (<see cref="RoleGrantsApplyIn"/>), видимість (<see cref="SeesDocumentsOf"/>), погодження
    /// (<see cref="ApprovesAnyIn"/>), видача передач (<c>EditAssignmentAccess.CanIssue</c>). ЗАБОРОНИ, які його не
    /// обмежують (закритий період, власна робота, роль кроку, вікно доступу), питають <see cref="Bypasses"/> — він ще й
    /// лишає слід; явна заборона знята в самих <see cref="Denies"/> / <see cref="Scoped"/>.
    /// </summary>
    /// <remarks>
    /// ⛔ Архів (дані фізично в <c>arc.*</c>) і симуляція (лише читання) діють як для всіх: їх перевіряють правила ДО рівня.
    /// Право — з ролей БЕЗ області (<see cref="Permissions"/>): роль лише проєкту A адміністратором усього не робить.
    /// Симуляція «очима користувача» бере права СУБ'ЄКТА, тож права актора сюди не потрапляють. Сторож
    /// <c>AdminBypassRuleTests</c> (IL) тримає перелік читачів цього правила.
    /// </remarks>
    public bool AdministersAll => !IsIntegrationWriter && Permissions.Contains(AdministerAllPermission);

    /// <summary>
    /// ✎ AC-45: чи обходить профіль заборону <paramref name="kind"/>. <c>true</c> — лише адміністратор усього; сам факт
    /// дописується в журнал обходів запиту (<see cref="AdminBypassJournal"/>) і піде однією подією безпеки з комітом дії.
    /// </summary>
    /// <remarks>
    /// ⛔ Кожна обійдена заборона питає САМЕ цей метод, а не <see cref="AdministersAll"/>: обхід без сліду неможливий.
    /// Лише там, де заборона справді спрацювала б (після перевірки її умови), — інакше журнал писав би обходи, яких не було.
    /// </remarks>
    /// <param name="kind">Заборона.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="sheetDefId">Аркуш; <c>0</c> — рівень документа.</param>
    /// <param name="periodKey">Період.</param>
    public bool Bypasses(AdminBypassKind kind, int projectId, int sheetDefId = 0, PeriodKey? periodKey = null)
    {
        if (!AdministersAll)
        {
            return false;
        }

        BypassJournal?.Note(new AdminBypassNote(kind, projectId, sheetDefId, periodKey?.Value));
        return true;
    }

    /// <summary>
    /// ✎ AC-45: слід явної заборони, знятої з адміністратора: оголошена заборона на один із <paramref name="keys"/> у
    /// проєкті (без області, з областю, звужений шар, що діє на аркуш і період).
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="keys">Ключі ресурсів рішення (<c>"{ResourceKind}:{Id}"</c>).</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <param name="periodKey">Період.</param>
    internal void NoteBypassedDeny(
        int projectId, IEnumerable<string> keys, int sheetDefId = 0, string? sheetCode = null, PeriodKey? periodKey = null)
    {
        if (BypassJournal is null || !AdministersAll)
        {
            return;
        }

        DeclaredScoped.TryGetValue(projectId, out var scoped);
        if (DeclaredDenies.Count == 0 && scoped is null)
        {
            return;
        }

        if (keys.Any(key => DeclaredDenies.Contains(key)
                            || (scoped is not null && IsScopedRegistryDeny(scoped, key))
                            || (scoped is not null
                                && (scoped.Denies.Contains(key)
                                    || scoped.Narrowed.Any(l => l.AppliesTo(sheetCode, periodKey) && l.Denies.Contains(key))))))
        {
            Bypasses(AdminBypassKind.Deny, projectId, sheetDefId, periodKey);
        }
    }

    private static bool IsScopedRegistryDeny(ScopedProjectAccess scoped, string key)
        => key.StartsWith("Registry:", StringComparison.Ordinal)
           && int.TryParse(key.AsSpan("Registry:".Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
           && scoped.RegistryDenies.Contains(id);

    /// <summary>Журнал обходів запиту; <c>null</c> — профіль не автора дії (кеш, чужий профіль, фонова задача): слід не пишеться.</summary>
    public AdminBypassJournal? BypassJournal { get; private init; }

    /// <summary>
    /// ✎ AC-45: усі проєкти — лише для адміністратора всього (порожньо для решти): у Legacy перелік проєктів і документів
    /// береться з грантів, а йому грант не потрібен.
    /// </summary>
    public IReadOnlySet<int> AdministeredProjectIds { get; private init; } = NoProjects;

    private static readonly IReadOnlySet<int> NoProjects = new HashSet<int>();

    /// <summary>Проєкти, документи яких видно без гранта: <c>Document.ViewAll</c> у режимі власника або адміністратор усього.</summary>
    public IEnumerable<int> ProjectsSeenWithoutGrant()
        => OwnerScopedProjectIds.Union(AdministeredProjectIds).Where(SeesDocumentsOf);

    /// <summary>
    /// Профіль адміністратора всього на ОДИН запит: повний набір проєктів і журнал обходів. Решті профілів — той самий об'єкт.
    /// </summary>
    /// <param name="projectIds">Усі проєкти.</param>
    /// <param name="journal">Журнал запиту; <c>null</c> — профіль не автора дії.</param>
    /// <remarks>⛔ Нова копія, а не зміна кешованого: кеш профілів спільний для всіх запитів користувача.</remarks>
    public AccessProfile ForAdministrator(IReadOnlySet<int> projectIds, AdminBypassJournal? journal)
        => AdministersAll
            ? Copy(CacheKey, HasDocumentParticipations, projectIds, journal)
            : this;

    /// <summary>
    /// The profile of a «view as» session: exactly the access of this (the subject's) profile, marked as a simulation run
    /// by <paramref name="actorUserId"/>.
    /// </summary>
    /// <param name="cacheKey">Session key; never the subject's key, or the simulation profile would reach the real user.</param>
    /// <param name="actorUserId">Who simulates; stays the author in the audit (D-86).</param>
    /// <remarks>
    /// ⛔ Built through <see cref="Copy"/>, the one place that lists every stored field, so a field added to the profile
    /// cannot be forgotten here (a hand-built copy once dropped <see cref="HasDocumentParticipations"/>, and «view as»
    /// refused documents a real login opened). Guarded by <c>AccessProfileSimulationCopyTests</c>.
    /// </remarks>
    /// <returns>A new profile; this one is not changed.</returns>
    public AccessProfile ForSimulation(string cacheKey, int actorUserId)
        => Copy(cacheKey, HasDocumentParticipations, AdministeredProjectIds, journal: null, simulationActorUserId: actorUserId);

    /// <summary>
    /// The same person for one action whose values come from a source (the refresh from a permit), not from the person: a submitted
    /// sheet takes them (<see cref="SourceMonthRule"/>). Every other right and ban stays.
    /// </summary>
    /// <remarks>⛔ Only for the decision of that action. Never put it into the profile cache or pass it to an edit of cells.</remarks>
    public AccessProfile ForSourceValues()
        => Copy(CacheKey, HasDocumentParticipations, AdministeredProjectIds, BypassJournal, bringsSourceValues: true);

    /// <summary>The same person with the entries by which they work in place of owners today; without entries - this profile.</summary>
    /// <param name="standIns">Entries in force.</param>
    /// <remarks>⛔ A new copy: the cached profile is shared by the requests of the person, and the entries are read for each.</remarks>
    public AccessProfile WithStandIns(IReadOnlyList<StandInRight> standIns)
    {
        ArgumentNullException.ThrowIfNull(standIns);

        return standIns.Count == 0 && StandIns.Count == 0
            ? this
            : Copy(
                CacheKey + string.Concat(standIns.Select(s => string.Create(
                    System.Globalization.CultureInfo.InvariantCulture, $"|in-place:{s.Id}.{s.Version}({s.Owner.CacheKey})"))),
                HasDocumentParticipations, AdministeredProjectIds, BypassJournal, standIns: standIns);
    }

    /// <summary>The same person with own rights alone, without the entries by which they work in place of owners.</summary>
    /// <remarks>To ask whether the person could do the same alone (<see cref="StandInWrites.OwnerInWhosePlaceAsync"/>).</remarks>
    public AccessProfile WithoutStandIns()
        => StandIns.Count == 0
            ? this
            : Copy(CacheKey + "|own-rights", HasDocumentParticipations, AdministeredProjectIds, BypassJournal, standIns: []);

    /// <summary>The same person with the choice of an owner in registries, for one document of that owner.</summary>
    /// <param name="owner">The owner.</param>
    /// <remarks>⛔ Only for choosing entries of registries; every other question goes to the profile itself.</remarks>
    public AccessProfile WithChoiceOf(AccessProfile owner)
        => Copy(CacheKey, HasDocumentParticipations, AdministeredProjectIds, BypassJournal, alsoChoosesAs: owner);

    private AccessProfile Copy(
        string cacheKey,
        bool hasDocumentParticipations,
        IReadOnlySet<int> administered,
        AdminBypassJournal? journal,
        int? simulationActorUserId = null,
        bool? bringsSourceValues = null,
        IReadOnlyList<StandInRight>? standIns = null,
        AccessProfile? alsoChoosesAs = null)
        => new()
        {
            CacheKey = cacheKey,
            UserId = UserId,
            SecurityStamp = SecurityStamp,
            Permissions = Permissions,
            Grants = Grants,
            Denies = DeclaredDenies,
            RoleIds = RoleIds,
            UnscopedRoleIds = UnscopedRoleIds,
            Scoped = DeclaredScoped,
            IsSimulation = IsSimulation || simulationActorUserId is not null,
            IsIntegrationWriter = IsIntegrationWriter,
            BringsSourceValues = bringsSourceValues ?? BringsSourceValues,
            SimulatedForUserId = simulationActorUserId is not null ? UserId : SimulatedForUserId,
            SimulationActorUserId = simulationActorUserId ?? SimulationActorUserId,
            HasDocumentParticipations = hasDocumentParticipations,
            OwnerScopedProjectIds = OwnerScopedProjectIds,
            AdministeredProjectIds = administered,
            BypassJournal = journal,
            StandIns = standIns ?? StandIns,
            _firstStandIns = standIns is null ? _firstStandIns : new(),
            AlsoChoosesAs = alsoChoosesAs ?? AlsoChoosesAs,
        };

    /// <summary>
    /// Той самий профіль БЕЗ ознаки учасника (D-443): межі «лише за ролями» для фільтрів переліку, що діють на
    /// весь проєкт (межа одного документа-надання на інші документи проєкту не поширюється). Work in place of an owner is not a role either.
    /// </summary>
    public AccessProfile WithoutParticipations()
        => !HasDocumentParticipations && StandIns.Count == 0
            ? this
            : Copy(CacheKey + "|roles-only", hasDocumentParticipations: false, AdministeredProjectIds, BypassJournal, standIns: []);

    /// <summary>Проєкти з забороною ролі на сам проєкт (D-443: надання учасника їх не відкриває).</summary>
    public IReadOnlyList<int> DeniedProjectIds()
    {
        var prefix = $"{ResourceKind.Project}:";
        var ids = new SortedSet<int>();
        foreach (var key in Denies.Concat(Scoped.Values.SelectMany(s => s.Denies.Concat(s.Narrowed.SelectMany(l => l.Denies)))))
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(key.AsSpan(prefix.Length), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var id))
            {
                ids.Add(id);
            }
        }

        return [.. ids];
    }

    /// <summary>
    /// Чи заборонено користувачеві проєкт цілком (<c>IsDeny</c> на <c>Project:{id}</c> від будь-якої ролі — без
    /// області, з областю, звуженої). D-443: така заборона перемагає й надання учасника документа.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    public bool DeniesProject(int projectId)
    {
        var key = $"{ResourceKind.Project}:{projectId}";
        return Denies.Contains(key)
               || (Scoped.TryGetValue(projectId, out var scoped)
                   && (scoped.Denies.Contains(key) || scoped.Narrowed.Any(l => l.Denies.Contains(key))));
    }

    /// <summary>
    /// Профіль побудований у сеансі симуляції «очима користувача» (D-96).
    /// Права беруться повністю від <see cref="SimulatedForUserId"/>, але
    /// <b>будь-яка</b> дія запису відхиляється з
    /// <see cref="EditDenyReason.SimulationReadOnly"/>. Клієнт зобов'язаний
    /// показувати банер увесь час, поки прапорець стоїть.
    /// </summary>
    public bool IsSimulation { get; init; }

    /// <summary>
    /// Профіль технічного автора задачі інтеграції: пише значення збору в
    /// будь-який проєкт БЕЗ грантів, але в межах усіх заборон (<see cref="EditRules"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Ставиться ЛИШЕ поверх кешованого профілю, у мить побудови, з
    /// контексту виконання (<c>ICurrentUser.IsIntegrationJob</c>) — ніколи не
    /// кладеться в кеш профілів за <c>userId</c>. Інакше хто перший зігрів би
    /// кеш (HTTP чи задача), той і визначив би права іншого.
    ///
    /// ⚠ Не дає ні функціональних прав (<see cref="Permissions"/> порожні), ні
    /// подання, затвердження чи повернення в роботу: інтеграція лише ПИШЕ
    /// значення, відповідальність за звіт лишається на людині.
    /// </remarks>
    public bool IsIntegrationWriter { get; init; }

    /// <summary>The action writes values of a source on behalf of a person (<see cref="ForSourceValues"/>).</summary>
    public bool BringsSourceValues { get; init; }

    /// <summary>Чиїми очима; <c>null</c> поза симуляцією.</summary>
    public int? SimulatedForUserId { get; init; }

    /// <summary>Хто симулює. Автор в аудиті — саме він, не суб'єкт.</summary>
    public int? SimulationActorUserId { get; init; }

    /// <summary>
    /// Чи має користувач функціональне право БЕЗ огляду на проєкт — лише з
    /// ролей без області дії.
    /// </summary>
    /// <remarks>
    /// ⛔ Для проєктного права (усе, чого немає в
    /// <see cref="Domain.Entities.Security.PermissionScopes.Global"/>) там, де
    /// проєкт відомий, — <see cref="Has(string, int)"/>. Сторож
    /// <c>ProjectPermissionCheckTests</c> (IL) тримає це правило.
    /// </remarks>
    public bool Has(string permissionCode) => Permissions.Contains(permissionCode);

    /// <summary>
    /// Чи має користувач функціональне право в проєкті (ФВ-6.14): з ролей
    /// без області — скрізь, з ролей з областю — лише в її проєктах.
    /// </summary>
    /// <param name="permissionCode">Код права.</param>
    /// <param name="projectId">Проєкт, у якому діє перевірка.</param>
    /// <remarks>
    /// ⚠ Роль, звужена аркушами чи періодами (D-214), дає тут лише права рівня
    /// документа (<see cref="Domain.Entities.Security.PermissionScopes.Narrowable"/>)
    /// — інших у її шарі немає, їх відсіяно при побудові профілю.
    /// </remarks>
    public bool Has(string permissionCode, int projectId)
        => Permissions.Contains(permissionCode)
           || (Scoped.TryGetValue(projectId, out var scoped)
               && (scoped.Permissions.Contains(permissionCode)
                   || scoped.Narrowed.Any(l => l.Permissions.Contains(permissionCode))));

    /// <summary>
    /// Чи є право бодай у якомусь проєкті — вхідна перевірка ПЕРЕЛІКІВ через
    /// проєкти.
    /// </summary>
    /// <param name="permissionCode">Код права.</param>
    /// <remarks>
    /// ⛔ Лише як вхід: далі кожен елемент переліку фільтрується через
    /// <see cref="Has(string, int)"/>. Сама по собі дала б оператору проєкту A
    /// бачити B. Сторож вимагає реєструвати кожне використання.
    /// </remarks>
    /// <remarks>
    /// ✎ D-443: учасник документа (<see cref="HasDocumentParticipations"/>) має вхід і в права, які надання дає
    /// в його документі (<see cref="DocumentParticipation.ImpliedPermissions"/>, <c>Document.View</c>): далі
    /// кожен документ перевіряється окремо (<c>DocumentVisibility.RequireVisibleAsync</c>).
    /// </remarks>
    public bool HasInAnyProject(string permissionCode)
        => Permissions.Contains(permissionCode)
           || Scoped.Values.Any(s => s.Permissions.Contains(permissionCode)
                                     || s.Narrowed.Any(l => l.Permissions.Contains(permissionCode)))
           || ((HasDocumentParticipations || StandIns.Count > 0) && DocumentParticipation.ImpliedPermissions.Contains(permissionCode));

    /// <summary>Ефективний рівень гранта на ресурс з урахуванням заборон.</summary>
    public GrantLevel LevelFor(ResourceKind kind, int resourceId)
    {
        // ✎ AC-44/AC-45: адміністратор усього — Manage у будь-якому проєкті й без гранта; знята заборона лишає слід.
        if (kind == ResourceKind.Project && AdministersAll)
        {
            NoteBypassedDeny(resourceId, [$"{kind}:{resourceId}"]);
            return GrantLevel.Manage;
        }

        var key = $"{kind}:{resourceId}";
        return Resolve(Denies.Contains(key), Grants.TryGetValue(key, out var level) ? level : null);
    }

    /// <summary>
    /// Єдине місце, де живе правило «заборона виграє на будь-якому рівні
    /// (ФВ-6.6), інакше — грант, інакше — <see cref="GrantLevel.None"/>».
    /// </summary>
    /// <remarks>
    /// І <see cref="LevelFor"/> над доменною формою (<see cref="Grants"/>/
    /// <see cref="Denies"/>), і клієнтська проєкція
    /// <see cref="GetCurrentUserHandler.LevelForProject"/> над
    /// серіалізованим у рядки <c>CurrentUserView</c> викликають саме цей
    /// метод. До <c>Q-188</c> це були дві незалежні реалізації одного
    /// правила над різними формами тих самих даних — правка порядку
    /// перевірки чи формату ключа в одній не гарантовано потрапляла б у
    /// другу (той самий клас дефекту, що вже стався з <c>DenyReason</c> на
    /// клієнті до <c>A7-02</c>). Кожен виклик відповідає лише за побудову
    /// ключа й пошук у своїй формі даних; саме рішення — тут і тільки тут.
    /// </remarks>
    internal static GrantLevel Resolve(bool isDenied, GrantLevel? grant)
        => isDenied ? GrantLevel.None : grant ?? GrantLevel.None;
}

/// <summary>Що ролі з областю дії дають в одному проєкті (ФВ-6.14).</summary>
/// <param name="Grants">Гранти на аркуш/таблицю/колонку: ключ <c>"{ResourceKind}:{ResourceId}"</c>.</param>
/// <param name="Denies">Заборони на аркуш/таблицю/колонку.</param>
/// <param name="RoleIds">Ролі, чинні в проєкті: без області плюс ті, чия область його містить.</param>
/// <param name="Permissions">
/// Проєктні функціональні права ролей з областю, що містить цей проєкт;
/// глобальні (<see cref="Domain.Entities.Security.PermissionScopes.Global"/>) сюди не потрапляють.
/// </param>
public sealed record ScopedProjectAccess(
    IReadOnlyDictionary<string, GrantLevel> Grants,
    IReadOnlySet<string> Denies,
    IReadOnlySet<int> RoleIds,
    IReadOnlySet<string> Permissions)
{
    /// <summary>
    /// Шари ролей, чия область у цьому проєкті звужена ще й аркушами чи
    /// періодами (D-214) — окремо на кожне призначення.
    /// </summary>
    /// <remarks>
    /// ⛔ Окремо, а не злиті з полями вище: шар діє лише там, де його аркуш і
    /// період (<see cref="NarrowedAccess.AppliesTo"/>). Злиття зробило б грант
    /// ролі «лише аркуш F1» грантом на весь проєкт.
    /// </remarks>
    public IReadOnlyList<NarrowedAccess> Narrowed { get; init; } = [];

    /// <summary>
    /// P48: серед ролей без звуження, призначених на цей проєкт, є роль із <c>Registry.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>Registry.View</c> — у <see cref="Domain.Entities.Security.PermissionScopes.Global"/>, тож у
    /// <see cref="Permissions"/> не потрапляє і <c>Has(code, projectId)</c> його не бачить. Окремий прапорець лише для
    /// ВИБОРУ запису Lookup у документі проєкту (шапка, комірка, книга): оператор, призначений на проєкт, обирає записи
    /// довідників; перегляд довідників, пікер і адміністрування прапорець НЕ відкриває.
    /// </remarks>
    public bool RegistryView { get; init; }

    /// <summary>
    /// P50 (Аудит-2 W14g): ЗАБОРОНИ на довідники (<c>RegistryDefId</c>), видані ролям без звуження, призначеним на цей
    /// проєкт. Діють лише в документах цього проєкту й перебивають <see cref="RegistryView"/>, глобальний View і гранти.
    /// </summary>
    public IReadOnlySet<int> RegistryDenies { get; init; } = new HashSet<int>();

    /// <summary>
    /// P50: ресурсні гранти на довідники (<c>RegistryDefId</c> -> рівень) ролей без звуження, призначених на цей проєкт;
    /// дають право ЧИТАТИ (вибирати запис) довідник у документах цього проєкту. Заборона з
    /// <see cref="RegistryDenies"/> сильніша.
    /// </summary>
    public IReadOnlyDictionary<int, GrantLevel> RegistryGrants { get; init; } = new Dictionary<int, GrantLevel>();

    /// <summary>✎ AC-45: та сама область без жодної заборони (адміністратор усього).</summary>
    public ScopedProjectAccess WithoutDenies()
        => this with
        {
            Denies = new HashSet<string>(StringComparer.Ordinal),
            RegistryDenies = new HashSet<int>(),
            Narrowed = [.. Narrowed.Select(l => l with { Denies = new HashSet<string>(StringComparer.Ordinal) })],
        };
}

/// <summary>Що дає одне призначення ролі, звужене аркушами чи періодами (D-214), в одному проєкті.</summary>
/// <param name="SheetCodes">Коди аркушів; <c>null</c> — усі аркуші.</param>
/// <param name="PeriodFrom">Перший період, включно; <c>null</c> — відкрито.</param>
/// <param name="PeriodTo">Останній період, включно; <c>null</c> — відкрито.</param>
/// <param name="Grants">Гранти ролі на будь-який рівень, включно з проєктом: ключ <c>"{ResourceKind}:{ResourceId}"</c>.</param>
/// <param name="Denies">Заборони ролі.</param>
/// <param name="RoleIds">Роль (ролі) шару.</param>
/// <param name="Permissions">Лише права рівня документа (<see cref="Domain.Entities.Security.PermissionScopes.Narrowable"/>).</param>
public sealed record NarrowedAccess(
    IReadOnlySet<string>? SheetCodes,
    PeriodKey? PeriodFrom,
    PeriodKey? PeriodTo,
    IReadOnlyDictionary<string, GrantLevel> Grants,
    IReadOnlySet<string> Denies,
    IReadOnlySet<int> RoleIds,
    IReadOnlySet<string> Permissions)
{
    /// <summary>Чи діє шар на аркуші в періоді.</summary>
    /// <param name="sheetCode">Код аркуша; <c>null</c> — невідомий.</param>
    /// <param name="period">Період; <c>null</c> — невідомий.</param>
    /// <remarks>
    /// ⛔ Невідомий вимір при звуженні за ним — шар НЕ діє (закрито за
    /// замовчуванням): рішення без аркуша чи періоду не може знати, що воно в
    /// межах області.
    /// </remarks>
    public bool AppliesTo(string? sheetCode, PeriodKey? period)
        => (SheetCodes is null || (sheetCode is not null && SheetCodes.Contains(sheetCode)))
           && CoversPeriod(period);

    /// <summary>Чи входить період у проміжок шару; без проміжку — завжди, невідомий період — ні.</summary>
    /// <param name="period">Період.</param>
    public bool CoversPeriod(PeriodKey? period)
        => (PeriodFrom is null && PeriodTo is null)
           || (period is { } p
               && (PeriodFrom is not { } from || p.Value >= from.Value)
               && (PeriodTo is not { } to || p.Value <= to.Value));

    /// <summary>
    /// ✎ P-1201-LIMITS: те саме для КОЛОНКИ: у місячному проєкті колонка місяця <c>m</c> належить періоду <c>m</c> свого року,
    /// тож у річному документі шар «листопад» відкриває лише колонку листопада — і лише коли й сам період рішення в області.
    /// </summary>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <param name="period">Період рішення.</param>
    /// <param name="columnMonth">Місяць місячної колонки; <c>null</c> — колонка не місячна.</param>
    public bool AppliesToColumn(string? sheetCode, PeriodKey? period, byte? columnMonth)
        => AppliesTo(sheetCode, period)
           && (columnMonth is not { } month
               || !MonthsArePeriods
               || period is not { } p
               || CoversPeriod(new PeriodKey((p.Year * 100) + month)));

    /// <summary>
    /// ✎ P-1201-LIMITS: шар дала роль заступника чи супервізора — <c>Document.ViewAll</c> разом із <c>Document.ApproveAny</c> або
    /// <c>Document.ActAsDeputy</c> в ОДНІЙ ролі. Діє лише в проєкті режиму власника (<see cref="AccessProfile.HasDocumentRoleScopeIn"/>).
    /// </summary>
    public bool IsDocumentRole => ApprovesAny || ActsAsDeputy;

    /// <summary>Роль шару погоджує документи будь-якого власника (у своїй області).</summary>
    public bool ApprovesAny { get; init; }

    /// <summary>Роль шару заступає власника (у своїй області).</summary>
    public bool ActsAsDeputy { get; init; }

    /// <summary>Календар проєкту місячний: номер періоду дорівнює місяцю колонки.</summary>
    public bool MonthsArePeriods { get; init; }
}
