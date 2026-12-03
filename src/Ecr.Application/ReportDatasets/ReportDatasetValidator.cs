using System.Globalization;
using Ecr.Domain.Entities.ReportDatasets;

namespace Ecr.Application.ReportDatasets;

/// <summary>
/// Перевірка опису звітного набору — чиста, без бази: правила публікації редакції (PLAN.md, розд. 6.1).
/// </summary>
/// <remarks>
/// ⛔ Генератор SQL — друга лінія, а не перша: він лише відмовляється збирати вʼюху з опису, якого не розуміє, і лишає
/// попередню. Зрозумілу людині причину («колонка Volume у джерелі 2 — текст, а в наборі число») дає ця перевірка.
/// </remarks>
public static class ReportDatasetValidator
{
    /// <summary>Перевіряє чернетку.</summary>
    /// <param name="draft">Чернетка.</param>
    /// <param name="published">Діюча редакція (<c>null</c> — першої публікації ще не було): контракт лише розширюється.</param>
    /// <param name="sourceSchemas">Що база знає про кожне джерело; ключ — номер джерела з 1. Без запису — джерело не звірялось.</param>
    /// <param name="limits">Стелі.</param>
    public static IReadOnlyList<DatasetDiagnostic> Validate(
        ReportDatasetSpec draft,
        ReportDatasetSpec? published,
        IReadOnlyDictionary<int, DatasetSourceSchema> sourceSchemas,
        ReportDatasetLimits limits)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(sourceSchemas);
        ArgumentNullException.ThrowIfNull(limits);

        var result = new List<DatasetDiagnostic>();

        if (!ReportDataset.IsValidCode(draft.Code))
        {
            result.Add(Error("rds.check.datasetCode", "Dataset code: letters, digits and underscore, up to 100 characters."));
        }

        if (draft.Name is null || !draft.Name.Values.Any(v => !string.IsNullOrWhiteSpace(v)))
        {
            result.Add(Error("rds.check.nameRequired", "The dataset needs a name in at least one language."));
        }

