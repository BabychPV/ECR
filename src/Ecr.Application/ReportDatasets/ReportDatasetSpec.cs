using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Ecr.Domain.Entities.ReportDatasets;

namespace Ecr.Application.ReportDatasets;

/// <summary>
/// Опис звітного набору як значення: одна форма для API, файла обміну й перевірки. Посилання на шаблон — кодами, тож
/// опис переноситься між базами.
/// </summary>
/// <param name="Schema">Версія форми опису; зараз <see cref="ReportDatasetSpec.CurrentSchema"/>.</param>
/// <param name="Code">Код набору — частина імені вʼюхи <c>rpt.ds_&lt;Код&gt;</c>.</param>
/// <param name="Name">Назва: мова → текст.</param>
/// <param name="Description">Опис: мова → текст.</param>
/// <param name="Consumer">Хто читає набір (назва звіту).</param>
/// <param name="Columns">Колонки набору в порядку вʼюхи.</param>
/// <param name="Sources">Джерела в порядку гілок вʼюхи; номер гілки — позиція з 1.</param>
public sealed record ReportDatasetSpec(
    int Schema,
    string Code,
    IReadOnlyDictionary<string, string> Name,
    IReadOnlyDictionary<string, string>? Description,
    string? Consumer,
    IReadOnlyList<DatasetColumnSpec> Columns,
    IReadOnlyList<DatasetSourceSpec> Sources)
{
    /// <summary>Поточна версія форми опису.</summary>
    public const int CurrentSchema = 1;

    /// <summary>Параметри серіалізації опису (файл обміну, журнал).</summary>
    public static JsonSerializerOptions SerializerOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Whether another description says the same: the order of names and of mapped columns does not matter.</summary>
    /// <param name="other">The other description.</param>
    public bool SaysTheSameAs(ReportDatasetSpec other)
        => JsonNode.DeepEquals(JsonSerializer.SerializeToNode(this, SerializerOptions), JsonSerializer.SerializeToNode(other, SerializerOptions));
}

/// <summary>Колонка набору.</summary>
public sealed record DatasetColumnSpec(
    string Code,
    ReportDatasetColumnKind Kind,
    IReadOnlyDictionary<string, string>? Name = null,
    string? Note = null);

/// <summary>Джерело набору.</summary>
/// <param name="Label">Підпис для автора.</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="SheetCode">Код аркуша.</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="Shape">Широка вʼюха чи «місяць — рядок».</param>
/// <param name="FromYearMonth">Перший місяць межі <c>yyyymm</c>, включно.</param>
/// <param name="ToYearMonth">Останній місяць межі <c>yyyymm</c>, включно.</param>
/// <param name="TemplateVersions">Необовʼязковий перелік версій шаблону.</param>
/// <param name="Succeeds">Номер джерела, яке це продовжує: межі не мають перетинатись і лишати дірок.</param>
/// <param name="RowFilter">Відбір рядків.</param>
/// <param name="Map">Код колонки набору → звідки брати. Колонка без запису — порожня в цьому джерелі.</param>
/// <param name="Joins">Приєднання: довідкові вʼюхи, з яких джерело бере додаткові колонки. Рядків не додають.</param>
/// <param name="CalcSubjectCode">
/// Для <see cref="ReportDatasetSourceShape.CalcSubject"/>: код потоку розрахунку, вʼюха <c>rpt.cs_&lt;Код&gt;</c>; тоді
/// <paramref name="TemplateCode"/>, <paramref name="SheetCode"/>, <paramref name="TableCode"/> порожні. Для решти форм —
/// <c>null</c>. Необовʼязкове поле: описи без нього (до integ-calc-pi-3) читаються як раніше.
/// </param>
/// <param name="Base">
/// F399: what a source of the shapes permit, table of a permit, registry and gas composition starts from; <c>null</c> for the others. A description without
/// it is read as before.
/// </param>
public sealed record DatasetSourceSpec(
    string? Label,
    string TemplateCode,
    string SheetCode,
    string TableCode,
    ReportDatasetSourceShape Shape,
    int? FromYearMonth,
    int? ToYearMonth,
    IReadOnlyList<string>? TemplateVersions,
    int? Succeeds,
    IReadOnlyList<DatasetRowFilterSpec>? RowFilter,
    IReadOnlyDictionary<string, DatasetMapSpec> Map,
    IReadOnlyList<DatasetJoinSpec>? Joins = null,
    string? CalcSubjectCode = null,
    DatasetBaseSpec? Base = null);

