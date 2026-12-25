// src/Ecr.Application/Registries/RegistryAdminHandlers.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Dto;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;

namespace Ecr.Application.Registries;

/// <summary>Перелік довідників — це метадані, не дані (ФВ-8.2).</summary>
/// <remarks>
/// Записи навмисно не приєднуються: довідників десятки, а записів у
/// <c>Permit</c> — тисячі, і разом вони перетворили б відкриття конфігуратора
/// на вивантаження всієї бази довідників.
/// </remarks>
public sealed class ListRegistriesHandler(
    IRegistryStore registries,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IPermitTypeStore? permits = null,
    IPermitGroupStore? permitGroups = null)
{
    // ⚠ `permits` (Permits, PM-03) і `permitGroups` (PRMG) необов'язкові лише для тестів, що будують обробник руками;
    // контейнер підставляє їх завжди. Він прибирає з переліку приховані реєстри типів дозволів (шапки, таблиці,
    // списки «лише для типу»): користувач бачить їх тільки через «Permits».

    /// <summary>Право на читання довідників (`02-contracts.md` §9).</summary>
    public const string Permission = "Registry.View";

    /// <summary>Читає перелік.</summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// UI-35: лічильники (<c>EntryCount</c>, використання в шаблонах, чернетка) — три агрегатні
    /// запити на весь перелік, а не по запиту на довідник. Використання й чернетка віддаються лише
    /// з правом <c>Registry.EditDefinition</c>: перелік відкритий за <c>Registry.View</c>, а те, у
    /// яких шаблонах довідник і чи правиться його опис, — підготовка до зміни опису.
    /// </remarks>
    public Task<IReadOnlyList<RegistryDefDto>> HandleAsync(CancellationToken ct)
        => HandleAsync(includePermitHeaders: false, ct);

    /// <summary>Читає перелік; шапки типів дозволів - лише за явною згодою (вибір цілі Lookup).</summary>
    /// <param name="includePermitHeaders">
    /// <c>true</c> - у перелік потрапляють реєстри ШАПОК опублікованих типів дозволів (<c>PRM_&lt;TYPE&gt;</c>), бо
    /// конструктор шаблону і піцкер шапки документа адресують ціль Lookup за ідентифікатором. Права ті самі:
    /// <c>Registry.View</c> і S18-заборона на довідник. Таблиці типів і списки «лише для типу» лишаються прихованими.
    /// За замовчуванням (<c>false</c>) перелік «Довідники» не змінюється.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<IReadOnlyList<RegistryDefDto>> HandleAsync(bool includePermitHeaders, CancellationToken ct)
    {
        await Templates.ListTemplatesHandler
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        var definitions = await registries.ListDefinitionsAsync(ct).ConfigureAwait(false);

        // ⛔ S18: довідник із явною забороною в переліку немає — глобальне право його не повертає.
        var profile = await access.BuildProfileAsync(currentUser.UserId!.Value, ct).ConfigureAwait(false);

        var entryCounts = await registries
            .CountCurrentEntriesAsync(DateOnly.FromDateTime(clock.UtcNow), ct).ConfigureAwait(false);

        var canSeeUsage = Security.PermissionCheck.IsGranted(profile, GetRegistryUsageHandler.Permission);
        var usage = canSeeUsage
            ? await registries.CountTemplateUsageAsync(ct).ConfigureAwait(false)
            : null;
        var drafts = canSeeUsage
            ? await registries.ListDefinitionIdsWithDraftAsync(ct).ConfigureAwait(false)
            : null;

        // Ім'я автора опису — за тим самим правом, що використання й чернетка (D-86: ім'я, не логін).
        var updaterIds = canSeeUsage
            ? definitions.Where(d => d.DefinitionUpdatedByUserId is not null)
                .Select(d => d.DefinitionUpdatedByUserId!.Value).Distinct().ToList()
            : [];
        var updaterNames = canSeeUsage
            ? await registries.GetUserDisplayNamesAsync(updaterIds, ct).ConfigureAwait(false)
            : null;

        var byId = definitions.ToDictionary(d => d.Id);

        IReadOnlySet<int> hidden = permits is null
            ? new HashSet<int>()
            : await permits.ListHiddenRegistryIdsAsync(ct).ConfigureAwait(false);

        IReadOnlySet<int> headerIds = new HashSet<int>();
        if (includePermitHeaders && permits is not null && hidden.Count > 0)
        {
            headerIds = await permits.ListPublishedHeaderRegistryIdsAsync(ct).ConfigureAwait(false);
            hidden = hidden.Where(id => !headerIds.Contains(id)).ToHashSet();
        }

        // PRMG: прихований реєстр групи - ціль Lookup, а не довідник. Без прапора його в переліку немає; з прапором віддаються
        // лише АКТИВНІ групи (деактивована не обирається новою ціллю), з описом для вибору цілі.
        var groupBriefs = permitGroups is null
            ? new Dictionary<int, PermitGroupBrief>()
            : (await permitGroups.ListBriefAsync(ct).ConfigureAwait(false)).ToDictionary(g => g.RegistryDefId);
        hidden = hidden.Concat(groupBriefs.Keys).ToHashSet();
        var shownGroups = includePermitHeaders
            ? groupBriefs.Values.Where(g => g.IsActive).Select(g => g.RegistryDefId).ToHashSet()
            : [];

        return definitions
            .Where(d => !hidden.Contains(d.Id) || shownGroups.Contains(d.Id))
            .Where(d => !RegistryAccess.IsDenied(profile, d.Id))
            .Select(d => new RegistryDefDto(
                d.Id,
                d.Code,
                d.NameL10n,

                // Ієрархічність — властивість опису: довідник ієрархічний тоді,
                // коли має поле-посилання на самого себе. Окремого прапорця в
                // схемі немає, а рахувати його по записах означало б читати
                // тисячі рядків заради одного bool у переліку метаданих.
                IsHierarchical: d.Fields.Any(f => f.RefRegistryDefId == d.Id),
                d.IsTemporal,
                d.SourceKind,
                d.Fields
                    .OrderBy(f => f.Ordinal)
                    .Select(f => new RegistryFieldDto(
                        f.Id, f.Code, f.NameL10n, f.DataType.ToString(),
                        f.IsRequired,

                        // Звужувати доступ можна за ключовими полями: саме їх
                        // бере RoleAssignment.ScopeJson. Решта для звуження
                        // недоступна — інакше область прав залежала б від
                        // необов'язкового атрибута.
                        IsScopeField: f.IsKey,
                        f.RefRegistryDefId,
                        f.UnitId,
                        IsRetired: f.IsRetired))
                    .ToList(),
                EntryCount: entryCounts.GetValueOrDefault(d.Id),
                DefinitionVersion: d.DefinitionVersion,
                DataChangedAt: d.DataChangedAt,
                UsedInColumns: usage is null ? null : usage.GetValueOrDefault(d.Id)?.Columns ?? 0,
                UsedInTemplates: usage is null ? null : usage.GetValueOrDefault(d.Id)?.Templates ?? 0,
                HasDraft: drafts?.Contains(d.Id),
                UpdatedAt: d.DefinitionUpdatedAt,
                UpdatedByDisplayName: d.DefinitionUpdatedByUserId is { } updater
                    ? updaterNames?.GetValueOrDefault(updater)
                    : null,
                AsOfRequired: RequiresAsOf(d, byId),
                DescriptionL10n: groupBriefs.TryGetValue(d.Id, out var brief) ? brief.DescriptionL10n : null,
                Kind: brief is not null
                    ? RegistryDefKind.PermitGroup
                    : headerIds.Contains(d.Id) ? RegistryDefKind.PermitHeader : RegistryDefKind.Dictionary))
            .ToList();
    }

    /// <summary>
    /// Чи вимагає читання записів довідника <c>asOf</c> (D1-06): він сам темпоральний або темпоральний
    /// будь-який батько його ланцюжка композиції - те саме правило, що в <c>GetRegistryEntriesHandler</c> і
    /// <c>GetRegistryRowsHandler</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Прапорця <c>IsTemporal</c> клієнту мало: частина композиції сама нетемпоральна (це правило опису), але під
    /// темпоральним батьком читається лише з датою, і піцкер без неї отримував <c>422</c>. Цикл композицій опис
    /// забороняє, але обхід зупиняється на баченому довіднику.
    /// </remarks>
    private static bool RequiresAsOf(RegistryDef definition, Dictionary<int, RegistryDef> byId)
    {
        if (definition.IsTemporal)
        {
            return true;
        }

        var seen = new HashSet<int> { definition.Id };
        var child = definition;

        while (child.Fields.FirstOrDefault(f => f.RelationKind == RegistryRelationKind.Composition
                                                && f.RefRegistryDefId is not null) is { } field
               && seen.Add(field.RefRegistryDefId!.Value)
               && byId.TryGetValue(field.RefRegistryDefId.Value, out var parent))
        {
            if (parent.IsTemporal)
            {
                return true;
            }

            child = parent;
        }

        return false;
    }
}

