// src/Ecr.Application/ReportDatasets/ReportDatasetCoverageRules.cs
using System.Globalization;
using Ecr.Domain.Enums;

namespace Ecr.Application.ReportDatasets;

/// <summary>Таблиця шаблону, яку читає джерело набору.</summary>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="SheetCode">Код аркуша.</param>
/// <param name="TableCode">Код таблиці.</param>
public sealed record DatasetTableKey(string TemplateCode, string SheetCode, string TableCode);

/// <summary>Колонка таблиці в одній версії шаблону.</summary>
/// <param name="Code">Код колонки.</param>
/// <param name="DataType">Тип даних.</param>
/// <param name="Month">Month the column is bound to; <c>null</c> - not a month column.</param>
public sealed record TemplateTableColumn(string Code, CellDataType DataType, byte? Month = null)
{
    /// <summary>
    /// Name under which a "month is a row" view gives the values of this month column; <c>null</c> - it gives the column as it is.
    /// </summary>
    /// <remarks>
    /// ⚠ The rule of <c>rpt.usp_GenerateMonthView</c>, not of the calculation: the month is the binding of the column, the name is in its
    /// usual code, and links (<c>cfg.MonthInputAlias</c>) are not asked, because the view does not ask them. When the view does, this
    /// is the one place to change: a warning must say what the view really gives.
    /// </remarks>
    public string? MonthFamily => Month is { } month ? Domain.Services.MonthColumnCodes.Default.NameOf(Code, month) : null;
}

/// <summary>Таблиця в одній версії шаблону.</summary>
/// <param name="TemplateVersionId">Версія шаблону.</param>
/// <param name="Version">Її номер.</param>
/// <param name="IsCandidate">Ще не опублікована версія, для якої рахуємо «що буде, якщо опублікувати».</param>
/// <param name="HasTable">Чи є в цій версії таблиця.</param>
/// <param name="Columns">Колонки таблиці (порожньо, якщо таблиці немає).</param>
public sealed record TemplateTableVersion(
    int TemplateVersionId, string Version, bool IsCandidate, bool HasTable, IReadOnlyList<TemplateTableColumn> Columns);

/// <summary>Історія таблиці шаблону: версії від найстарішої до найновішої (кандидат — останній).</summary>
/// <param name="Table">Таблиця.</param>
/// <param name="Versions">Версії за порядком публікації.</param>
/// <param name="Renames">Перейменування колонок таблиці (<c>cfg.ColumnRename</c>).</param>
public sealed record TemplateTableHistory(
    DatasetTableKey Table, IReadOnlyList<TemplateTableVersion> Versions, IReadOnlyList<DatasetColumnRename> Renames);

/// <summary>
/// Покриття набору при зміні шаблону (docs/design/report-datasets/PLAN.md, 6.2). Чиста функція: опис набору × історія
/// версій таблиць → зауваження. Читає лише структуру (<c>cfg.*</c>); «рядки поза межею» — окрема перевірка, що читає дані.
/// </summary>
/// <remarks>
/// Що вважаємо «останньою версією»: останню опубліковану або версію-кандидата, якщо рахуємо наперед для діалогу публікації.
/// Колонку набору, якої немає в жодній версії таблиці (службова, супутня чи помилкова), тут не чіпаємо — це справа
/// перевірки опису проти стабільної вʼюхи.
/// </remarks>
public static class ReportDatasetCoverageRules
{
    /// <summary>Скільки нових колонок називаємо в тексті довідки.</summary>
    private const int MaxNamedColumns = 10;

