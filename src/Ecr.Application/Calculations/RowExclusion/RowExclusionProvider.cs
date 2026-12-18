// src/Ecr.Application/Calculations/RowExclusion/RowExclusionProvider.cs
using System.Collections.Concurrent;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.RowExclusion;

/// <summary>
/// ✎ R3 F1: реалізація <see cref="IRowExclusion"/> — одне місце, де вирішується «рядок не рахується»: версія-скрипт —
/// речення скрипта (<see cref="ScriptRowActivity"/>, та сама функція, що в прогоні), legacy-версія — прапорець
/// <c>Methodology.RowActivityFilter</c> (D-425) через <see cref="IRowActivityFilterSource"/>.
/// </summary>
/// <remarks>
/// <para>
/// Правило — раз на (версія шаблону, таблиця, версія методології) на час області (scoped); розбір тексту скрипта — раз на
/// (версія, хеш тексту) на процес. Коди таблиці й колонок — зі знімка версії шаблону (<see cref="IMetadataCache"/>), Id записів
/// <c>entry()</c> — через <see cref="IRegistryStore"/> без урахування регістру кодів (як <c>ScriptRuntime.EntryKey</c>).
/// </para>
/// <para>
/// ⚠ Версія-скрипт без тексту, без речень для цієї таблиці або без знімка/довідників — <see cref="RowExclusionRule.None"/>
/// (рядок рахується), як і відсутній <c>active when</c> (<c>Match.cs</c>: «нікого не виключає»).
/// </para>
/// </remarks>
/// <param name="methodologies">Сховище методологій (текст і рушій версії).</param>
/// <param name="legacy">Прапорці D-425 legacy-версій; <c>null</c> — фільтра немає.</param>
/// <param name="metadata">Знімки версій шаблону; <c>null</c> — скрипти не перевіряються (лише тести без шаблону).</param>
/// <param name="registries">Записи довідників для <c>entry()</c>.</param>
/// <param name="templates">Коди шаблонів (речення <c>rows from Шаблон.Таблиця</c>).</param>
public sealed class RowExclusionProvider(
    IMethodologyStore methodologies,
    IRowActivityFilterSource? legacy = null,
    IMetadataCache? metadata = null,
    IRegistryStore? registries = null,
    IScriptRuntimeStore? templates = null) : IRowExclusion
{
    private const int MaxParsedScripts = 4096;

    private static readonly ConcurrentDictionary<(int VersionId, string Hash), IReadOnlyList<RowsClause>> Parsed = new();

    private readonly ConcurrentDictionary<(int TemplateVersionId, int TableDefId, int VersionId), RowExclusionRule> _rules = new();
    private readonly ConcurrentDictionary<int, MethodologyScript?> _scripts = new();
    private readonly ConcurrentDictionary<string, string?> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Recalculation.ColumnDefaultSet> _defaults = new();

    /// <summary>
    /// ✎ R3 F1 (Q1): дефолти колонок/рядків версії шаблону (C-5, B175) — ті самі, що читання зрізу розрахунку підставляє в
    /// незаписані комірки; споживачі без дефолтів у значеннях класифікують через <c>Classify(valueOf, rowKey, isStored)</c>.
    /// </summary>
    private async Task<Recalculation.ColumnDefaultSet> DefaultsAsync(int templateVersionId, CancellationToken ct)
    {
        if (templateVersionId <= 0 || metadata is null || registries is null)
        {
            return Recalculation.ColumnDefaultSet.Empty;
        }

        if (_defaults.TryGetValue(templateVersionId, out var known))
        {
            return known;
        }

        var set = await new Recalculation.ColumnDefaultValues(metadata, registries).ForVersionAsync(templateVersionId, ct).ConfigureAwait(false);
        _defaults[templateVersionId] = set;
        return set;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, RowExclusionRule>> ForVersionsAsync(
        int templateVersionId, int tableDefId, IReadOnlyCollection<RowExclusionVersion> versions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(versions);

        var result = new Dictionary<int, RowExclusionRule>();
        var legacyVersions = new List<RowExclusionVersion>();
        Recalculation.ColumnDefaultSet? defaults = null;

        // ✎ R3 F2 (AC-14): тексти скриптів невідомих версій — ОДНИМ зверненням (доти — по одному на версію на кожен PATCH).
        var unknown = versions
            .Where(v => v.Engine != MethodologyEngine.Formulas
                        && !_rules.ContainsKey((templateVersionId, tableDefId, v.MethodologyVersionId))
                        && !_scripts.ContainsKey(v.MethodologyVersionId))
            .Select(v => v.MethodologyVersionId)
            .Distinct()
            .ToList();
        if (unknown.Count > 1)
        {
            // Знайдені — у пам'ять; версії без тексту в пакетній відповіді дочитуються поштучно (як доти) — пакет лише прискорює.
            var loaded = await methodologies.GetScriptsAsync(unknown, ct).ConfigureAwait(false);
            foreach (var (id, script) in loaded ?? new Dictionary<int, MethodologyScript>())
            {
                _scripts[id] = script;
            }
        }

        foreach (var version in versions.DistinctBy(v => v.MethodologyVersionId))
        {
            var key = (templateVersionId, tableDefId, version.MethodologyVersionId);
            if (_rules.TryGetValue(key, out var known))
            {
                result[version.MethodologyVersionId] = known;
                continue;
            }

            if (version.Engine == MethodologyEngine.Formulas)
            {
                legacyVersions.Add(version);
                continue;
            }

            var script = await ScriptAsync(version.MethodologyVersionId, ct).ConfigureAwait(false);
            if (script is null || script.Engine != MethodologyEngine.Script)
            {
                if (version.Engine == MethodologyEngine.Script)
                {
                    result[version.MethodologyVersionId] = _rules.GetOrAdd(key, RowExclusionRule.None);
                }
                else
                {
                    legacyVersions.Add(version);
                }

                continue;
            }

            var rule = await ScriptRuleAsync(version.MethodologyVersionId, script, templateVersionId, tableDefId, ct)
                .ConfigureAwait(false);
            defaults ??= await DefaultsAsync(templateVersionId, ct).ConfigureAwait(false);
            result[version.MethodologyVersionId] = _rules.GetOrAdd(key, rule.WithDefaults(defaults, tableDefId));
        }

        if (legacyVersions.Count > 0)
        {
            defaults ??= await DefaultsAsync(templateVersionId, ct).ConfigureAwait(false);
            var tableRule = await TableRuleAsync(templateVersionId, tableDefId, ct).ConfigureAwait(false);
            await ContainerFilterRulesAsync(templateVersionId, tableDefId, legacyVersions, result, defaults, tableRule, ct).ConfigureAwait(false);
        }

        return result;
    }

    private readonly ConcurrentDictionary<(int TemplateVersionId, int TableDefId), TableRowExclusionRule?> _tableRules = new();

    /// <inheritdoc />
    public async Task<TableRowExclusionRule?> TableRuleAsync(int templateVersionId, int tableDefId, CancellationToken ct)
    {
        if (templateVersionId <= 0 || metadata is null)
        {
            return null;
        }

        if (_tableRules.TryGetValue((templateVersionId, tableDefId), out var known))
        {
            return known;
        }

        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var table = snapshot?.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == tableDefId);
        TableRowExclusionRule? rule = null;
        if (table?.RowExclusion is { } stored
            && table.Columns.FirstOrDefault(c => !c.IsDeleted
                                                 && string.Equals(c.Code, stored.StatusColumnCode, StringComparison.OrdinalIgnoreCase)) is { } column)
        {
            rule = new TableRowExclusionRule(stored, column.Id);
            rule.WithDefaults(await DefaultsAsync(templateVersionId, ct).ConfigureAwait(false), tableDefId);
        }

        return _tableRules.GetOrAdd((templateVersionId, tableDefId), rule);
    }

    // ✎ perf-missing-inputs-panel: прапорці D-425 (методологія, таблиця), прочитані наперед для кількох таблиць.
    private readonly ConcurrentDictionary<(int MethodologyId, int TableDefId), RowActivityFilterResolution?> _legacyFlags = new();

    /// <inheritdoc />
    /// <remarks>
    /// Три читання на запит, а не на таблицю: тексти скриптів невідомих версій — одним зверненням (<c>GetScriptsAsync</c>; версія
    /// без тексту — <c>null</c>, як і поштучно), записи <c>entry()</c> усіх речень <c>rows from</c> цих скриптів — пакетом на
    /// довідник, прапорці D-425 legacy-версій — одним зверненням на всі таблиці. Розв'язок прапорця несе колонки статусу ВСІХ
    /// запитаних таблиць; правило таблиці бере лише свої (<see cref="RowActivityFilterResolution.ColumnsOf"/>), тож воно те саме,
    /// що й поштучний виклик з однією таблицею.
    /// </remarks>
    public async Task PrefetchAsync(
        IReadOnlyCollection<RowExclusionVersion> versions, IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(versions);
        ArgumentNullException.ThrowIfNull(tableDefIds);
        if (versions.Count == 0 || tableDefIds.Count == 0)
        {
            return;
        }

        var unknown = versions
            .Where(v => v.Engine != MethodologyEngine.Formulas && !_scripts.ContainsKey(v.MethodologyVersionId))
            .Select(v => v.MethodologyVersionId)
            .Distinct()
            .ToList();
        if (unknown.Count > 0)
        {
            var loaded = await methodologies.GetScriptsAsync(unknown, ct).ConfigureAwait(false)
                         ?? new Dictionary<int, MethodologyScript>();
            foreach (var id in unknown)
            {
                _scripts[id] = loaded.GetValueOrDefault(id);
            }
        }

        if (metadata is not null)
        {
            var wanted = versions
                .Select(v => (v.MethodologyVersionId, Script: _scripts.GetValueOrDefault(v.MethodologyVersionId)))
                .Where(v => v.Script is { Engine: MethodologyEngine.Script })
                .SelectMany(v => ScriptRowActivity.EntriesOf(Parse(v.MethodologyVersionId, v.Script!)))
                .ToList();
            await ResolveEntriesAsync(wanted, ct).ConfigureAwait(false);
        }

        var legacyIds = versions
            .Where(v => v.MethodologyId > 0 && v.Engine == MethodologyEngine.Formulas)
            .Select(v => v.MethodologyId)
            .Distinct()
            .Where(m => tableDefIds.Any(t => !_legacyFlags.ContainsKey((m, t))))
            .ToList();
        if (legacy is null || legacyIds.Count == 0)
        {
            return;
        }

        var resolved = await legacy.ResolveForMethodologiesAsync(legacyIds, tableDefIds, ct).ConfigureAwait(false);
        foreach (var methodologyId in legacyIds)
        {
            var resolution = resolved.GetValueOrDefault(methodologyId);
            foreach (var tableDefId in tableDefIds)
            {
                _legacyFlags.TryAdd((methodologyId, tableDefId), resolution);
            }
        }
    }
    private async Task ContainerFilterRulesAsync(
        int templateVersionId, int tableDefId, List<RowExclusionVersion> versions, Dictionary<int, RowExclusionRule> result,
        Recalculation.ColumnDefaultSet defaults, TableRowExclusionRule? tableRule, CancellationToken ct)
    {
        // ✎ R3 F2 (AC-8): legacy-версія БЕЗ власного прапорця D-425 успадковує правило таблиці шаблону (дефолт); власний
        // прапорець — перевизначення методології. Версія-скрипт правила таблиці не успадковує (N1: відсутній `active when` =
        // «усі рядки», опубліковані версії не перетлумачуються).
        void Put(RowExclusionVersion version, RowActivityFilterResolution? resolution)
            => result[version.MethodologyVersionId] = _rules.GetOrAdd(
                (templateVersionId, tableDefId, version.MethodologyVersionId),
                resolution is null
                    ? (RowExclusionRule?)tableRule ?? RowExclusionRule.None
                    : new ContainerFilterRule(resolution, tableDefId).WithDefaults(defaults, tableDefId));

        if (legacy is null)
        {
            foreach (var version in versions)
            {
                Put(version, null);
            }

            return;
        }

        // Методологію знаємо — прапорці одним читанням (як доти в обов'язкових входах); ні — за версією (як доти в прогоні).
        // ✎ perf-missing-inputs-panel: наперед прочитані для кількох таблиць (PrefetchAsync) — з пам'яті області.
        var byMethodology = new List<RowExclusionVersion>();
        foreach (var version in versions.Where(v => v.MethodologyId > 0))
        {
            if (_legacyFlags.TryGetValue((version.MethodologyId, tableDefId), out var prefetched))
            {
                Put(version, prefetched);
            }
            else
            {
                byMethodology.Add(version);
            }
        }

        if (byMethodology.Count > 0)
        {
            var resolved = await legacy
                .ResolveForMethodologiesAsync([.. byMethodology.Select(v => v.MethodologyId).Distinct()], [tableDefId], ct)
                .ConfigureAwait(false);
            foreach (var version in byMethodology)
            {
                Put(version, resolved.GetValueOrDefault(version.MethodologyId));
            }
        }

        foreach (var version in versions.Where(v => v.MethodologyId <= 0))
        {
            Put(version, await legacy.ResolveForVersionAsync(version.MethodologyVersionId, [tableDefId], ct).ConfigureAwait(false));
        }
    }

    private async Task<MethodologyScript?> ScriptAsync(int versionId, CancellationToken ct)
    {
        if (_scripts.TryGetValue(versionId, out var known))
        {
            return known;
        }

        var script = await methodologies.GetScriptAsync(versionId, ct).ConfigureAwait(false);
        _scripts[versionId] = script;
        return script;
    }

    private async Task<RowExclusionRule> ScriptRuleAsync(
        int versionId, MethodologyScript script, int templateVersionId, int tableDefId, CancellationToken ct)
    {
        if (metadata is null)
        {
            return RowExclusionRule.None;
        }

        var rows = Parse(versionId, script);
        if (rows.Count == 0)
        {
            return RowExclusionRule.None;
        }

        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == tableDefId);
        if (table is null)
        {
            return RowExclusionRule.None;
        }

        string? templateCode = null;
        if (templates is not null && rows.Any(c => c.Tables.Any(t => t.TemplateCode is not null)))
        {
            var codes = await templates.GetTemplateCodesAsync([templateVersionId], ct).ConfigureAwait(false);
            templateCode = codes.GetValueOrDefault(templateVersionId);
        }

        var clauses = ScriptRowActivity.ClausesFor(rows, table.Code, templateCode);
        if (clauses.Count == 0)
        {
            return RowExclusionRule.None;
        }

        // ✎ R3 F2 (AC-14): записи entry() — пакетом на довідник (одне звернення за кодами), а не по два на кожен запис.
        var entries = new Dictionary<string, string?>(StringComparer.Ordinal);
        await ResolveEntriesAsync(ScriptRowActivity.EntriesOf(clauses), ct).ConfigureAwait(false);
        foreach (var entry in ScriptRowActivity.EntriesOf(clauses))
        {
            var key = EntryKey(entry.RegistryCode, entry.EntryCode);
            entries.TryAdd(key, _entries.GetValueOrDefault(key));
        }

        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.Columns.Where(c => !c.IsDeleted))
        {
            columns.TryAdd(column.Code, column.Id);
        }

        return new ScriptRowActivityRule(clauses, columns, entries);
    }

    private async Task ResolveEntriesAsync(IEnumerable<MatchValue.Entry> wanted, CancellationToken ct)
    {
        var missing = wanted
            .Where(e => !_entries.ContainsKey(EntryKey(e.RegistryCode, e.EntryCode)))
            .GroupBy(e => e.RegistryCode, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var registry in missing)
        {
            var codes = registry.Select(e => e.EntryCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (registries is not null
                && await DefinitionIdAsync(registries, registry.Key, ct).ConfigureAwait(false) is { } definitionId)
            {
                // Коди без урахування регістру (ScriptRuntime.EntryKey): точний збіг першим, інакше — без регістру.
                var exact = await registries.FindEntriesByCodesAsync(definitionId, codes, ct).ConfigureAwait(false) ?? [];
                foreach (var entry in exact)
                {
                    found.TryAdd(entry.Code.ToString(), entry.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                foreach (var code in codes.Where(c => !found.ContainsKey(c)))
                {
                    if (await registries.FindEntryByCodeAsync(definitionId, code, ct).ConfigureAwait(false) is { } one)
                    {
                        found[code] = one.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
            }

            foreach (var code in codes)
            {
                _entries[EntryKey(registry.Key, code)] = found.GetValueOrDefault(code);
            }
        }
    }

    /// <summary>Ключ запису без регістру — той самий, що <c>ScriptRuntime.EntryKey</c> (статуси «Running»/«RUNNING» — одне).</summary>
    internal static string EntryKey(string registryCode, string entryCode)
        => registryCode.ToUpperInvariant() + "\u0001" + entryCode.ToUpperInvariant();

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 6): Id опису довідника за кодом — у задачі перерахунку раз на код (кеш задачі), поза нею —
    /// як було, запитом.
    /// </summary>
    private static async Task<int?> DefinitionIdAsync(IRegistryStore registries, string code, CancellationToken ct)
    {
        async Task<int?> Load() => (await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false))?.Id;

        return CalculationJobCache.Current is { } job
            ? await job.GetOrAddAsync("rowExclusion|registryDef|" + code.ToUpperInvariant(), Load, ct).ConfigureAwait(false)
            : await Load().ConfigureAwait(false);
    }

    private static IReadOnlyList<RowsClause> Parse(int versionId, MethodologyScript script)
    {
        var hash = Convert.ToHexString(script.Hash ?? ScriptCompiler.Hash(script.Text));
        if (Parsed.TryGetValue((versionId, hash), out var known))
        {
            return known;
        }

        // ⚠ Семантичні діагностики (напр. імпорт без резолвера) скрипт не скасовують — речення rows будуються «як є».
        var compiled = ScriptCompiler.Compile(script.Text, new ScriptCompileOptions(script.NumericMode, script.IsLibrary)).Script;
        IReadOnlyList<RowsClause> rows = compiled?.Rows ?? [];
        if (Parsed.Count >= MaxParsedScripts)
        {
            Parsed.Clear();
        }

        Parsed[(versionId, hash)] = rows;
        return rows;
    }

    /// <summary>Правило версії-скрипта: речення таблиці над значеннями рядка за <c>ColumnDefId</c>.</summary>
    private sealed class ScriptRowActivityRule : RowExclusionRule
    {
        private readonly IReadOnlyList<RowsClause> _clauses;
        private readonly Dictionary<string, int> _columns;
        private readonly Dictionary<string, string?> _entries;

        public ScriptRowActivityRule(
            IReadOnlyList<RowsClause> clauses, Dictionary<string, int> columns, Dictionary<string, string?> entries)
        {
            _clauses = clauses;
            _columns = columns;
            _entries = entries;
            HasActivity = clauses.Any(c => c.Active is not null);
            ColumnIds = [.. clauses
                .SelectMany(c => ScriptRowActivity.ColumnsOf(c.Where).Concat(ScriptRowActivity.ColumnsOf(c.Active)))
                .Select(code => columns.TryGetValue(code, out var id) ? id : 0)
                .Where(id => id != 0)
                .Distinct()];
        }

        public override bool HasActivity { get; }

        public override IReadOnlyList<int> ColumnIds { get; }

        public override RowExclusionOutcome Classify(Func<int, string?> valueOf)
        {
            ArgumentNullException.ThrowIfNull(valueOf);
            return ClassifyCore(valueOf, null);
        }

        public override RowExclusionOutcome ClassifyRow(Func<int, string?> valueOf, string rowKey)
        {
            ArgumentNullException.ThrowIfNull(valueOf);
            return ClassifyCore(valueOf, rowKey);
        }

        protected override bool ExcludedByKeyCore(Func<int, string?> valueOf, string rowKey)
            => ScriptRowActivity.ExcludedByKey(
                _clauses,
                code => _columns.TryGetValue(code, out var id) ? valueOf(id) : null,
                (registry, entry) => _entries.GetValueOrDefault(EntryKey(registry, entry)),
                rowKey);

        private RowExclusionOutcome ClassifyCore(Func<int, string?> valueOf, string? rowKey)
            => ScriptRowActivity.Classify(
                _clauses,
                code => _columns.TryGetValue(code, out var id) ? valueOf(id) : null,
                (registry, entry) => _entries.GetValueOrDefault(EntryKey(registry, entry)),
                rowKey);
    }

    /// <summary>Правило legacy-версії: прапорець контейнера D-425, колонки статусу таблиці за довідником.</summary>
    private sealed class ContainerFilterRule(RowActivityFilterResolution resolution, int tableDefId) : RowExclusionRule
    {
        private readonly IReadOnlyList<int> _columns = resolution.ColumnsOf(tableDefId);

        public override bool HasActivity => _columns.Count > 0;

        public override bool IsInert => _columns.Count == 0;

        public override IReadOnlyList<int> ColumnIds => _columns;

        public override RowExclusionOutcome Classify(Func<int, string?> valueOf)
        {
            ArgumentNullException.ThrowIfNull(valueOf);
            if (_columns.Count == 0 || resolution.Admits(tableDefId, valueOf))
            {
                return RowExclusionOutcome.Included;
            }

            return _columns.Any(c => valueOf(c) is null)
                ? RowExclusionOutcome.ExcludedEmpty
                : RowExclusionOutcome.ExcludedInactive;
        }
    }
}
