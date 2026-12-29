// src/Ecr.Domain/Entities/External/SourceEntity.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Domain.Entities.External;

/// <summary>
/// Сутність збору в зовнішньому джерелі (<c>ext.SourceEntity</c>).
/// </summary>
/// <remarks>
/// Імена не вводяться руками: конфігуратор читає **каталог джерела** і дає
/// обрати зі списку (ФВ-13.13). Введене руками ім'я атрибута PI AF
/// відрізняється від справжнього одним символом рівно тоді, коли це найважче
/// помітити.
/// </remarks>
public sealed class SourceEntity : Entity<int>
{
    private SourceEntity() { }

    /// <summary>Створює сутність збору.</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="code">Код сутності в джерелі; входить у ключ унікальності.</param>
    /// <param name="sourceKind">Хто master для цих даних (ФВ-8.9).</param>
    /// <param name="kind">Вид сутності в джерелі (<c>D-597</c>); типово — <see cref="SourceEntityKind.Element"/>.</param>
    /// <param name="ownerEntityId">Сутність-власник (шаблон для атрибута шаблону); <c>null</c> — без власника.</param>
    public SourceEntity(
        int dataSourceId,
        string code,
        RegistrySourceKind sourceKind,
        SourceEntityKind kind = SourceEntityKind.Element,
        int? ownerEntityId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);