/// <summary>
/// Приєднання джерела: звідки ще, крім самої таблиці, гілка бере колонки. У вʼюсі — <c>LEFT JOIN</c>; у текст потрапляє
/// лише приєднання, з якого взято хоч одну колонку.
/// </summary>
/// <param name="Alias">Псевдонім, унікальний у джерелі; на нього посилається <see cref="DatasetMapSpec.Join"/>.</param>
/// <param name="Kind">Вид.</param>
/// <param name="Target">Що приєднується.</param>
/// <param name="Keys">Ключі: «колонка рядка (чи шапки документа) = колонка приєднаної вʼюхи».</param>
public sealed record DatasetJoinSpec(string Alias, ReportDatasetJoinKind Kind, DatasetJoinTarget Target, IReadOnlyList<DatasetJoinKey> Keys)
{
    /// <summary>
    /// Вбудоване приєднання — шапка документа <c>rpt.hdr_&lt;Шаблон&gt;</c> за документом: є в кожному джерелі без опису.
    /// </summary>
    public const string HeaderAlias = "header";

    /// <summary>Стеля приєднань на джерело.</summary>
    public const int MaxPerSource = 6;
}

/// <summary>Ціль приєднання — кодами, як і джерело.</summary>
/// <param name="PermitType">Код типу дозволу (шапка й таблиця дозволу).</param>
/// <param name="Table">Код таблиці типу дозволу.</param>
/// <param name="Registry">Код реєстру.</param>
/// <param name="Sheet">Код аркуша — для «іншої таблиці документа» (разом із <paramref name="Table"/>).</param>
public sealed record DatasetJoinTarget(string? PermitType = null, string? Table = null, string? Registry = null, string? Sheet = null)
{
    /// <summary>The same target with codes as a source with a base keeps them: without spaces around them.</summary>
    /// <returns>The target to keep.</returns>
    public DatasetJoinTarget WithTrimmedCodes()
        => this with { PermitType = PermitType?.Trim(), Table = Table?.Trim(), Registry = Registry?.Trim(), Sheet = Sheet?.Trim() };
}

/// <summary>Ключ приєднання.</summary>
/// <param name="Source">Колонка рядка джерела; з <paramref name="From"/> = <c>header</c> — колонка шапки документа.</param>
/// <param name="Target">Колонка приєднаної вʼюхи.</param>
/// <param name="From"><c>null</c> — рядок джерела; <c>header</c> — шапка документа (дозвіл стоїть у шапці).</param>
/// <param name="AsOf">
/// <c>null</c> — значення ключа як записано; <c>periodEnd</c> — дозвіл, чинний на кінець місяця/періоду за історією
/// дозволу документа (правило <c>rpt.v_DocumentCellsByPermit</c>). Лише для приєднань дозволу.
/// </param>
public sealed record DatasetJoinKey(string Source, string Target, string? From = null, string? AsOf = null)
{
    /// <summary>Значення <see cref="AsOf"/>: дозвіл, чинний на кінець місяця/періоду.</summary>
    public const string AsOfPeriodEnd = "periodEnd";
}

/// <summary>Скільки записів приєднання відповідає рядкам джерела.</summary>
/// <param name="SourceRows">Рядків джерела в його межі.</param>
/// <param name="Unmatched">Рядків без пари (зокрема з порожнім ключем).</param>
/// <param name="Duplicated">Рядків із кількома парами: у наборі вони розмножаться.</param>
public sealed record DatasetJoinCardinality(long SourceRows, long Unmatched, long Duplicated);