/// <summary>
/// Перемикання master-джерела <b>набором довідників</b> (ФВ-8.9, ФВ-13.10).
/// </summary>
/// <remarks>
/// ⛔ У відкритому періоді заборонено — <c>ECR-REG-0422</c>. Причина не
/// технічна: master визначає, чий набір записів вважається істинним, і зміна
/// посеред періоду означала б, що частина документів заповнена за одним
/// переліком дозволів, а частина — за іншим, без жодної позначки в даних.
///
/// ⛔ Операція <b>над набором</b>, а не над одним довідником, і сутності
/// «група довідників» немає навмисно. Група — це факт ОДНОГО перемикання, а
/// не властивість довідника: через рік після переходу всі довідники будуть
/// у <c>Local</c>, групи виконають свою роль і лишаться в базі довідником
/// довідників, який ніхто не оновлює. Наступний, хто заводитиме довідник,
/// побачить поле «група» і питатиме, що туди писати.
///
/// ⚠ Уся інформація, заради якої була б потрібна група, зберігається в
/// АУДИТІ: один запис із повним набором кодів і причиною. Через рік видно,
/// що саме перемикали разом — і це все, що від групи потрібно.
/// </remarks>
public sealed class SwitchRegistrySourceHandler(
    IRegistryStore registries,
    IUnitOfWork uow,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>
    /// Право на перемикання master — <b>небезпечне</b> (<c>ФВ-6.12</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Не <c>Registry.EditDefinition</c>. Перемикання master — це крок
    /// поетапного переходу (<c>ФВ-11.4</c>), а не правка визначення
    /// довідника: воно міняє, чия система вважається джерелом істини для
    /// цілого блоку даних. Право видається поіменно і в seed не має ніхто.
    /// </remarks>
    public const string Permission = "Integration.Manage";

    /// <summary>Перемикає master для всього набору однією транзакцією.</summary>
    /// <param name="registryCodes">Коди довідників; порожній набір — помилка.</param>
    /// <param name="kind">Нове джерело для всіх.</param>
    /// <param name="reason">Причина; потрапляє в аудит разом із набором.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки довідників справді змінили джерело.</returns>
    /// <exception cref="NotFoundException">Хоча б одного довідника немає — <c>ECR-REG-0404</c>.</exception>
    /// <exception cref="BusinessRuleException">Порожній набір, дублі, порожня причина або відкритий період.</exception>
    public async Task<int> HandleAsync(
        IReadOnlyList<string> registryCodes,
        RegistrySourceKind kind,
        string reason,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryCodes);

        var profile = await Security.PermissionCheck
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401",
                "Анонімний запит не змінює довідники.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        if (registryCodes.Count == 0)
        {
            throw new BusinessRuleException(
                "ECR-REG-0422",
                "Набір довідників порожній: перемикати нічого.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0422.emptySwitchSet" });
        }

        // Прохід по відмовах 2: `[null]` чи порожній код падав 500 на ключі словника нижче.
        if (registryCodes.Any(string.IsNullOrWhiteSpace))
        {
            throw new BusinessRuleException(
                "ECR-REG-0422",
                "Набір довідників містить порожній код.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0422.switchCodeEmpty" });
        }

        // ⚠ Дубль у наборі — не дрібниця. Він означає, що набір складали не
        // руками, а зліпили з двох переліків, і другий міг містити зайве.
        var duplicates = registryCodes
            .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        if (duplicates.Count > 0)
        {
            throw new BusinessRuleException(
                "ECR-REG-0422",
                $"Коди повторюються в наборі: {string.Join(", ", duplicates)}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.duplicateCodes",
                    ["codes"] = string.Join(", ", duplicates),
                });
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            // ⛔ Причина обов'язкова: через рік питання «навіщо перемикали цей
            // набір разом» — єдине, на яке треба буде відповісти, і відповідь
            // має бути в журналі, а не в чиїйсь пам'яті.
            throw new BusinessRuleException(
                "ECR-REG-0422",
                "Причина перемикання master обов'язкова.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0422.switchReasonRequired" });
        }

        // ⛔ СПЕРШУ розв'язуються ВСІ коди, і лише потім міняється хоч що
        // одне. Невідомий код у переліку означає, що набір складено помилково,
        // і перемкнути «те, що знайшлося», було б гірше за відмову: половина
        // блоку опинилася б в одному режимі, половина в іншому, і ніхто б не
        // знав, де межа.
        //
        // ⛔ Рядок `RD-06`: розв'язуються вони ОДНИМ запитом, а не
        // `FindDefinitionAsync` у циклі. Набір — це блок довідників (десятки),
        // і по запиту на код означало десятки звернень заради операції, яка
        // далі робить рівно одне збереження.
        //
        // ⚠ `AsNoTracking` тут НЕ додається, і це не недогляд: нижче
        // `definition.SwitchSource(kind)` і `SaveChangesAsync`. Невідстежувані
        // сутності зробили б перемикання порожньою операцією — причому
        // МОВЧКИ: `changed.Count` рахує доменні об'єкти в пам'яті й лишився б
        // тим самим, аудит записався б, а таблиця не змінилася б.
        // PRMG: master прихованого реєстру групи типів дозволів не перемикається (він не має зовнішнього джерела).
        foreach (var managedCode in registryCodes)
        {
            Permits.Groups.PermitGroupRegistryGuard.RequireNotManaged(managedCode.Trim());
        }

        var found = await registries.FindDefinitionsAsync(registryCodes, ct).ConfigureAwait(false);

        var byCode = new Dictionary<string, RegistryDef>(
            found.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var definition in found)
        {
            byCode.TryAdd(definition.Code, definition);
        }

        var definitions = new List<RegistryDef>(registryCodes.Count);

        foreach (var code in registryCodes)
        {
            // ⛔ L5-08: заборонений довідник — 404, як неіснуючий (перемикання не розкриває й не змінює його).
            if (byCode.TryGetValue(code, out var denied) && RegistryAccess.IsDenied(profile, denied.Id))
            {
                throw RegistryAccess.NotFound(code);
            }

            definitions.Add(
                byCode.TryGetValue(code, out var definition)
                    ? definition
                    : throw new NotFoundException(
                        "ECR-REG-0404",
                        $"Довідника «{code}» не існує.",
                        new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0404.registry", ["registryCode"] = code }));
        }

        // ⚠ Питання ставиться ОДИН раз на весь набір і ГЛОБАЛЬНО, а не по
        // проєкту: довідник один на всі проєкти, і перемикання «у закритому
        // проєкті» змінило б перелік записів у сусідньому, відкритому.
        if (await registries.HasOpenPeriodAsync(ct).ConfigureAwait(false))
        {
            throw new BusinessRuleException(
                "ECR-REG-0422",
                "Перемикання джерела заборонене, доки є відкриті періоди: частина документів "
                + "заповнилася б за одним переліком записів, частина — за іншим.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.openPeriod",
                    ["registryCodes"] = string.Join(",", registryCodes),
                    ["to"] = kind.ToString(),
                });
        }

        var changed = new List<object>(definitions.Count);

        foreach (var definition in definitions)
        {
            if (definition.SourceKind == kind)
            {
                // Той самий стан — не помилка, але й не подія. У наборі такі
                // трапляються постійно: перемикають блок, частина вже там.
                continue;
            }

            changed.Add(new { code = definition.Code, from = definition.SourceKind.ToString() });
            definition.SwitchSource(kind);

            // ⚠ Ревізія даних НЕ рухається: змінився власник довідника, а не
            // його вміст. Рухати її означало б інвалідувати кеш там, де нічого
            // не змінилося, і привчити клієнта ігнорувати ревізію.
        }

        if (changed.Count == 0)
        {
            return 0;
        }

        // ⛔ Q-244: аудит і фінальне збереження — одна транзакція
        // (`ExecuteInTransactionAsync`), а не просто «одне збереження»:
        // коментар класу вище стверджував «однією транзакцією» до цієї
        // правки, хоч аудит писався сирим SQL БЕЗ жодної відкритої
        // транзакції, а `SaveChangesAsync` комітив окремо.
        //
        // ⚠ ОДИН запис аудиту на весь набір, а не по запису на довідник.
        // Три записи поруч у журналі не відрізняються від трьох випадкових
        // перемикань, зроблених того ж дня, — а саме зв'язок між ними і є тим
        // єдиним, заради чого була б потрібна сутність «група».
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    ChangedAt: clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: "cfg.RegistryDef",

                    // Набір не має одного ідентифікатора; коди — у JSON нижче.
                    EntityId: 0,
                    ChangeClass: ChangeClass.Guarded,
                    Operation: "SwitchSourceSet",
                    OldJson: JsonSerializer.Serialize(new { registries = changed }),
                    NewJson: JsonSerializer.Serialize(
                        new { sourceKind = kind.ToString(), registryCodes }),
                    ChangeReason: reason,
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            // ⛔ Одне збереження на весь набір: або перемкнулися всі, або жоден.
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return changed.Count;
    }
}

