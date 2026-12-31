using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Projects;

/// <summary>Проєкт у переліку.</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код.</param>
/// <param name="Status">Стан проєкту.</param>
/// <param name="TimeZoneId">Пояс майданчика — ідентифікатор IANA (`Asia/Atyrau`).</param>
/// <param name="PeriodKind">Періодичність.</param>
/// <param name="CurrentPeriodId">Поточний період — підказка UI, не правило доступу (D-77).</param>
/// <param name="PeriodCount">Скільки періодів у календарі.</param>
/// <param name="DocumentCount">
/// ✎ UAT 08.11 (P2 живого проходу): скільки документів у проєкті — діалог «Recalculate the whole project?» називає
/// область числом («92 documents»), а не «Every document of every period». Перерахунок проєкту однаково йде по всіх
/// документах проєкту, тож число — та сама область, яку запускає людина з цим проєктом у переліку.
/// ✎ P-1129-ACCESS: читачеві, що в режимі власника бачить лише власні документи, — кількість ВЛАСНИХ.
/// </param>
/// <param name="DocumentAccessMode">✎ P-1129-ACCESS: режим доступу до документів проєкту.</param>
/// <param name="PurgeIncomplete">
/// ✎ b29 AC-5: видалення проєкту порціями обірвалось — видалено N з M документів; <c>null</c> — ні. Проєкт у переліку
/// позначається «видалення не завершено», дія «Продовжити видалення» — та сама, що й «Видалити з усіма даними».
/// </param>
public sealed record ProjectSummary(
    int Id,
    string Code,
    ProjectStatus Status,
    string TimeZoneId,
    PeriodKind PeriodKind,
    int? CurrentPeriodId,
    int PeriodCount,
    int DocumentCount = 0,
    DocumentAccessMode DocumentAccessMode = DocumentAccessMode.Legacy,
    ProjectPurgeProgress? PurgeIncomplete = null)
{
    /// <summary>✎ project-window (етап 2, рішення 24-A): власник проєкту; <c>null</c> — не призначено.</summary>
    public int? OwnerUserId { get; init; }

    /// <summary>✎ project-window (етап 2): ім'я власника для показу.</summary>
    public string? OwnerDisplayName { get; init; }

    /// <summary>✎ project-window (етап 2): власне зміщення вікна; <c>null</c> — «як у системі».</summary>
    public int? WindowOffsetDays { get; init; }

    /// <summary>✎ project-window (етап 2): звідки чинне зміщення.</summary>
    public ProjectWindowSource WindowOffsetSource { get; init; }

    /// <summary>✎ project-window (етап 2): чинне зміщення вікна, днів.</summary>
    public int EffectiveWindowOffsetDays { get; init; }

    /// <summary>✎ project-window (етап 2): кінець вікна проєкту (виключно), UTC.</summary>
    public DateTime WindowEndsAtUtc { get; init; }

    /// <summary>✎ project-window (етап 4): правила потоків PI на проєкті (<c>Legacy</c> — як доти, <c>Enforced</c> — суворі).</summary>
    public StreamEnforcement StreamEnforcement { get; init; }
}

/// <summary>Перелік проєктів. Право <c>Document.View</c> або <c>Report.ViewRegulatory</c>.</summary>
/// <remarks>
/// ⛔ FP-1 (прохід «від першого обличчя» 2026-10-11, P1). Перелік читав лише
/// <c>Document.View</c>, а вбудована роль <c>ReportViewer</c> («для регулятора»)
/// має <c>Report.ViewRegulatory</c>, <c>Report.ViewSnapshot</c> і <c>Report.Export</c> — без
/// <c>Document.View</c>. Екран зрізів (<c>/admin/snapshots</c>) бере перелік проєктів для
/// вибору, і роль, створена саме для читання зрізів, отримувала на ньому 403 на
/// <c>GET /projects</c> разом із «зрізів ще немає». Тепер перелік віддається і за правом
/// переглядача звітів — з тим самим фільтром за грантами: проєкти без гранта Read не
/// видно, а право перевіряється в самому проєкті (ФВ-6.14), так що роль з областю {A} бачить A.
/// </remarks>
public sealed class ListProjectsHandler(
    IProjectStore projects, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Право перегляду.</summary>
    public const string Permission = "Document.View";

    /// <summary>
    /// Друге право, за яким перелік теж віддається: екран регуляторних зрізів без
    /// переліку проєктів порожній (FP-1).
    /// </summary>
    public const string ReportPermission = "Report.ViewRegulatory";

    /// <summary>Повертає сторінку проєктів, видимих користувачу.</summary>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<PagedResult<ProjectSummary>> HandleAsync(CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        if (!profile.HasInAnyProject(Permission) && !profile.HasInAnyProject(ReportPermission))
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Permission {Permission} required.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.permission",
                    ["permission"] = Permission,
                });
        }

        // ⛔ Родина REQ, а не CELL. Саме цей рядок і назвав дефект (`P-25`,
        // рядок 1): хибний `limit` у переліку ПРОЄКТІВ приходив клієнтові як
        // помилка валідації комірки документа — екрана, до якого користувач
        // ще навіть не дійшов.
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

        // ⛔ Фільтр за грантами — У ЗАПИТІ, не після сторінки (UX-прохід
        // 2026-09-24). До цього `ListAsync` брав N перших проєктів БАЗИ, а
        // грант перевірявся вже над ними: користувач із грантом лише на
        // (N+1)-й проєкт бачив порожній перелік і курсор «є ще», тобто екран
        // «немає проєктів» при наявному доступі. Гранти вже розгорнуті в
        // профілі, тож множина id береться звідти, а не другим походом у базу.
        // Перелік проєктів без доступу — розвідка структури підприємства,
        // тому фільтр обов'язковий.
        var visibleIds = profile.Grants.Keys
            .Select(ProjectIdOf)
            .OfType<int>()
            .Where(id => profile.LevelFor(ResourceKind.Project, id) >= GrantLevel.Read)

            // ✎ P-1129-ACCESS (3c, B1): носій Document.ViewAll бачить проєкт режиму власника і без гранта. Legacy — порожньо.
            .Union(profile.ProjectsSeenWithoutGrant())

            // ✎ P-1201-LIMITS: і проєкт, документи якого відкриває звужена роль заступника чи супервізора.
            .Union(profile.ProjectsSeenWithinScope())

            // ⛔ ФВ-6.14: і право перегляду — в самому проєкті (оператор
            // з областю «A» бачить у переліку лише A).
            // ⛔ FP-1: або право перегляду документів, або право переглядача звітів — теж у
            // самому проєкті, не глобально.
            .Where(id => PermissionCheck.IsGrantedIn(profile, Permission, id)
                         || PermissionCheck.IsGrantedIn(profile, ReportPermission, id))
            .ToList();

        var ownOnly = visibleIds
            .Where(id => profile.SeesOnlyOwnDocumentsIn(id) || (profile.HasDocumentRoleScopeIn(id) && !profile.SeesDocumentsOf(id)))
            .ToList();
        return ownOnly.Count == 0
            ? await projects.ListAsync(page, visibleIds, ct).ConfigureAwait(false)
            : profile.StandIns.Count == 0
            ? await projects.ListAsync(page, visibleIds, ownOnly, userId, ct).ConfigureAwait(false)
            : await projects.ListAsync(
                    page, visibleIds, ownOnly, userId,
                    [.. (await access.StandInDocumentsAsync(profile, ct).ConfigureAwait(false)).Keys], ct)
                .ConfigureAwait(false);
    }

    /// <summary>Id проєкту з ключа гранта <c>"Project:{id}"</c>; інший ресурс — <c>null</c>.</summary>
    private static int? ProjectIdOf(string grantKey)
    {
        const string prefix = nameof(ResourceKind.Project) + ":";

        return grantKey.StartsWith(prefix, StringComparison.Ordinal)
               && int.TryParse(grantKey.AsSpan(prefix.Length), System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : null;
    }
}

/// <summary>
/// Політики періодів для вибору при створенні проєкту. Право <c>Project.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ Обробник з'явився через <c>A7-56</c>: форма створення проєкту не мала з
/// чого вибирати політику, тому надсилала запит без неї, а сервер відхиляв
/// його з <c>ECR-PRD-0422</c>. Тобто перший крок роботи із системою — створити
/// проєкт — не працював із інтерфейсу взагалі.
/// </remarks>
public sealed class ListPeriodPoliciesHandler(
    IPeriodStore periods, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Право керування проєктами: політика потрібна лише при створенні.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Повертає всі політики.</summary>
    /// <param name="ct">Токен скасування.</param>
    public async Task<IReadOnlyList<PeriodPolicyDto>> HandleAsync(CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var all = await periods.ListPoliciesAsync(ct).ConfigureAwait(false);

        return [.. all.Select(p => new PeriodPolicyDto(
            p.Id, p.Code, p.OpenOffsetDays, p.GraceOffsetDays, p.HardCloseOffsetDays, p.YearGraceOffsetDays))];
    }
}

