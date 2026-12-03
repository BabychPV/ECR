using System.Text.Json;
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
    IReadOnlyDictionary<string, DatasetMapSpec> Map);

/// <summary>Відповідність колонки набору в одному джерелі.</summary>
/// <param name="Kind">Вид.</param>
/// <param name="Column">Для <see cref="ReportDatasetMapKind.Column"/>: колонка джерела.</param>
/// <param name="Value">Для <see cref="ReportDatasetMapKind.Constant"/>: значення текстом.</param>
/// <param name="Columns">Для <see cref="ReportDatasetMapKind.FirstNonEmpty"/>: колонки джерела за порядком.</param>
/// <param name="Service">Для <see cref="ReportDatasetMapKind.Service"/>: одне з <see cref="DatasetMapSpec.ServiceValues"/>.</param>
public sealed record DatasetMapSpec(
    ReportDatasetMapKind Kind,
    string? Column = null,
    string? Value = null,
    IReadOnlyList<string>? Columns = null,
    string? Service = null)
{
    /// <summary>Службові значення, доступні виду <see cref="ReportDatasetMapKind.Service"/> (ті самі, що розуміє генератор).</summary>
    public static readonly IReadOnlyList<string> ServiceValues =
        ["year", "month", "periodKey", "projectCode", "templateVersion", "sheetDisplayName", "rowKey"];

    /// <summary>Аргументи виду у формі, яку читає генератор (<c>cfg.ReportDatasetMap.ArgsJson</c>).</summary>
    public string? ToArgsJson() => Kind switch
    {
        ReportDatasetMapKind.Column => JsonSerializer.Serialize(new { column = Column }),
        ReportDatasetMapKind.Constant => JsonSerializer.Serialize(new { value = Value }),
        ReportDatasetMapKind.FirstNonEmpty => JsonSerializer.Serialize(new { columns = Columns ?? [] }),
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
            Service: Text(root, "service"));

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

/// <summary>Що база знає про джерело: імʼя стабільної вʼюхи, чи вона є, її колонки.</summary>
public sealed record DatasetSourceSchema(string ViewName, bool Exists, IReadOnlyList<DatasetSourceColumn> Columns);

/// <summary>Стелі опису набору.</summary>
public sealed record ReportDatasetLimits(int WarnSources = 6, int MaxSources = 12, int MaxColumns = 250);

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