/// <summary>
/// Видалення запису довідника (ФВ-8.6).
/// </summary>
/// <remarks>
/// ⛔ Запис, на який посилаються дані, не видаляється взагалі —
/// <c>ECR-REG-0409</c>. Правильний спосіб вивести його з обігу — закрити датою
/// через <see cref="SetEntryValidityHandler"/>: історія лишається читабельною,
/// а в нових періодах запис не пропонується.
/// <para>
/// Сам заборон тримає зовнішній ключ <c>doc.CellValue.ValueRegistryEntryId</c>
/// (ФВ-8.7). Перевірка тут існує, щоб віддати зрозумілий код замість помилки
/// провайдера — а не замість неї.
/// </para>
/// </remarks>
public sealed class DeleteRegistryEntryHandler(
    IRegistryStore registries,
    IUnitOfWork uow,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    Keys.RegistryKeyService? keys = null,
    FlaringRegistryLock? flaring = null)
{
    // ⚠ `keys` необов'язковий лише для тестів, що будують обробник руками (як в
    // `UpsertRegistryEntryHandler`); контейнер підставляє `RegistryKeyService` завжди. Що
    // видалення звільняє ключ на справжньому шляху, тримає `RegistryKeyLifecycleHttpTests`.

    /// <summary>Право на зміну даних довідника (`02-contracts.md` §9).</summary>
    public const string Permission = "Registry.EditData";

    /// <summary>Логічно видаляє запис, якщо на нього ніхто не посилається.</summary>
    /// <param name="registryCode">Довідник зі шляху запиту.</param>
    /// <param name="registryEntryId">Запис.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="dryRun">
    /// Прогін, який відкотиться (пробний прогін пакета): ревізію даних довідника й частин не піднімає
    /// (L5-13) — інакше кожна жива перевірка робила б справжній <c>UPDATE cfg.RegistryDef</c> і тримала його
    /// блокування до відкату.
    /// </param>
    /// <exception cref="NotFoundException">
    /// Запису немає — або він належить ІНШОМУ довіднику, ніж названий у шляху.
    /// </exception>
    /// <exception cref="BusinessRuleException">На запис посилаються дані — <c>ECR-REG-0409</c>.</exception>
    /// <remarks>
    /// ⚠ <paramref name="registryCode"/> не декоративний. Ідентифікатор запису
    /// наскрізний по всіх довідниках, тож без цієї звірки
    /// <c>DELETE /registries/FuelTypes/entries/{id запису EmissionSources}</c>
    /// мовчки видалив би чужий запис — «бо id збігся». Відповідь на таке —
    /// <c>404</c>, а не видалення і не <c>400</c>: для того, хто питає, запису
    /// в ЦЬОМУ довіднику справді не існує.
    /// </remarks>
    public async Task HandleAsync(string registryCode, long registryEntryId, CancellationToken ct, bool dryRun = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryCode);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401",
                "Анонімний запит не змінює довідники.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        // ⛔ S18: спершу довідник ЗА КОДОМ з маршруту і право на нього, лише потім запис. Доти запис
        // читався першим і право питалось на довідник ЗАПИСУ: запис схованого забороною довідника
        // відповідав `404 registryId` з його `registryDefId`, без гранта — `403`, а неіснуючий —
        // `404 registryEntry`. Три різні відповіді розкривали, що запис є і де він живе.
        var lookup = new RegistryLookup(registries, registryCode);
        await RegistryAccess
            .RequireAsync(access, currentUser, Permission, GrantLevel.Write, lookup, ct)
            .ConfigureAwait(false);

        var definition = await lookup.RequireAsync(ct).ConfigureAwait(false);
        var entry = await registries.FindEntryAsync(registryEntryId, ct).ConfigureAwait(false);

        // ⚠ Ідентифікатор запису наскрізний по всіх довідниках: запис ЧУЖОГО довідника — та сама
        // `404`, що й неіснуючий, а не видалення «бо id збігся».
        // ⛔ AN-92: уже видалений запис — теж `404` (як у правки, зміни чинності й читання): повторний
        // `DELETE` перезаписував `DeletedAt`/`DeletedByUserId`, піднімав ревізію даних довідника (скидаючи
        // кеш переліку) і писав другий запис журналу «Delete» про те, чого вже немає.
        if (entry is null || entry.IsDeleted || entry.RegistryDefId != definition.Id)
        {
            throw RegistryAccess.EntryNotFound(registryEntryId, registryCode);
        }

        // ⛔ D-211: запис External-довідника вручну не видаляється — master AF.
        ExternalRegistryGuard.EnsureManualEditAllowed(definition);

        // ✎ DESIGN-sg-flaring §5.7 (C4): видалення запису довідника факелів — його вікно зникає з замкнених періодів.
        await ExternalRegistryGuard.EnsureFlaringEditAllowedAsync(
                definition,
                () => Task.FromResult<IReadOnlyCollection<FlaringRegistryEdit>>([FlaringRegistryEdit.Remove(entry.Window)]),
                flaring,
                ct)
            .ConfigureAwait(false);

        // ⛔ RT-12 (ФВ-8.16, D-155): частини композиції з `Cascade` видаляються разом із батьком —
        // на всю глибину (потік → кейс → рядки складу). Частина з `Restrict` у набір не входить і
        // лишається посиланням ззовні — наявна відмова 409 `entryReferenced` нижче.
        var parts = await CascadePartsAsync(entry, ct).ConfigureAwait(false);

        // ⛔ D-211 + RT-12: каскад у External-довідник — та сама ручна правка його записів, лише
        // обхідним шляхом через батька. Опис кожного зачепленого довідника читається тут, до
        // перевірки посилань, і нижче лише отримує нову ревізію.
        var partRegistries = new List<RegistryDef>();
        foreach (var partRegistryId in parts.Select(p => p.RegistryDefId).Distinct().Where(id => id != definition.Id))
        {
            if (await registries.FindDefinitionByIdAsync(partRegistryId, ct).ConfigureAwait(false) is { } partRegistry)
            {
                // ⛔ L1-05: каскад видаляє записи ДОЧІРНІХ довідників — потрібен той самий доступ на запис і до них
                // (глобальне Registry.EditData або грант Write; заборона = 404), а не лише до батьківського.
                await RegistryAccess
                    .RequireAsync(access, currentUser, Permission, GrantLevel.Write, partRegistry.Id, ct)
                    .ConfigureAwait(false);

                ExternalRegistryGuard.EnsureManualEditAllowed(partRegistry);
                await ExternalRegistryGuard.EnsureFlaringEditAllowedAsync(
                        partRegistry,
                        () => Task.FromResult<IReadOnlyCollection<FlaringRegistryEdit>>(
                            [.. parts.Where(p => p.RegistryDefId == partRegistry.Id).Select(p => FlaringRegistryEdit.Remove(p.Window))]),
                        flaring,
                        ct)
                    .ConfigureAwait(false);
                partRegistries.Add(partRegistry);
            }
        }

        // ⚠ Без частин — рівно наявний підрахунок; з частинами — посилання ЗЗОВНІ набору: частина
        // посилається на батька полем композиції, а її видалення ще не збережено, тож запит до бази
        // побачив би її живою й не дав би видалити жодного батька з частинами.
        var references = parts.Count == 0
            ? await registries.CountReferencesAsync(registryEntryId, ct).ConfigureAwait(false)
            : await registries
                .CountReferencesFromOutsideAsync([registryEntryId, .. parts.Select(p => p.Id)], ct)
                .ConfigureAwait(false);
        if (references.Total > 0)
        {
            // ⛔ V-08: відмова несе не лише загальне число, а й розклад за
            // видами — «на запис посилаються 3 константи методології» людина
            // може піти й виправити, «3 посилання» — ні.
            var byKind = references.ByKind();

            throw new BusinessRuleException(
                "ECR-REG-0409",
                $"Запис «{entry.Code}» не видаляється: на нього посилаються — {references.Total} "
                + $"({string.Join(", ", byKind.Select(k => $"{k.Key}: {k.Value}"))}). "
                + "Закрийте його датою — історія лишиться читабельною, а в нових періодах він не пропонуватиметься.",
                new Dictionary<string, object?>
                {
                    // Сирі числа лишаються для клієнта; резолвер підставляє лише рядки.
                    ["messageKey"] = "err.ECR-REG-0409.entryReferenced",
                    ["code"] = entry.Code,
                    ["referenceCount"] = references.Total.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["registryEntryId"] = registryEntryId,
                    ["references"] = references.Total,
                    ["referenceKinds"] = byKind,
                });
        }

        entry.SoftDelete(userId, clock.UtcNow);

        // ⚠ Той самий `definition`, що вже прочитаний вище для звірки коду.
        // Повторне читання тут було б другим запитом за тим самим рядком — і,
        // що гірше, другою правдою про те, який саме довідник змінюється.
        //
        // ⛔ L5-13: не в прогоні, що відкотиться (`dryRun` пакета) — ревізію підніме справжній запис.
        if (!dryRun)
        {
            definition.BumpDataRevision();
        }

        // Частини: логічне видалення й ревізія КОЖНОГО зачепленого довідника — інакше кеш
        // переліку складу (ключ — ревізія довідника) віддавав би видалені рядки.
        foreach (var part in parts)
        {
            part.SoftDelete(userId, clock.UtcNow);
        }

        if (!dryRun)
        {
            foreach (var partRegistry in partRegistries)
            {
                partRegistry.BumpDataRevision();
            }
        }

        // ⛔ Слід у журналі структурних змін — як у сусідньої дії над тим самим
        // записом (`SetEntryValidityHandler`, `Operation = "SetValidity"`). Без
        // нього видалення лишало по собі лише прапорці `IsDeleted`/`DeletedAt`
        // на самому рядку: побачити «хто прибрав запис, на який учора ще
        // посилалися» можна було тільки в самому довіднику, і тільки доти, доки
        // його не видалять удруге. Журнал довідника (`GET …/{code}/history`)
        // при цьому мовчав, хоч відповідає саме на таке питання.
        //
        // ⚠ Аудит і збереження — ОДНІЄЮ транзакцією (`Q-244`): інакше збій між
        // ними лишає журнал і довідник у різних станах.
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ RT-10b: видалений запис ключ не тримає (`IsLive = 0`). Без цього рядок ключа
            // лишався живим, і новий запис із тим самим ключем отримував 409 від запису,
            // якого вже немає.
            if (keys is not null)
            {
                await keys.ReleaseAsync(entry, innerCt).ConfigureAwait(false);

                // ⛔ RT-12: частини звільняють свої ключі в тій самій транзакції (ФВ-8.16) —
                // інакше новий рядок складу з тим самим ключем отримав би 409 від видаленого.
                foreach (var part in parts)
                {
                    await keys.ReleaseAsync(part, innerCt).ConfigureAwait(false);
                }
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // ⚠ Один запис журналу на дію людини, як і досі; частини — переліком у ньому ж.
            var codesByRegistry = partRegistries.ToDictionary(r => r.Id, r => r.Code);
            codesByRegistry[definition.Id] = definition.Code;
            await audit.WriteStructureChangeAsync(
                new StructureChangeRecord(
                    ChangedAt: clock.UtcNow,
                    TemplateVersionId: 0,
                    EntityType: "dic.RegistryEntry",
                    EntityId: checked((int)registryEntryId),
                    ChangeClass: ChangeClass.Breaking,
                    Operation: "Delete",
                    OldJson: parts.Count == 0
                        ? JsonSerializer.Serialize(new { registry = definition.Code, code = entry.Code })
                        : JsonSerializer.Serialize(new
                        {
                            registry = definition.Code,
                            code = entry.Code,
                            cascade = parts.Select(p => new
                            {
                                registry = codesByRegistry.GetValueOrDefault(p.RegistryDefId),
                                code = p.Code,
                            }),
                        }),
                    NewJson: null,
                    ChangeReason: parts.Count == 0
                        ? $"Записів довідника «{definition.Code}» прибрано: 1."
                        : $"Записів довідника «{definition.Code}» прибрано: 1, разом із частинами композиції: {parts.Count}.",
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Логічно видаляє НАБІР записів одного довідника однією дією (NAE N3b, заміна рядків Air Limits).
    /// </summary>
    /// <remarks>
    /// Ті самі правила, що в <see cref="HandleAsync"/>, але набір читається, перевіряється й зберігається
    /// пакетом: право на довідник — раз; записи, каскад, посилання, ключі — запитами на набір; одне
    /// збереження; одна ревізія даних довідника на набір (а не N); журнал — рівно по одному запису
    /// <c>Delete</c> на кожен запис набору (пакетним <c>INSERT</c>). Посилання рахуються ЗЗОВНІ набору
    /// (як для частин композиції): набір видаляється разом. Блокуюче посилання — та сама відмова
    /// <c>ECR-REG-0409</c>, що й для одного запису: її кидає поштучний шлях для першого блокованого запису.
    /// <para>
    /// ⚠ Усе або нічого: виклик має бути всередині <see cref="IUnitOfWork.ExecuteInTransactionAsync"/> або сам
    /// відкриває його тут; збій відкочує і записи, і журнал.
    /// </para>
    /// </remarks>
    /// <param name="registryCode">Довідник зі шляху запиту.</param>
    /// <param name="registryEntryIds">Записи довідника.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Хоч одного запису немає, він видалений або з іншого довідника.</exception>
    /// <exception cref="BusinessRuleException">На запис посилаються дані — <c>ECR-REG-0409</c>.</exception>
    public async Task HandleManyAsync(string registryCode, IReadOnlyCollection<long> registryEntryIds, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryCode);
        ArgumentNullException.ThrowIfNull(registryEntryIds);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401",
                "Анонімний запит не змінює довідники.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var ids = registryEntryIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var lookup = new RegistryLookup(registries, registryCode);
        await RegistryAccess
            .RequireAsync(access, currentUser, Permission, GrantLevel.Write, lookup, ct)
            .ConfigureAwait(false);

        var definition = await lookup.RequireAsync(ct).ConfigureAwait(false);
        var found = (await registries.FindEntriesByIdsAsync(ids, ct).ConfigureAwait(false)).ToDictionary(e => e.Id);
        foreach (var id in ids)
        {
            if (!found.TryGetValue(id, out var candidate) || candidate.IsDeleted || candidate.RegistryDefId != definition.Id)
            {
                throw RegistryAccess.EntryNotFound(id, registryCode);
            }
        }

        ExternalRegistryGuard.EnsureManualEditAllowed(definition);

        // ✎ DESIGN-sg-flaring §5.7 (C4): видалення набору записів довідника факелів.
        await ExternalRegistryGuard.EnsureFlaringEditAllowedAsync(
                definition,
                () => Task.FromResult<IReadOnlyCollection<FlaringRegistryEdit>>([.. ids.Select(id => FlaringRegistryEdit.Remove(found[id].Window))]),
                flaring,
                ct)
            .ConfigureAwait(false);

        // Каскад: рівнями на весь набір; кожна частина приписана КОРЕНЮ, від якого вона дійшла (для журналу).
        var rootOf = ids.ToDictionary(id => id, id => id);
        var parts = new List<(RegistryEntry Entry, long Root)>();
        var level = ids.ToList();
        while (level.Count > 0)
        {
            var next = new List<long>();
            foreach (var child in await registries.ListCompositionChildrenAsync(level, ct).ConfigureAwait(false))
            {
                if (child.OnParentDelete != ParentDeletePolicy.Cascade || !rootOf.TryAdd(child.Entry.Id, rootOf[child.ParentEntryId]))
                {
                    continue;
                }

                parts.Add((child.Entry, rootOf[child.Entry.Id]));
                next.Add(child.Entry.Id);
            }

            level = next;
        }

        var partRegistries = new List<RegistryDef>();
        foreach (var partRegistryId in parts.Select(p => p.Entry.RegistryDefId).Distinct().Where(id => id != definition.Id))
        {
            if (await registries.FindDefinitionByIdAsync(partRegistryId, ct).ConfigureAwait(false) is { } partRegistry)
            {
                await RegistryAccess
                    .RequireAsync(access, currentUser, Permission, GrantLevel.Write, partRegistry.Id, ct)
                    .ConfigureAwait(false);

                ExternalRegistryGuard.EnsureManualEditAllowed(partRegistry);
                await ExternalRegistryGuard.EnsureFlaringEditAllowedAsync(
                        partRegistry,
                        () => Task.FromResult<IReadOnlyCollection<FlaringRegistryEdit>>(
                            [.. parts.Where(p => p.Entry.RegistryDefId == partRegistry.Id).Select(p => FlaringRegistryEdit.Remove(p.Entry.Window))]),
                        flaring,
                        ct)
                    .ConfigureAwait(false);
                partRegistries.Add(partRegistry);
            }
        }

        var everything = ids.Concat(parts.Select(p => p.Entry.Id)).ToList();
        var references = await registries.CountReferencesFromOutsideAsync(everything, ct).ConfigureAwait(false);
        if (references.Total > 0)
        {
            // Блокування: той самий текст відмови, що й у поштучному шляху, — для першого блокованого запису.
            // Its numbers are its own and those of its parts. One question for the set: each of them scans the archive.
            var byEntry = await registries.CountReferencesByEntryAsync(everything, ct).ConfigureAwait(false);
            var ownParts = parts.ToLookup(p => p.Root, p => p.Entry.Id);
            foreach (var id in ids)
            {
                var one = ownParts[id].Prepend(id)
                    .Aggregate(RegistryEntryReferences.None, (sum, own) => sum.Plus(byEntry.GetValueOrDefault(own, RegistryEntryReferences.None)));
                if (one.Total > 0)
                {
                    throw ReferencedRefusal(found[id], id, one);
                }
            }

            throw ReferencedRefusal(found[ids[0]], ids[0], references);
        }

        var now = clock.UtcNow;
        foreach (var id in ids)
        {
            found[id].SoftDelete(userId, now);
        }

        foreach (var part in parts)
        {
            part.Entry.SoftDelete(userId, now);
        }

        definition.BumpDataRevision();
        foreach (var partRegistry in partRegistries)
        {
            partRegistry.BumpDataRevision();
        }

        var codesByRegistry = partRegistries.ToDictionary(r => r.Id, r => r.Code);
        codesByRegistry[definition.Id] = definition.Code;

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            if (keys is not null)
            {
                await keys.ReleaseManyAsync([.. ids.Select(id => found[id]), .. parts.Select(p => p.Entry)], innerCt)
                    .ConfigureAwait(false);
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            var records = new List<StructureChangeRecord>(ids.Count);
            foreach (var id in ids)
            {
                var entry = found[id];
                var own = parts.Where(p => p.Root == id).Select(p => p.Entry).ToList();
                records.Add(new StructureChangeRecord(
                    ChangedAt: now,
                    TemplateVersionId: 0,
                    EntityType: "dic.RegistryEntry",
                    EntityId: checked((int)id),
                    ChangeClass: ChangeClass.Breaking,
                    Operation: "Delete",
                    OldJson: own.Count == 0
                        ? JsonSerializer.Serialize(new { registry = definition.Code, code = entry.Code })
                        : JsonSerializer.Serialize(new
                        {
                            registry = definition.Code,
                            code = entry.Code,
                            cascade = own.Select(p => new { registry = codesByRegistry.GetValueOrDefault(p.RegistryDefId), code = p.Code }),
                        }),
                    NewJson: null,
                    ChangeReason: own.Count == 0
                        ? $"Записів довідника «{definition.Code}» прибрано: 1."
                        : $"Записів довідника «{definition.Code}» прибрано: 1, разом із частинами композиції: {own.Count}.",
                    ChangedByUserId: userId,
                    CorrelationId: currentUser.CorrelationId));
            }

            await audit.WriteStructureChangesAsync(records, innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static BusinessRuleException ReferencedRefusal(RegistryEntry entry, long registryEntryId, RegistryEntryReferences references)
    {
        var byKind = references.ByKind();
        return new BusinessRuleException(
            "ECR-REG-0409",
            $"Запис «{entry.Code}» не видаляється: на нього посилаються — {references.Total} "
            + $"({string.Join(", ", byKind.Select(k => $"{k.Key}: {k.Value}"))}). "
            + "Закрийте його датою — історія лишиться читабельною, а в нових періодах він не пропонуватиметься.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REG-0409.entryReferenced",
                ["code"] = entry.Code,
                ["referenceCount"] = references.Total.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["registryEntryId"] = registryEntryId,
                ["references"] = references.Total,
                ["referenceKinds"] = byKind,
            });
    }

    /// <summary>
    /// Частини композиції з <c>Cascade</c>, що видаляються разом із записом, — на всю глибину
    /// (RT-12, FEATURE-REGISTRY-TABLES §4.8).
    /// </summary>
    /// <param name="root">Запис, який видаляють.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Відстежувані частини всіх рівнів, без <paramref name="root"/>.</returns>
    /// <remarks>
    /// ⚠ Обхід рівнями: один запит на рівень, а не на запис. Частина з <c>Restrict</c> сюди не
    /// потрапляє і далі вниз не розгортається: вона лишається посиланням ззовні набору, і
    /// видалення відмовляє як для будь-якого іншого посилання.
    ///
    /// ⚠ Уже бачений запис удруге не береться: цикл композицій забороняє опис, але дані могли
    /// прийти повз нього — тоді обхід зупиняється, а не крутиться.
    /// </remarks>
    private async Task<IReadOnlyList<RegistryEntry>> CascadePartsAsync(RegistryEntry root, CancellationToken ct)
    {
        var seen = new HashSet<long> { root.Id };
        var parts = new List<RegistryEntry>();
        List<long> level = [root.Id];

        while (level.Count > 0)
        {
            var children = await registries.ListCompositionChildrenAsync(level, ct).ConfigureAwait(false);

            var next = new List<long>();
            foreach (var child in children)
            {
                if (child.OnParentDelete != ParentDeletePolicy.Cascade || !seen.Add(child.Entry.Id))
                {
                    continue;
                }

                parts.Add(child.Entry);
                next.Add(child.Entry.Id);
            }

            level = next;
        }

        return parts;
    }
}