/// <summary>Політика зсувів періодів.</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код політики.</param>
/// <param name="OpenOffsetDays">Через скільки днів після початку періоду він відкривається.</param>
/// <param name="GraceOffsetDays">Скільки днів після кінця періоду діє пільговий строк.</param>
/// <param name="HardCloseOffsetDays">Через скільки днів період закривається остаточно.</param>
/// <param name="YearGraceOffsetDays">Пільговий строк на рік.</param>
public sealed record PeriodPolicyDto(
    int Id,
    string Code,
    int OpenOffsetDays,
    int GraceOffsetDays,
    int HardCloseOffsetDays,
    int YearGraceOffsetDays);

/// <summary>
/// Створення політики періодів (T6/#37). Право <c>Project.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ До цього CRUD не було: єдиний спосіб завести політику — сідинг або рука
/// DBA. Річний пільговий строк <c>Project.cs:33</c> стояв літералом
/// <c>45</c> НЕЗАЛЕЖНО від політики саме тому — політику неможливо було
/// налаштувати інакше, ніж редагуючи `09-seed.sql` і перерозгортаючи базу.
/// </remarks>
public sealed class CreatePeriodPolicyHandler(
    IPeriodStore periods, IAccessDecisionService access, ICurrentUser currentUser, IUnitOfWork uow)
{
    /// <summary>Право керування проєктами.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Створює політику.</summary>
    /// <param name="code">Код політики; має бути унікальним.</param>
    /// <param name="openOffsetDays">Коли період відкривається від початку.</param>
    /// <param name="graceOffsetDays">Пільговий строк після кінця періоду.</param>
    /// <param name="hardCloseOffsetDays">Коли період закривається остаточно.</param>
    /// <param name="yearGraceOffsetDays">Пільговий строк після кінця року.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">Код зайнятий (<c>ECR-PRD-4091</c>).</exception>
    /// <exception cref="DomainException">
    /// <c>ECR-PRD-4225</c> — пільговий строк довший за жорстке закриття, або
    /// річний пільговий строк від'ємний.
    /// </exception>
    public async Task<PeriodPolicyDto> HandleAsync(
        string code, int openOffsetDays, int graceOffsetDays, int hardCloseOffsetDays,
        int yearGraceOffsetDays, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var ecrCode = EcrCode.Create(code);

        // ⚠ Перевірка ТУТ, а не покладання на `UQ_PeriodPolicy`: без неї
        // помилка друкарки в коді доїжджала б `500`-кою без пояснення поля —
        // той самий клас дефекту, що й `ECR-USR-0409`/`ECR-RPT-4091`.
        // Політик — одиниці (`ListPoliciesAsync` не має межі сторінки саме
        // тому), тож другий похід у базу не потрібен.
        var existing = await periods.ListPoliciesAsync(ct).ConfigureAwait(false);
        if (existing.Any(p => string.Equals(p.Code, ecrCode.Value, StringComparison.Ordinal)))
        {
            throw new BusinessRuleException(
                ErrorCodes.PeriodPolicyDuplicate,
                $"Політика з кодом «{ecrCode.Value}» уже існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-4091.code",
                    ["code"] = ecrCode.Value,
                });
        }

        PeriodPolicy.EnsureOffsetsInRange(openOffsetDays, graceOffsetDays, hardCloseOffsetDays, yearGraceOffsetDays);

        var policy = new PeriodPolicy(
            ecrCode, openOffsetDays, graceOffsetDays, hardCloseOffsetDays, yearGraceOffsetDays);

        periods.AddPolicy(policy);
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        return PeriodPolicyMapping.ToDto(policy);
    }
}

