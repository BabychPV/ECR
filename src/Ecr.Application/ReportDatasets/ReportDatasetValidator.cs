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
    /// <param name="joinSchemas">
    /// Що база знає про вʼюхи приєднань; ключ — номер джерела з 1 і псевдонім (<see cref="DatasetJoinSpec.HeaderAlias"/> —
    /// шапка документа). Без запису — приєднання не звірялось.
    /// </param>
    /// <param name="calcSubjects">
    /// Потоки розрахунку за кодом (джерело «зовнішній розрахунок», integ-calc-pi-3); <c>null</c> — не звірялись.
    /// </param>
    /// <param name="shadows">F198: the shadows among the streams that <paramref name="calcSubjects"/> does not have, with the calculation to choose.</param>
    public static IReadOnlyList<DatasetDiagnostic> Validate(
        ReportDatasetSpec draft,
        ReportDatasetSpec? published,
        IReadOnlyDictionary<int, DatasetSourceSchema> sourceSchemas,
        ReportDatasetLimits limits,
        IReadOnlyDictionary<(int Ordinal, string Alias), DatasetSourceSchema>? joinSchemas = null,
        IReadOnlyDictionary<string, DatasetCalcSubject>? calcSubjects = null,
        IReadOnlyDictionary<string, string>? shadows = null)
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
        CheckSources(draft, sourceSchemas, joinSchemas, calcSubjects, shadows, limits, result);
        CheckBounds(draft, result);
        return result;
    }

    /// <summary>Чи можна змінити тип колонки діючого набору з <paramref name="from"/> на <paramref name="to"/> без зламу звіту.</summary>
    /// <remarks>
    /// Ширшим за все є текст: число, дата, так/ні й ключ читаються як текст; ключ читається як число; число й ключ — як
    /// широке число (<c>decimal(38,12)</c>).
    /// </remarks>
    public static bool IsWidening(ReportDatasetColumnKind from, ReportDatasetColumnKind to)
        => from == to
           || to == ReportDatasetColumnKind.Text
           || (from == ReportDatasetColumnKind.Key && to is ReportDatasetColumnKind.Number or ReportDatasetColumnKind.WideNumber)
           || (from == ReportDatasetColumnKind.Number && to == ReportDatasetColumnKind.WideNumber);

    /// <summary>Чи значення типу джерела <paramref name="source"/> приводиться до типу колонки набору <paramref name="target"/>.</summary>
    public static bool IsCompatible(ReportDatasetColumnKind source, ReportDatasetColumnKind target)
        => IsWidening(source, target)
           || (source == ReportDatasetColumnKind.Bool
               && target is ReportDatasetColumnKind.Number or ReportDatasetColumnKind.Key or ReportDatasetColumnKind.WideNumber)
           || IsNarrowingNumber(source, target);

    /// <summary>
    /// Широке число джерела (<c>decimal(38,12)</c>, числа вʼюхи потоку <c>rpt.cs_*</c>) у колонці «число» набору
    /// (<c>decimal(34,16)</c>): приводиться, але значення понад 18 цілих знаків стануть NULL — перевірка попереджає.
    /// </summary>
    public static bool IsNarrowingNumber(ReportDatasetColumnKind source, ReportDatasetColumnKind target)
        => source == ReportDatasetColumnKind.WideNumber && target == ReportDatasetColumnKind.Number;

    /// <summary>Імʼя вʼюхи набору.</summary>
    public static string ViewName(string datasetCode) => "ds_" + datasetCode;

    /// <summary>
    /// Службові значення, які має джерело «зовнішній розрахунок»: у потоку є лише період (<c>_PeriodKey</c>) — документа,
    /// рядка шаблону, копії аркуша й версії шаблону немає.
    /// </summary>
    public static readonly IReadOnlyList<string> CalcSubjectServiceValues = ["year", "month", "periodKey"];

    private static void CheckColumns(ReportDatasetSpec draft, ReportDatasetLimits limits, List<DatasetDiagnostic> result)
    {
        if (draft.Columns is null || draft.Columns.Count == 0)
        {
            result.Add(Error("rds.check.noColumns", "The dataset has no columns."));
            return;
        }

        if (draft.Columns.Count > limits.EffectiveMaxColumns)
        {
            result.Add(Error(
                "rds.check.tooManyColumns",
                $"The dataset has {draft.Columns.Count} columns; the limit is {limits.EffectiveMaxColumns}.",
                parameters: P(("count", draft.Columns.Count), ("max", limits.EffectiveMaxColumns))));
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
        IReadOnlyDictionary<(int Ordinal, string Alias), DatasetSourceSchema>? joinSchemas,
        IReadOnlyDictionary<string, DatasetCalcSubject>? calcSubjects,
        IReadOnlyDictionary<string, string>? shadows,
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

            var isCalc = source.Shape == ReportDatasetSourceShape.CalcSubject;
            if (ReportDatasetBaseRules.IsBase(source))
            {
                if (!ReportDatasetBaseRules.Check(source, ordinal, result))
                {
                    continue;
                }
            }
            else if (ReportDatasetBaseRules.NotStorable(source, ordinal) is { } mixed)
            {
                result.Add(mixed);
                continue;
            }
            else if (isCalc)
            {
                if (!CheckCalcSubject(source, ordinal, calcSubjects, shadows, result))
                {
                    continue;
                }
            }
            else if (string.IsNullOrWhiteSpace(source.TemplateCode) || string.IsNullOrWhiteSpace(source.SheetCode)
                || string.IsNullOrWhiteSpace(source.TableCode))
            {
                result.Add(Error("rds.check.sourceTable", $"Source {ordinal}: template, sheet and table codes are required.", ordinal));
                continue;
            }
            else if (source.CalcSubjectCode is not null)
            {
                result.Add(Error(
                    "rds.check.calcSubjectSource",
                    $"Source {ordinal}: a calculation stream code is set, but the source reads a template table.",
                    ordinal));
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
            if (schema is { Exists: false } && isCalc)
            {
                result.Add(Error(
                    "rds.check.calcSubjectViewMissing",
                    $"Source {ordinal}: view rpt.{schema.ViewName} of calculation stream '{source.CalcSubjectCode}' does not exist. "
                    + "Generate the stream views first.",
                    ordinal,
                    parameters: P(("view", schema.ViewName), ("subject", source.CalcSubjectCode ?? string.Empty))));
                schema = null;
            }
            else if (schema is { Exists: false } && source.Shape == ReportDatasetSourceShape.Permit)
            {
                result.Add(ReportDatasetBaseRules.BaseMissing(source, ordinal));
                schema = null;
            }
            else if (schema is { NameShared: true } && ReportDatasetBaseRules.IsBase(source))
            {
                result.Add(ReportDatasetBaseRules.ViewShared(source.Base?.PermitType, ordinal));
            }
            else if (schema is { Exists: false })
            {
                result.Add(Error(
                    "rds.check.sourceViewMissing",
                    $"Source {ordinal}: view rpt.{schema.ViewName} does not exist. The table has no published version, "
                    + "or the month-row view was not generated for it.",
                    ordinal,
                    parameters: P(("view", schema.ViewName))));
                schema = null;
            }

            if (schema is { OneRowAYear: true } && DatasetSourceSchema.CutsYear(source.FromYearMonth, source.ToYearMonth))
            {
                result.Add(Error(
                    schema.MonthRowsSplit ? "rds.check.yearRowBounds" : "rds.check.yearRowBoundsWhole",
                    $"Source {ordinal}: this table keeps a whole year in one row, so its months cannot be bounds. "
                    + (schema.MonthRowsSplit ? "Choose \"Rows by month\", or bounds from January to December." : "Choose bounds from January to December."),
                    ordinal));
            }

            if (source.Shape == ReportDatasetSourceShape.MonthRows && schema is not null)
            {
                var table = $"{source.TemplateCode}.{source.SheetCode}.{source.TableCode}";
                if (schema.MonthColumnsLeft is { Length: > 0 } left)
                {
                    result.Add(new DatasetDiagnostic(
                        DatasetDiagnosticLevel.Warning,
                        "rds.check.monthColumnsLeft",
                        $"Source {ordinal}: \"Rows by month\" does not split these month columns of table {table}: {left}. "
                        + "They come in the rows without a month. Link them by month in the template, or take them from \"Table rows\".",
                        ordinal,
                        MessageParams: P(("table", table), ("columns", left))));
                }

                if (schema.MonthNamesOther is { Length: > 0 } other)
                {
                    result.Add(new DatasetDiagnostic(
                        DatasetDiagnosticLevel.Info,
                        "rds.check.monthNamesOther",
                        $"Source {ordinal}: the template gives some month columns of table {table} two names; the first is used: {other}.",
                        ordinal,
                        MessageParams: P(("table", table), ("names", other))));
                }
            }

            var sourceColumns = schema?.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            CheckFilter(source, ordinal, sourceColumns, result);
            var joins = CheckJoins(source, ordinal, sourceColumns, joinSchemas, result);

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

                CheckMap(map, column, ordinal, sourceColumns, joins, result);
                if (isCalc && map.Kind == ReportDatasetMapKind.Service && map.Service is not null
                    && DatasetMapSpec.ServiceValues.Contains(map.Service, StringComparer.Ordinal)
                    && !CalcSubjectServiceValues.Contains(map.Service, StringComparer.Ordinal))
                {
                    result.Add(Error(
                        "rds.check.calcSubjectService",
                        $"Source {ordinal}, column '{code}': a calculation stream has only the period; '{map.Service}' is not available.",
                        ordinal,
                        code,
                        P(("service", map.Service))));
                }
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
        Dictionary<string, Dictionary<string, DatasetSourceColumn>?> joins,
        List<DatasetDiagnostic> result)
    {
        // Колонки беруться із самого джерела або з приєднання, названого псевдонімом.
        if (map.Kind is ReportDatasetMapKind.Column or ReportDatasetMapKind.FirstNonEmpty && !string.IsNullOrWhiteSpace(map.Join)
            && !joins.TryGetValue(map.Join, out sourceColumns))
        {
            result.Add(Error(
                "rds.check.joinUnknown",
                $"Source {ordinal}, column '{column.Code}': the source has no join '{map.Join}'.",
                ordinal,
                column.Code,
                P(("join", map.Join))));
            return;
        }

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
        else if (IsNarrowingNumber(sourceColumn.Kind, column.Kind))
        {
            result.Add(new DatasetDiagnostic(
                DatasetDiagnosticLevel.Warning,
                "rds.check.numberNarrowed",
                $"Source {ordinal}, column '{column.Code}': source column '{name}' is {sourceColumn.Kind} (decimal(38,12)), the dataset column "
                + $"is {column.Kind} (decimal(34,16)): values with more than 18 integer digits will become NULL. Choose {ReportDatasetColumnKind.WideNumber} to keep them.",
                ordinal,
                column.Code,
                P(("sourceColumn", name), ("from", sourceColumn.Kind), ("to", column.Kind))));
        }
    }

    /// <summary>The column of the report views with the number of the copy of the sheet; the original is 1.</summary>
    private const string SheetCopyColumn = "_SheetCopyOrdinal";

    /// <summary>
    /// Приєднання джерела (PLAN.md, розд. 14): псевдонім, ціль, ключі, наявність вʼюхи й колонок ключів, рід типів ключів.
    /// Повертає колонки кожного приєднання за псевдонімом (<c>null</c> — приєднання не звірялось); шапка документа — завжди.
    /// </summary>
    private static Dictionary<string, Dictionary<string, DatasetSourceColumn>?> CheckJoins(
        DatasetSourceSpec source,
        int ordinal,
        Dictionary<string, DatasetSourceColumn>? sourceColumns,
        IReadOnlyDictionary<(int Ordinal, string Alias), DatasetSourceSchema>? joinSchemas,
        List<DatasetDiagnostic> result)
    {
        var known = new Dictionary<string, Dictionary<string, DatasetSourceColumn>?>(StringComparer.OrdinalIgnoreCase);
        var joins = source.Joins ?? [];
        var mapped = (source.Map ?? new Dictionary<string, DatasetMapSpec>()).Values
            .Where(m => !string.IsNullOrWhiteSpace(m.Join)).Select(m => m.Join!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Шапка документа — вбудоване приєднання: її вʼюха потрібна лише тоді, коли з неї щось береться. У потоку розрахунку
        // (integ-calc-pi-3) документа немає — і шапки теж: посилання на неї — «немає такого приєднання».
        var isCalc = source.Shape == ReportDatasetSourceShape.CalcSubject;
        var headerUsed = mapped.Contains(DatasetJoinSpec.HeaderAlias)
            || joins.Any(j => (j.Keys ?? []).Any(k => string.Equals(k.From, DatasetJoinSpec.HeaderAlias, StringComparison.Ordinal)));
        var isBase = ReportDatasetBaseRules.IsBase(source);
        if (!isCalc && !isBase)
        {
            known[DatasetJoinSpec.HeaderAlias] = Columns(DatasetJoinSpec.HeaderAlias, headerUsed);
        }

        var headerColumns = known.GetValueOrDefault(DatasetJoinSpec.HeaderAlias);

        if (joins.Count > DatasetJoinSpec.MaxPerSource)
        {
            result.Add(Error(
                "rds.check.tooManyJoins",
                $"Source {ordinal} has {joins.Count} joins; the limit is {DatasetJoinSpec.MaxPerSource}.",
                ordinal,
                parameters: P(("count", joins.Count), ("max", DatasetJoinSpec.MaxPerSource))));
        }

        foreach (var join in joins)
        {
            if (join.Alias is null || join.Alias.Length > 64 || !ReportDataset.IsValidCode(join.Alias)
                || string.Equals(join.Alias, DatasetJoinSpec.HeaderAlias, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(Error(
                    "rds.check.joinAlias",
                    $"Source {ordinal}: join alias '{join.Alias}' — letters, digits and underscore, up to 64 characters; "
                    + $"'{DatasetJoinSpec.HeaderAlias}' is reserved for the document header.",
                    ordinal,
                    parameters: P(("join", join.Alias ?? string.Empty))));
                continue;
            }

            if (known.ContainsKey(join.Alias))
            {
                result.Add(Error(
                    "rds.check.joinAliasDuplicate", $"Source {ordinal}: join '{join.Alias}' is declared twice.", ordinal,
                    parameters: P(("join", join.Alias))));
                continue;
            }

            if (isBase && (join.Kind == ReportDatasetJoinKind.TemplateTable || (join.Keys ?? []).Any(k => k.AsOf is not null)))
            {
                known[join.Alias] = null;
                result.Add(ReportDatasetBaseRules.JoinNeedsDocument(ordinal, join.Alias));
                continue;
            }

            if (isCalc && join.Kind == ReportDatasetJoinKind.TemplateTable)
            {
                known[join.Alias] = null;
                result.Add(Error(
                    "rds.check.calcSubjectJoin",
                    $"Source {ordinal}, join '{join.Alias}': a calculation stream has no template document; join a permit or a registry.",
                    ordinal,
                    parameters: P(("join", join.Alias))));
                continue;
            }

            var targetSet = join.Kind switch
            {
                ReportDatasetJoinKind.PermitHeader => !string.IsNullOrWhiteSpace(join.Target?.PermitType),
                ReportDatasetJoinKind.PermitTable => !string.IsNullOrWhiteSpace(join.Target?.PermitType) && !string.IsNullOrWhiteSpace(join.Target?.Table),
                ReportDatasetJoinKind.Registry => !string.IsNullOrWhiteSpace(join.Target?.Registry),
                ReportDatasetJoinKind.TemplateTable => !string.IsNullOrWhiteSpace(join.Target?.Sheet) && !string.IsNullOrWhiteSpace(join.Target?.Table),
                _ => false,
            };
            if (!targetSet)
            {
                known[join.Alias] = null;
                result.Add(Error(
                    "rds.check.joinTarget",
                    $"Source {ordinal}, join '{join.Alias}': choose what to join — a permit type, a permit type table or a registry.",
                    ordinal,
                    parameters: P(("join", join.Alias))));
                continue;
            }

            var columns = Columns(join.Alias, required: true);
            known[join.Alias] = columns;
            if (joinSchemas is not null && joinSchemas.TryGetValue((ordinal, join.Alias), out var joined) && joined.NameShared)
            {
                // F421: a dataset that already works this way goes on being published, so there it is only a warning.
                var shared = ReportDatasetBaseRules.ViewShared(join.Target!.PermitType, ordinal);
                result.Add(isBase ? shared : shared with { Level = DatasetDiagnosticLevel.Warning });
            }

            if (join.Keys is null || join.Keys.Count == 0)
            {
                result.Add(Error(
                    "rds.check.joinKeys", $"Source {ordinal}, join '{join.Alias}': the join has no keys.", ordinal,
                    parameters: P(("join", join.Alias))));
            }

            foreach (var key in join.Keys ?? [])
            {
                var fromHeader = string.Equals(key.From, DatasetJoinSpec.HeaderAlias, StringComparison.Ordinal);
                if (key.AsOf is not null
                    && (!string.Equals(key.AsOf, DatasetJoinKey.AsOfPeriodEnd, StringComparison.Ordinal)
                        || join.Kind is not (ReportDatasetJoinKind.PermitHeader or ReportDatasetJoinKind.PermitTable)
                        || key.Target is not ("_EntryId" or "_PermitId")))
                {
                    result.Add(Error(
                        "rds.check.joinKeyAsOf",
                        $"Source {ordinal}, join '{join.Alias}': 'permit valid at period end' applies only to the permit key of a permit join.",
                        ordinal,
                        parameters: P(("join", join.Alias))));
                }
                else if (key.AsOf is not null && isCalc)
                {
                    // Потік дає дозвіл рядка сам (_PermitId); історії дозволу документа в нього немає.
                    result.Add(Error(
                        "rds.check.calcSubjectJoin",
                        $"Source {ordinal}, join '{join.Alias}': a calculation stream takes the permit of the row (_PermitId); "
                        + "'permit valid at period end' must be off.",
                        ordinal,
                        parameters: P(("join", join.Alias))));
                }
                else if (key.AsOf is not null && source.Shape == Domain.Entities.ReportDatasets.ReportDatasetSourceShape.PermitFact)
                {
                    // «Факт за дозволом» уже розкладає клітинки за дозволом, чинним на дату: режим переписав би частини
                    // поділеного місяця на один дозвіл.
                    result.Add(Error(
                        "rds.check.joinKeyAsOfFact",
                        $"Source {ordinal}, join '{join.Alias}': a 'fact by permit' source already takes the permit by date; "
                        + "'permit valid at period end' must be off.",
                        ordinal,
                        parameters: P(("join", join.Alias))));
                }

                if (string.IsNullOrWhiteSpace(key.Source) || string.IsNullOrWhiteSpace(key.Target) || (key.From is not null && !fromHeader)
                    || (fromHeader && (isCalc || isBase)))
                {
                    result.Add(Error(
                        "rds.check.joinKey",
                        $"Source {ordinal}, join '{join.Alias}': a key needs a source column and a join column; "
                        + $"the source side is the row or '{DatasetJoinSpec.HeaderAlias}'.",
                        ordinal,
                        parameters: P(("join", join.Alias))));
                    continue;
                }

                var side = fromHeader ? headerColumns : sourceColumns;
                DatasetSourceColumn? left = null;
                DatasetSourceColumn? right = null;
                if (side is not null && !side.TryGetValue(key.Source, out left))
                {
                    result.Add(Error(
                        "rds.check.joinKeySourceMissing",
                        $"Source {ordinal}, join '{join.Alias}': the {(fromHeader ? "document header" : "source")} has no column '{key.Source}'.",
                        ordinal,
                        parameters: P(("join", join.Alias), ("sourceColumn", key.Source))));
                }

                if (columns is not null && !columns.TryGetValue(key.Target, out right))
                {
                    result.Add(Error(
                        "rds.check.joinKeyTargetMissing",
                        $"Source {ordinal}, join '{join.Alias}': the joined view has no column '{key.Target}'.",
                        ordinal,
                        parameters: P(("join", join.Alias), ("joinColumn", key.Target))));
                }

                // ⛔ Генератор не пише неявного приведення ключів: ціле з цілим, текст із текстом, інакше — той самий тип.
                if (left is not null && right is not null && !string.Equals(KeyFamily(left), KeyFamily(right), StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(Error(
                        "rds.check.joinKeyType",
                        $"Source {ordinal}, join '{join.Alias}': key '{key.Source}' is {left.TypeName}, '{key.Target}' is {right.TypeName}; "
                        + "the key types must match.",
                        ordinal,
                        parameters: P(("join", join.Alias), ("sourceColumn", key.Source), ("joinColumn", key.Target),
                            ("from", left.TypeName), ("to", right.TypeName))));
                }
            }

            // D06: a copy of a sheet has the row keys of the original. Without the copy among the keys every row meets the rows of all copies,
            // and the report counts double. A sheet may have no copies at all, so this is a warning. An unused join is not in the view.
            if (join.Kind == ReportDatasetJoinKind.TemplateTable && mapped.Contains(join.Alias) && join.Keys is { Count: > 0 }
                && !join.Keys.Any(k => string.Equals(k.Target, SheetCopyColumn, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Warning,
                    "rds.check.joinSheetCopy",
                    $"Source {ordinal}, join '{join.Alias}': the keys do not name the copy of the sheet ({SheetCopyColumn}). A copy has the row keys "
                    + $"of the original, so where a sheet has a copy the rows and sums are doubled. Add the key {SheetCopyColumn} = {SheetCopyColumn}.",
                    ordinal,
                    MessageParams: P(("join", join.Alias), ("joinColumn", SheetCopyColumn))));
            }

            if (!mapped.Contains(join.Alias))
            {
                result.Add(new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Info,
                    "rds.check.joinUnused",
                    $"Source {ordinal}: no column is taken from join '{join.Alias}'; it will not be part of the view.",
                    ordinal,
                    MessageParams: P(("join", join.Alias))));
            }
        }

        return known;

        Dictionary<string, DatasetSourceColumn>? Columns(string alias, bool required)
        {
            if (joinSchemas is null || !joinSchemas.TryGetValue((ordinal, alias), out var schema))
            {
                return null;
            }

            if (schema.Exists)
            {
                return schema.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
            }

            if (required && (isBase || schema.ViewName.Length == 0))   // no name: not known to this reader
            {
                result.Add(ReportDatasetBaseRules.JoinTargetMissing(ordinal, alias));
            }
            else if (required)
            {
                result.Add(Error(
                    "rds.check.joinViewMissing",
                    $"Source {ordinal}, join '{alias}': view rpt.{schema.ViewName} does not exist. The permit type is not published, "
                    + "the registry is unknown, or the template has no published version with a document header.",
                    ordinal,
                    parameters: P(("join", alias), ("view", schema.ViewName))));
            }

            return null;
        }
    }

    /// <summary>
    /// Джерело «зовнішній розрахунок»: код потоку задано, полів таблиці шаблону немає, потік відомий і діє, версій шаблону
    /// немає. <c>false</c> — далі джерело не перевіряється (немає що звіряти).
    /// </summary>
    private static bool CheckCalcSubject(
        DatasetSourceSpec source, int ordinal, IReadOnlyDictionary<string, DatasetCalcSubject>? calcSubjects,
        IReadOnlyDictionary<string, string>? shadows, List<DatasetDiagnostic> result)
    {
        if (string.IsNullOrWhiteSpace(source.CalcSubjectCode) || source.CalcSubjectCode.Trim().Length > ReportDatasetSource.MaxCalcSubjectCodeLength
            || !string.IsNullOrEmpty(source.TemplateCode) || !string.IsNullOrEmpty(source.SheetCode) || !string.IsNullOrEmpty(source.TableCode))
        {
            result.Add(Error(
                "rds.check.calcSubjectSource",
                $"Source {ordinal}: an external calculation source needs a calculation stream and no template, sheet or table.",
                ordinal));
            return false;
        }

        if (calcSubjects is not null)
        {
            if (!calcSubjects.TryGetValue(source.CalcSubjectCode.Trim(), out var subject))
            {
                if (shadows is not null && shadows.TryGetValue(source.CalcSubjectCode.Trim(), out var compared))
                {
                    result.Add(Error(
                        "rds.check.calcSubjectShadow",
                        $"Source {ordinal}: calculation stream '{source.CalcSubjectCode}' is a shadow of '{compared}'; choose '{compared}'.",
                        ordinal,
                        parameters: P(("subject", source.CalcSubjectCode), ("base", compared))));
                    return false;
                }

                result.Add(Error(
                    "rds.check.calcSubjectUnknown",
                    $"Source {ordinal}: calculation stream '{source.CalcSubjectCode}' does not exist.",
                    ordinal,
                    parameters: P(("subject", source.CalcSubjectCode))));
                return false;
            }

            if (!subject.IsActive)
            {
                result.Add(Error(
                    "rds.check.calcSubjectInactive",
                    $"Source {ordinal}: calculation stream '{source.CalcSubjectCode}' is switched off.",
                    ordinal,
                    parameters: P(("subject", source.CalcSubjectCode))));
            }
        }

        if (source.TemplateVersions is { Count: > 0 })
        {
            result.Add(Error(
                "rds.check.calcSubjectVersions",
                $"Source {ordinal}: a calculation stream has no template versions; clear the version list.",
                ordinal));
        }

        return true;
    }

    private static readonly string[] IntegerTypes = ["bigint", "int", "smallint", "tinyint"];
    private static readonly string[] TextTypes = ["nvarchar", "nchar", "varchar", "char"];

    /// <summary>Рід типу ключа приєднання — те саме правило, що в <c>rpt.usp_BuildDatasetSelect</c>.</summary>
    private static string KeyFamily(DatasetSourceColumn column)
        => IntegerTypes.Contains(column.TypeName, StringComparer.OrdinalIgnoreCase) ? "int"
            : TextTypes.Contains(column.TypeName, StringComparer.OrdinalIgnoreCase) ? "text"
            : column.TypeName;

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
            if (ReportDatasetBaseRules.IsBase(prev) || ReportDatasetBaseRules.IsBase(next))
            {
                result.Add(ReportDatasetBaseRules.CannotSucceed(i + 1, prevOrdinal));
                continue;
            }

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
        ReportDatasetColumnKind.Number or ReportDatasetColumnKind.WideNumber => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _),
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