/// <summary>Відповідність колонки набору в одному джерелі.</summary>
/// <param name="Kind">Вид.</param>
/// <param name="Column">Для <see cref="ReportDatasetMapKind.Column"/>: колонка джерела.</param>
/// <param name="Value">Для <see cref="ReportDatasetMapKind.Constant"/>: значення текстом.</param>
/// <param name="Columns">Для <see cref="ReportDatasetMapKind.FirstNonEmpty"/>: колонки джерела за порядком.</param>
/// <param name="Service">Для <see cref="ReportDatasetMapKind.Service"/>: одне з <see cref="DatasetMapSpec.ServiceValues"/>.</param>
/// <param name="Join">
/// Для колонок (<see cref="ReportDatasetMapKind.Column"/>, <see cref="ReportDatasetMapKind.FirstNonEmpty"/>): псевдонім
/// приєднання, з якого вони беруться; <c>null</c> — саме джерело.
/// </param>
public sealed record DatasetMapSpec(
    ReportDatasetMapKind Kind,
    string? Column = null,
    string? Value = null,
    IReadOnlyList<string>? Columns = null,
    string? Service = null,
    string? Join = null)
{
    /// <summary>Службові значення, доступні виду <see cref="ReportDatasetMapKind.Service"/> (ті самі, що розуміє генератор).</summary>
    public static readonly IReadOnlyList<string> ServiceValues =
        ["year", "month", "periodKey", "projectCode", "templateVersion", "sheetDisplayName", "rowKey"];

    /// <summary>Аргументи виду у формі, яку читає генератор (<c>cfg.ReportDatasetMap.ArgsJson</c>).</summary>
    public string? ToArgsJson() => Kind switch
    {
        ReportDatasetMapKind.Column => string.IsNullOrWhiteSpace(Join)
            ? JsonSerializer.Serialize(new { column = Column })
            : JsonSerializer.Serialize(new { column = Column, join = Join }),
        ReportDatasetMapKind.Constant => JsonSerializer.Serialize(new { value = Value }),
        ReportDatasetMapKind.FirstNonEmpty => string.IsNullOrWhiteSpace(Join)
            ? JsonSerializer.Serialize(new { columns = Columns ?? [] })
            : JsonSerializer.Serialize(new { columns = Columns ?? [], join = Join }),
        ReportDatasetMapKind.Service => JsonSerializer.Serialize(new { service = Service }),
        _ => null,
    };

    /// <summary>Відновлює відповідність зі збережених аргументів.</summary>
    public static DatasetMapSpec FromArgsJson(ReportDatasetMapKind kind, string? argsJson)
    {
        if (string.IsNullOrEmpty(argsJson))
        {
            return new DatasetMapSpec(kind);
        }

        using var doc = JsonDocument.Parse(argsJson);
        var root = doc.RootElement;
        return new DatasetMapSpec(
            kind,
            Column: Text(root, "column"),
            Value: Text(root, "value"),
            Columns: root.TryGetProperty("columns", out var cols) && cols.ValueKind == JsonValueKind.Array
                ? [.. cols.EnumerateArray().Select(x => x.GetString() ?? string.Empty)]
                : null,
            Service: Text(root, "service"),
            Join: Text(root, "join"));

        static string? Text(JsonElement e, string name)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}

/// <summary>Умова відбору рядків джерела.</summary>
/// <param name="Column">Колонка джерела.</param>
/// <param name="Op"><c>eq</c>, <c>in</c> або <c>notEmpty</c>.</param>
/// <param name="Values">Значення для <c>eq</c> / <c>in</c>.</param>
public sealed record DatasetRowFilterSpec(string Column, string Op, IReadOnlyList<string>? Values = null)
{
    /// <summary>Дозволені операції.</summary>
    public static readonly IReadOnlyList<string> Ops = ["eq", "in", "notEmpty"];
}

/// <summary>Колонка стабільної вʼюхи-джерела.</summary>
/// <param name="Name">Імʼя колонки вʼюхи.</param>
/// <param name="TypeName">Тип SQL.</param>
/// <param name="Kind">Тип колонки набору, до якого значення приводиться без втрат.</param>
/// <param name="IsService">Службова (імʼя з «_»).</param>
/// <param name="IsCompanion">Супутник довідника чи одиниці (<c>_Id</c> / <c>_Text</c>).</param>
public sealed record DatasetSourceColumn(string Name, string TypeName, ReportDatasetColumnKind Kind, bool IsService, bool IsCompanion);

/// <summary>Звідки береться дозвіл рядка джерела: колонка-довідник рядка або поле шапки документа.</summary>
public enum DatasetPermitKeySource
{
    /// <summary>Колонка-довідник у рядку таблиці.</summary>
    Row = 0,

    /// <summary>Поле дозволу в шапці документа (таблиця своєї колонки дозволу не має).</summary>
    Header = 1,
}

/// <summary>Кандидат ключа приєднання дозволу (правило застосунку «де дозвіл»).</summary>
/// <param name="Source">Рядок чи шапка.</param>
/// <param name="Code">Код колонки таблиці або поля шапки; ключ приєднання — <c>&lt;Code&gt;_Id</c>.</param>
public sealed record DatasetPermitKeyCandidate(DatasetPermitKeySource Source, string Code);

/// <summary>Що база знає про джерело: імʼя стабільної вʼюхи, чи вона є, її колонки.</summary>
/// <param name="ViewName">Імʼя вʼюхи.</param>
/// <param name="Exists">Чи вʼюха є.</param>
/// <param name="Columns">Колонки вʼюхи.</param>
/// <param name="PermitKeys">
/// Кандидати ключа дозволу для таблиці шаблону, перший — той, що бере застосунок; <c>null</c> — не визначалось
/// (опис вʼюхи приєднання, а не таблиці).
/// </param>
public sealed record DatasetSourceSchema(
    string ViewName, bool Exists, IReadOnlyList<DatasetSourceColumn> Columns,
    IReadOnlyList<DatasetPermitKeyCandidate>? PermitKeys = null)
{
    /// <summary>The wide form over a year sheet: one row a year, so months can neither bound nor filter it (rpt-shared-value-once).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OneRowAYear { get; init; }

    /// <summary>"Rows by month" splits the months of this table, so it can be advised instead.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool MonthRowsSplit { get; init; }

    /// <summary>Month columns for which no name was found: "Rows by month" gives them as they are, in the rows without a month.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? MonthColumnsLeft { get; init; }

    /// <summary>Another published permit type or table gives the same name of a view, so the rows could be of either.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NameShared { get; init; }

    /// <summary>Second names of month columns linked by several: "taken = other".</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? MonthNamesOther { get; init; }

    /// <summary>Whether the bounds cut a year in two: a row of a whole year would be on one side of them with all its months.</summary>
    /// <param name="from">First month, <c>yyyymm</c>; <c>null</c> - no bound.</param>
    /// <param name="to">Last month; <c>null</c> - no bound.</param>
    public static bool CutsYear(int? from, int? to) => (from is { } first && first % 100 != 1) || (to is { } last && last % 100 != 12);
}

/// <summary>Потік розрахунку для джерела «зовнішній розрахунок» (вибір у редакторі й перевірка опису).</summary>
/// <param name="Code">Код потоку — частина імені вʼюхи <c>rpt.cs_&lt;Код&gt;</c>.</param>
/// <param name="Name">Назва потоку.</param>
/// <param name="IsActive">Чи потік діє.</param>
/// <param name="PermitTypeCode">Тип дозволу потоку (для приєднання шапки дозволу за <c>_PermitId</c>); <c>null</c> — не задано.</param>
/// <param name="MethodologyId">Методологія потоку.</param>
/// <param name="MethodologyCode">Код методології.</param>
public sealed record DatasetCalcSubject(
    string Code, string Name, bool IsActive, string? PermitTypeCode, int? MethodologyId, string? MethodologyCode);

/// <summary>Колонка вʼюхи потоку за конфігурацією (<c>calc.CalcSubjectViewColumn</c>) — для ланцюга й покриття.</summary>
/// <param name="ColumnName">Імʼя колонки вʼюхи.</param>
/// <param name="Kind"><c>Input</c>, <c>Output</c>, <c>Permit</c> або <c>Service</c>.</param>
/// <param name="SourceName">Звідки колонка: поле входу, вихід методології чи поле дозволу.</param>
public sealed record DatasetCalcSubjectColumn(string ColumnName, string Kind, string SourceName);

/// <summary>Потік розрахунку з колонками вʼюхи.</summary>
/// <param name="Subject">Потік.</param>
/// <param name="Columns">Колонки вʼюхи за конфігурацією, у порядку.</param>
public sealed record DatasetCalcSubjectDetail(DatasetCalcSubject Subject, IReadOnlyList<DatasetCalcSubjectColumn> Columns);

/// <summary>Стелі опису набору.</summary>
/// <remarks>
/// ✎ integ-rds-max-columns: межа колонок типово 1024 (було 250: таблиця T3_00 має 532 колонки) і налаштовується
/// ключем <see cref="MaxColumnsKey"/> (1..<see cref="MaxColumnsCeiling"/>; перевіряє <c>EcrConfigurationValidation</c>).
/// Вʼюха <c>rpt.ds_*</c> — це SQL-вʼюха, а в SQL Server їй не більше 1024 колонок разом зі службовими
/// (<see cref="ServiceColumnReserve"/> із запасом), тож <see cref="EffectiveMaxColumns"/> не перевищує
/// <c>1024 − запас</c>, хоч би що задали.
/// </remarks>
public sealed record ReportDatasetLimits(int WarnSources = 6, int MaxSources = 12, int MaxColumns = ReportDatasetLimits.DefaultMaxColumns)
{
    /// <summary>Ключ конфігурації межі колонок.</summary>
    public const string MaxColumnsKey = "ReportDatasets:MaxColumns";

    /// <summary>Типова межа колонок набору.</summary>
    public const int DefaultMaxColumns = 1024;

    /// <summary>Найбільше допустиме значення налаштування (вище не має сенсу — стеля вʼюхи SQL Server нижча).</summary>
    public const int MaxColumnsCeiling = 4000;

    /// <summary>Стеля колонок вʼюхи SQL Server.</summary>
    public const int SqlViewColumnLimit = 1024;

    /// <summary>Запас під службові колонки вʼюхи (_ProjectId…_SourceTable, приєднання) у стелі вʼюхи SQL Server.</summary>
    public const int ServiceColumnReserve = 32;

    /// <summary>Межа, що діє насправді: налаштування, не вище за стелю вʼюхи SQL Server без службових колонок.</summary>
    public int EffectiveMaxColumns => Math.Min(MaxColumns, SqlViewColumnLimit - ServiceColumnReserve);

    /// <summary>Межі з рядка конфігурації; порожній чи недійсний — типові (недійсне зупиняє старт раніше).</summary>
    /// <param name="maxColumns">Значення <c>ReportDatasets:MaxColumns</c>.</param>
    public static ReportDatasetLimits From(string? maxColumns)
        => int.TryParse(maxColumns, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value)
           && value is >= 1 and <= MaxColumnsCeiling
            ? new ReportDatasetLimits(MaxColumns: value)
            : new ReportDatasetLimits();
}

/// <summary>Рівень зауваження перевірки.</summary>
public enum DatasetDiagnosticLevel
{
    /// <summary>Довідка.</summary>
    Info = 0,

    /// <summary>Попередження — публікації не заважає.</summary>
    Warning = 1,

    /// <summary>Помилка — публікація неможлива.</summary>
    Error = 2,
}

/// <summary>Зауваження перевірки опису набору.</summary>
/// <param name="Level">Рівень.</param>
/// <param name="MessageKey">Ключ каталогу рядків (<c>rds.check.*</c>).</param>
/// <param name="Message">Запасний текст англійською.</param>
/// <param name="SourceOrdinal">Номер джерела, якого стосується.</param>
/// <param name="ColumnCode">Колонка набору, якої стосується.</param>
/// <param name="MessageParams">Підстановки для ключа.</param>
public sealed record DatasetDiagnostic(
    DatasetDiagnosticLevel Level,
    string MessageKey,
    string Message,
    int? SourceOrdinal = null,
    string? ColumnCode = null,
    IReadOnlyDictionary<string, string>? MessageParams = null);
