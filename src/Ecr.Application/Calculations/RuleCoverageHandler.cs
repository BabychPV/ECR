using System.Globalization;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations;

/// <summary>
/// Матриця покриття «рядки реальних даних × правила» (ФВ-13.4, ФВ-13.9).
/// </summary>
/// <remarks>
/// Осі — distinct-комбінації значень колонок, які згадують правила, по живих рядках
/// таблиць прив'язок методології за вікно періодів. Класифікація — та сама, що в
/// прогоні (<see cref="MethodologyRuleMatcher.Classify"/>). Назовні — значення колонок,
/// які згадують правила (зазвичай коди, але й числа, якщо правило ключує числову
/// колонку), і лічильники рядків/документів.
///
/// ⛔ Рядки — лише з проєктів, які користувач може читати (аудит S7): значення комірок
/// і лічильники — це дані проєкту, а <c>Calculation.View</c> — право на методологію.
/// </remarks>
public sealed class RuleCoverageHandler(
    IMethodologyDraftStore drafts,
    IMethodologyStore methodologies,
    ICalculationBindingStore bindings,
    IRuleCoverageReader reader,
    IClock clock,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IColumnPathMapper? columnMapper = null,
    IRowExclusion? rowExclusion = null)
{
    /// <summary>Право — як у симуляції: перегляд, не публікація.</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Стеля комбінацій у відповіді.</summary>
    public const int MaxCombinations = 5000;

    /// <summary>Будує матрицю.</summary>
    /// <param name="methodologyId">Методологія з адреси.</param>
    /// <param name="methodologyVersionId">Версія.</param>
    /// <param name="tableDefId">Лише одна з таблиць прив'язок; <c>null</c> — усі.</param>
    /// <param name="periodFrom">Нижня межа вікна; <c>null</c> — початок минулого року.</param>
    /// <param name="periodTo">Верхня межа; <c>null</c> — кінець поточного року.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<RuleCoverageDto> HandleAsync(
        int methodologyId,
        int methodologyVersionId,
        int? tableDefId,
        int? periodFrom,
        int? periodTo,
        CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await MethodologyVersionGuard
            .RequireOwnAsync(drafts, methodologyId, [methodologyVersionId], ct)
            .ConfigureAwait(false);

        // Дефолт — останній рік (B18/B19): минулий і поточний календарні роки.
        var year = clock.UtcNow.Year;
        var from = PeriodKey.Parse(periodFrom ?? ((year - 1) * 100) + 1).Value;
        var to = PeriodKey.Parse(periodTo ?? (year * 100) + 99).Value;
        if (from > to)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Вікно періодів порожнє: periodFrom {from} більший за periodTo {to}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.coverageWindow",
                    ["periodFrom"] = from.ToString(CultureInfo.InvariantCulture),
                    ["periodTo"] = to.ToString(CultureInfo.InvariantCulture),
                });
        }

        var rules = await methodologies.GetRulesAsync(methodologyVersionId, ct).ConfigureAwait(false);
        var compiled = MethodologyRuleMatcher.Compile(rules);

        // Колонки осі — union ключів предикатів. Нечисловий ключ ні з чим не збігається
        // (значення рядка ключуються ColumnDefId), тож осі не додає.
        var columns = compiled
            .SelectMany(r => r.Pairs ?? [])
            .Select(p => int.TryParse(p.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .Order()
            .ToList();

        var tables = (await bindings.ListAsync(methodologyId, ct).ConfigureAwait(false))
            .Where(b => b.IsActive && (tableDefId is null || b.TableDefId == tableDefId))
            .Select(b => b.TableDefId)
            .Distinct()
            .Order()
            .ToList();

        // ⛔ Аудит S7: `Calculation.View` — право на методологію, не на дані проєктів.
        // Рядки беруться лише з проєктів, які користувач може читати, — той самий
        // набір, що в переліку документів і пошуку (`ReadableProjects`, заборони
        // включно). Немає жодного гранта — порожня матриця (200), а не 403: так само
        // поводяться перелік документів, пошук і перелік зрізів звітності.
        var projects = ListDocumentsHandler.ReadableProjects(profile);
        // ⛔ D-425: фільтр активності рядків — той самий, що в прогоні (`MethodologyResolver`): рядок, який прогін
        // не рахує, не повинен виглядати «непокритим» тут. Відсіяне лишається у лічильнику `ExcludedRows`.
        // ✎ R3 F1: правило — ЛИШЕ через провайдер (IRowExclusion); матриця покриття — про правила відбору (MatchJson), тобто
        // legacy-версію: її правило — прапорець D-425, як і доти.
        Dictionary<int, RowExclusionRule>? activity = null;
        if (rowExclusion is not null)
        {
            activity = [];

            // ✎ R3 F2 (AC-10): версія шаблону таблиці — щоб правило несло дефолти статусу (B175), як у зрізі розрахунку.
            IReadOnlyDictionary<int, int> templateVersions = columnMapper is null || tables.Count == 0
                ? new Dictionary<int, int>()
                : await columnMapper.GetTemplateVersionsOfTablesAsync(tables, ct).ConfigureAwait(false);
            foreach (var table in tables)
            {
                var resolved = await rowExclusion
                    .ForVersionsAsync(
                        templateVersions.GetValueOrDefault(table), table,
                        [new RowExclusionVersion(methodologyVersionId, Engine: Domain.Enums.MethodologyEngine.Formulas)], ct)
                    .ConfigureAwait(false);
                activity[table] = resolved[methodologyVersionId];
            }
        }

        IReadOnlyList<RuleCoverageCombination> read = [];
        long excludedRows = 0;
        if (projects.Count > 0)
        {
            (read, excludedRows) = await ReadFilteredAsync(tables, columns, projects, from, to, activity, ct)
                .ConfigureAwait(false);
        }

        var combinations = read
            .Take(MaxCombinations)
            .Select(c => Classify(compiled, columns, c))
            .OrderBy(c => c.State)
            .ThenByDescending(c => c.Rows)
            .ToList();

        return new RuleCoverageDto(
            methodologyVersionId,
            from,
            to,
            tables,
            columns,
            [.. rules.Select(r => new RuleCoverageRuleDto(r.Code, r.Priority))],
            combinations,
            read.Count > MaxCombinations,
            excludedRows);
    }

    private static string KeyOf(RuleCoverageCombination combination)
        => string.Join(
            '\u0001',
            combination.Values.Select(v => v is null ? "\u0000" : MethodologyRuleMatcher.Text(v) ?? "\u0000"));

    /// <summary>
    /// Читає комбінації з урахуванням фільтра активності рядків (D-425): таблиці з колонкою статусу читаються
    /// окремо, зі статусом на осі; комбінації не-активного статусу відкидаються й потрапляють у лічильник.
    /// </summary>
    private async Task<(IReadOnlyList<RuleCoverageCombination> Read, long Excluded)> ReadFilteredAsync(
        List<int> tables,
        List<int> columns,
        IReadOnlyCollection<int> projects,
        int from,
        int to,
        Dictionary<int, RowExclusionRule>? activity,
        CancellationToken ct)
    {
        var filtered = activity is null ? [] : tables.Where(t => activity[t].HasActivity).ToList();
        if (filtered.Count == 0)
        {
            return (await ReadLocalizedAsync(tables, columns, projects, from, to, ct).ConfigureAwait(false), 0);
        }

        var merged = new Dictionary<string, RuleCoverageCombination>(StringComparer.Ordinal);

        void Merge(RuleCoverageCombination combination)
        {
            var key = KeyOf(combination);
            merged[key] = merged.TryGetValue(key, out var seen)
                ? new RuleCoverageCombination(seen.Values, seen.Rows + combination.Rows, seen.Documents + combination.Documents)
                : combination;
        }

        var plain = tables.Except(filtered).ToList();
        if (plain.Count > 0)
        {
            foreach (var combination in await ReadLocalizedAsync(plain, columns, projects, from, to, ct).ConfigureAwait(false))
            {
                Merge(combination);
            }
        }

        long excluded = 0;
        foreach (var table in filtered)
        {
            var rule = activity![table];
            var statusColumns = rule.ColumnIds;
            var local = columns;
            if (columnMapper is not null && columns.Count > 0)
            {
                var versions = await columnMapper.GetTemplateVersionsOfTablesAsync([table], ct).ConfigureAwait(false);
                if (versions.TryGetValue(table, out var version))
                {
                    var map = await columnMapper.MapToVersionAsync(columns, version, ct).ConfigureAwait(false);
                    local = [.. columns.Select(id => map.TryGetValue(id, out var l) ? l : 0)];
                }
            }

            // ✎ R3 F2 (AC-10): правило з дефолтами — комбінації несуть «запис є» статусу і ключ рядка з власним дефолтом.
            var withDefaults = rule.HasDefaults;
            var part = withDefaults
                ? await reader
                    .ReadAsync([table], [.. local, .. statusColumns], projects, from, to, MaxCombinations, local.Count, rule.DefaultedRowKeys, ct)
                    .ConfigureAwait(false)
                : await reader
                    .ReadAsync([table], [.. local, .. statusColumns], projects, from, to, MaxCombinations, ct)
                    .ConfigureAwait(false);

            foreach (var combination in part)
            {
                var statuses = combination.Values
                    .Skip(columns.Count)
                    .Select(v => v is null ? null : MethodologyRuleMatcher.Text(v))
                    .ToList();

                var statusOf = statusColumns.Select((column, index) => (column, index)).ToDictionary(p => p.column, p => statuses[p.index]);
                var storedOf = statusColumns.Select((column, index) => (column, index))
                    .ToDictionary(p => p.column, p => combination.Stored is { } s && p.index < s.Count && s[p.index]);
                var outcome = withDefaults && combination.Stored is not null
                    ? rule.Classify(column => statusOf.GetValueOrDefault(column), combination.RowKey ?? string.Empty, column => storedOf.GetValueOrDefault(column))
                    : rule.Classify(column => statusOf.GetValueOrDefault(column));
                if (RowExclusionRule.IsExcluded(outcome))
                {
                    excluded += combination.Rows;
                    continue;
                }

                Merge(new RuleCoverageCombination([.. combination.Values.Take(columns.Count)], combination.Rows, combination.Documents));
            }
        }

        return ([.. merged.Values.OrderByDescending(m => m.Rows)], excluded);
    }

    /// <summary>
    /// Читає комбінації значень, звертаючись до колонок КОЖНОЇ версії шаблону за її локальними Id (C1).
    /// </summary>
    /// <remarks>
    /// ⛔ Правила ключуються Id колонок версії-джерела, а таблиці прив'язок можуть бути з різних версій шаблону
    /// (клон). Вісь матриці лишається в Id правил (так працює <see cref="Classify"/>), а читаються комірки колонок,
    /// що відповідають їм за шляхом у версії таблиці. Колонка без відповідника читається як Id <c>0</c> — порожнє
    /// значення, тож рядок не покритий правилом, що її згадує (явний «пропуск», а не збіг навмання). Документ
    /// належить одній версії, тож лічильники документів різних версій можна просто додати.
    /// </remarks>
    private async Task<IReadOnlyList<RuleCoverageCombination>> ReadLocalizedAsync(
        List<int> tables, List<int> columns, IReadOnlyCollection<int> projects, int from, int to, CancellationToken ct)
    {
        if (columnMapper is null || tables.Count == 0 || columns.Count == 0)
        {
            return await reader.ReadAsync(tables, columns, projects, from, to, MaxCombinations, ct).ConfigureAwait(false);
        }

        var versions = await columnMapper.GetTemplateVersionsOfTablesAsync(tables, ct).ConfigureAwait(false);
        var groups = tables.GroupBy(t => versions.TryGetValue(t, out var v) ? v : 0).ToList();

        var merged = new Dictionary<string, (IReadOnlyList<CellValueData?> Values, long Rows, int Documents)>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var map = group.Key == 0
                ? new Dictionary<int, int>()
                : await columnMapper.MapToVersionAsync(columns, group.Key, ct).ConfigureAwait(false);
            var local = columns.Select(id => map.TryGetValue(id, out var l) ? l : 0).ToList();

            var part = await reader.ReadAsync([.. group], local, projects, from, to, MaxCombinations, ct)
                .ConfigureAwait(false);
            if (groups.Count == 1)
            {
                return part;
            }

            foreach (var combination in part)
            {
                var key = string.Join(
                    '\u0001',
                    combination.Values.Select(v => v is null ? "\u0000" : MethodologyRuleMatcher.Text(v) ?? "\u0000"));
                merged[key] = merged.TryGetValue(key, out var seen)
                    ? (seen.Values, seen.Rows + combination.Rows, seen.Documents + combination.Documents)
                    : (combination.Values, combination.Rows, combination.Documents);
            }
        }

        return [.. merged.Values
            .OrderByDescending(m => m.Rows)
            .Select(m => new RuleCoverageCombination(m.Values, m.Rows, m.Documents))];
    }

    private static RuleCoverageCombinationDto Classify(
        IReadOnlyList<CompiledMethodologyRule> rules, List<int> columns, RuleCoverageCombination combination)
    {
        var texts = combination.Values.Select(v => v is null ? null : MethodologyRuleMatcher.Text(v)).ToList();
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < columns.Count; i++)
        {
            if (texts[i] is not null)
            {
                values[columns[i].ToString(CultureInfo.InvariantCulture)] = texts[i];
            }
        }

        var result = MethodologyRuleMatcher.Classify(rules, values);
        var state = result.Winner is null ? RuleCoverageState.Gap
            : result.IsTie ? RuleCoverageState.Conflict
            : RuleCoverageState.Covered;

        return new RuleCoverageCombinationDto(
            texts,
            state,
            result.Winner?.Code,
            [.. result.Matches.Select(m => m.Code)],
            combination.Rows,
            combination.Documents);
    }
}