/// <summary>
/// Зміна offsets наявної політики періодів (T6/#37). Право <c>Project.Manage</c>
/// і грант <c>Manage</c> у КОЖНОМУ проєкті, що її використовує (S19).
/// </summary>
/// <remarks>
/// ⚠ Проєкти, які вже посилаються на цю політику, не перераховують межі
/// автоматично: наступний ідемпотентний виклик <c>GET …/periods</c>
/// (<c>BuildPeriodCalendarHandler</c>) підхопить нові offsets сам.
///
/// ⛔ S19 (аудит безпеки). Політика СПІЛЬНА: її зсуви діють на межі періодів
/// усіх проєктів, що на неї посилаються. Доти вистачало глобального
/// <c>Project.Manage</c> — власник одного проєкту зсував відкриття й закриття
/// періодів чужих, і в журналі не лишалося нічого. Тепер: право й грант
/// <c>Manage</c> на кожен такий проєкт; політика без жодного проєкту —
/// глобальне <c>Project.Manage</c>, як і її створення. Зміна й запис
/// <c>StructureChange</c> (старі й нові зсуви) — одна транзакція.
/// </remarks>
public sealed class UpdatePeriodPolicyHandler(
    IPeriodStore periods,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IMaterializationScheduler? materialization = null,
    IOpenedPeriodRecalculation? openedRecalculation = null,
    // ✎ project-window (етап 2): системне типове зміщення вікна й резолвер; `null` (тести) — 45 і вбудований.
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    // integ-recalc-self-heal (A2): the opened-period recalculation as intents in the policy change's transaction.
    IRecalcOutbox? recalcOutbox = null)
{
    /// <summary>Право керування проєктами.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Тип сутності в <c>aud.StructureChange</c>.</summary>
    public const string AuditEntityType = "PeriodPolicy";

    /// <summary>Причина переходів стану в журналі (UAT 08.11, сценарій e).</summary>
    public const string StateCatchUpReason = "Period policy offsets changed";

    /// <summary>Змінює offsets політики.</summary>
    /// <param name="id">Політика.</param>
    /// <param name="openOffsetDays">Коли період відкривається від початку.</param>
    /// <param name="graceOffsetDays">Пільговий строк після кінця періоду.</param>
    /// <param name="hardCloseOffsetDays">Коли період закривається остаточно.</param>
    /// <param name="yearGraceOffsetDays">Пільговий строк після кінця року.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Політики немає (<c>ECR-PRD-0422</c>).</exception>
    /// <exception cref="AccessDeniedException">
    /// <c>ECR-AUTH-0403</c> — немає права чи гранта <c>Manage</c> бодай на один
    /// проєкт політики (<c>periodPolicyShared</c>, лише кількість таких проєктів —
    /// без id, щоб не розповідати про невидимі).
    /// </exception>
    /// <exception cref="DomainException">
    /// <c>ECR-PRD-4225</c> — пільговий строк довший за жорстке закриття, або
    /// річний пільговий строк від'ємний.
    /// </exception>
    public async Task<PeriodPolicyDto> HandleAsync(
        int id, int openOffsetDays, int graceOffsetDays, int hardCloseOffsetDays,
        int yearGraceOffsetDays, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot change the period policy.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        PeriodPolicyDto? result = null;
        var toMaterialize = new Dictionary<int, IReadOnlyList<int>>();
        var toRecalculate = new Dictionary<int, IReadOnlyList<int>>();
        var openedIntents = new Dictionary<int, RecalcIntentRef>();

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⚠ Стратегія повторів може виконати замикання вдруге — перелік збирається заново.
            toMaterialize.Clear();
            toRecalculate.Clear();

            var policy = await periods.GetPolicyAsync(id, innerCt).ConfigureAwait(false);
            var projectIds = await periods.ListProjectIdsUsingPolicyAsync(id, innerCt).ConfigureAwait(false);

            // ⚠ Перевірки — саме тут, у тілі `HandleAsync`, а не в окремому
            // методі: сторож `ProjectPermissionCheckTests` (IL) парує вхід «хоч у
            // якомусь проєкті» з перевіркою в проєкті В ТОМУ САМОМУ методі.
            if (projectIds.Count == 0)
            {
                // Політика ні на що не діє — як і її створення, це дія поза
                // будь-яким проєктом (`GlobalUseOfProjectCode`).
                if (!PermissionCheck.IsGranted(profile, Permission))
                {
                    throw new AccessDeniedException(
                        "ECR-AUTH-0403", $"Permission {Permission} required.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-AUTH-0403.permission",
                            ["permission"] = Permission,
                        });
                }
            }
            else
            {
                var unmanaged = projectIds.Count(pid =>
                    !PermissionCheck.IsGrantedIn(profile, Permission, pid)
                    || profile.LevelFor(ResourceKind.Project, pid) < GrantLevel.Manage);

                if (unmanaged > 0)
                {
                    // ⚠ Лише КІЛЬКІСТЬ, без id: серед них можуть бути проєкти,
                    // яких людина не бачить (S17 — їхнє існування не розкривається).
                    throw new AccessDeniedException(
                        "ECR-AUTH-0403",
                        $"Політику використовують проєкти ({unmanaged}), якими ви не керуєте.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-AUTH-0403.periodPolicyShared",
                            ["projectCount"] = unmanaged.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        });
                }
            }

            var before = PeriodPolicyMapping.ToDto(policy);
            PeriodPolicy.EnsureOffsetsInRange(openOffsetDays, graceOffsetDays, hardCloseOffsetDays, yearGraceOffsetDays);
            policy.UpdateOffsets(openOffsetDays, graceOffsetDays, hardCloseOffsetDays, yearGraceOffsetDays);
            var after = PeriodPolicyMapping.ToDto(policy);

            // ⛔ ФВ-1.6: збережені `Computed*At` наявних періодів перераховуються В ТІЙ САМІЙ
            // транзакції — раніше вони мінялися лише при перебудові календаря, і новий зсув
            // «діяв» лише на майбутні періоди. Закриті не чіпаємо (`PeriodBoundaryRefresh`).
            foreach (var projectId in projectIds)
            {
                var project = await periods.FindProjectAsync(projectId, innerCt).ConfigureAwait(false);
                if (project is null)
                {
                    continue;
                }

                // ⛔ R9-F3 / F3-03: з поточним моментом — перевідкритий і ефективно закритий
                // період нових меж не отримує (зміна політики не відкриває закрите).
                Periods.PeriodBoundaryRefresh.Apply(
                    project.Periods, policy,
                    Domain.ValueObjects.SiteTimeZone.Create(project.TimeZoneId).ToTimeZoneInfo(),
                    clock.UtcNow);

                // ⛔ UAT 08.11 (e): «кнопки реопен немає». Нові межі — і стан ОДРАЗУ за ними (той самий шлях, що
                // F-08 в архівації), з аудитом кожного переходу; раніше `Open` лишався до прогону задачі станів.
                var advanced = await Periods.PeriodStateCatchUp
                    .ApplyAsync(
                        project, clock.UtcNow, audit, userId, StateCatchUpReason, currentUser.CorrelationId, innerCt,
                        windowDefaults, windowResolver)
                    .ConfigureAwait(false);

                if (Periods.PeriodStateCatchUp.ToMaterialize(advanced) is { Count: > 0 } keys)
                {
                    toMaterialize[projectId] = keys;
                }

                // ✎ D-575: місяць, який нова політика відкрила, досі не мав обчислених формул.
                if (Periods.PeriodStateCatchUp.ToRecalculate(advanced) is { Count: > 0 } opened)
                {
                    toRecalculate[projectId] = opened;
                }
            }

            // ⛔ Журнал — у тій самій транзакції, що й зміна: збій збереження не
            // лишає запису про зміну, якої не сталося, і навпаки.
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    clock.UtcNow,

                    // ⚠ Нуль, як і для інших сутностей поза шаблоном: політика
                    // спільна для проєктів різних версій.
                    TemplateVersionId: 0,
                    EntityType: AuditEntityType,
                    EntityId: policy.Id,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: "UpdateOffsets",
                    OldJson: OffsetsJson(before, projectIds),
                    NewJson: OffsetsJson(after, projectIds),
                    ChangeReason: null,
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // integ-recalc-self-heal (A2): one intent per project, committed with the policy change.
            openedIntents.Clear();
            foreach (var (projectId, keys) in toRecalculate)
            {
                if (await recalcOutbox
                        .TryAddAsync(openedRecalculation is null ? null : Calculations.RecalcIntents.ForOpenedPeriods(projectId, keys), innerCt)
                        .ConfigureAwait(false) is { } intent)
                {
                    openedIntents[projectId] = intent;
                }
            }

            result = after;
        }, ct).ConfigureAwait(false);

        // ⚠ Після коміту, як в активації: відкритий політикою період отримує матеріалізацію зібраних точок.
        if (materialization is not null)
        {
            foreach (var (projectId, keys) in toMaterialize)
            {
                await materialization.EnqueueAfterTransitionAsync(projectId, keys, ct).ConfigureAwait(false);
            }
        }

        // ✎ D-575: після коміту — перерахунок документів відкритих політикою періодів (збій постановки не валить запит).
        if (openedRecalculation is not null)
        {
            foreach (var (projectId, keys) in toRecalculate)
            {
                await recalcOutbox
                    .AfterCommitAsync(
                        openedIntents.TryGetValue(projectId, out var intent) ? intent : null,
                        () => openedRecalculation.RequestAsync(projectId, keys, ct),
                        ct)
                    .ConfigureAwait(false);
            }
        }

        return result!;
    }

    private static string OffsetsJson(PeriodPolicyDto dto, IReadOnlyList<int> projectIds)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            openOffsetDays = dto.OpenOffsetDays,
            graceOffsetDays = dto.GraceOffsetDays,
            hardCloseOffsetDays = dto.HardCloseOffsetDays,
            yearGraceOffsetDays = dto.YearGraceOffsetDays,
            projectIds,
        });
}

/// <summary>Спільне перетворення сутності в DTO для обох обробників CRUD політик.</summary>
internal static class PeriodPolicyMapping
{
    public static PeriodPolicyDto ToDto(PeriodPolicy policy) => new(
        policy.Id, policy.Code, policy.OpenOffsetDays, policy.GraceOffsetDays,
        policy.HardCloseOffsetDays, policy.YearGraceOffsetDays);
}