        CheckColumns(draft, limits, result);
        CheckContract(draft, published, result);
        CheckSources(draft, sourceSchemas, limits, result);
        CheckBounds(draft, result);
        return result;
    }

    /// <summary>Чи можна змінити тип колонки діючого набору з <paramref name="from"/> на <paramref name="to"/> без зламу звіту.</summary>
    /// <remarks>Ширшим за все є текст: число, дата, так/ні й ключ читаються як текст; ключ читається як число.</remarks>
    public static bool IsWidening(ReportDatasetColumnKind from, ReportDatasetColumnKind to)
        => from == to
           || to == ReportDatasetColumnKind.Text
           || (from == ReportDatasetColumnKind.Key && to == ReportDatasetColumnKind.Number);

    /// <summary>Чи значення типу джерела <paramref name="source"/> приводиться до типу колонки набору <paramref name="target"/>.</summary>
    public static bool IsCompatible(ReportDatasetColumnKind source, ReportDatasetColumnKind target)
        => IsWidening(source, target)
           || (source == ReportDatasetColumnKind.Bool && target is ReportDatasetColumnKind.Number or ReportDatasetColumnKind.Key);

    /// <summary>Імʼя вʼюхи набору.</summary>
    public static string ViewName(string datasetCode) => "ds_" + datasetCode;

    private static void CheckColumns(ReportDatasetSpec draft, ReportDatasetLimits limits, List<DatasetDiagnostic> result)
    {
        if (draft.Columns is null || draft.Columns.Count == 0)
        {
            result.Add(Error("rds.check.noColumns", "The dataset has no columns."));
            return;
        }

        if (draft.Columns.Count > limits.MaxColumns)
        {
            result.Add(Error(
                "rds.check.tooManyColumns",
                $"The dataset has {draft.Columns.Count} columns; the limit is {limits.MaxColumns}.",
                parameters: P(("count", draft.Columns.Count), ("max", limits.MaxColumns))));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in draft.Columns)
        {
            if (!ReportDataset.IsValidCode(column.Code))
            {
                result.Add(Error(
                    "rds.check.columnCode",
                    $"Column code '{column.Code}': letters, digits and underscore, up to 100 characters.",
                    column: column.Code));
                continue;
            }

            // ⛔ Імена з «_» — службові колонки вʼюхи (_ProjectId, _SourceOrdinal…): колонка набору з таким іменем
            // зіткнулася б із ними або з майбутніми.
            if (column.Code.StartsWith('_'))
            {
                result.Add(Error(
                    "rds.check.columnCodeReserved",
                    $"Column code '{column.Code}' starts with an underscore; such names are reserved for service columns.",
                    column: column.Code));
            }

            if (!seen.Add(column.Code))
            {
                result.Add(Error("rds.check.columnDuplicate", $"Column '{column.Code}' is declared twice.", column: column.Code));
            }

            if (!Enum.IsDefined(column.Kind))
            {
                result.Add(Error("rds.check.columnKind", $"Column '{column.Code}' has an unknown type.", column: column.Code));
            }
        }
    }

    private static void CheckContract(ReportDatasetSpec draft, ReportDatasetSpec? published, List<DatasetDiagnostic> result)
    {
        if (published is null)
        {
            return;
        }

        // ⛔ D-53: вʼюха — зовнішній контракт. Колонку діючої редакції не можна ні прибрати, ні звузити.
        var now = (draft.Columns ?? []).ToDictionary(c => c.Code, StringComparer.OrdinalIgnoreCase);
        foreach (var old in published.Columns)
        {
            if (!now.TryGetValue(old.Code, out var current))
            {
                result.Add(Error(
                    "rds.check.columnRemoved",
                    $"Column '{old.Code}' exists in the published revision and cannot be removed: reports read it.",
                    column: old.Code));
            }
            else if (!IsWidening(old.Kind, current.Kind))
            {
                result.Add(Error(
                    "rds.check.columnNarrowed",
                    $"Column '{old.Code}' was {old.Kind} in the published revision and cannot become {current.Kind}.",
                    column: old.Code,
                    parameters: P(("from", old.Kind), ("to", current.Kind))));
            }
        }
    }

    private static void CheckSources(
        ReportDatasetSpec draft,
        IReadOnlyDictionary<int, DatasetSourceSchema> sourceSchemas,
        ReportDatasetLimits limits,
        List<DatasetDiagnostic> result)
    {
        if (draft.Sources is null || draft.Sources.Count == 0)
        {
            result.Add(Error("rds.check.noSources", "The dataset has no sources."));
            return;
        }

        if (draft.Sources.Count > limits.MaxSources)
        {
            result.Add(Error(
                "rds.check.tooManySources",
                $"The dataset has {draft.Sources.Count} sources; the limit is {limits.MaxSources}.",
                parameters: P(("count", draft.Sources.Count), ("max", limits.MaxSources))));
        }
        else if (draft.Sources.Count >= limits.WarnSources)
        {
            result.Add(new DatasetDiagnostic(
                DatasetDiagnosticLevel.Warning,
                "rds.check.manySources",
                $"The dataset has {draft.Sources.Count} sources; every report query pays for each of them.",
                MessageParams: P(("count", draft.Sources.Count))));
        }

        var columns = (draft.Columns ?? [])
            .GroupBy(c => c.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < draft.Sources.Count; i++)
        {
            var ordinal = i + 1;
            var source = draft.Sources[i];

            if (string.IsNullOrWhiteSpace(source.TemplateCode) || string.IsNullOrWhiteSpace(source.SheetCode)
                || string.IsNullOrWhiteSpace(source.TableCode))
            {
                result.Add(Error("rds.check.sourceTable", $"Source {ordinal}: template, sheet and table codes are required.", ordinal));
                continue;
            }

            if (!IsYearMonth(source.FromYearMonth) || !IsYearMonth(source.ToYearMonth))
            {
                result.Add(Error("rds.check.sourceBoundFormat", $"Source {ordinal}: a bound is a year and month, yyyymm.", ordinal));
            }
            else if (source.FromYearMonth > source.ToYearMonth)
            {
                result.Add(Error("rds.check.sourceBoundOrder", $"Source {ordinal}: the first month is later than the last.", ordinal));
            }

            if (source.Succeeds is { } succeeds && (succeeds < 1 || succeeds > draft.Sources.Count || succeeds == ordinal))
            {
                result.Add(Error("rds.check.sourceSucceeds", $"Source {ordinal}: it continues source {succeeds}, which does not exist.", ordinal));
            }

            sourceSchemas.TryGetValue(ordinal, out var schema);
            if (schema is { Exists: false })
            {
                result.Add(Error(
                    "rds.check.sourceViewMissing",
                    $"Source {ordinal}: view rpt.{schema.ViewName} does not exist. The table has no published version, "
                    + "or the month-row view was not generated for it.",
                    ordinal,
                    parameters: P(("view", schema.ViewName))));
                schema = null;
            }

            var sourceColumns = schema?.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            CheckFilter(source, ordinal, sourceColumns, result);

            foreach (var (code, map) in source.Map ?? new Dictionary<string, DatasetMapSpec>())
            {
                if (!columns.TryGetValue(code, out var column))
                {
                    result.Add(Error(
                        "rds.check.mapUnknownColumn",
                        $"Source {ordinal}: the map names column '{code}', which the dataset does not have.",
                        ordinal,
                        code));
                    continue;
                }

                CheckMap(map, column, ordinal, sourceColumns, result);
            }

            // Колонка без відповідності в джерелі — не помилка (у старій таблиці її могло не бути), але видна.
            foreach (var column in columns.Values)
            {
                if (source.Map is null || !source.Map.Keys.Contains(column.Code, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(new DatasetDiagnostic(
                        DatasetDiagnosticLevel.Info,
                        "rds.check.mapMissing",
                        $"Source {ordinal}: column '{column.Code}' is not mapped and will be empty for its rows.",
                        ordinal,
                        column.Code));
                }
            }
        }
    }

    private static void CheckMap(
        DatasetMapSpec map,
        DatasetColumnSpec column,
        int ordinal,
        Dictionary<string, DatasetSourceColumn>? sourceColumns,
        List<DatasetDiagnostic> result)
    {
        switch (map.Kind)
        {
            case ReportDatasetMapKind.Column:
                CheckSourceColumn(map.Column, column, ordinal, sourceColumns, result);
                break;

            case ReportDatasetMapKind.FirstNonEmpty:
                if (map.Columns is null || map.Columns.Count == 0)
                {
                    result.Add(Error(
                        "rds.check.mapColumnRequired",
                        $"Source {ordinal}, column '{column.Code}': choose the source columns.",
                        ordinal,
                        column.Code));
                    break;
                }

                foreach (var name in map.Columns)
                {
                    CheckSourceColumn(name, column, ordinal, sourceColumns, result);
                }

                break;

            case ReportDatasetMapKind.Constant:
                if (map.Value is null)
                {
                    result.Add(Error(
                        "rds.check.mapValueRequired",
                        $"Source {ordinal}, column '{column.Code}': the constant has no value.",
                        ordinal,
                        column.Code));
                }
                else if (!ConstantFits(map.Value, column.Kind))
                {
                    result.Add(Error(
                        "rds.check.mapValueType",
                        $"Source {ordinal}, column '{column.Code}': '{map.Value}' is not a valid {column.Kind} value.",
                        ordinal,
                        column.Code,
                        P(("value", map.Value), ("kind", column.Kind))));
                }

                break;

            case ReportDatasetMapKind.Service:
                if (map.Service is null || !DatasetMapSpec.ServiceValues.Contains(map.Service, StringComparer.Ordinal))
                {
                    result.Add(Error(
                        "rds.check.mapService",
                        $"Source {ordinal}, column '{column.Code}': unknown service value '{map.Service}'.",
                        ordinal,
                        column.Code));
                }

                break;

            case ReportDatasetMapKind.Empty:
                break;

            default:
                result.Add(Error("rds.check.mapKind", $"Source {ordinal}, column '{column.Code}': unknown map kind.", ordinal, column.Code));
                break;
        }
    }

    private static void CheckSourceColumn(
        string? name,
        DatasetColumnSpec column,
        int ordinal,
        Dictionary<string, DatasetSourceColumn>? sourceColumns,
        List<DatasetDiagnostic> result)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            result.Add(Error(
                "rds.check.mapColumnRequired",
                $"Source {ordinal}, column '{column.Code}': choose the source column.",
                ordinal,
                column.Code));
            return;
        }

        if (sourceColumns is null)
        {
            return; // джерело не звірялось або його вʼюхи немає — про це вже сказано
        }

        if (!sourceColumns.TryGetValue(name, out var sourceColumn))
        {
            result.Add(Error(
                "rds.check.sourceColumnMissing",
                $"Source {ordinal}, column '{column.Code}': the source has no column '{name}'.",
                ordinal,
                column.Code,
                P(("sourceColumn", name))));
        }
        else if (!IsCompatible(sourceColumn.Kind, column.Kind))
        {
            result.Add(Error(
                "rds.check.sourceColumnType",
                $"Source {ordinal}, column '{column.Code}': source column '{name}' is {sourceColumn.Kind}, the dataset column is {column.Kind}.",
                ordinal,
                column.Code,
                P(("sourceColumn", name), ("from", sourceColumn.Kind), ("to", column.Kind))));
        }
    }

    private static void CheckFilter(
        DatasetSourceSpec source,
        int ordinal,
        Dictionary<string, DatasetSourceColumn>? sourceColumns,
        List<DatasetDiagnostic> result)
    {
        foreach (var filter in source.RowFilter ?? [])
        {
            if (!DatasetRowFilterSpec.Ops.Contains(filter.Op, StringComparer.Ordinal))
            {
                result.Add(Error("rds.check.filterOp", $"Source {ordinal}: unknown row filter operation '{filter.Op}'.", ordinal));
            }
            else if (filter.Op != "notEmpty" && (filter.Values is null || filter.Values.Count == 0))
            {
                result.Add(Error("rds.check.filterValues", $"Source {ordinal}: the row filter on '{filter.Column}' has no values.", ordinal));
            }

            if (sourceColumns is not null && !sourceColumns.ContainsKey(filter.Column ?? string.Empty))
            {
                result.Add(Error(
                    "rds.check.sourceColumnMissing",
                    $"Source {ordinal}: the row filter names column '{filter.Column}', which the source does not have.",
                    ordinal,
                    parameters: P(("sourceColumn", filter.Column ?? string.Empty))));
            }
        }
    }

    /// <summary>Межі джерел, позначених наступниками: перетин — помилка (рядок потрапив би у звіт двічі), дірка — попередження.</summary>
    private static void CheckBounds(ReportDatasetSpec draft, List<DatasetDiagnostic> result)
    {
        var sources = draft.Sources ?? [];
        for (var i = 0; i < sources.Count; i++)
        {
            var next = sources[i];
            if (next.Succeeds is not { } prevOrdinal || prevOrdinal < 1 || prevOrdinal > sources.Count || prevOrdinal == i + 1)
            {
                continue;
            }

            var prev = sources[prevOrdinal - 1];
            if (prev.ToYearMonth is null || next.FromYearMonth is null)
            {
                result.Add(Error(
                    "rds.check.boundOpen",
                    $"Source {i + 1} continues source {prevOrdinal}: source {prevOrdinal} needs a last month and source {i + 1} a first month.",
                    i + 1));
                continue;
            }

            var expected = NextMonth(prev.ToYearMonth.Value);
            if (next.FromYearMonth.Value < expected)
            {
                result.Add(Error(
                    "rds.check.boundOverlap",
                    $"Sources {prevOrdinal} and {i + 1} overlap: {prevOrdinal} ends in {prev.ToYearMonth}, {i + 1} starts in {next.FromYearMonth}.",
                    i + 1,
                    parameters: P(("prev", prevOrdinal), ("to", prev.ToYearMonth.Value), ("from", next.FromYearMonth.Value))));
            }
            else if (next.FromYearMonth.Value > expected)
            {
                result.Add(new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Warning,
                    "rds.check.boundGap",
                    $"There is a gap between sources {prevOrdinal} and {i + 1}: {prevOrdinal} ends in {prev.ToYearMonth}, {i + 1} starts in {next.FromYearMonth}.",
                    i + 1,
                    MessageParams: P(("prev", prevOrdinal), ("to", prev.ToYearMonth.Value), ("from", next.FromYearMonth.Value))));
            }
        }
    }

    private static bool ConstantFits(string value, ReportDatasetColumnKind kind) => kind switch
    {
        ReportDatasetColumnKind.Number => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _),
        ReportDatasetColumnKind.Key => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
        ReportDatasetColumnKind.Bool => value is "0" or "1",
        ReportDatasetColumnKind.Date => DateTime.TryParseExact(
            value, ["yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        _ => value.Length <= 4000,
    };

    private static bool IsYearMonth(int? value)
        => value is null || (value is >= 190001 and <= 999912 && value % 100 is >= 1 and <= 12);

    private static int NextMonth(int yearMonth) => yearMonth % 100 == 12 ? ((yearMonth / 100) + 1) * 100 + 1 : yearMonth + 1;

    private static DatasetDiagnostic Error(
        string key, string message, int? source = null, string? column = null, IReadOnlyDictionary<string, string>? parameters = null)
        => new(DatasetDiagnosticLevel.Error, key, message, source, column, parameters);

    private static Dictionary<string, string> P(params (string Key, object Value)[] items)
        => items.ToDictionary(x => x.Key, x => Convert.ToString(x.Value, CultureInfo.InvariantCulture) ?? string.Empty);
}