    /// <summary>Рахує зауваження покриття для одного опису.</summary>
    /// <param name="spec">Опис набору.</param>
    /// <param name="histories">Історії таблиць, які читають джерела.</param>
    /// <param name="calcSubjects">
    /// Потоки розрахунку з колонками вʼюхи для джерел «зовнішній розрахунок» (integ-calc-pi-3); <c>null</c> — не звірялись.
    /// </param>
    public static IReadOnlyList<DatasetDiagnostic> Evaluate(
        ReportDatasetSpec spec, IReadOnlyList<TemplateTableHistory> histories, IReadOnlyList<DatasetCalcSubjectDetail>? calcSubjects = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(histories);

        var result = new List<DatasetDiagnostic>();
        var sources = spec.Sources ?? [];
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var ordinal = i + 1;

            // Потік розрахунку — не таблиця шаблону: історії версій немає, звіряються колонки вʼюхи потоку з конфігурацією.
            if (source.Shape == Domain.Entities.ReportDatasets.ReportDatasetSourceShape.CalcSubject)
            {
                if (calcSubjects is not null)
                {
                    EvaluateCalcSubject(source, ordinal, calcSubjects, result);
                }

                continue;
            }

            var table = $"{source.TemplateCode}.{source.SheetCode}.{source.TableCode}";
            var history = histories.FirstOrDefault(h =>
                Same(h.Table.TemplateCode, source.TemplateCode) && Same(h.Table.SheetCode, source.SheetCode) && Same(h.Table.TableCode, source.TableCode));
            var withTable = history?.Versions.Where(v => v.HasTable).ToList() ?? [];
            if (history is null || withTable.Count == 0)
            {
                result.Add(new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Warning,
                    "rds.coverage.tableUnknown",
                    $"Source {ordinal}: table {table} is not in any published version of the template.",
                    ordinal,
                    MessageParams: Params(("table", table))));
                continue;
            }

            var latest = history.Versions[^1];
            if (!latest.HasTable)
            {
                // Закрита межа чи наступниця — автор уже сказав, що таблиця скінчилась.
                var hasSuccessor = sources.Any(s => s.Succeeds == ordinal);
                if (source.ToYearMonth is null && !hasSuccessor)
                {
                    result.Add(new DatasetDiagnostic(
                        DatasetDiagnosticLevel.Warning,
                        "rds.coverage.tableGone",
                        $"Source {ordinal}: table {table} is not in template version {latest.Version} and the source has no successor, "
                        + "so the dataset gets no rows from documents of that version.",
                        ordinal,
                        MessageParams: Params(("table", table), ("version", latest.Version))));
                }

                continue;
            }

            // «Факт за дозволом» читає фіксовані колонки вʼюхи факту (Value, PermitCode…), а не колонки таблиці шаблону:
            // історія колонок версій до нього не стосується — лише наявність самої таблиці (перевірено вище).
            if (source.Shape == Domain.Entities.ReportDatasets.ReportDatasetSourceShape.PermitFact)
            {
                continue;
            }