/// <summary>Створення проєкту. Право <c>Project.Manage</c>.</summary>
public sealed class CreateProjectHandler(
    IPeriodStore periods,
    IAccessDecisionService access,
    IUserStore users,
    IAuditWriter audit,
    IUnitOfWork uow,
    ICurrentUser currentUser,
    IClock clock,

    // D-474 (4): розкладка версії шаблону. `null` (прямий конструктор у тестах) — перевірки розкладки немає.
    IRepository<Domain.Entities.Configuration.TemplateVersion, int>? templateVersions = null,

    // ✎ B74 P3 (D-576): шаблон кожної додаткової версії (архівований шаблон не приєднується). `null` — без перевірки.
    ITemplateVersionStore? templateStore = null,

    // ✎ project-window (етап 7, §10.6 п. 1): рік, уже перенесений в архів, — відмова. `null` — без перевірки.
    IArchivedYearCheck? archivedYears = null)
{
    /// <summary>Право керування проєктами.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Створює проєкт на звітний рік.</summary>
    /// <param name="code">Код проєкту.</param>
    /// <param name="name">Назва мовами каталогу.</param>
    /// <param name="timeZoneId">Пояс майданчика — ідентифікатор IANA (<c>Asia/Atyrau</c>).</param>
    /// <param name="periodKind">Періодичність.</param>
    /// <param name="year">Звітний рік; <c>null</c> — поточний **у поясі майданчика**.</param>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="periodPolicyId">Політика періодів.</param>
    /// <param name="customPeriodCount">
    /// Кількість періодів для <see cref="PeriodKind.Custom"/> (T6/#36);
    /// ігнорується для решти періодичностей.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="additionalTemplateVersionIds">
    /// ✎ B74 P3 (D-576): версії ІНШИХ шаблонів, які проєкт отримує з першого дня (проєкт «рік · об'єкт» з кількома
    /// шаблонами); основний шаблон — <paramref name="templateVersionId"/>. Два однакові шаблони —
    /// <c>422 ECR-TMPL-0422 duplicateTemplate</c>.
    /// </param>
    /// <param name="documentAccessMode">
    /// ✎ AC-35: режим доступу до документів; <c>null</c> — <see cref="DocumentAccessMode.OwnerScoped"/> (новий проєкт не
    /// починається з «роль відкриває всі документи»). Явний <c>Legacy</c> потребує <c>Security.ManageRoles</c>.
    /// </param>
    /// <param name="windowOffsetDays">
    /// ✎ project-window (етап 2): власне зміщення вікна проєкту; <c>null</c> — «як у системі»: проєкт успадковує
    /// системне типове <c>Projects.WindowOffsetDays</c> (рішення 13.12; число політики на вікно не впливає).
    /// </param>
    /// <param name="excludeFromSources">
    /// ✎ no-hardcode-templates PR6: документи проєкту не є джерелом даних для інших шаблонів (проєкт золотих тестів).
    /// <c>true</c> потребує ще й <c>Project.DeleteWithData</c> (403 інакше).
    /// </param>
    /// <exception cref="DomainException">
    /// <c>ECR-CFG-4221</c> — пояс порожній, невідомий або не є ідентифікатором IANA;
    /// <c>ECR-PRD-4224</c> — <paramref name="customPeriodCount"/> поза межами
    /// 1..12 або не ділить рік нарівно (лише для <see cref="PeriodKind.Custom"/>).
    /// </exception>
    public async Task<int> HandleAsync(
        string code,
        IReadOnlyDictionary<string, string> name,
        string timeZoneId,
        PeriodKind periodKind,
        int? year,
        int templateVersionId,
        int periodPolicyId,
        CancellationToken ct,
        int? customPeriodCount = null,
        IReadOnlyList<int>? additionalTemplateVersionIds = null,
        DocumentAccessMode? documentAccessMode = null,
        int? windowOffsetDays = null,
        bool excludeFromSources = false)
    {
        ArgumentNullException.ThrowIfNull(name);

        var profile = await Security.PermissionCheck
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ✎ AC-35 (P-1130-ACCESS-ON): новий проєкт — у режимі власника; просити Legacy може лише той, хто міг би його й
        // перемкнути (`ChangeDocumentAccessModeHandler`) — інакше створення обходило б право на режим.
        var accessMode = documentAccessMode ?? DocumentAccessMode.OwnerScoped;
        if (accessMode != DocumentAccessMode.OwnerScoped)
        {
            await Security.PermissionCheck
                .RequireAsync(access, currentUser, ChangeDocumentAccessModeHandler.SecurityPermission, ct)
                .ConfigureAwait(false);
        }

        // ✎ L-огляд #1216: «не джерело даних» вимикає проєкт для всіх споживачів даних — лише з правом, яким керують проєктом
        // золотих тестів (видалення проєкту з даними, `Project.DeleteWithData`), не просто `Project.Manage`.
        if (excludeFromSources)
        {
            await Security.PermissionCheck
                .RequireAsync(access, currentUser, PurgeProjectHandler.Permission, ct)
                .ConfigureAwait(false);
        }

        // ⛔ Пояс перевіряється ПЕРШИМ із усього, і саме тут. Він вічний
        // (ФВ-1.1a), тож невідомий ідентифікатор став би вічною властивістю
        // проєкту; і без нього не можна порахувати навіть звітний рік нижче.
        //
        // ⛔ Перевіряє `SiteTimeZone`, а не `FindSystemTimeZoneById`. Тут стояв
        // саме він, і вимогу «IANA» не забезпечував: виміряно, що на Windows
        // він приймає і `Central Asia Standard Time`, і `UTC+13`. Тобто
        // директиву №06 §3 старий код проходив лише на вигляд.
        //
        // ⚠ Виняток доменний, тому це 422 з кодом і текстом, а не 500:
        // невідомий пояс — помилка ВВЕДЕННЯ, і той, хто його надіслав, має
        // побачити, що саме не так.
        var zone = SiteTimeZone.Create(timeZoneId);

        // ⛔ Рік беремо в поясі МАЙДАНЧИКА, а не сервера. Тут стояло
        // `clock.UtcNow.Year`, і для майданчика на `Asia/Atyrau` (UTC+5)
        // проєкт, створений 1 січня о 02:00 за місцем (це 31 грудня 21:00
        // UTC), отримував МИНУЛИЙ рік: дванадцять періодів із ключами
        // `YYYY*100+N` не того року. `PeriodKey` — ключ партиціонування (R-A6),
        // тож дані поїхали б у чужі партиції й у чужий архів, а виглядало б це
        // як «конфігуратор помилився роком».
        var reportingYear = year ?? TimeZoneInfo.ConvertTimeFromUtc(clock.UtcNow, zone.ToTimeZoneInfo()).Year;

        // ⛔ Нуль тут — не «значення за замовчуванням», а відсутність вибору.
        // Проєкт без версії шаблону не має структури, без політики періодів —
        // меж; створений таким, він виглядав би робочим до першої спроби
        // відкрити документ.
        if (templateVersionId <= 0)
        {
            // ⛔ B-19 (UX-аудит, четвертий раунд): код був `ECR-TMPL-0404`
            // («шаблон або версія не знайдені», §7 контракту — 404), хоча
            // виняток — `BusinessRuleException`, який без власного арма в
            // `ExceptionHandlingMiddleware.Map` доїжджає як 422. Клієнт, що
            // читає HTTP-статус раніше за код, бачив 422 у відповіді на код,
            // що обіцяє 404, — розбіжність між статус-рядком і кодом у тілі.
            // Причина не «нічого не знайдено» — templateVersionId узагалі не
            // обрано, це помилка ВВЕДЕННЯ форми створення проєкту, тобто той
            // самий код, що й решта структурних відмов шаблону.
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid, "A project cannot be created without a template version.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-TMPL-0422.versionRequired" });
        }

        if (periodPolicyId <= 0)
        {
            throw new BusinessRuleException(
                "ECR-PRD-0422", "A project cannot be created without a period policy.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRD-0422.periodPolicyRequired" });
        }

        // ⛔ Політика завантажується ТУТ, а не лише посилається ідентифікатором
        // (T6/#37): неіснуючий `periodPolicyId` раніше падав аж на
        // `FK_Project_Policy` під час `SaveChanges` (500 без коду й тексту),
        // а `GetPolicyAsync` віддає `ECR-PRD-0422` заздалегідь.
        var policy = await periods.GetPolicyAsync(periodPolicyId, ct).ConfigureAwait(false);

        // ✎ project-window (етап 2, рішення 13.12): новий проєкт УСПАДКОВУЄ системне типове зміщення вікна — без явного
        // `windowOffsetDays` викликача власне число лишається NULL («як у системі»). «Year grace» політики на вікно нового
        // проєкту більше не впливає (поле з UI політик прибрано); наявні проєкти ця зміна не чіпає. Клон передає сюди
        // «власне/як у системі» джерела — джерело, що успадковує, дає клон, який теж успадковує.

        // ⛔ D-474 (4): річний проєкт має ОДИН період на рік, а розкладка «копія на місяць» вимагає дванадцяти —
        // місячні копії не мали б куди лягти. Відмова тут, а не порожній документ потім.
        // ✎ B74 PT01: версія потрібна й для шаблону проєкту (doc.ProjectTemplate), тож читається для будь-якої періодичності.
        var version = templateVersions is null
            ? null
            : await templateVersions.FindAsync(templateVersionId, ct).ConfigureAwait(false);

        if (periodKind == PeriodKind.Yearly)
        {
            if (version is { Layout: TemplateLayout.PerMonthCopies })
            {
                throw new BusinessRuleException(
                    ErrorCodes.TemplateInvalid,
                    "Річний проєкт потребує версії шаблону з розкладкою «рік, місяці в колонках».",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0422.yearlyProjectNeedsYearLayout",
                        ["versionId"] = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
            }
        }

        // ✎ B74 P3 (D-576): додаткові шаблони — ті самі правила, що й приєднання до наявного проєкту (D-474 для річного,
        // архівований шаблон не береться), і кожен шаблон — один раз (UQ_ProjectTemplate).
        var additional = await AdditionalTemplatesAsync(
            version, templateVersionId, additionalTemplateVersionIds, periodKind, ct).ConfigureAwait(false);

        // F250: quarters and periods of the project's own have no place for columns of single months.
        await MonthColumnGuard.EnsureFitsAsync(
            templateStore, periodKind, [templateVersionId, .. additional.Select(a => a.Id)], ct).ConfigureAwait(false);

        // ✎ project-window (етап 2, план §5.1): прапорець шаблону `YearEditWindow` — лише типове правило при приєднанні
        // (`ProjectTemplate.DefaultRuleKind`). Без сховища шаблонів (прямий конструктор у тестах) — «як у проєкті».
        var yearWindowTemplates = new HashSet<int>();
        if (templateStore is not null)
        {
            foreach (var id in additional.Select(a => a.Id).Prepend(templateVersionId))
            {
                if (await templateStore.FindTemplateOfVersionAsync(id, ct).ConfigureAwait(false) is { YearEditWindow: true } flagged)
                {
                    yearWindowTemplates.Add(flagged.Id);
                }
            }
        }

        // ⛔ T6/#36: перевіряється ТУТ, а не відкладається до першого
        // `GET …/periods`. `PeriodCalendar.CountFor` кидає `ECR-PRD-4224`, якщо
        // кількість поза 1..12 або не ділить рік нарівно — а для решти
        // періодичностей (`Monthly`/`Quarterly`/`Yearly`) аргумент просто
        // ігнорується, тож виклик безпечний завжди.
        var validatedCustomCount = Domain.Services.PeriodCalendar.CountFor(periodKind, customPeriodCount ?? 0);

        Project Build() => new(
            EcrCode.Create(code),
            new LocalizedText(name.ToDictionary(StringComparer.Ordinal)),
            new DateOnly(reportingYear, 1, 1),
            new DateOnly(reportingYear, 12, 31),
            templateVersionId,
            periodKind,
            periodPolicyId,

            // Перевірене значення, а не вхідний рядок: у базу має лягти рівно
            // те, за чим порахований `reportingYear` вище.
            zone,

            // ✎ project-window: власне зміщення або NULL («як у системі») — див. вище.
            windowOffsetDays,

            // Зберігається лише для Custom: для решти періодичностей кількість
            // визначає сам `PeriodKind`, і зберігати тут щось означало б давати
            // друге джерело істини про те саме число.
            periodKind == PeriodKind.Custom ? validatedCustomCount : null);

        // ⚠ Помилки введення (код, назва) — до транзакції, а не всередині неї.
        _ = Build();

        // ✎ project-window (етап 7, §10.6 п. 1): рік, перенесений в архів, — не для нового проєкту.
        await Archive.ArchivedYearGuard.EnsureNotArchivedAsync(
                archivedYears, new DateOnly(reportingYear, 1, 1), new DateOnly(reportingYear, 12, 31), ct)
            .ConfigureAwait(false);

        // ⛔ Виявлено ПІСЛЯ `Q-179`: якщо є право створити проєкт — є право
        // ним володіти. До цього творець не отримував ЖОДНОГО гранта на
        // щойно створений проєкт — `Activate`/`Archive`/`Clone`/маршрут
        // погодження (усі перевіряють `GrantLevel.Manage` на конкретний
        // `projectId` після `Q-179`) відмовляли б власному творцю доти,
        // доки хтось не видасть грант окремим кроком.
        //
        // ⛔ Проєкт і грант власності — ОДИН коміт. Доти проєкт комітився
        // першим, грант — окремою транзакцією: збій на гранті лишав проєкт
        // без власника, якого ніхто не бачив і не міг навіть видалити.
        return await CreateOwnedAsync(
            profile,
            async token =>
            {
                // Будується всередині: повтор транзакції стратегією не має
                // додавати вже відстежувану (і відкочену) сутність удруге.
                var project = Build();

                // ✎ B74 P1 (подвійний запис): основний шаблон проєкту - той самий коміт, що й проєкт. Без сховища версій
                // (прямий конструктор у тестах) рядок доповнить блок ремонту 99-epilogue.sql.
                if (version is not null)
                {
                    project.AttachTemplate(
                        version.TemplateId, templateVersionId, yearWindowTemplates.Contains(version.TemplateId));
                }

                foreach (var extra in additional)
                {
                    project.AttachTemplate(extra.TemplateId, extra.Id, yearWindowTemplates.Contains(extra.TemplateId));
                }

                project.ChangeDocumentAccessMode(accessMode); // AC-35
                project.SetExcludeFromSources(excludeFromSources); // ✎ no-hardcode-templates PR6

                // ✎ project-window (етап 2, рішення 24-A): власник — творець.
                project.AssignOwner(profile.UserId);

                await periods.AddProjectAsync(project, token).ConfigureAwait(false);
                await uow.SaveChangesAsync(token).ConfigureAwait(false);
                return project.Id;
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Записує проєкт і видає його у володіння творцю — однією транзакцією.
    /// </summary>
    /// <remarks>
    /// ⛔ Грант прив'язаний до РОЛІ (`sec.ResourceGrant.RoleId`), не до
    /// користувача — окремої таблиці особистих грантів немає. Рішення
    /// людини: видати грант КОЖНІЙ ролі творця, яка сама несе
    /// <see cref="Permission"/> — тій самій «сумі ролей», яку вже застосовує
    /// <c>AccessDecisionService.LoadAsync</c> для читання грантів (найширший
    /// рівень серед ролей перемагає). Побічний наслідок — свідомо прийнятий:
    /// усі, хто поділяє цю роль із творцем, теж отримують доступ до нового
    /// проєкту, так само як вони вже поділяють саме право його створювати.
    ///
    /// ⚠ НЕ `RotateStampsForRoleAsync`. Перша версія цього фікса викликала
    /// його — і розлоговувала ТВОРЦЯ його ж власною дією: наступний запит
    /// тією самою сесією отримував `401`, бо ротація штампа інвалідує живу
    /// сесію негайно й навмисно (ФВ-6.7) — саме так і мало бути, коли
    /// адміністратор відкликає ЧУЖИЙ доступ, але не тоді, коли користувач
    /// побічно розширює ВЛАСНИЙ. Підтверджено сценарієм
    /// `Творець_одразу_активує_власний_проєкт_без_стороннього_гранта`:
    /// з ротацією — `Unauthorized` на першому ж запиті після створення.
    ///
    /// Замість цього — точкове скидання кешованого профілю ЛИШЕ творця
    /// (`InvalidateProfileAsync`, без зміни штампа): наступний запит цією ж
    /// сесією просто перебудує профіль і побачить новий грант, а сесія
    /// лишається дійсною. Побічний наслідок, прийнятий свідомо: інші носії
    /// тієї самої ролі побачать грант лише при природному сплині кешу (до 30
    /// хв) або новому вході — так само, як будь-яка інша зміна грантів, що
    /// не супроводжується ротацією штампа.
    /// </remarks>
    private async Task<IReadOnlyList<Domain.Entities.Configuration.TemplateVersion>> AdditionalTemplatesAsync(
        Domain.Entities.Configuration.TemplateVersion? primary, int primaryVersionId, IReadOnlyList<int>? versionIds,
        PeriodKind periodKind, CancellationToken ct)
    {
        var ids = (versionIds ?? []).Where(id => id != primaryVersionId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        if (templateVersions is null || primary is null)
        {
            throw new InvalidOperationException("Кілька шаблонів при створенні проєкту потребують сховища версій шаблонів.");
        }

        var seen = new HashSet<int> { primary.TemplateId };
        var result = new List<Domain.Entities.Configuration.TemplateVersion>(ids.Count);
        foreach (var id in ids)
        {
            var extra = await templateVersions.FindAsync(id, ct).ConfigureAwait(false)
                        ?? throw new NotFoundException(
                            ErrorCodes.TemplateNotFound, $"Template version {id} does not exist.",
                            new Dictionary<string, object?>
                            {
                                ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                                ["versionId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            });

            if (!seen.Add(extra.TemplateId))
            {
                throw new BusinessRuleException(
                    ErrorCodes.TemplateInvalid, $"Template version {id} is already selected for this project.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0422.duplicateTemplate",
                        ["versionId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
            }

            if (periodKind == PeriodKind.Yearly && extra.Layout == TemplateLayout.PerMonthCopies)
            {
                throw new BusinessRuleException(
                    ErrorCodes.TemplateInvalid,
                    "Річний проєкт потребує версії шаблону з розкладкою «рік, місяці в колонках».",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0422.yearlyProjectNeedsYearLayout",
                        ["versionId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
            }

            if (templateStore is not null
                && await templateStore.FindTemplateOfVersionAsync(id, ct).ConfigureAwait(false) is { } template)
            {
                template.EnsureOfferedForNewDocuments();
            }

            result.Add(extra);
        }

        return result;
    }

    private Task<int> CreateOwnedAsync(
        AccessProfile profile, Func<CancellationToken, Task<int>> createProject, CancellationToken ct)
        => ProjectOwnershipGrant.CreateOwnedAsync(
            users, access, audit, uow, currentUser, clock,
            profile, Permission, "CreateProjectOwnership", createProject, ct);
}

/// <summary>
/// Активація проєкту: <c>Draft → Active</c>. Право <c>Project.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ Обробник закриває `A7-25` — відсутність переходу, без якого система не
/// працює взагалі. Проєкт створюється чернеткою, а <c>PeriodStateJob</c>
/// обробляє лише активні: доки проєкт лишається чернеткою, жоден період не
/// відкривається, і на кожній комірці стоїть «період ще не відкрито». Причина
/// при цьому неправдива — за датами період відкритий.
///
/// ⚠ Активація вимагає, щоб у проєкті БУЛИ періоди. Активний проєкт без
/// періодів — це та сама мовчазна непрацездатність, тільки на крок далі:
/// відкривати нема чого, а стан каже, що все гаразд.
///
/// ⛔ Активація САМА переводить періоди в належний стан — тією ж транзакцією
/// (директива №09 `W8` п.1, `S-11`). Доти єдиним, хто кликав
/// <c>Period.AdvanceTo</c>, був <c>PeriodStateJob</c> на годинному розкладі:
/// щойно активований проєкт до години показував «період ще не відкрито», хоч
/// за датами він давно відкритий. Причина неправдива, а перевірити її
/// оператору нічим — саме той клас дрібниці, що ламає довіру до всього екрана.
/// </remarks>
public sealed class ActivateProjectHandler(
    IPeriodStore periods,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    Domain.Services.PeriodStateCalculator periodStates,
    IClock clock,
    Periods.PeriodCalendarMaterializer calendar,
    IMaterializationScheduler? materialization = null,
    // ✎ project-window (етап 2): системне типове зміщення вікна й резолвер; `null` (тести) — 45 і вбудований.
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    // ✎ recalc-window (план §6 п. 7): нічний тригер перерахунку щойно активованого проєкту й запис журналу про активацію;
    // `null` (тести, що конструюють обробник вручну) — без тригера й без запису, як доти.
    INightlyRecalculationRegistrar? nightly = null,
    IAuditWriter? audit = null,
    // ✎ project-window (етап 5, §8.4): момент активації наступника — у рядок переходу року; `null` (тести) — без запису.
    IProjectRolloverStore? rollovers = null,
    // ✎ project-window (етап 5b, §8.4): після активації синхронізація прив'язаних потоків ставиться в чергу — місяці, що
    // отримали власника, синхронізація сама позначає до перерахунку (§7.5); `null` (тести) — без постановки.
    IBackgroundJobScheduler? jobs = null,
    // fx-activate-after-version-migration: a draft has calculated numbers, but its months cannot be queued before they open.
    IUnlockedMonthRecalculation? unlocked = null)
{
    /// <summary>Тип події журналу безпеки про активацію проєкту.</summary>
    public const string ActivatedEventType = "ProjectActivated";

    /// <summary>Тип сутності запису <c>aud.StructureChange</c> про активацію — той самий, що в архівації/видалення.</summary>
    public const string AuditEntityType = "Project";

    /// <summary>Операція запису <c>aud.StructureChange</c> про активацію.</summary>
    public const string AuditOperation = "Activate";

    // ⚠ `materialization` необов'язковий лише заради наявних прямих
    // конструювань обробника в тестах; у застосунку порт зареєстровано
    // (`Ecr.Infrastructure.DependencyInjection`), і контейнер його передає.

    /// <summary>Право на активацію.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Активує проєкт.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Проєкту немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-PRJ-0422</c> — проєкт уже не чернетка або в ньому немає періодів.
    /// </exception>
    public async Task HandleAsync(int projectId, CancellationToken ct)
    {
        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ Родина PRJ, а не ROW (`P-25`, рядок 2). `ROW` — це рядок ТАБЛИЦІ
        // ДОКУМЕНТА, і «проєкту немає» доїжджало до обробника помилок сітки,
        // якої на екрані переліку проєктів немає взагалі.
        //
        // ⛔ S17: невидимий проєкт (немає гранта Read) — та сама відповідь, що
        // й неіснуючий (`ProjectVisibility`). Доти існування перевірялося ДО
        // гранта, і різниця 404/403 розповідала, які id проєктів існують.
        // `403` нижче — лише для ВИДИМОГО проєкту, якому бракує рівня.
        ProjectVisibility.RequireKnownByRole(profile, projectId);

        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
            ?? throw ProjectVisibility.NotFound(projectId);

        // ⛔ Q-179 (аудит фази 2, авторизація): грант на КОНКРЕТНИЙ проєкт,
        // не лише глобальне `Project.Manage` — рішення людини. Глобальне
        // право каже «ця людина взагалі керує проєктами», грант — «саме
        // цим». Той самий патерн, що вже застосований до `CreateDocumentHandler`
        // (`Q-176`) і сусідів.
        // ⛔ ФВ-6.14: право — у ЦЬОМУ проєкті.
        Security.PermissionCheck.RequireIn(profile, Permission, projectId);

        if (profile.LevelFor(ResourceKind.Project, projectId) < GrantLevel.Manage)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No Manage grant on project {projectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectManageGrant",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        if (project.Status != Domain.Enums.ProjectStatus.Draft)
        {
            throw new BusinessRuleException(
                ErrorCodes.ProjectActivationInvalid,
                $"Активувати можна лише чернетку; проєкт у стані {project.Status}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRJ-0422.notDraft",
                    ["status"] = project.Status.ToString(),
                });
        }

        // ⛔ КАЛЕНДАР ДОБУДОВУЄТЬСЯ ТУТ, а не покладається на те, що хтось до
        // цього відкрив екран періодів. Так було не завжди, і попередній
        // коментар нижче це чесно визнавав: «межі періодів уже пораховані
        // календарем (побічний ефект `GET …/periods`)». Тобто щойно створений
        // проєкт активувати було НЕМОЖЛИВО — `BuildPeriodCalendarHandler`
        // викликався рівно з одного місця, з читання календаря, і без цього
        // читання `project.Periods` лишався порожнім. Відмова при цьому звучала
        // як «У проєкті немає жодного періоду: активувати нічого», тобто
        // звинувачувала дані, а не називала справжню причину — не зроблено
        // кроку, про який ніде не написано. Порядок виклику двох маршрутів не
        // може бути частиною контракту, якої в контракті немає.
        //
        // ⛔ B158 (b10): добудова й її збереження — під блоком рядка проєкту, проєкт перечитується ПІСЛЯ блоку
        // (той самий об'єкт контексту: EF дотягує періоди, які встиг зберегти одночасний `GET …/periods`), тож
        // календар не будується вдруге і не падає на `UQ_Period`.
        IReadOnlyList<Period> created = [];
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            created = [];
            await periods.LockProjectCalendarAsync(projectId, innerCt).ConfigureAwait(false);
            project = await periods.FindProjectAsync(projectId, innerCt).ConfigureAwait(false)
                      ?? throw ProjectVisibility.NotFound(projectId);
            created = await calendar.MaterializeAsync(project, clock.UtcNow, innerCt).ConfigureAwait(false);
            if (created.Count > 0)
            {
                // ⛔ ЗБЕРЕЖЕННЯ ТУТ — вимушене, і ціна назвала себе сама. Нижче
                // `SetCurrentPeriodAutomatically` записує ІДЕНТИФІКАТОР періоду, а
                // `Period.Id` призначає база (`Entity<int>`, identity). Щойно
                // побудований період до збереження має `Id = 0`, тож без цього
                // рядка активація новоствореного проєкту прописала б поточним
                // періодом нуль — мовчки, без жодної помилки.
                //
                // ⚠ Отже транзакція таки ділиться надвоє, і це свідомий розмін.
                // Проміжний стан — «календар є, проєкт ще чернетка» — рівно той
                // самий, що існував і досі (його лишав `GET …/periods`), він
                // безпечний і самовиправний: календар ідемпотентний, повторна
                // активація доведе справу до кінця.
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        // ⚠ Об'єднання ЯВНЕ: `MaterializeAsync` кладе нові періоди у сховище, а
        // не в колекцію агрегата (див. його ⚠). Порахувати стани по
        // `project.Periods` означало б не побачити щойно створених — активація
        // пройшла б, а періоди лишилися б у стані за замовчуванням.
        //
        // ⛔ Із відсіванням за ключем періоду, а не `Distinct()`. EF МОЖЕ
        // підтягнути щойно додані рядки в навігаційну колекцію агрегата сам
        // (fixup), і тоді конкатенація дала б кожен новий період двічі.
        // `Distinct()` тут не рятує, а шкодить: `Entity<int>` порівнюється за
        // `Id`, а в нових періодів він однаковий (нуль) рівно доти, доки їх не
        // збережено, — усі вони злилися б в один. `PeriodKeyValue` унікальний
        // у межах проєкту за побудовою календаря, тому відсіваємо саме за ним.
        var allPeriods = created.Count == 0
            ? project.Periods
            : [.. project.Periods.Concat(created).DistinctBy(p => p.PeriodKeyValue)];

        if (allPeriods.Count == 0)
        {
            // ⚠ Тепер це справді про дані, а не про пропущений крок: календар
            // щойно збудовано, і він не дав жодного періоду.
            throw new BusinessRuleException(
                ErrorCodes.ProjectActivationInvalid,
                $"Календар проєкту {projectId} не дав жодного періоду: "
                + "перевірте періодичність, звітний рік і політику зсувів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRJ-0422.noPeriods",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        var now = clock.UtcNow;
        project.Activate(now);

        // ✎ project-window (етап 5, §8.4): проєкт створено переходом року — його активація лягає в рядок переходу попередника
        // (той самий SaveChanges, що й стан проєкту).
        if (rollovers is not null && project.PredecessorProjectId is { } predecessorId
            && await rollovers.FindAsync(predecessorId, ct).ConfigureAwait(false) is { } rollover
            && rollover.SuccessorProjectId == project.Id)
        {
            rollover.MarkActivated(now);
        }

        // ⛔ Стани періодів рахуються ТУТ САМО, а не чекають годинного прогону
        // `PeriodStateJob` (директива №09 `W8` п.1, `S-11`). Рішення те саме —
        // спільний `PeriodStateCalculator.Plan`, — тому «примусовий прогін
        // задачі» і «явний перехід» дають однаковий результат; різниця лише в
        // тому, що тут немає ні черги, ні гонки: перехід лягає тією ж
        // транзакцією, що й сама активація.
        //
        // ⚠ Межі періодів пораховані календарем щойно вище, у цій самій
        // транзакції — а не побічним ефектом чужого маршруту.
        var zone = Domain.ValueObjects.SiteTimeZone.Create(project.TimeZoneId).ToTimeZoneInfo();

        var toMaterialize = new List<int>();

        // ⚠ ФВ-1.8: те саме річне вікно, що передає `PeriodStateJob`: активація
        // в межах вікна переводить періоди року в `Grace` (D-204 — усі, що вже
        // пройшли власний пільговий строк), як і наступний прогін задачі.
        // Закритих періодів у чернетки немає; системний Reopen закритого
        // (`YearReopens`) робить лише задача — вона пише аудит.
        var yearGrace = (await windowResolver.ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), ct)
            .ConfigureAwait(false)).PeriodGrace;

        foreach (var (period, target) in periodStates.Plan(allPeriods, now, zone, yearGrace))
        {
            var before = period.State;
            period.AdvanceTo(target, now);

            if (PeriodMaterializationTrigger.Requires(before, period.State))
            {
                toMaterialize.Add(period.PeriodKeyValue);
            }
        }

        // ⚠ Поточний період — теж зараз, а не за годину: інакше щойно
        // активований проєкт лишався б без поточного періоду, і кожен екран,
        // що на нього спирається, показував би порожнечу. «Пін» людини не
        // чіпаємо (D-77).
        if (project.CurrentPeriodMode == Domain.Enums.CurrentPeriodMode.Auto)
        {
            project.SetCurrentPeriodAutomatically(
                periodStates.SelectCurrentPeriod(allPeriods, now, zone)?.Id, now);
        }

        // ⛔ F2-02 (аудит R11): черга в базі (MI-02 (в)) — збереження й постановка
        // матеріалізації В ОДНІЙ транзакції, постановка останньою (як у
        // `PeriodStateJob`, L2-06). Доти постановка йшла ПІСЛЯ коміту, і її збій
        // лишав проєкт `Active` з відкритими періодами, але без задачі: точки PI,
        // зібрані поки період був `Scheduled`, лишались сирими назавжди.
        // ✎ recalc-window (план §6 п. 7): запис журналу про активацію — тією ж транзакцією, що й сама активація (доти
        // активація не лишала в журналі нічого).
        RecalcIntentRef? migrated = null;
        async Task SaveAsync(CancellationToken token)
        {
            await uow.SaveChangesAsync(token).ConfigureAwait(false);
            if (audit is not null)
            {
                await audit.WriteSecurityEventAsync(
                    new SecurityEventRecord(
                        now, ActivatedEventType, TargetUserId: null, TargetRoleId: null,
                        System.Text.Json.JsonSerializer.Serialize(new
                        {
                            projectId,
                            code = project.Code,
                            periods = allPeriods.Count,
                            nightlyRecalculation = nightly is not null,
                        }),
                        profile.UserId,
                        currentUser.CorrelationId),
                    token).ConfigureAwait(false);

                // ⛔ F-8 (стенд 17.12): активація лишала слід лише в журналі безпеки, а історію проєкту (архівація,
                // повернення з архіву, зміна вікна, створення чернетки переходом року, видалення) веде
                // `aud.StructureChange` з `EntityType = Project` — у ній чернетка «ставала» активною нізвідки.
                // Запис — тією ж транзакцією; `SecurityEvent` вище лишається.
                await audit.WriteStructureChangeAsync(
                    new StructureChangeRecord(
                        now,
                        // ⚠ Нуль, як в архівації і зміні вікна: стан — властивість проєкту, не версії шаблону.
                        TemplateVersionId: 0,
                        EntityType: AuditEntityType,
                        EntityId: projectId,
                        ChangeClass: ChangeClass.Guarded,
                        Operation: AuditOperation,
                        OldJson: System.Text.Json.JsonSerializer.Serialize(new { status = nameof(ProjectStatus.Draft) }),
                        NewJson: System.Text.Json.JsonSerializer.Serialize(new
                        {
                            status = nameof(ProjectStatus.Active),
                            code = project.Code,
                            periods = allPeriods.Count,
                        }),
                        ChangeReason: null,
                        ChangedByUserId: profile.UserId,
                        CorrelationId: currentUser.CorrelationId),
                    token).ConfigureAwait(false);
            }

            migrated = unlocked is null ? null : await unlocked.MarkAsync(new UnlockedMonths(projectId), token).ConfigureAwait(false);
        }

        // First after the commit: a failure of a later step must not lose the recalculation.
        Task EnqueueMigratedAsync() => unlocked?.EnqueueAsync(migrated, CancellationToken.None) ?? Task.CompletedTask;

        if (materialization is { EnlistsInCallerTransaction: true })
        {
            await uow.ExecuteInTransactionAsync(async innerCt =>
            {
                await SaveAsync(innerCt).ConfigureAwait(false);
                await materialization
                    .EnqueueAfterTransitionAsync(projectId, toMaterialize, innerCt)
                    .ConfigureAwait(false);
            }, ct).ConfigureAwait(false);

            await EnqueueMigratedAsync().ConfigureAwait(false);
            await RegisterNightlyAsync(projectId, ct).ConfigureAwait(false);
            return;
        }

        await uow.ExecuteInTransactionAsync(SaveAsync, ct).ConfigureAwait(false);
        await EnqueueMigratedAsync().ConfigureAwait(false);
        await RegisterNightlyAsync(projectId, ct).ConfigureAwait(false);

        // ⛔ Матеріалізація PI для періодів, які перевела сама активація, — ПІСЛЯ
        // коміту, коли черга поза базою (Quartz у пам'яті, не транзакційна).
        // Точки, зібрані поки проєкт був чернеткою, а період `Scheduled`, інакше
        // чекали б збору з вікном, що перетинає період, — а за вимкненого
        // розкладу не дочекалися б ніколи. Для періодів, що активація одразу
        // закрила, задача лишить `SkippedPeriodClosed` у журналі покриття
        // замість мовчання.
        if (materialization is not null)
        {
            await materialization.EnqueueAfterTransitionAsync(projectId, toMaterialize, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ✎ recalc-window (план §6 п. 7): нічний тригер перерахунку — одразу після коміту активації. Доти його ставив лише
    /// старт сервера (для активних на ту мить проєктів), і проєкт, активований пізніше, не перераховувався вночі до
    /// перезапуску служби.
    /// </summary>
    /// <remarks>Після коміту: планувальник поза транзакцією бази; постановка ідемпотентна (старт сервера ставить те саме).</remarks>
    private async Task RegisterNightlyAsync(int projectId, CancellationToken ct)
    {
        if (nightly is not null)
        {
            await nightly.RegisterAsync(projectId, ct).ConfigureAwait(false);
        }

        // ✎ project-window (етап 5b, §8.4): проєкт щойно став власником місяців своїх потоків (чернетка власником не
        // була, §7.5) — синхронізація кожного прив'язаного потоку ставиться одразу, не чекаючи його розкладу. Злиття за
        // ключем потоку: уже поставлена синхронізація другої не породжує.
        if (jobs is null || rollovers is null)
        {
            return;
        }

        foreach (var streamId in await rollovers.ListBoundStreamIdsAsync(projectId, ct).ConfigureAwait(false))
        {
            await jobs
                .EnqueueCoalescedAsync<Calculations.Subjects.ICalcSubjectSyncJob>(
                    Calculations.Subjects.CalcSubjectSync.CalcSubjectSyncHandler.TargetKey(streamId),
                    new Calculations.Subjects.CalcSubjectSyncRequest(streamId),
                    ct)
                .ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Позначає проєкт заархівованим. Право <c>Project.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ Другий бік `A7-25`: стан <c>Archived</c> існував у переліку, і до нього
/// не вів жоден перехід. Стан, якого не досягти, — це той самий дефект, що й
/// <c>Active</c> без активації, тільки в кінці життєвого циклу.
///
/// ⚠ Дозволено лише коли ВСІ періоди закриті або заархівовані (`D-123`).
/// Архівація проєкту з відкритим періодом означала б, що дані стають
/// доступними лише для читання під руками того, хто їх заповнює.
/// </remarks>
public sealed class ArchiveProjectHandler(
    IPeriodStore periods,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IClock clock,

    // B69: діючі винятки «місяць відкрито для документа»; `null` — тестові фабрики обробника (без винятків, як доти).
    IDocumentPeriodReopenStore? documentReopens = null,
    // ✎ project-window (етап 2): системне типове зміщення вікна й резолвер; `null` (тести) — 45 і вбудований.
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    // ✎ project-window (етап 7): факти готовності (подані-непогоджені) і журнал; `null` — тестові фабрики.
    IArchiveReadinessStore? readiness = null,
    IAuditWriter? audit = null)
{
    /// <summary>Право на архівацію.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Позначає проєкт заархівованим.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Проєкту немає.</exception>
    /// <exception cref="ConcurrencyConflictException">
    /// <c>ECR-PRD-0409</c> — є незакриті періоди; у подробицях їхній перелік.
    /// </exception>
    public async Task HandleAsync(int projectId, CancellationToken ct)
    {
        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ S17: невидимий проєкт — як неіснуючий (див. `ActivateProjectHandler`).
        ProjectVisibility.RequireKnownByRole(profile, projectId);

        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
            ?? throw ProjectVisibility.NotFound(projectId);

        // ⛔ Q-179 (аудит фази 2, авторизація): грант на КОНКРЕТНИЙ проєкт,
        // не лише глобальне `Project.Manage` — рішення людини.
        // ⛔ ФВ-6.14: право — у ЦЬОМУ проєкті.
        Security.PermissionCheck.RequireIn(profile, Permission, projectId);

        if (profile.LevelFor(ResourceKind.Project, projectId) < GrantLevel.Manage)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No Manage grant on project {projectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectManageGrant",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ⛔ P-1201-LIMITS: архівація стосується документів УСІХ власників, тож у режимі власника її робить лише той, хто їх
        // бачить (`Document.ViewAll` у проєкті або адміністратор усього). Legacy: роль на проєкт бачить усе — як було.
        if (!profile.SeesDocumentsOf(projectId))
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Only someone who sees all documents of project {projectId} can archive it.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.archiveNeedsViewAll",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ⛔ F-08: стан — на `clock.UtcNow`, а не збережений годинною задачею. Перевідкритий період, чий `ReopenedUntil`
        // минув, ще до години блокував архівацію «незакритим періодом». Переходи, що вже мали статися, фіксуються тут же.
        // ⚠ ФВ-1.8 / D-204: те саме річне вікно, що в задачі станів і в рішенні про запис.
        // ⛔ B69 (G1) / B81 (G3): винятки документів і позначка — в ОДНІЙ транзакції під UPDLOCK рядків періодів.
        // ✎ project-window (етап 7, §10.1): тепер ще й відмова за поданих-непогоджених аркушів (зі списком), звірка
        // станів періодів під замком (гонка з повторним відкриттям) і запис у журнал (§10.6 п. 5). Ядро спільне з
        // автоматичною позначкою — `ProjectArchiving`.
        IReadOnlyList<SheetPeriodStatus> held = [];
        try
        {
            await Archive.ProjectArchiving.ArchiveAsync(
                    new Archive.ProjectArchivingPorts(
                        periods, uow, documentReopens, readiness, audit, windowDefaults, windowResolver, Held: sheets => held = sheets),
                    project,
                    Archive.ArchiveMode.Manual,
                    profile.UserId,
                    currentUser.CorrelationId,
                    clock.UtcNow,
                    ct)
                .ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException) when (held.Count > 0)
        {
            // The rights are read here, after the transaction: the rows of the project are not held for it.
            var seen = await Archive.ArchiveSheetsSeen.ReadAsync(access, profile, held.Select(s => s.DocumentId), ct).ConfigureAwait(false);
            throw Archive.ProjectArchiving.SubmittedNotApproved(projectId, held, seen.Of(held));
        }
    }
}

/// <summary>
/// Змінює пояс майданчика проєкту. Право <c>Project.Manage</c> (T6/#52).
/// </summary>
/// <remarks>
/// ⚠ Ре-верифіковано проти твердження аудиту (`[звірка]`, слабша впевненість):
/// домен УЖЕ мав повний, протестований <see cref="Project.ChangeTimeZone"/>
/// (перевірено — <c>TimeZoneImmutabilityTests</c> покриває і дозволений, і
/// заборонений випадок), просто без застосункового обробника й ендпоінта над
/// ним. Тобто прогалина була рівно там, де аудит і назвав: не в правилі, а в
/// доступі до нього через API. Само правило («не після відкриття першого
/// періоду», <c>ECR-CFG-4221</c>/<c>ECR-PRD-0409</c>) не чіпається: обробник
/// лише виносить наявний метод сутності на HTTP.
///
/// ⛔ «Шість сутностей для деактивації», згадані в тому ж пункті аудиту, — не
/// реалізовано. Жодного тексту, який їх називає (структура, коментарі, історія
/// git), у цьому репозиторії не знайдено: сам аудит зізнається, що цей
/// підпункт «частково незрозумілий». Вигадувати шість сутностей означало б
/// закривати рядок аудиту, а не проблему; правильна дія тут — назвати
/// прогалину, а не заповнити її здогадкою (правило винятку «факти, яких я не
/// знаю» цього ж проєкту).
/// </remarks>
public sealed class ChangeProjectTimeZoneHandler(
    IPeriodStore periods, IAccessDecisionService access, ICurrentUser currentUser, IUnitOfWork uow)
{
    /// <summary>Право на зміну поясу.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Змінює пояс майданчика.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="timeZoneId">Новий пояс — ідентифікатор IANA.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Проєкту немає (<c>ECR-PRJ-0404</c>).</exception>
    /// <exception cref="DomainException">
    /// <c>ECR-CFG-4221</c> — значення не є відомим ідентифікатором IANA;
    /// <c>ECR-PRD-0409</c> — перший період уже відкривався (ФВ-1.1a).
    /// </exception>
    public async Task HandleAsync(int projectId, string timeZoneId, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ S17: невидимий проєкт — як неіснуючий (див. `ActivateProjectHandler`).
        ProjectVisibility.RequireKnownByRole(profile, projectId);

        var project = await periods.FindProjectAsync(projectId, ct).ConfigureAwait(false)
            ?? throw ProjectVisibility.NotFound(projectId);

        // ⛔ Той самий патерн гранта на КОНКРЕТНИЙ проєкт, що й
        // Activate/Archive/Clone (Q-179): глобальне `Project.Manage` каже «ця
        // людина взагалі керує проєктами», грант — «саме цим».
        // ⛔ ФВ-6.14: право — у ЦЬОМУ проєкті.
        Security.PermissionCheck.RequireIn(profile, Permission, projectId);

        if (profile.LevelFor(ResourceKind.Project, projectId) < GrantLevel.Manage)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No Manage grant on project {projectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectManageGrant",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // Уся перевірка — в сутності: невідомий IANA-ідентифікатор і спроба
        // зміни після відкриття першого періоду обидва йдуть звідти
        // (`Project.ChangeTimeZone`), обробник нічого не дублює.
        project.ChangeTimeZone(timeZoneId);

        // ⛔ ФВ-1.6: пояс змінюється лише поки всі періоди Scheduled, але їхні збережені
        // `Computed*At` уже пораховані в СТАРОМУ поясі — перераховуємо в новому.
        Periods.PeriodBoundaryRefresh.Apply(
            project.Periods,
            await periods.GetPolicyAsync(project.PeriodPolicyId, ct).ConfigureAwait(false),
            Domain.ValueObjects.SiteTimeZone.Create(project.TimeZoneId).ToTimeZoneInfo());

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