        DataSourceId = dataSourceId;
        Code = code;
        SourceKind = sourceKind;
        Kind = kind;
        OwnerEntityId = ownerEntityId;
        IsActive = true;
    }

    public int DataSourceId { get; private set; }

    /// <summary>Код сутності в джерелі.</summary>
    public string Code { get; private set; } = null!;

    /// <summary>Підпис для конфігуратора; береться з каталогу джерела.</summary>
    public string? DisplayName { get; private set; }

    /// <summary>Шлях в ієрархії джерела: <c>\\Server\Db\Element</c>.</summary>
    public string? EntityPath { get; private set; }

    /// <summary>Вид сутності в джерелі (<c>D-597</c>): що саме в PI AF вона позначає.</summary>
    public SourceEntityKind Kind { get; private set; }

    /// <summary>
    /// Сутність-власник: шаблон для атрибута шаблону, шаблон подій для його атрибута; <c>null</c> — власника немає
    /// (наявні рядки, елементи, шаблони).
    /// </summary>
    public int? OwnerEntityId { get; private set; }

    /// <summary>Перекласифіковує наявний рядок (команда перенесення, AC-R).</summary>
    /// <param name="kind">Новий вид.</param>
    /// <param name="ownerEntityId">Власник; <c>null</c> — без власника.</param>
    public void Classify(SourceEntityKind kind, int? ownerEntityId)
    {
        Kind = kind;
        OwnerEntityId = ownerEntityId;
    }

    /// <summary>Стеля імені атрибута бізнес-ключа — ширина колонки <c>KeyAttribute</c>.</summary>
    public const int MaxKeyAttributeLength = 128;

    /// <summary>
    /// PI-FLOW-C2 (AC-8): атрибут, значення якого — ключ зіставлення рядка вʼюхи / запиту за шаблоном (елемента чи події)
    /// замість <c>ID</c> AF; <c>null</c> — зіставлення за <c>ID</c>, як раніше.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>e.ID</c> ненадійний: після переїзду сервера 14 з 15 елементів отримали новий суфікс
    /// (<c>ECR_01_Air_PISqlClientExportedObjects.sql</c>), і синк за <c>ID</c> бачив би «усі зникли + усі нові».
    /// </remarks>
    public string? KeyAttribute { get; private set; }

    /// <summary>Найбільша довжина <see cref="ExternalElementId"/> (GUID AF — 36; запас на інші джерела).</summary>
    public const int MaxExternalElementIdLength = 64;

    /// <summary>
    /// ✎ all1217-pi-data-flow: ID елемента AF, який адресує сутність (вид <see cref="SourceEntityKind.Element"/> чи
    /// <see cref="SourceEntityKind.Attribute"/>); ім'я (<see cref="Code"/>) і шлях (<see cref="EntityPath"/>) — для показу.
    /// <c>null</c> — не визначено (<see cref="ElementIdState"/>).
    /// </summary>
    public string? ExternalElementId { get; private set; }

    /// <summary>Стан <see cref="ExternalElementId"/>: не визначено / визначено / неоднозначне ім'я / немає в джерелі.</summary>
    public SourceElementIdState ElementIdState { get; private set; }

    /// <summary>Чи адресує вид сутності один елемент (і тому має ID елемента).</summary>
    public bool AddressesElement => Kind is SourceEntityKind.Element or SourceEntityKind.Attribute;

    /// <summary>
    /// ✎ all1217-pi-data-flow: ID елемента для читання шляху <paramref name="sourcePath"/> — лише коли ID визначено і шлях
    /// адресує саме елемент сутності (ім'я до першого <c>|</c>); інакше <c>null</c> — читання за іменем.
    /// </summary>
    /// <param name="sourcePath">Шлях «елемент|атрибут» або ім'я елемента.</param>
    public string? ElementIdFor(string sourcePath)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        if (!AddressesElement || ElementIdState != SourceElementIdState.Resolved || ExternalElementId is null)
        {
            return null;
        }

        var split = sourcePath.IndexOf('|', StringComparison.Ordinal);
        var element = split > 0 ? sourcePath[..split] : sourcePath;
        return string.Equals(element, ElementName, StringComparison.OrdinalIgnoreCase) ? ExternalElementId : null;
    }

    /// <summary>Ім'я елемента, яке адресує сутність: код до <c>|</c> (атрибут) або весь код (елемент).</summary>
    public string ElementName
    {
        get
        {
            var split = Code.IndexOf('|', StringComparison.Ordinal);
            return split > 0 ? Code[..split] : Code;
        }
    }

    /// <summary>Задає ID елемента (однозначне ім'я, каталог за ID або вибір адміністратора).</summary>
    /// <exception cref="DomainException"><c>ECR-REQ-0422</c>: порожній чи задовгий ID, або вид не адресує елемент.</exception>
    public void SetElementId(string elementId)
    {
        if (!AddressesElement || string.IsNullOrWhiteSpace(elementId) || elementId.Trim().Length > MaxExternalElementIdLength)
        {
            throw new DomainException(
                ErrorCodes.RequestInvalid,
                $"ID елемента — від 1 до {MaxExternalElementIdLength} символів і лише для елемента чи атрибута елемента.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.elementIdInvalid",
                    ["entity"] = Code,
                    ["max"] = MaxExternalElementIdLength,
                });
        }

        ExternalElementId = elementId.Trim();
        ElementIdState = SourceElementIdState.Resolved;
    }

    /// <summary>За іменем кілька елементів: ID не вгадується, збір відмовляє до вибору адміністратора.</summary>
    public void MarkElementIdAmbiguous()
    {
        ExternalElementId = null;
        ElementIdState = SourceElementIdState.Ambiguous;
    }

    /// <summary>За іменем елемента в джерелі немає.</summary>
    public void MarkElementIdNotFound()
    {
        ExternalElementId = null;
        ElementIdState = SourceElementIdState.NotFound;
    }

    /// <summary>Задає атрибут бізнес-ключа (AC-8).</summary>
    /// <param name="keyAttribute">Ім'я атрибута; <c>null</c> — зіставлення за <c>ID</c>.</param>
    /// <exception cref="DomainException"><c>ECR-REQ-0422</c>: порожнє чи задовге ім'я.</exception>
    public void SetKeyAttribute(string? keyAttribute)
    {
        // ⚠ Порожнє — помилка, а не «не задано» (те саме правило, що в ConfigureRegistrySync).
        if (keyAttribute is not null
            && (string.IsNullOrWhiteSpace(keyAttribute) || keyAttribute.Trim().Length > MaxKeyAttributeLength))
        {
            throw new DomainException(
                ErrorCodes.RequestInvalid,
                $"Атрибут ключа — від 1 до {MaxKeyAttributeLength} символів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.keyAttributeInvalid",
                    ["max"] = MaxKeyAttributeLength,
                });
        }

        KeyAttribute = keyAttribute?.Trim();
    }

    /// <summary>Хто master: зовнішня система, гібрид або ECR (ФВ-8.9).</summary>
    public RegistrySourceKind SourceKind { get; private set; }

    /// <summary>Довідник, який наповнюється з цієї сутності; <c>null</c> — не довідник.</summary>
    public int? RegistryDefId { get; private set; }

    public bool IsActive { get; private set; }

    /// <summary>
    /// ✎ integ-source-delete-cascade: коли об'єкт видалено м'яко (кошик, <c>ext.SourceDeletion</c>); <c>null</c> — не видалено.
    /// Видалений зникає з переліків і не збирається; у межах утримання його повертає «Відновити», після — фонове стирання.
    /// Пишеться лише сховищем видалення (SQL, одна транзакція з вимкненням збору).
    /// </summary>
    public DateTime? DeletedAt { get; private set; }

    /// <summary>Ставить дані з каталогу джерела.</summary>
    /// <param name="displayName">Підпис.</param>
    /// <param name="entityPath">Шлях в ієрархії.</param>
    public void Describe(string? displayName, string? entityPath)
    {
        DisplayName = displayName;
        EntityPath = entityPath;
    }

    /// <summary>
    /// F338.5: the name to ask the source for. A view is kept in the path when the entity has a code of its own; everything else is asked by its code.
    /// </summary>
    /// <remarks>A path in the AF hierarchy (<c>\\Server\Db\…</c>) is not the name of a view.</remarks>
    public string NameInSource()
        => Kind == SourceEntityKind.TemplateView && !string.IsNullOrWhiteSpace(EntityPath) && !EntityPath.StartsWith('\\')
            ? EntityPath.Trim()
            : Code;

    /// <summary>Прив'язує сутність до довідника.</summary>
    /// <param name="registryDefId">Довідник; <c>null</c> — відв'язати.</param>
    public void BindRegistry(int? registryDefId) => RegistryDefId = registryDefId;

    /// <summary>Вимикає збір із цієї сутності.</summary>
    public void Deactivate() => IsActive = false;

    /// <summary>Вмикає збір із цієї сутності знову (fx-source-entity-active-toggle).</summary>
    public void Activate() => IsActive = true;

    /// <summary>Стеля імені атрибута чинності — ширина колонок <c>Valid*Attribute</c>.</summary>
    public const int MaxValidityAttributeLength = 200;

    /// <summary>Що робить синк довідника із записом, чий елемент зник із джерела (<c>D-212</c>).</summary>
    public RegistryMissingPolicy OnMissingInSource { get; private set; }

    /// <summary>
    /// Атрибут елемента AF, з якого синк бере <c>RegistryEntry.ValidFrom</c>;
    /// <c>null</c> — чинність не синхронізується.
    /// </summary>
    public string? ValidFromAttribute { get; private set; }

    /// <summary>Атрибут елемента AF, з якого синк бере кінець чинності; <c>null</c> — не береться.</summary>
    public string? ValidToAttribute { get; private set; }

    /// <summary>
    /// <c>true</c> — значення <see cref="ValidToAttribute"/> є ОСТАННІМ чинним днем
    /// (включна межа), і синк додає день, бо <c>RegistryEntry.ValidTo</c> виключна.
    /// </summary>
    public bool ValidToInclusive { get; private set; }

    /// <summary>Задає політику синку довідника з цієї сутності (<c>D-212</c>).</summary>
    /// <param name="policy">Що робити з записом, чий елемент зник у джерелі.</param>
    /// <param name="validFromAttribute">Атрибут початку чинності; <c>null</c> — не синхронізувати.</param>
    /// <param name="validToAttribute">Атрибут кінця чинності; <c>null</c> — не синхронізувати.</param>
    /// <param name="validToInclusive">Кінець у джерелі — останній чинний день.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-REQ-0422</c>: невідома політика, порожнє чи задовге ім'я атрибута,
    /// або включна межа без атрибута кінця.
    /// </exception>
    public void ConfigureRegistrySync(
        RegistryMissingPolicy policy,
        string? validFromAttribute,
        string? validToAttribute,
        bool validToInclusive)
    {
        // ⚠ Порожнє ім'я — помилка, а не «не задано»: «не задано» — це null, і
        // мовчазне перетворення "" на null сховало б зламану форму клієнта.
        if (!Enum.IsDefined(policy)
            || !IsValidAttribute(validFromAttribute)
            || !IsValidAttribute(validToAttribute)
            || (validToInclusive && validToAttribute is null))
        {
            throw new DomainException(
                ErrorCodes.RequestInvalid,
                $"Політика синку: невідоме значення або ім'я атрибута порожнє чи довше за {MaxValidityAttributeLength} символів; "
                + "включна межа вимагає атрибута кінця.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.registrySyncPolicyInvalid",
                    ["max"] = MaxValidityAttributeLength,
                });
        }

        OnMissingInSource = policy;
        ValidFromAttribute = validFromAttribute?.Trim();
        ValidToAttribute = validToAttribute?.Trim();
        ValidToInclusive = validToInclusive;
    }

    /// <summary>Стеля імені колонки джерела — ширина <c>ext.SourceEntityColumn.ColumnName</c>.</summary>
    public const int MaxColumnNameLength = 256;

    /// <summary>Стеля назви колонки в ECR.</summary>
    public const int MaxEcrNameLength = 128;

    /// <summary>Стеля імені типу з метаданих.</summary>
    public const int MaxDataTypeLength = 64;

    /// <summary>Стеля тексту власного запиту.</summary>
    public const int MaxSourceSqlLength = 20000;

    /// <summary>Стеля кількості обраних колонок.</summary>
    public const int MaxColumns = 200;

    /// <summary>Колонка ідентифікатора рядка/події джерела: як ключ означає <see cref="KeyAttribute"/> = <c>null</c>.</summary>
    public const string RowIdColumn = "ID";

    /// <summary>Символи, недопустимі в імені колонки джерела: вона йде в текст запиту читання (lane 3) у квадратних дужках.</summary>
    private static readonly char[] ColumnNameForbidden = [']', '[', ';', '\'', '"'];

    /// <summary>
    /// Ключ повідомлення відмови набору колонок за причиною (<c>Key</c>, <c>Start</c>…). Кожен ключ — повним літералом:
    /// сторож <c>ErrorTitleCatalogTests</c> звіряє з сідом саме літерали.
    /// </summary>
    /// <param name="reason">Причина відмови.</param>
    public static string ColumnsInvalidKey(string reason) => reason switch
    {
        "Method" => "err.ECR-REQ-0422.sourceColumnsMethod",
        "Sql" => "err.ECR-REQ-0422.sourceColumnsSql",
        "Count" => "err.ECR-REQ-0422.sourceColumnsCount",
        "Column" => "err.ECR-REQ-0422.sourceColumnsColumn",
        "Duplicate" => "err.ECR-REQ-0422.sourceColumnsDuplicate",
        "ChangedAtType" => "err.ECR-REQ-0422.sourceColumnsChangedAtType",
        "Key" => "err.ECR-REQ-0422.sourceColumnsKey",
        "SingleRole" => "err.ECR-REQ-0422.sourceColumnsSingleRole",
        "Start" => "err.ECR-REQ-0422.sourceColumnsStart",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Невідома причина відмови набору колонок."),
    };

    private readonly List<SourceEntityColumn> _columns = [];

    /// <summary>Як сутність читає джерело; <c>null</c> — наявні рядки, поведінка без змін.</summary>
    public SourceReadMethod? ReadMethod { get; private set; }

    /// <summary>Власний запит (лише для <see cref="SourceReadMethod.Sql"/>).</summary>
    public string? SourceSql { get; private set; }

    /// <summary>Обрані колонки з ролями (порядок — <see cref="SourceEntityColumn.Ordinal"/>).</summary>
    public IReadOnlyList<SourceEntityColumn> Columns => _columns;

    /// <summary>
    /// Замінює спосіб читання й набір обраних колонок цілком (integ-pi-source-wizard lane 2). Роль <c>Key</c> пише й
    /// <see cref="KeyAttribute"/> — наявний синк зіставляє за ним, як і раніше.
    /// </summary>
    /// <remarks>
    /// Інваріанти: спосіб відповідає виду сутності (вʼюха — <see cref="SourceEntityKind.TemplateView"/>, шаблон — шаблон подій
    /// чи елементів, запит — не атрибут); запит є рівно для <see cref="SourceReadMethod.Sql"/>; колонок 1…<see cref="MaxColumns"/>,
    /// імена й назви ECR непорожні, без керівних символів, унікальні без регістру; рівно один <c>Key</c>; не більше одного
    /// <c>Start</c>/<c>End</c>/<c>ChangedAt</c>; події (вʼюха, запит, шаблон подій) потребують <c>Start</c>; <c>ChangedAt</c>
    /// відомого типу — дата/час. Перевірку «лише SELECT» робить застосунок до виклику (правило <c>D-44</c> живе там).
    /// </remarks>
    /// <param name="method">Спосіб читання.</param>
    /// <param name="sourceSql">Запит для <see cref="SourceReadMethod.Sql"/>; інакше <c>null</c>.</param>
    /// <param name="columns">Обрані колонки в порядку показу.</param>
    /// <exception cref="DomainException"><c>ECR-REQ-0422</c> <see cref="ColumnsInvalidKey"/>.</exception>
    public void ConfigureColumns(
        SourceReadMethod method,
        string? sourceSql,
        IReadOnlyList<(string ColumnName, SourceColumnRole Role, string EcrName, string? DataType)> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);

        if (!Enum.IsDefined(method) || !MethodFits(method, Kind))
        {
            throw ColumnsInvalid("Method", null, $"Спосіб читання {method} не підходить сутності виду {Kind}.");
        }

        var sql = sourceSql?.Trim();
        if (method == SourceReadMethod.Sql
                ? string.IsNullOrEmpty(sql) || sql.Length > MaxSourceSqlLength
                : sourceSql is not null)
        {
            throw ColumnsInvalid("Sql", null, $"Запит — лише для способу Sql, від 1 до {MaxSourceSqlLength} символів.");
        }

        if (columns.Count == 0 || columns.Count > MaxColumns)
        {
            throw ColumnsInvalid("Count", null, $"Колонок — від 1 до {MaxColumns}.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ecrNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SourceEntityColumn>(columns.Count);
        foreach (var (columnName, role, ecrName, dataType) in columns)
        {
            var name = columnName?.Trim();
            var ecr = ecrName?.Trim();
            var type = string.IsNullOrWhiteSpace(dataType) ? null : dataType.Trim();
            if (!IsName(name, MaxColumnNameLength) || name!.IndexOfAny(ColumnNameForbidden) >= 0 || !IsName(ecr, MaxEcrNameLength)
                || (type is not null && type.Length > MaxDataTypeLength) || !Enum.IsDefined(role))
            {
                throw ColumnsInvalid("Column", name, $"Колонка «{name}»: ім'я 1…{MaxColumnNameLength} без ] [ ; ' \", назва 1…{MaxEcrNameLength} символів, роль відома.");
            }

            if (!names.Add(name!) || !ecrNames.Add(ecr!))
            {
                throw ColumnsInvalid("Duplicate", name, $"Колонка «{name}» чи назва «{ecr}» повторюється.");
            }

            if (role == SourceColumnRole.ChangedAt && type is not null && !IsDateTime(type))
            {
                throw ColumnsInvalid("ChangedAtType", name, $"Колонка зміни «{name}» має тип {type}, а не дата/час.");
            }

            result.Add(new SourceEntityColumn(name!, role, ecr!, type, result.Count + 1));
        }

        if (result.Count(c => c.Role == SourceColumnRole.Key) != 1)
        {
            throw ColumnsInvalid("Key", null, "Потрібна рівно одна ключова колонка.");
        }

        if (result.GroupBy(c => c.Role).Any(g => g.Key is SourceColumnRole.Start or SourceColumnRole.End or SourceColumnRole.ChangedAt
                                                 && g.Count() > 1))
        {
            throw ColumnsInvalid("SingleRole", null, "Початок, кінець і час зміни — не більше ніж по одній колонці.");
        }

        if (NeedsStart(method, Kind) && result.All(c => c.Role != SourceColumnRole.Start))
        {
            throw ColumnsInvalid("Start", null, "Подіям потрібна колонка початку: за нею визначається місяць.");
        }

        var key = result.Single(c => c.Role == SourceColumnRole.Key).ColumnName;
        if (key.Length > MaxKeyAttributeLength)
        {
            throw ColumnsInvalid("Key", key, $"Ключова колонка довша за {MaxKeyAttributeLength} символів.");
        }

        ReadMethod = method;
        SourceSql = method == SourceReadMethod.Sql ? sql : null;
        _columns.Clear();
        _columns.AddRange(result);
        // ⛔ Ключ «ID» — це сам row.Id / ідентифікатор події, а не атрибут: KeyAttribute = null, як і без ключа (SourceRowKeys
        // шукає непорожній KeyAttribute у Values/атрибутах події; «ID» там немає — синк загубив би всі рядки й події).
        KeyAttribute = string.Equals(key, RowIdColumn, StringComparison.OrdinalIgnoreCase) ? null : key;
    }

    private static bool MethodFits(SourceReadMethod method, SourceEntityKind kind) => method switch
    {
        SourceReadMethod.View => kind == SourceEntityKind.TemplateView,
        SourceReadMethod.Template => kind is SourceEntityKind.EventTemplate or SourceEntityKind.ElementTemplate,
        SourceReadMethod.Sql => kind is not (SourceEntityKind.Attribute or SourceEntityKind.TemplateAttribute),
        _ => false,
    };

    private static bool NeedsStart(SourceReadMethod method, SourceEntityKind kind)
        => method is SourceReadMethod.View or SourceReadMethod.Sql || kind == SourceEntityKind.EventTemplate;

    private static bool IsDateTime(string type)
        => type.Contains("date", StringComparison.OrdinalIgnoreCase) || type.Contains("time", StringComparison.OrdinalIgnoreCase);

    private static bool IsName(string? name, int max)
        => !string.IsNullOrEmpty(name) && name.Length <= max && !name.Any(char.IsControl);

    private static DomainException ColumnsInvalid(string reason, string? column, string message)
        => new(
            ErrorCodes.RequestInvalid,
            message,
            new Dictionary<string, object?>
            {
                ["messageKey"] = ColumnsInvalidKey(reason),
                ["reason"] = reason,
                ["column"] = column ?? string.Empty,
                ["max"] = MaxColumns,
            });

    private static bool IsValidAttribute(string? name)
        => name is null || (!string.IsNullOrWhiteSpace(name) && name.Trim().Length <= MaxValidityAttributeLength);
}
