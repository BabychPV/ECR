// src/Ecr.Application/Sources/SourceEntityHandlers.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Sources;

/// <summary>
/// Заводить сутність збору з каталогу джерела (<c>ФВ-13.11</c>, <c>ФВ-13.13</c>).
/// Право <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ До цього обробника <c>new SourceEntity(</c> траплявся лише в тестах і сіді:
/// з вебу сутність збору не заводилась, тобто «сутність збору — дані, які
/// налаштовуються у вебі» (ФВ-13.11) лишалося написаним і нічиїм.
///
/// ⚠ Каталог джерела тут НЕ перечитується. Код, підпис і шлях приходять із
/// позиції каталогу, яку людина щойно обрала у формі
/// (<c>GET /data-sources/{id}/catalog</c>); повторне звернення до чужої
/// системи зробило б заведення конфігурації залежним від того, чи відповідає
/// PI саме зараз, — а збір за неіснуючим кодом і так видно в журналі покриття.
///
/// ✎ AN-40 / L9-27: виняток — КОРІНЬ каталогу, і лише для шляхів AF
/// (<c>\\сервер\база\…</c>). Шухляда одного з'єднання, перевикористана для
/// іншого, слала шлях каталогу A з <c>dataSourceId</c> B, і сервер це приймав:
/// сутність B збирала б дані бази A. Тому, коли корінь каталогу з'єднання
/// читається, шлях мусить лежати в одній із його баз AF — інакше
/// <c>422 sourceEntityPathForeign</c>. Корінь не прочитався (джерело лежить,
/// межа очікування, не AF) — перевірка пропускається, і заведення не залежить
/// від доступності PI, як і раніше.
/// </remarks>
public sealed class CreateSourceEntityHandler(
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
    /// <summary>Право на керування інтеграцією (`02-contracts.md` §9).</summary>
    public const string Permission = "Integration.Manage";

    /// <summary>Операція в журналі структурних змін (<c>ФВ-12.10</c>).</summary>
    public const string AuditOperation = "CreateSourceEntity";

    /// <summary>Стеля коду — ширина колонки <c>ext.SourceEntity.Code</c>.</summary>
    public const int MaxCodeLength = 200;

    /// <summary>Стеля підпису й шляху — ширина колонок <c>DisplayName</c>/<c>EntityPath</c>.</summary>
    public const int MaxTextLength = 400;

    /// <summary>Заводить сутність.</summary>
    /// <param name="command">Позиція каталогу й з'єднання.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="NotFoundException">З'єднання немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// Код порожній чи задовгий (<c>ECR-REQ-0422</c>) або вже зайнятий у цьому
    /// з'єднанні (<c>ECR-INT-0409</c>).
    /// </exception>
    public async Task<SourceEntityDto> HandleAsync(CreateSourceEntityCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var code = command.Code?.Trim() ?? string.Empty;
        var kind = command.SourceKind ?? RegistrySourceKind.External;

        if (code.Length is 0 or > MaxCodeLength
            || command.DisplayName?.Length > MaxTextLength
            || command.EntityPath?.Length > MaxTextLength
            || !Enum.IsDefined(kind))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Код сутності — від 1 до {MaxCodeLength} символів, підпис і шлях — до {MaxTextLength}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.sourceEntityInvalid",
                    ["maxCode"] = MaxCodeLength,
                    ["maxText"] = MaxTextLength,
                });
        }

        var dataSource = await ListDataSourcesHandler
            .FindAsync(dataSources, command.DataSourceId, ct)
            .ConfigureAwait(false);

        // ⚠ Перевірка ДО запису, а не спіймане порушення UQ_SourceEntity:
        // інакше відмова доїхала б як збій бази, а не як «такий код уже є».
        var entityKind = command.Kind ?? InferKind(code);
        if (!Enum.IsDefined(entityKind) || entityKind == SourceEntityKind.Unclassified)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Невідомий вид сутності збору.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.sourceEntityInvalid", ["maxCode"] = MaxCodeLength, ["maxText"] = MaxTextLength });
        }

        foreach (var taken in DuplicateKindsOf(entityKind))
        {
            if (await sources.FindSourceEntityIdAsync(dataSource.Id, taken, code, ct).ConfigureAwait(false) is not null)
            {
                throw CodeTaken(dataSource.Code, code);
            }
        }

        var owner = await ResolveOwnerAsync(dataSource, entityKind, code, ct).ConfigureAwait(false);

        // ⚠ Спершу нормалізація, потім перевірка бази AF: токен навігації каталогу — не шлях.
        var path = NormalizePath(command.EntityPath);
        await RequirePathOfSourceAsync(dataSource, path, ct).ConfigureAwait(false);

        var entity = new SourceEntity(dataSource.Id, code, kind, entityKind, owner);
        entity.Describe(Blank(command.DisplayName), path);
        entity.SetKeyAttribute(command.KeyAttribute);

        // ФВ-12.10: заведення сутності збору лишає слід у журналі структурних змін (в одній транзакції).
        SourceEntity? created = null;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            created = await sources.AddSourceEntityAsync(entity, innerCt).ConfigureAwait(false);

            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.SourceEntityType, created.Id, AuditOperation,
                oldJson: null, newJson: IntegrationConfigAudit.Snapshot(created),
                reason: IntegrationConfigAudit.Reason("integrationAudit.sourceEntityCreated", ("entity", created.Code), ("connection", dataSource.Code)), innerCt)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return SourceEntityDto.From(created!);
    }

    /// <summary>
    /// Відмова «код сутності в цьому з'єднанні зайнятий» (<c>409 ECR-INT-0409 sourceEntityDuplicate</c>): спільна для
    /// перевірки обробника й для порушення <c>UQ_SourceEntity</c> у сховищі (B158 c4, програш гонки).
    /// </summary>
    /// <param name="dataSourceCode">Код з'єднання.</param>
    /// <param name="code">Код сутності.</param>
    public static BusinessRuleException CodeTaken(string dataSourceCode, string code)
        => new(
            ErrorCodes.EntityFieldMapStateConflict,
            $"У з'єднання «{dataSourceCode}» вже є сутність збору з кодом «{code}».",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-INT-0409.sourceEntityDuplicate",
                ["code"] = code,
                ["dataSource"] = dataSourceCode,
            });

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Шлях сутності для запису: порожній — <c>null</c>; той, що починається з <c>?</c>, — теж <c>null</c>
    /// (L-рев'ю #1092).
    /// </summary>
    /// <param name="value">Шлях із позиції каталогу.</param>
    /// <remarks>
    /// ⛔ <c>?template=…</c>, <c>?element=…</c> — токени навігації каталогу (позиція шаблону чи атрибута без шляху AF),
    /// а не шлях: <c>?</c> заборонений в іменах AF, тож справжній шлях із нього не починається. Записаний як
    /// <c>EntityPath</c>, такий токен збір читав би як адресу точки.
    /// </remarks>
    public static string? NormalizePath(string? value)
    {
        var path = Blank(value);

        return path is not null && path.StartsWith('?') ? null : path;
    }

    /// <summary>
    /// Види, у яких той самий код означає дубль нової сутності: для видів, що збирають точки за кодом
    /// (<c>Element</c>, <c>Attribute</c>), — обидва, бо старий рядок <c>Element</c> з кодом <c>x|y</c> і новий
    /// <c>Attribute</c> <c>x|y</c> (вид за кодом, <see cref="InferKind"/>) збирали б ту саму точку двічі
    /// (L-рев'ю #1092); для решти — лише власний вид (<c>UQ_SourceEntity</c> = DataSourceId, Kind, Code).
    /// </summary>
    /// <param name="kind">Вид нової сутності.</param>
    /// <remarks>
    /// Атрибут шаблону (<c>TemplateAttribute</c>) лишається з перевіркою власного виду: його код
    /// <c>шаблон|атрибут</c> розгортається на елементи шаблону й іменує не ту точку, що <c>елемент|атрибут</c>.
    /// </remarks>
    public static IReadOnlyList<SourceEntityKind> DuplicateKindsOf(SourceEntityKind kind)
        => kind is SourceEntityKind.Element or SourceEntityKind.Attribute
            ? [SourceEntityKind.Element, SourceEntityKind.Attribute]
            : [kind];

    /// <summary>Вид за кодом, коли клієнт його не передав: <c>елемент|атрибут</c> — атрибут елемента, інакше — елемент.</summary>
    /// <param name="code">Код сутності.</param>
    public static SourceEntityKind InferKind(string code)
        => code.Contains('|', StringComparison.Ordinal) ? SourceEntityKind.Attribute : SourceEntityKind.Element;

    /// <summary>
    /// Власник нової сутності (DESIGN-PI-FLOW §1, Q2 «атрибут сам собі не належить»): атрибут шаблону — шаблон
    /// елементів, атрибут шаблону подій — шаблон подій (обидва обов'язкові, інакше <c>422 sourceEntityOwnerMissing</c>);
    /// атрибут елемента — елемент, якщо його заведено (необов'язково); решта — без власника.
    /// </summary>
    private async Task<int?> ResolveOwnerAsync(DataSource dataSource, SourceEntityKind kind, string code, CancellationToken ct)
    {
        SourceEntityKind? ownerKind = kind switch
        {
            SourceEntityKind.TemplateAttribute => SourceEntityKind.ElementTemplate,
            SourceEntityKind.EventTemplateAttribute => SourceEntityKind.EventTemplate,
            SourceEntityKind.Attribute => SourceEntityKind.Element,
            _ => null,
        };
        var required = kind is SourceEntityKind.TemplateAttribute or SourceEntityKind.EventTemplateAttribute;

        if (ownerKind is null)
        {
            return null;
        }

        var bar = code.IndexOf('|', StringComparison.Ordinal);
        var ownerCode = bar > 0 ? code[..bar] : string.Empty;
        var ownerId = ownerCode.Length == 0
            ? null
            : await sources.FindSourceEntityIdAsync(dataSource.Id, ownerKind.Value, ownerCode, ct).ConfigureAwait(false);

        if (ownerId is null && required)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Спершу заведіть власника «{ownerCode}» ({ownerKind}) у з'єднанні «{dataSource.Code}»: атрибут сам собі не належить.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.sourceEntityOwnerMissing",
                    ["owner"] = ownerCode,
                    ["dataSource"] = dataSource.Code,
                });
        }

        return ownerId;
    }

    /// <summary>
    /// База AF шляху — <c>\\сервер\база</c>; <c>null</c> — шлях не AF (SQL-джерело, відносний шлях) або коротший
    /// за «сервер\база\елемент».
    /// </summary>
    /// <param name="path">Шлях з каталогу.</param>
    public static string? AfDatabaseOf(string? path)
    {
        if (path is null || !path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = path[2..].Split('\\');

        return parts.Length < 3 || parts[0].Length == 0 || parts[1].Length == 0 || parts[2].Length == 0
            ? null
            : $@"\\{parts[0]}\{parts[1]}";
    }

    /// <summary>
    /// Шлях AF має лежати в базі, яку віддає корінь каталогу з'єднання (L9-27); коли корінь не прочитано —
    /// без перевірки.
    /// </summary>
    private async Task RequirePathOfSourceAsync(DataSource dataSource, string? path, CancellationToken ct)
    {
        var database = AfDatabaseOf(path);
        if (database is null)
        {
            return;
        }

        HashSet<string> known;
        using (var deadline = catalogPolicy.StartDeadline())
        using (var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token))
        {
            try
            {
                var roots = await catalog.BrowseAsync(dataSource.Id, null, bounded.Token).ConfigureAwait(false);
                known = new HashSet<string>(
                    roots.Select(r => AfDatabaseOf(r.EntityPath)).OfType<string>(),
                    StringComparer.OrdinalIgnoreCase);
            }

            // ⚠ Будь-яка відмова читання — «не знаємо», а не «чуже»: заведення конфігурації не залежить від того,
            // чи відповідає PI саме зараз (див. remarks класу). Скасування самого запиту — не ковтається.
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return;
            }
        }

        if (known.Count == 0 || known.Contains(database))
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.RequestInvalid,
            $"Шлях «{path}» не належить каталогу з'єднання «{dataSource.Code}»: його база AF — {string.Join(", ", known.Order(StringComparer.OrdinalIgnoreCase))}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REQ-0422.sourceEntityPathForeign",
                ["path"] = path,
                ["dataSource"] = dataSource.Code,
                ["database"] = string.Join(", ", known.Order(StringComparer.OrdinalIgnoreCase)),
            });
    }
}

