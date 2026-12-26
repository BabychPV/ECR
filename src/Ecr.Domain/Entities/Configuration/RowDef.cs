using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>
/// Рядок фіксованої таблиці. Ідентичність — <see cref="RowKey"/>;
/// <see cref="Ordinal"/> відповідає лише за порядок на екрані.
/// </summary>
/// <remarks>
/// Це головна відмінність від чинного рішення, де ідентичність рядка була
/// позиційною (<c>Attribute_0010</c> = «перший рядок діапазону»), і вставка
/// рядка в Excel робила всі раніше збережені дані неправильними.
/// </remarks>
public sealed class RowDef : Entity<int>
{
    private RowDef() { }

    public RowDef(int tableDefId, RowKey rowKey, int ordinal, LocalizedText label, RowKind rowKind)
    {
        TableDefId = tableDefId;
        RowKeyValue = rowKey.Value;
        Ordinal = ordinal;
        LabelL10n = label;
        RowKind = rowKind;
    }

    public int TableDefId { get; private set; }

    /// <summary>Стабільна бізнес-ідентичність (<c>"7001001"</c>).</summary>
    public string RowKeyValue { get; private set; } = null!;

    /// <summary>Порядок відображення. Змінюється після публікації — це презентаційна правка.</summary>
    public int Ordinal { get; private set; }

    public LocalizedText LabelL10n { get; private set; } = null!;
    public RowKind RowKind { get; private set; }
    public int? ParentRowDefId { get; private set; }
    public bool IsReadOnly { get; private set; }

    /// <summary>
    /// ✎ no-hardcode PR11 (огляд L #1286): роль рядка в розрахунку місячних колонок (<see cref="RowCalculationRole"/>); не
    /// залежить від <see cref="IsReadOnly"/> — рядок вводу, заблокований адміністратором, лишається вводом.
    /// </summary>
    public RowCalculationRole CalculationRole { get; private set; }

    /// <summary>
    /// integ-source-doc-reader-generic: the short formula target of a calculated row (<c>&lt;ns&gt;_&lt;table&gt;_&lt;target&gt;</c>
    /// addresses this row); <c>null</c> - only the full row key addresses it. Template data, not a row-name convention.
    /// </summary>
    public string? CalculationTarget { get; private set; }

    /// <summary>
    /// The month (1-12) this row and the rows under it belong to, in a year sheet that holds its months in rows; <c>null</c> - the month of
    /// the row above it, or every month (<see cref="RowMonths"/>). Template data: never read from the key or the label.
    /// </summary>
    public byte? MonthNumber { get; private set; }

    /// <summary>
    /// Unit of the numbers in this row, for the columns that have none of their own (a table with components in rows and months in
    /// columns); <c>null</c> - the row has no unit. Published versions are never changed, as <see cref="ColumnDef.UnitId"/>.
    /// </summary>
    public int? UnitId { get; private set; }

    public int? StyleId { get; private set; }
    public bool IsDeleted { get; private set; }
    public DateTime? DeletedAt { get; private set; }
    public int? DeletedByUserId { get; private set; }

    /// <summary>
    /// ✎ B175: значення комірок рядка за замовчуванням — JSON-об'єкт <c>{"&lt;код колонки&gt;":"&lt;текст&gt;"}</c>
    /// (<c>cfg.RowDef.CellDefaultsJson</c>); <c>null</c> — немає. Дзеркало <see cref="ColumnDef.DefaultValue"/> на
    /// рівні рядка: Lookup — КОД запису довідника; <c>""</c> — прибрати дефолт колонки в цьому рядку. Підставляється
    /// лише при ЧИТАННІ (D-283 Q10=A), ніколи не пишеться в комірки.
    /// </summary>
    public string? CellDefaultsJson
    {
        get => _cellDefaultsJson;
        private set
        {
            _cellDefaultsJson = value;
            _cellDefaults = null;
        }
    }

    private string? _cellDefaultsJson;
    private IReadOnlyDictionary<string, string>? _cellDefaults;

    /// <summary>
    /// Типізований доступ до <see cref="CellDefaultsJson"/>: код колонки → текст (порожньо — дефолтів немає).
    /// Непридатний JSON (рука в базі) читається як «немає» — показ і розрахунок не падають через конфігурацію.
    /// </summary>
    public IReadOnlyDictionary<string, string> CellDefaults => _cellDefaults ??= ParseCellDefaults(_cellDefaultsJson);