            var referenced = Referenced(source);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, columnCode) in referenced)
            {
                var code = BaseCode(name, withTable);
                if (code is null || !used.Add(code))
                {
                    continue;
                }

                // «Місяць — рядок»: колонка вʼюхи може бути родиною <Код>_M01.._M12 — сама колонка <Код> з версії могла зникнути,
                // а вʼюха її й далі віддає (одна колонка <Код> у рядку _Month = місяць). Це не «колонки немає».
                if (!Has(latest, code, history.Renames)
                    && !(source.Shape == Domain.Entities.ReportDatasets.ReportDatasetSourceShape.MonthRows && HasMonthFamily(latest, code)))
                {
                    result.Add(new DatasetDiagnostic(
                        DatasetDiagnosticLevel.Warning,
                        "rds.coverage.columnGone",
                        $"Source {ordinal}: column '{code}' of table {table} is not in template version {latest.Version}; "
                        + "rows of that version come with an empty value.",
                        ordinal,
                        columnCode,
                        Params(("table", table), ("column", code), ("version", latest.Version))));
                }

                var families = withTable
                    .SelectMany(v => v.Columns.Where(c => Same(c.Code, code)).Select(c => (Family: Family(c.DataType), v.Version)))
                    .Where(x => x.Family is not null)
                    .GroupBy(x => x.Family!, StringComparer.Ordinal)
                    .Select(g => $"{g.Key} ({string.Join(", ", g.Select(x => x.Version))})")
                    .ToList();
                if (families.Count > 1)
                {
                    var detail = string.Join("; ", families);
                    result.Add(new DatasetDiagnostic(
                        DatasetDiagnosticLevel.Error,
                        "rds.coverage.typeConflict",
                        $"Source {ordinal}: column '{code}' of table {table} has different types across template versions: {detail}.",
                        ordinal,
                        columnCode,
                        Params(("table", table), ("column", code), ("types", detail))));
                }
            }

            // Нові колонки: є в останній версії, не замаплені й зʼявились уже після першої версії таблиці.
            var earlier = withTable.Where(v => !ReferenceEquals(v, latest)).ToList();
            var added = latest.Columns
                .Select(c => c.Code)
                .Where(code => !used.Any(u => Same(u, code) || ReportDatasetAutoMapper.Linked(u, code, history.Renames)))
                .Where(code => earlier.Any(v => !Has(v, code, history.Renames)))
                .ToList();
            if (added.Count > 0)
            {
                var names = string.Join(", ", added.Take(MaxNamedColumns)) + (added.Count > MaxNamedColumns ? ", …" : string.Empty);
                result.Add(new DatasetDiagnostic(
                    DatasetDiagnosticLevel.Info,
                    "rds.coverage.newColumns",
                    $"Source {ordinal}: table {table} has columns the dataset does not read: {names}.",
                    ordinal,
                    MessageParams: Params(
                        ("table", table), ("columns", names), ("count", added.Count.ToString(CultureInfo.InvariantCulture)))));
            }
        }

        return result;
    }

    /// <summary>Коди потоків розрахунку, які читають джерела «зовнішній розрахунок» (без повторів).</summary>
    public static IReadOnlyList<string> CalcSubjects(ReportDatasetSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return [.. (spec.Sources ?? [])
            .Where(s => s.Shape == Domain.Entities.ReportDatasets.ReportDatasetSourceShape.CalcSubject && !string.IsNullOrWhiteSpace(s.CalcSubjectCode))
            .Select(s => s.CalcSubjectCode!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Покриття джерела «зовнішній розрахунок»: потік є й діє, а кожна колонка, яку бере опис, є в конфігурації колонок
    /// вʼюхи потоку (<c>calc.CalcSubjectViewColumn</c>). Службові колонки (<c>_…</c>) і <c>ProjectId</c> вʼюха має завжди.
    /// </summary>
    private static void EvaluateCalcSubject(
        DatasetSourceSpec source, int ordinal, IReadOnlyList<DatasetCalcSubjectDetail> calcSubjects, List<DatasetDiagnostic> result)
    {
        var code = source.CalcSubjectCode ?? string.Empty;
        var detail = calcSubjects.FirstOrDefault(d => Same(d.Subject.Code, code));
        if (detail is null)
        {
            result.Add(new DatasetDiagnostic(
                DatasetDiagnosticLevel.Warning,
                "rds.coverage.calcSubjectUnknown",
                $"Source {ordinal}: calculation stream '{code}' does not exist; the dataset gets no rows from it.",
                ordinal,
                MessageParams: Params(("subject", code))));
            return;
        }

        if (!detail.Subject.IsActive)
        {
            result.Add(new DatasetDiagnostic(
                DatasetDiagnosticLevel.Warning,
                "rds.coverage.calcSubjectInactive",
                $"Source {ordinal}: calculation stream '{code}' is switched off; its rows are no longer refreshed.",
                ordinal,
                MessageParams: Params(("subject", code))));
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, columnCode) in Referenced(source))
        {
            if (name.StartsWith('_') || Same(name, "ProjectId") || !used.Add(name)
                || detail.Columns.Any(c => Same(c.ColumnName, name)))
            {
                continue;
            }

            result.Add(new DatasetDiagnostic(
                DatasetDiagnosticLevel.Warning,
                "rds.coverage.calcColumnGone",
                $"Source {ordinal}: column '{name}' is not among the view columns of calculation stream '{code}'; it comes empty.",
                ordinal,
                columnCode,
                Params(("subject", code), ("column", name))));
        }
    }

    /// <summary>Таблиці, які читають джерела опису (без повторів).</summary>
    public static IReadOnlyList<DatasetTableKey> Tables(ReportDatasetSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return [.. (spec.Sources ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.TemplateCode) && !string.IsNullOrWhiteSpace(s.SheetCode) && !string.IsNullOrWhiteSpace(s.TableCode))
            .Select(s => new DatasetTableKey(s.TemplateCode, s.SheetCode, s.TableCode))
            .DistinctBy(k => $"{k.TemplateCode}\u0001{k.SheetCode}\u0001{k.TableCode}".ToUpperInvariant())];
    }

    /// <summary>Колонки джерела, на які посилається опис: відповідності й відбір рядків.</summary>
    private static List<(string Name, string? ColumnCode)> Referenced(DatasetSourceSpec source)
    {
        var result = new List<(string, string?)>();
        foreach (var (columnCode, map) in source.Map ?? new Dictionary<string, DatasetMapSpec>())
        {
            // Колонка приєднання (дозвіл, реєстр, шапка) — не колонка таблиці шаблону: її історія версій не стосується.
            if (!string.IsNullOrWhiteSpace(map.Join))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(map.Column))
            {
                result.Add((map.Column, columnCode));
            }

            result.AddRange((map.Columns ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => (c, (string?)columnCode)));
        }

        result.AddRange((source.RowFilter ?? []).Where(f => !string.IsNullOrWhiteSpace(f.Column)).Select(f => (f.Column, (string?)null)));

        // Ключ приєднання з рядка джерела — колонка таблиці: її зникнення ламає приєднання.
        result.AddRange((source.Joins ?? [])
            .SelectMany(j => j.Keys ?? [])
            .Where(k => k.From is null && !string.IsNullOrWhiteSpace(k.Source))
            .Select(k => (k.Source, (string?)null)));
        return result;
    }

    /// <summary>Код колонки шаблону за іменем колонки вʼюхи: сам код або код без суфікса супутника.</summary>
    private static string? BaseCode(string name, List<TemplateTableVersion> versions)
    {
        if (name.StartsWith('_'))
        {
            return null;
        }

        foreach (var candidate in new[] { name, Trim(name, "_Id"), Trim(name, "_Text") })
        {
            if (candidate is not null && versions.Any(v => v.Columns.Any(c => Same(c.Code, candidate))))
            {
                return candidate;
            }
        }

        return null;

        static string? Trim(string value, string suffix)
            => value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && value.Length > suffix.Length ? value[..^suffix.Length] : null;
    }

    /// <summary>Чи має версія колонку — під цим кодом або під перейменованим.</summary>
    private static bool Has(TemplateTableVersion version, string code, IReadOnlyList<DatasetColumnRename> renames)
        => version.Columns.Any(c => Same(c.Code, code) || ReportDatasetAutoMapper.Linked(code, c.Code, renames));

    /// <summary>Whether a "month is a row" view gives the name from month columns of the version (at least one).</summary>
    private static bool HasMonthFamily(TemplateTableVersion version, string code)
        => version.Columns.Any(c => c.MonthFamily is { } family && Same(family, code));

    /// <summary>Родина типу; <c>null</c> — тип значення з типу колонки не видно (формула, одиниця).</summary>
    private static string? Family(CellDataType type) => type switch
    {
        CellDataType.String => "text",
        CellDataType.Int or CellDataType.Decimal => "number",
        CellDataType.Bool => "bool",
        CellDataType.Date => "date",
        CellDataType.Lookup => "lookup",
        _ => null,
    };

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> Params(params (string Key, string Value)[] items)
        => items.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
}