/// <summary>
/// Прив'язує сутність збору до довідника або відв'язує її (<c>ФВ-8.11</c>).
/// Право <c>Integration.Manage</c> і право редагувати дані довідника
/// (<c>Registry.EditData</c> або грант <c>Write</c>) — цільового й поточного.
/// </summary>
/// <remarks>
/// ⚠ Прив'язка — передумова мапінгу на поле довідника: саме за нею
/// <see cref="CreateEntityFieldMapHandler"/> відрізняє «своє» поле від поля
/// сусіднього довідника.
/// </remarks>
public sealed class BindSourceEntityRegistryHandler(
    ICollectionStore sources,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Операція в журналі структурних змін (<c>ФВ-12.10</c>).</summary>
    public const string AuditOperation = "BindSourceEntityRegistry";

    /// <summary>Прив'язує (<paramref name="registryDefId"/>) або відв'язує (<c>null</c>).</summary>
    /// <param name="sourceEntityId">Сутність збору.</param>
    /// <param name="registryDefId">Довідник; <c>null</c> — відв'язати.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="NotFoundException">Сутності чи довідника немає.</exception>
    /// <exception cref="AccessDeniedException">
    /// Немає <c>Integration.Manage</c> або права на дані цільового чи поточного довідника.
    /// </exception>
    public async Task<SourceEntityDto> HandleAsync(int sourceEntityId, int? registryDefId, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAsync(access, currentUser, CreateSourceEntityHandler.Permission, ct)
            .ConfigureAwait(false);

        var entity = await sources.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.SourceEntityNotFound,
                $"Сутності джерела {sourceEntityId} немає або вона вимкнена.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                    ["id"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
                });

        if (registryDefId is { } id
            && !await sources.RegistryDefExistsAsync(id, ct).ConfigureAwait(false))
        {
            throw new NotFoundException(
                ErrorCodes.RegistryEntryNotFound,
                $"Довідника {id} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0404.registryId",
                    ["registryDefId"] = id.ToString(CultureInfo.InvariantCulture),
                });
        }

        // ⛔ Одного Integration.Manage мало: після прив'язки синк пише в дані
        // довідника від імені svc-integration (FEATURE-REGISTRY-SYNC §3), тобто
        // прив'язка — це делегування права редагувати дані довідника. Тому
        // вимагається те саме, що й для запису даних цього довідника
        // (UpsertRegistryEntryHandler): Registry.EditData АБО грант Write на
        // RegistryDefId. Відв'язка й переприв'язка знімають синк із ПОТОЧНОГО
        // довідника — та сама вимога щодо нього. Судження розробки (D-202,
        // доповнення 2026-09-29), на підтвердження людиною.
        // Після 404 на неіснуючий довідник — порядок відмов лишається тим самим.
        if (registryDefId is { } target)
        {
            await RegistryAccess
                .RequireAsync(access, currentUser, UpsertRegistryEntryHandler.Permission, GrantLevel.Write, target, ct)
                .ConfigureAwait(false);
        }

        if (entity.RegistryDefId is { } current && current != registryDefId)
        {
            await RegistryAccess
                .RequireAsync(access, currentUser, UpsertRegistryEntryHandler.Permission, GrantLevel.Write, current, ct)
                .ConfigureAwait(false);
        }

        // ⛔ AN-34 L4-01: один довідник - одна сутність у з'єднанні. Зв'язки синку довідника
        // (dic.RegistryExternalKey) тримаються за парою (з'єднання, довідник) без сутності, тож
        // друга сутність змусила б кожну вважати зв'язки іншої «зниклими» й вимикати чужі записи
        // щопрогону. Перевірка ДО запису, а не спіймане порушення UQ_SourceEntity_Registry (його
        // ловить лише гонку - CollectionStore.SaveSourceEntityAsync). Після перевірок прав: чужу
        // прив'язку бачить лише той, кому дозволено прив'язувати.
        if (registryDefId is { } bindTo
            && entity.RegistryDefId != bindTo
            && await sources.RegistryBoundByOtherEntityAsync(entity.DataSourceId, bindTo, entity.Id, ct).ConfigureAwait(false))
        {
            throw AlreadyBound(entity.DataSourceId, bindTo);
        }

        var before = IntegrationConfigAudit.Snapshot(entity);
        entity.BindRegistry(registryDefId);

        // ФВ-12.10: прив'язка/відв'язка довідника — зміна мапінгу на рівні сутності; старий і новий стан у журналі.
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await sources.SaveSourceEntityAsync(entity, innerCt).ConfigureAwait(false);

            // Повторна прив'язка до того самого довідника нічого не змінила — шуму в журналі не пишемо.
            var after = IntegrationConfigAudit.Snapshot(entity);
            if (string.Equals(before, after, StringComparison.Ordinal))
            {
                return;
            }

            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.SourceEntityType, entity.Id, AuditOperation,
                before, after,
                reason: registryDefId is null
                    ? IntegrationConfigAudit.Reason("integrationAudit.sourceEntityUnbound", ("entity", entity.Code))
                    : IntegrationConfigAudit.Reason("integrationAudit.sourceEntityBound", ("entity", entity.Code), ("registry", registryDefId)),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return SourceEntityDto.From(entity);
    }

    /// <summary>Ключ каталогу: довідник цього з'єднання вже тримає інша сутність збору.</summary>
    public const string RegistryAlreadyBoundKey = "err.ECR-INT-0409.registryAlreadyBound";

    /// <summary>
    /// Відмова «довідник уже прив'язаний до іншої сутності цього з'єднання» (<c>409 ECR-INT-0409</c>):
    /// спільна для перевірки обробника й для порушення <c>UQ_SourceEntity_Registry</c> у сховищі.
    /// </summary>
    /// <param name="dataSourceId">З'єднання.</param>
    /// <param name="registryDefId">Довідник.</param>
    public static BusinessRuleException AlreadyBound(int dataSourceId, int registryDefId)
        => new(
            ErrorCodes.EntityFieldMapStateConflict,
            $"Довідник {registryDefId} уже прив'язаний до іншої сутності збору цього з'єднання ({dataSourceId}): " +
            "одному довіднику - одна сутність на з'єднання; спершу відв'яжіть іншу.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = RegistryAlreadyBoundKey,
                ["registryDefId"] = registryDefId.ToString(CultureInfo.InvariantCulture),
                ["dataSourceId"] = dataSourceId.ToString(CultureInfo.InvariantCulture),
            });
}