    /// <summary>
    /// ✎ B175: задає дефолти комірок рядка (<c>null</c>/порожньо — прибрати). Коди й значення перевіряє обробник
    /// (колонки цієї таблиці, тип, довідник) — сутність не бачить колонок таблиці.
    /// </summary>
    public void SetCellDefaults(IReadOnlyDictionary<string, string>? defaults)
    {
        if (defaults is null || defaults.Count == 0)
        {
            CellDefaultsJson = null;
            return;
        }

        // Детермінований порядок ключів: та сама мапа — той самий текст (аудит і порівняння клонів без шуму).
        var ordered = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (code, value) in defaults)
        {
            ordered[code] = value ?? string.Empty;
        }

        CellDefaultsJson = System.Text.Json.JsonSerializer.Serialize(ordered);
    }

    private static IReadOnlyDictionary<string, string> ParseCellDefaults(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Empty;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json) is { Count: > 0 } map
                ? new Dictionary<string, string>(map, StringComparer.Ordinal)
                : Empty;
        }
        catch (System.Text.Json.JsonException)
        {
            return Empty;
        }
    }

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// ✎ no-hardcode-templates (квіз 14.12 п. 1): «назва для розрахунків» — ім'я показника, під яким рядок читають
    /// методології з документа-джерела (<c>Density20</c> для рядка <c>F_Density_20</c>). <c>null</c> — ключ рядка;
    /// <c>""</c> — рядок не експортується (його ім'я дає інший рядок таблиці).
    /// </summary>
    public string? ExportName { get; private set; }

    /// <summary>
    /// ✎ no-hardcode-templates: імена, які рядок ДАЄ як запасне джерело, — JSON <c>{"&lt;ім'я&gt;":&lt;пріоритет&gt;}</c>
    /// (<c>cfg.RowDef.ExportAliasesJson</c>); <c>null</c> — немає. Ім'я з псевдонімами в таблиці береться ЛИШЕ з них: перший
    /// за пріоритетом (менше — раніше) рядок зі значенням; немає — імені немає. Розв'язувач —
    /// <c>Ecr.Application.Registries.SourceExportNames</c>.
    /// </summary>
    public string? ExportAliasesJson
    {
        get => _exportAliasesJson;
        private set
        {
            _exportAliasesJson = value;
            _exportAliases = null;
        }
    }

    private string? _exportAliasesJson;
    private IReadOnlyDictionary<string, int>? _exportAliases;

    /// <summary>Типізований доступ до <see cref="ExportAliasesJson"/>: ім'я → пріоритет (порожньо — немає).</summary>
    public IReadOnlyDictionary<string, int> ExportAliases => _exportAliases ??= ParseAliases(_exportAliasesJson);

    /// <summary>Задає «назву для розрахунків» (<c>null</c> — ключ рядка, <c>""</c> — не експортується).</summary>
    /// <param name="exportName">Ім'я показника.</param>
    public void SetExportName(string? exportName)
    {
        if (exportName is { Length: > 128 })
        {
            throw new ArgumentOutOfRangeException(nameof(exportName), "Назва для розрахунків довша за 128 символів.");
        }

        ExportName = exportName;
    }

    /// <summary>Задає імена, які рядок дає як запасне джерело (<c>null</c>/порожньо — прибрати).</summary>
    /// <param name="aliases">Ім'я → пріоритет.</param>
    public void SetExportAliases(IReadOnlyDictionary<string, int>? aliases)
    {
        if (aliases is null || aliases.Count == 0)
        {
            ExportAliasesJson = null;
            return;
        }

        var ordered = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, priority) in aliases)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ordered[name] = priority;
        }

        var json = System.Text.Json.JsonSerializer.Serialize(ordered);

        // ✎ L-огляд #1206: межа колонки cfg.RowDef.ExportAliasesJson (nvarchar(1000)) — помилка домену, а не обрізання чи збій SQL.
        if (json.Length > MaxExportAliasesJsonLength)
        {
            throw new DomainException(
                "ECR-TMPL-0422",
                $"Запасні імена рядка {RowKeyValue} займають {json.Length} символів JSON — більше за {MaxExportAliasesJsonLength}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0422.exportAliasesTooLong",
                    ["rowKey"] = RowKeyValue,
                    ["length"] = json.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["max"] = MaxExportAliasesJsonLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        ExportAliasesJson = json;
    }

    /// <summary>Найбільша довжина JSON запасних імен (<c>cfg.RowDef.ExportAliasesJson</c>).</summary>
    public const int MaxExportAliasesJsonLength = 1000;

    private static IReadOnlyDictionary<string, int> ParseAliases(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return EmptyAliases;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(json) is { Count: > 0 } map
                ? new Dictionary<string, int>(map, StringComparer.Ordinal)
                : EmptyAliases;
        }
        catch (System.Text.Json.JsonException)
        {
            return EmptyAliases;
        }
    }

    private static readonly IReadOnlyDictionary<string, int> EmptyAliases = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>Змінює порядок — презентаційна операція.</summary>
    public void Reorder(int ordinal) => Ordinal = ordinal;

    /// <summary>
    /// Змінює підпис рядка.
    /// </summary>
    /// <remarks>
    /// ⛔ До появи <c>PUT …/tables/{tableId}/rows/{code}</c> (<c>W5.2</c>)
    /// сеттера не існувало: рядок фіксованої таблиці заводили лише тести й
    /// офлайновий генератор. Той самий випадок, що й
    /// <see cref="SheetDef.Rename"/> у <c>W5.0</c>.
    ///
    /// ⚠ <c>LabelL10n</c> — поле презентаційного шару (<see
    /// cref="Services.ChangeClassifier.PresentationFields"/>).
    /// </remarks>
    public void Rename(LocalizedText label)
    {
        ArgumentNullException.ThrowIfNull(label);
        LabelL10n = label;
    }

    /// <summary>
    /// Заборона ручного вводу в рядок (наприклад, підсумковий рядок балансу).
    /// </summary>
    public void SetReadOnly(bool readOnly) => IsReadOnly = readOnly;

    /// <summary>Задає роль рядка в розрахунку місячних колонок (дані шаблону; не структурна зміна).</summary>
    /// <param name="role">Роль.</param>
    public void SetCalculationRole(RowCalculationRole role)
    {
        if (!Enum.IsDefined(role))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, null);
        }

        CalculationRole = role;
    }

    /// <summary>Sets the month of the row (<see cref="MonthNumber"/>).</summary>
    /// <param name="monthNumber">1-12; <c>null</c> - none of its own.</param>
    public void SetMonthNumber(byte? monthNumber)
    {
        if (monthNumber is < 1 or > 12)
        {
            throw new ArgumentOutOfRangeException(nameof(monthNumber), monthNumber, "A month is 1-12.");
        }

        MonthNumber = monthNumber;
    }

    /// <summary>Sets the unit of the row (<see cref="UnitId"/>).</summary>
    /// <param name="unitId">Unit of <c>uom.Unit</c>; <c>null</c> - none.</param>
    public void SetUnit(int? unitId) => UnitId = unitId;

    /// <summary>Longest <see cref="CalculationTarget"/> (<c>cfg.RowDef.CalculationTarget</c>).</summary>
    public const int MaxCalculationTargetLength = 100;

    /// <summary>Sets the short formula target of a calculated row (template data); blank - none.</summary>
    /// <param name="target">Target name.</param>
    public void SetCalculationTarget(string? target)
    {
        var value = string.IsNullOrWhiteSpace(target) ? null : target.Trim();
        if (value is { Length: > MaxCalculationTargetLength })
        {
            throw new ArgumentOutOfRangeException(nameof(target), value.Length, $"Longer than {MaxCalculationTargetLength}.");
        }

        CalculationTarget = value;
    }

    /// <summary>
    /// Задає стиль рядка (<c>null</c> — стиль колонки без перекриття). Презентаційна операція за зразком
    /// <see cref="ColumnDef.SetPresentation"/>: <see cref="StyleId"/> — у
    /// <see cref="Services.ChangeClassifier.PresentationFields"/>, тож не потребує нової версії шаблону.
    /// Належність стилю версії перевіряє обробник (ключа на <c>cfg.StyleDef</c> немає).
    /// </summary>
    public void SetStyle(int? styleId) => StyleId = styleId;

    /// <summary>
    /// Прив'язує рядок до батьківського в ієрархії; <c>null</c> — корінь.
    /// </summary>
    /// <remarks>
    /// ⚠ Належність батька тій самій таблиці й відсутність циклу перевіряє
    /// ВИКЛИК (обробник): сеттер сутності не бачить графа версії, а без нього
    /// таку перевірку не зробити.
    /// </remarks>
    public void SetParent(int? parentRowDefId) => ParentRowDefId = parentRowDefId;

    /// <summary>
    /// Логічне видалення: фізично запис лишається, бо на нього посилаються
    /// комірки документів навіть у чернетці (ФВ-7.6) — той самий підхід, що
    /// й <see cref="SheetDef.SoftDelete"/>.
    /// </summary>
    public void SoftDelete(int userId, DateTime utcNow)
    {
        IsDeleted = true;
        DeletedAt = utcNow;
        DeletedByUserId = userId;
    }
}