/// <summary>Налаштування нової сутності збору — позиція каталогу джерела.</summary>
/// <param name="DataSourceId">З'єднання.</param>
/// <param name="Code">Код у джерелі (<c>SourceCatalogItem.Code</c>).</param>
/// <param name="DisplayName">Підпис із каталогу.</param>
/// <param name="EntityPath">Шлях в ієрархії джерела.</param>
/// <param name="SourceKind">Хто master (ФВ-8.9); <c>null</c> — <c>External</c>, як у схемі.</param>
/// <param name="Kind">Вид сутності (<c>D-597</c>); <c>null</c> — за кодом (<see cref="CreateSourceEntityHandler.InferKind"/>).</param>
/// <param name="KeyAttribute">PI-FLOW-C2 (AC-8): атрибут бізнес-ключа; <c>null</c> — зіставлення за <c>ID</c>.</param>
public sealed record CreateSourceEntityCommand(
    int DataSourceId,
    string? Code,
    string? DisplayName,
    string? EntityPath,
    RegistrySourceKind? SourceKind,
    SourceEntityKind? Kind = null,
    string? KeyAttribute = null);

/// <summary>Сутність збору у відповіді на заведення чи прив'язку.</summary>
/// <param name="Id">Ідентифікатор <c>ext.SourceEntity</c>.</param>
/// <param name="DataSourceId">З'єднання.</param>
/// <param name="Code">Код у джерелі.</param>
/// <param name="DisplayName">Підпис.</param>
/// <param name="EntityPath">Шлях в ієрархії.</param>
/// <param name="SourceKind">Хто master.</param>
/// <param name="RegistryDefId">Довідник; <c>null</c> — не прив'язана.</param>
/// <param name="IsActive">Чи ввімкнено збір.</param>
/// <param name="OnMissingInSource">Політика синку: зникнення елемента в джерелі (<c>D-212</c>).</param>
/// <param name="ValidFromAttribute">Атрибут початку чинності; <c>null</c> — не синхронізується.</param>
/// <param name="ValidToAttribute">Атрибут кінця чинності; <c>null</c> — не синхронізується.</param>
/// <param name="ValidToInclusive">Кінець у джерелі — останній чинний день.</param>
/// <param name="Kind">Вид сутності в джерелі (<c>D-597</c>).</param>
/// <param name="OwnerEntityId">Сутність-власник; <c>null</c> — без власника.</param>
/// <param name="KeyAttribute">Атрибут бізнес-ключа (AC-8); <c>null</c> — зіставлення за <c>ID</c>.</param>
/// <param name="ReadMethod">Спосіб читання (integ-pi-source-wizard); <c>null</c> — наявні рядки, як раніше.</param>
/// <param name="SourceSql">Власний запит (лише спосіб <c>Sql</c>).</param>
/// <param name="Columns">Обрані колонки з ролями; <c>null</c> — набір не задано.</param>
/// <param name="ExternalElementId">✎ all1217-pi-data-flow: ID елемента AF, за яким читає збір; <c>null</c> — не визначено.</param>
/// <param name="ElementIdState">Стан ID елемента (звірка; <c>Ambiguous</c> — обирає адміністратор).</param>
public sealed record SourceEntityDto(
    int Id,
    int DataSourceId,
    string Code,
    string? DisplayName,
    string? EntityPath,
    RegistrySourceKind SourceKind,
    int? RegistryDefId,
    bool IsActive,
    RegistryMissingPolicy OnMissingInSource,
    string? ValidFromAttribute,
    string? ValidToAttribute,
    bool ValidToInclusive,
    SourceEntityKind Kind = SourceEntityKind.Element,
    int? OwnerEntityId = null,
    string? KeyAttribute = null,
    SourceReadMethod? ReadMethod = null,
    string? SourceSql = null,
    IReadOnlyList<SourceEntityColumnDto>? Columns = null,
    string? ExternalElementId = null,
    SourceElementIdState ElementIdState = SourceElementIdState.Unresolved)
{
    /// <summary>DTO з сутності.</summary>
    /// <param name="entity">Сутність.</param>
    public static SourceEntityDto From(SourceEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        return new(
            entity.Id, entity.DataSourceId, entity.Code, entity.DisplayName, entity.EntityPath,
            entity.SourceKind, entity.RegistryDefId, entity.IsActive,
            entity.OnMissingInSource, entity.ValidFromAttribute, entity.ValidToAttribute, entity.ValidToInclusive,
            entity.Kind, entity.OwnerEntityId, entity.KeyAttribute,
            entity.ReadMethod, entity.SourceSql,
            entity.Columns.Count == 0
                ? null
                : [.. entity.Columns.OrderBy(c => c.Ordinal).Select(c => new SourceEntityColumnDto(c.ColumnName, c.Role, c.EcrName, c.DataType))],
            entity.ExternalElementId,
            entity.ElementIdState);
    }
}

/// <summary>Обрана колонка сутності збору з роллю (integ-pi-source-wizard lane 2).</summary>
/// <param name="ColumnName">Ім'я колонки в джерелі.</param>
/// <param name="Role">Роль.</param>
/// <param name="EcrName">Назва в ECR.</param>
/// <param name="DataType">Тип із метаданих; <c>null</c> — невідомий.</param>
public sealed record SourceEntityColumnDto(string ColumnName, SourceColumnRole Role, string EcrName, string? DataType = null);
