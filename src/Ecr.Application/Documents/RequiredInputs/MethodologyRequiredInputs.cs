// src/Ecr.Application/Documents/RequiredInputs/MethodologyRequiredInputs.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.RequiredInputs;

/// <summary>
/// Обов'язкові входи методологій (<c>ECR-CALC-0437</c>): які методології таблиці чинні на дату й що вони вимагають від
/// рядка. ✎ D-577 (L6): ВИНЕСЕНО без змін семантики з <c>PatchCellsHandler</c> — тепер тим самим обчислювачем
/// користуються ворота запису (PATCH, книга), перелік «чого бракує» на таблицю при відкритті
/// (<c>GET …/required-inputs</c>) і подання (Q6).
/// </summary>
/// <param name="methodologies">Сховище методологій.</param>
/// <param name="columnMapper">C1: переклад Id колонок на версію документа; <c>null</c> — Id локальні.</param>
/// <param name="rowExclusion">
/// ✎ R3 F1: провайдер виключення рядків — той самий, що в прогоні (скрипт: <c>active when</c>; legacy: D-425); <c>null</c> —
/// рядки не виключаються.
/// </param>
public sealed class MethodologyRequiredInputs(
    IMethodologyStore methodologies, IColumnPathMapper? columnMapper, IRowExclusion? rowExclusion)
{
    /// <summary>
    /// ✎ Огляд M1: пам'ять відповідей сховища на час ОДНОГО звернення (подання аркуша, «Перевірити»): таблиці, прив'язані до тих
    /// самих методологій, не повторюють читань версій, правил, вимог, підписів і полів читання. <c>null</c> — без пам'яті (PATCH).
    /// </summary>
    public Dictionary<string, object>? Memo { get; init; }

    private async Task<T> MemoAsync<T>(
        string kind, IReadOnlyCollection<int> ids, Func<Task<T>> load, Func<T, HashSet<int>, T>? narrow = null)
        where T : class
    {
        if (Memo is null)
        {
            return await load().ConfigureAwait(false);
        }

        // ✎ Огляд M1: відповідь, наперед прочитана на ВСІ методології аркуша (PrefetchAsync), — підмножиною, без звернення.
        if (narrow is not null && Memo.TryGetValue(kind + ":*", out var wide) && wide is WideAnswer<T> all
            && ids.All(all.Ids.Contains))
        {
            return narrow(all.Value, [.. ids]);
        }

        var key = kind + ":" + string.Join(',', ids.Order());
        if (Memo.TryGetValue(key, out var known))
        {
            return (T)known;
        }

        var loaded = await load().ConfigureAwait(false);
        Memo[key] = loaded;
        return loaded;
    }

    private sealed record WideAnswer<T>(HashSet<int> Ids, T Value);

    private static IReadOnlyList<MethodologyVersion> NarrowPublished(IReadOnlyList<MethodologyVersion> all, HashSet<int> ids)
        => [.. all.Where(v => ids.Contains(v.MethodologyId))];

    private static IReadOnlyList<MethodologyRule> NarrowRules(IReadOnlyList<MethodologyRule> all, HashSet<int> ids)
        => [.. all.Where(r => ids.Contains(r.MethodologyVersionId))];

    private static IReadOnlyList<MethodologyRequiredInput> NarrowInputs(IReadOnlyList<MethodologyRequiredInput> all, HashSet<int> ids)
        => [.. all.Where(r => ids.Contains(r.MethodologyVersionId))];

    private static IReadOnlyList<MethodologyReadFieldInfo> NarrowReads(IReadOnlyList<MethodologyReadFieldInfo> all, HashSet<int> ids)
        => [.. all.Where(r => ids.Contains(r.MethodologyVersionId))];

    private static IReadOnlyDictionary<int, MethodologyVersionLabel> NarrowLabels(
        IReadOnlyDictionary<int, MethodologyVersionLabel> all, HashSet<int> ids)
        => all.Where(p => ids.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);

    /// <summary>
    /// ✎ Огляд M1 (D-577, L6): наперед — ОДНИМ зверненням на вид даних для ВСІХ методологій аркуша (версії, правила, вимоги, поля
    /// читання, підписи), щоб подальші <see cref="ResolveAsync"/> кожної таблиці брали підмножину з пам'яті: подання аркуша з
    /// N таблицями й різними методологіями робить ті самі ~5 звернень, що й з однією (доти — 5 на таблицю під замком аркуша).
    /// </summary>
    /// <param name="methodologyIds">Методології всіх таблиць.</param>
    /// <param name="onDate">Дата вибору версії.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="templateVersionId">
    /// ✎ perf-missing-inputs-panel: версія шаблону таблиць — переклад колонок усіх правил і вимог (C1) одним зверненням; далі
    /// <see cref="ResolveAsync"/> кожної таблиці цієї версії бере підмножину з пам'яті. <c>null</c> — переклад по таблиці (як доти).
    /// </param>
    /// <param name="tableDefIds">
    /// ✎ perf-missing-inputs-panel: таблиці запиту — прапорці D-425 legacy-версій одним зверненням на всі таблиці
    /// і тексти скриптів, записи entry() (<see cref="IRowExclusion.PrefetchAsync"/>). <c>null</c> — по таблиці (як доти).
    /// </param>
    internal async Task PrefetchAsync(
        IReadOnlyCollection<int> methodologyIds, DateOnly onDate, CancellationToken ct,
        int? templateVersionId = null, IReadOnlyCollection<int>? tableDefIds = null)
    {
        if (Memo is null || methodologyIds.Count == 0)
        {
            return;
        }

        var published = await methodologies.GetPublishedVersionsOfAsync(methodologyIds, ct).ConfigureAwait(false);
        Memo["published:*"] = new WideAnswer<IReadOnlyList<MethodologyVersion>>([.. methodologyIds], published);

        var lookup = published.ToLookup(v => v.MethodologyId);
        List<int> versionIds = [.. methodologyIds.Select(id => Choose(lookup[id], onDate)).OfType<MethodologyVersion>().Select(v => v.Id).Distinct()];
        if (versionIds.Count == 0)
        {
            return;
        }

        var rules = await methodologies.GetRulesOfVersionsAsync(versionIds, ct).ConfigureAwait(false);
        Memo["rules:*"] = new WideAnswer<IReadOnlyList<MethodologyRule>>([.. versionIds], rules);
        var inputs = await methodologies.GetRequiredInputsOfVersionsAsync(versionIds, ct).ConfigureAwait(false);
        Memo["inputs:*"] = new WideAnswer<IReadOnlyList<MethodologyRequiredInput>>([.. versionIds], inputs);
        var reads = await methodologies.GetReadFieldsOfVersionsAsync(versionIds, ct).ConfigureAwait(false);
        Memo["reads:*"] = new WideAnswer<IReadOnlyList<MethodologyReadFieldInfo>>([.. versionIds], reads);
        var labels = await methodologies.GetVersionLabelsAsync(versionIds, ct).ConfigureAwait(false);
        Memo["labels:*"] = new WideAnswer<IReadOnlyDictionary<int, MethodologyVersionLabel>>([.. versionIds], labels);

        if (templateVersionId is { } target)
        {
            _sharedMapper = await PrefetchedColumnMapper
                .CreateAsync(
                    columnMapper,
                    target,
                    rules.SelectMany(r => MethodologyRuleMatcher.ColumnIds(r.MatchJson)).Concat(inputs.Select(i => i.ColumnDefId)),
                    ct)
                .ConfigureAwait(false);
            _sharedMapperVersion = target;
        }

        if (rowExclusion is not null && tableDefIds is { Count: > 0 })
        {
            var chosen = versionIds.ToHashSet();
            await rowExclusion
                .PrefetchAsync(
                    [.. published.Where(v => chosen.Contains(v.Id)).Select(v => new RowExclusionVersion(v.Id, v.MethodologyId, v.Engine))],
                    tableDefIds,
                    ct)
                .ConfigureAwait(false);
        }
    }

    // ✎ perf-missing-inputs-panel: переклад колонок, наперед прочитаний PrefetchAsync для версії шаблону _sharedMapperVersion.
    private IColumnPathMapper? _sharedMapper;
    private int _sharedMapperVersion;

    /// <summary>Переклад колонок для версії шаблону: наперед прочитаний (<see cref="PrefetchAsync"/>), якщо він для неї; інакше — справжній.</summary>
    private IColumnPathMapper? MapperFor(int templateVersionId)
        => _sharedMapper is not null && _sharedMapperVersion == templateVersionId ? _sharedMapper : columnMapper;

    /// <summary>Те саме правило вибору, що й <c>MethodologyResolver.ResolveVersionAsync</c>.</summary>
    private static MethodologyVersion? Choose(IEnumerable<MethodologyVersion> published, DateOnly onDate)
        => published
            .Where(v => v.EffectiveFrom is not null && v.EffectiveFrom <= onDate)
            .OrderByDescending(
                v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id),
                MethodologyVersionKey.Currency)
            .FirstOrDefault();

    /// <summary>
    /// Колонки для зіставлення правил (<c>MatchJson</c>) і перевірки вимог,
    /// разом — щоб прочитати їх ОДНИМ пакетним запитом на всі рядки батчу.
    /// </summary>
    internal static List<int> ColumnIds(IReadOnlyList<ApplicableMethodology> applicable)
        => applicable
            .SelectMany(a => a.RequiredInputs.Where(r => r.IsMapped).Select(r => r.ColumnDefId))
            .Concat(applicable.SelectMany(a => a.Rules.SelectMany(r => MethodologyRuleMatcher.ColumnIds(r.MatchJson))))
            .Concat(applicable.SelectMany(a => a.Exclusion?.ColumnIds ?? []))
            .Concat(applicable.SelectMany(a => a.RequiredInputs.SelectMany(r => r.Guard?.Table.ColumnIds ?? [])))
            .Distinct()
            .ToList();

    /// <summary>Вимоги методологій до ОДНОГО рядка — без звернень до бази.</summary>
    /// <param name="applicable">Чинні методології таблиці (<see cref="ResolveAsync"/>).</param>
    /// <param name="neededColumnIds">Колонки зіставлення й вимог (<see cref="ColumnIds"/>).</param>
    /// <param name="valueOf">Значення колонки рядка як текст; <c>null</c> — порожньо.</param>
    /// <param name="isFilled">Чи вимога заповнена (значення або дефолт колонки, C-5).</param>
    /// <param name="humanBatch">Блокує лише людині (F1-01); інтеграції — попередження.</param>
    /// <param name="rowKey">✎ R3 F1 (Q1): ключ рядка — для дефолтів статусу (B175) у правилі виключення; <c>null</c> — без дефолтів.</param>
    /// <param name="isStored">✎ R3 F1 (Q1): чи є запис комірки (явна порожнеча дефолту не має); <c>null</c> — без дефолтів.</param>
    /// <param name="ruleKeyInput">
    /// ✎ DOCUX (живий прохід 27.11): лише перелік таблиці (<see cref="RequiredInputsScanner"/>) для РОЗПОЧАТОГО рядка — чи колонка
    /// є полем вводу цієї таблиці. Задано — порожній ключ правил (<c>MatchJson</c>) рядка, з яким не збіглася ЖОДНА методологія
    /// таблиці, — попередження (<see cref="RequiredInputSeverity.Warn"/>, <see cref="RuleKeyWarnings"/>). <c>null</c> (ворота PATCH,
    /// подання поштучно) — як доти.
    /// </param>
    internal static RequiredInputCollector EvaluateRow(
        IReadOnlyList<ApplicableMethodology> applicable,
        IReadOnlyList<int> neededColumnIds,
        Func<int, string?> valueOf,
        Func<int, bool> isFilled,
        bool humanBatch,
        Func<int, bool>? ruleKeyInput = null,
        string? rowKey = null,
        Func<int, bool>? isStored = null)
    {
        // ✎ integ-ms-script-rules (людина: «максимально продуктивним»): значення колонок рядка — ліниво, лише ті, що справді
        // питають правила/статус (колонки умов гілок у пакетному читанні є, але рядок не платить за них, поки поля вистачає).
        ArgumentNullException.ThrowIfNull(neededColumnIds);
        var matchValues = new LazyRowValues(valueOf);

        // ✎ 25.11 (живий прохід, банер «2 required column(s)» із 10 рядками й повторами): вимоги рядка зводяться
        // ПО КОЛОНЦІ — одне повідомлення на (рядок, колонку) з переліком методологій, а не на кожну методологію;
        // повтор тієї самої методології (дві прив'язки, обидві гілки) — один код.
        var missing = new RequiredInputCollector();
        var anyMatched = false;
        Dictionary<Ecr.Scripting.BranchGuard.BoundBranchGuard, Ecr.Scripting.BranchGuard.BoundBranchGuard.RowGuards>? rowGuards = null;
        List<(ApplicableMethodology Applied, LocalizedRequiredInput Required)>? ruleKeys = null;

        foreach (var applied in applicable)
        {
            // ⛔ D-425 / ✎ R3 F1: рядок, який прогін відсіює (статус не активний або порожній), не має вимог: інакше
            // gate блокував би збереження через входи, які ніхто не прочитає. Рішення — ЛИШЕ провайдера (IRowExclusion): для
            // версії-скрипта це `active when` скрипта (як у розрахунку), а не прапорець контейнера.
            // ✎ Q1: незаписана комірка статусу отримує дефолт (B175, RUNNING) так само, як у зрізі розрахунку.
            string? StatusOf(int c) => matchValues.GetValueOrDefault(c.ToString(System.Globalization.CultureInfo.InvariantCulture));

            // ✎ R3 F2 (AC-12): рядок, який скрипт НЕ вибирає (`where` не збігся — NotMatched), прогін не рахує — вимог цієї
            // методології він теж не має (доти перевірялися лише неактивні).
            if (applied.Exclusion is { } exclusion && !ReferenceEquals(exclusion, RowExclusionRule.None)
                && (rowKey is not null && isStored is not null
                    ? exclusion.Classify(StatusOf, rowKey, isStored)
                    : rowKey is not null ? exclusion.ClassifyRow(StatusOf, rowKey) : exclusion.Classify(StatusOf)) is var outcome
                && (RowExclusionRule.IsExcluded(outcome) || outcome == RowExclusionOutcome.NotMatched))
            {
                // ✎ selector-required (P-1204-TYPE-EQUIPMENT-BLOCK): активний рядок, який скрипт не вибрав, бо ПОРОЖНЯ колонка
                // його `where`, заведена методологом як Block, — «Required» (перелік і подання; ворота PATCH — ні, проти дедлоку
                // поклітинного введення). Заповнене, але чуже значення — і далі NoMatchingRule (лише порожні).
                // Рядок, який методологія виключає ЯВНО умовою на row.key (ExcludedByKey), «Required» не дає — його не рахує ніхто.
                if (outcome == RowExclusionOutcome.NotMatched && ruleKeyInput is not null
                    && !(rowKey is not null && exclusion.ExcludedByKey(StatusOf, rowKey, isStored)))
                {
                    foreach (var required in SelectorBlockInputs(applied, exclusion, id => ruleKeyInput(id) && !isFilled(id)))
                    {
                        (ruleKeys ??= []).Add((applied, required));
                    }
                }

                continue;
            }

            // ✎ D-577 (perf, 174 тис. рядків): предикати розібрано раз на методологію (ParsedRules), не на рядок; семантика —
            // та сама, що MethodologyRuleMatcher.Matches (бите правило не збігається, порожнє — збігається з усім).
            var winner = applied.Rules
                .Where((rule, i) => applied.ParsedRules[i] is { } pairs
                                    && pairs.All(p => matchValues.TryGetValue(p.Key, out var actual)
                                                      && string.Equals(actual, p.Value, StringComparison.Ordinal)))
                .FirstOrDefault();

            if (winner is null && !applied.MatchesEveryRow)
            {
                // Варіант B (рішення людини 11.11): порожній обов'язковий вхід, що сам є КЛЮЧЕМ правил, — причина,
                // чому правило не збіглося; без цієї гілки його вимога не спрацьовувала ніколи.
                foreach (var required in MissingRuleKeyInputs(applied, matchValues))
                {
                    missing.Add(applied, required, humanBatch);
                }

                if (ruleKeyInput is not null)
                {
                    foreach (var required in RuleKeyWarnings(applied, matchValues, id => ruleKeyInput(id) && !isFilled(id)))
                    {
                        (ruleKeys ??= []).Add((applied, required));
                    }
                }

                continue;
            }

            anyMatched = true;

            // ✎ integ-missing-inputs-optional (P-1203): рядок БЕЗ місячних даних - усі місячні входи методології порожні - не має
            // вимог за місячними комірками (їх немає з жодного джерела), а порожній тип/атрибут лише нейтральна підказка (Info).
            var monthInputs = applied.RequiredInputs.Where(r => r.ByMonth && r.IsMapped && r.Severity != RequiredInputSeverity.Optional).ToList();
            var noActivity = monthInputs.Count > 0 && monthInputs.All(r => !isFilled(r.ColumnDefId));

            foreach (var required in applied.RequiredInputs)
            {
                // ⛔ C1: вимога посилається на колонку, якої немає в цій версії шаблону (шлях змінено/вилучено).
                // Тихо пропустити = тихо зняти вимогу; блокувати — назавжди заблокувати збереження через те, чого
                // користувач не може заповнити. Тому — явне ПОПЕРЕДЖЕННЯ без назви колонки й методології
                // (читач міг не мати права їх бачити); перенос проєкту на таку версію відмовляється заздалегідь.
                // ✎ D-578 (Q3): виняток методолога «Optional» — поле може бути порожнім.
                if (required.Severity == RequiredInputSeverity.Optional)
                {
                    continue;
                }

                if (!required.IsMapped)
                {
                    missing.Unmapped = true;
                    continue;
                }

                if (isFilled(required.ColumnDefId))
                {
                    continue;
                }

                if (noActivity)
                {
                    if (!required.ByMonth)
                    {
                        missing.AddInfo(applied, required);
                    }

                    continue;
                }

                // ✎ integ-ms-script-rules (людина: «блокувати лише тоді, коли гілка справді виконується для рядка, а інакше нічого
                // не вимагати»): поле лише з гілки — умова гілки над значеннями ЦЬОГО рядка (уже прочитаними, без звернень до бази;
                // кожна умова — раз на рядок і лише коли поля бракує). Гілка не виконується — нічого; умову не обчислити через
                // порожнє поле умови — вимога до НЬОГО (рушій прочитав би його й не порахував рядок); умову не розпізнано —
                // попередження.
                var effective = required;
                if (required.Guard is { } guard)
                {
                    rowGuards ??= new Dictionary<Ecr.Scripting.BranchGuard.BoundBranchGuard, Ecr.Scripting.BranchGuard.BoundBranchGuard.RowGuards>(
                        ReferenceEqualityComparer.Instance);
                    if (!rowGuards.TryGetValue(guard.Table, out var row))
                    {
                        rowGuards[guard.Table] = row = guard.Table.ForRow(isFilled, valueOf);
                    }

                    var verdict = row.Evaluate(guard.Paths);
                    if (verdict.Outcome == Ecr.Scripting.BranchGuardOutcome.Skipped)
                    {
                        continue;
                    }

                    if (verdict.Outcome == Ecr.Scripting.BranchGuardOutcome.ConditionMissing)
                    {
                        foreach (var column in verdict.MissingColumns)
                        {
                            missing.Add(applied, new LocalizedRequiredInput(column, column, true, required.Severity, null, Derived: true), humanBatch);
                        }

                        continue;
                    }

                    effective = verdict.Outcome == Ecr.Scripting.BranchGuardOutcome.Unrecognized
                        ? required with { Severity = RequiredInputSeverity.Warn, Guard = null }
                        : required;
                }

                missing.Add(applied, effective, humanBatch);
            }
        }

        // ✎ DOCUX: рядок не порахує ЖОДНА методологія таблиці — назвати порожні ключі правил (амбра, лічильник), а не лише
        // «no calculation rule» +1 у підсумку прогону. Рядок, який порахує інша методологія, — тиша (ключі цієї йому не потрібні).
        if (!anyMatched && ruleKeys is not null)
        {
            foreach (var (applied, required) in ruleKeys)
            {
                missing.Add(applied, required, humanBatch);
            }
        }

        return missing;
    }

    /// <summary>
    /// ✎ selector-required: заведені методологом Block-входи, що є колонками правила відбору рядків (<c>where</c>/<c>active when</c>
    /// скрипта) і порожні в рядку. Рівень — Block (блокує подання), збереження комірки не блокує (<c>Derived</c>).
    /// </summary>
    internal static IEnumerable<LocalizedRequiredInput> SelectorBlockInputs(
        ApplicableMethodology applied, RowExclusionRule exclusion, Func<int, bool> emptyInput)
        => applied.RequiredInputs
            .Where(r => r.IsMapped && !r.Derived && r.Severity == RequiredInputSeverity.Block
                        && exclusion.ColumnIds.Contains(r.ColumnDefId) && emptyInput(r.ColumnDefId))
            .Select(r => r with { Derived = true });

    /// <summary>
    /// ✎ DOCUX (живий прохід 27.11, «Type of fuel» спорожнили — рядок мовчки випав із розрахунку): порожні ключі правил
    /// методології, з якою рядок не збігся, — ПОПЕРЕДЖЕННЯ (D-578: блокує лише заведений чи виведений Block; тут вимога лише
    /// пояснює, чому рядок не рахується).
    /// </summary>
    /// <remarks>
    /// Те саме «рядок у межах методології», що в <see cref="MissingRuleKeyInputs"/> (1)–(2), але без умови «розпочато»: її
    /// перевіряє викликач (перелік таблиці — лише рядки з введеним значенням), а на запис попередження не впливає. Колонка — поле
    /// вводу цієї таблиці (<paramref name="ruleKeyInput"/>); виняток методолога <see cref="RequiredInputSeverity.Optional"/> —
    /// тиша. Підказка — заведеної вимоги на цю колонку, якщо є.
    /// </remarks>
    internal static IEnumerable<LocalizedRequiredInput> RuleKeyWarnings(
        ApplicableMethodology applied, IReadOnlyDictionary<string, string?> matchValues, Func<int, bool> ruleKeyInput)
    {
        var declared = new Dictionary<string, LocalizedRequiredInput>(StringComparer.Ordinal);
        foreach (var required in applied.RequiredInputs.Where(r => r.IsMapped))
        {
            declared.TryAdd(required.ColumnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture), required);
        }

        var reported = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < applied.Rules.Count; index++)
        {
            if (applied.Rules[index].UnmappedColumnIds.Count > 0
                || applied.ParsedRules[index] is not { Count: > 0 } pairs
                || pairs.Any(p => matchValues.GetValueOrDefault(p.Key) is { } actual && !string.Equals(actual, p.Value, StringComparison.Ordinal)))
            {
                continue;
            }

            foreach (var (key, _) in pairs)
            {
                if (matchValues.GetValueOrDefault(key) is not null
                    || !int.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var columnId)
                    || !ruleKeyInput(columnId)
                    || !reported.Add(key))
                {
                    continue;
                }

                var own = declared.GetValueOrDefault(key);
                if (own?.Severity == RequiredInputSeverity.Optional)
                {
                    continue;
                }

                yield return new LocalizedRequiredInput(
                    columnId, own?.SourceColumnDefId ?? columnId, IsMapped: true, RequiredInputSeverity.Warn, own?.HintL10n, Derived: true);
            }
        }
    }

    /// <summary>
    /// Обов'язкові входи-КЛЮЧІ правил, порожні в рядку, з яким жодне правило методології не збіглося (варіант B).
    /// </summary>
    /// <remarks>
    /// Рядок вважається в межах методології, якщо є правило, для якого одночасно:
    /// (1) кожен ЗАПОВНЕНИЙ ключ дорівнює очікуваному (розбіжність — рядок іншої методології/варіанта, тиша як і до
    /// фіксу); (2) бодай один ключ порожній і він зареєстрований як вимога — саме його й названо;
    /// (3) рядок «розпочато»: методологія має фільтр активності D-425 (рядок сюди дійшов, отже його пройшов), або
    /// заповнено бодай один ключ правила, що сам НЕ є вимогою (напр. статус). Умова (3) — проти дедлоку поклітинного
    /// введення: ключі-вимоги можна вводити в будь-якому порядку, поки рядок не віднесено до методології.
    /// Звичайні (не-ключові) вимоги без збігу правила не перевіряються — як і до фіксу. Правило з ключем без
    /// відповідника у версії документа (C1) пропускається: воно не збіжеться ніколи. Без звернень до бази: ключі
    /// правил уже в <c>neededColumnIds</c> (пакетне читання базового стану).
    /// </remarks>
    internal static IEnumerable<LocalizedRequiredInput> MissingRuleKeyInputs(
        ApplicableMethodology applied, IReadOnlyDictionary<string, string?> matchValues)
    {
        var requiredByKey = new Dictionary<string, LocalizedRequiredInput>(StringComparer.Ordinal);
        foreach (var required in applied.RequiredInputs.Where(r => r.IsMapped && r.Severity != RequiredInputSeverity.Optional))
        {
            requiredByKey.TryAdd(
                required.ColumnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture), required);
        }

        var reported = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < applied.Rules.Count; index++)
        {
            var rule = applied.Rules[index];
            if (rule.UnmappedColumnIds.Count > 0
                || applied.ParsedRules[index] is not { Count: > 0 } pairs)
            {
                continue;
            }

            var missing = new List<string>();
            var started = applied.Exclusion is { HasActivity: true };
            var mismatch = false;
            foreach (var (key, expected) in pairs)
            {
                var actual = matchValues.GetValueOrDefault(key);
                if (actual is null)
                {
                    missing.Add(key);
                }
                else if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    mismatch = true;
                    break;
                }
                else if (!requiredByKey.ContainsKey(key))
                {
                    started = true;
                }
            }

            if (mismatch || !started)
            {
                continue;
            }

            foreach (var key in missing)
            {
                if (requiredByKey.TryGetValue(key, out var required) && reported.Add(key))
                {
                    yield return required;
                }
            }
        }
    }

    /// <summary>
    /// Те саме для кількох методологій — пакетом: версії, правила, вимоги й коди читаються ОДНИМ зверненням на
    /// вид даних (≤ 4 на будь-яке число методологій), а не 3-5 на кожну.
    /// </summary>
    /// <remarks>
    /// ⛔ Семантика поштучного шляху не змінюється: вибір версії той самий, методологія без чинної версії, без
    /// активних правил або без вимог пропускається; порядок результату — порядок <paramref name="methodologyIds"/>.
    /// Кешу тут немає навмисно: gate запису читає методологію на кожен запис
    /// (<c>MethodologyRequiredColumnsCache</c>, зауваження «стеля несвіжості»).
    /// </remarks>
    internal async Task<List<ApplicableMethodology>> ResolveAsync(
        IReadOnlyList<int> methodologyIds, DateOnly onDate, int templateVersionId, int tableDefId, CancellationToken ct,
        TableDef? derivedFor = null,
        IReadOnlySet<int>? tableColumns = null,
        IReadOnlyCollection<int>? derivedMonths = null,
        TemplateVersionSnapshot? snapshot = null)
    {
        // ✎ Рішення координатора 27.11: вимога (заведена чи виведена), чия колонка — НЕ в цій таблиці (методологія прив'язана
        // до кількох таблиць шаблону, у кожної своя колонка), для цієї таблиці пропускається, а не «порожня» в кожному рядку.
        var ownColumns = tableColumns ?? derivedFor?.Columns.Select(c => c.Id).ToHashSet();
        var result = new List<ApplicableMethodology>();
        if (methodologyIds.Count == 0)
        {
            return result;
        }

        var published = (await MemoAsync("published", methodologyIds, () => methodologies.GetPublishedVersionsOfAsync(methodologyIds, ct), NarrowPublished).ConfigureAwait(false))
            .ToLookup(v => v.MethodologyId);

        var chosen = new List<(int MethodologyId, MethodologyVersion Version)>();
        foreach (var methodologyId in methodologyIds)
        {
            // ⚠ Те саме правило вибору, що й `MethodologyResolver.ResolveVersionAsync`
            // (пізніша `EffectiveFrom` → старша версія → більший Id) — той самий
            // компаратор домену, не друга копія.
            var version = Choose(published[methodologyId], onDate);

            if (version is not null)
            {
                chosen.Add((methodologyId, version));
            }
        }

        if (chosen.Count == 0)
        {
            return result;
        }

        var versionIds = chosen.Select(c => c.Version.Id).Distinct().ToList();
        var rulesByVersion = (await MemoAsync("rules", versionIds, () => methodologies.GetRulesOfVersionsAsync(versionIds, ct), NarrowRules).ConfigureAwait(false))
            .ToLookup(r => r.MethodologyVersionId);

        // Версія без активних правил не перевіряє нічого — вимоги для неї не питаються (як і поштучно).
        // ✎ P-1124-1 (UI-прохід редактора скрипта, 24.11): ВЕРСІЯ-СКРИПТ правил відбору не має — рядки вибирає сам
        // скрипт (`rows from …`), і прив'язана таблиця вся в її межах. Без цього винятку вимога, заведена у вкладці
        // «Required columns» нової версії-скрипта, не блокувала й не попереджала НІКОЛИ (gate тихо пропускав рядок).
        var scriptWithoutRules = chosen
            .Where(c => c.Version.Engine == MethodologyEngine.Script && !rulesByVersion[c.Version.Id].Any())
            .Select(c => c.Version.Id)
            .ToHashSet();
        var withRules = versionIds.Where(id => rulesByVersion[id].Any() || scriptWithoutRules.Contains(id)).ToList();
        if (withRules.Count == 0)
        {
            return result;
        }

        var inputsByVersion = (await MemoAsync("inputs", withRules, () => methodologies.GetRequiredInputsOfVersionsAsync(withRules, ct), NarrowInputs).ConfigureAwait(false))
            .ToLookup(r => r.MethodologyVersionId);

        // ✎ D-578 (рішення людини 26.11): вимоги, ВИВЕДЕНІ з полів, які читає скрипт версії (лише коли викликач передав
        // таблицю: перелік при відкритті, «Перевірити», подання; ворота PATCH їх не мають — збереження комірки не блокується).
        var monthResolved = new HashSet<(int Version, int Column)>();
        var unconditional = new HashSet<(int Version, int Column)>();
        var guards = new Dictionary<(int Version, int Column), RequiredInputGuard>();
        var undetermined = new HashSet<(int Version, int Column)>();
        var derived = derivedFor is null
            ? new Dictionary<int, IReadOnlyList<int>>()
            : await DerivedColumnsAsync(withRules, derivedFor, ct, derivedMonths, snapshot, monthResolved, unconditional, guards, undetermined).ConfigureAwait(false);

        // ✎ integ-ms-script-rules: поле, чию ознаку/умову ще не дозаписано (до старту), — як доти: версія з правилами, ВИВЕДЕНИМИ з
        // умови скрипта, лише попереджає, мігрована з правилами людини — Block (не послаблюємо мовчки).
        var derivedRuleVersions = withRules
            .Where(id => rulesByVersion[id].Any() && rulesByVersion[id].All(r => r.IsDerived))
            .ToHashSet();

        var gated = withRules.Where(id => inputsByVersion[id].Any() || derived.ContainsKey(id)).ToHashSet();
        if (gated.Count == 0)
        {
            return result;
        }

        // Код методології — для тексту вимоги; раніше `FindByVersionAsync` (агрегат з усіма версіями, 2 звернення
        // на методологію, ще й у відстеженні контексту запису), тепер підпис версії одним зверненням.
        var labels = await MemoAsync("labels", gated, () => methodologies.GetVersionLabelsAsync([.. gated], ct), NarrowLabels).ConfigureAwait(false);

        // ⛔ C1: переклад Id колонок на версію шаблону документа — ОДНИМ зверненням на всі версії: переклад кожного Id
        // не залежить від сусідів у наборі (шлях аркуш/таблиця/колонка), тож підмножина спільної відповіді — рівно те,
        // що дав би окремий виклик.
        var mapper = await PrefetchedColumnMapper
            .CreateAsync(
                MapperFor(templateVersionId),
                templateVersionId,
                gated.SelectMany(id => rulesByVersion[id].SelectMany(r => MethodologyRuleMatcher.ColumnIds(r.MatchJson))
                    .Concat(inputsByVersion[id].Select(i => i.ColumnDefId))),
                ct)
            .ConfigureAwait(false);

        // ✎ R3 F1: правила виключення рядків — провайдером, одним викликом на всі версії, що дійшли до перевірки.
        var exclusions = rowExclusion is null
            ? null
            : await rowExclusion
                .ForVersionsAsync(
                    templateVersionId,
                    tableDefId,
                    [.. chosen.Where(c => gated.Contains(c.Version.Id))
                        .Select(c => new RowExclusionVersion(c.Version.Id, c.MethodologyId, c.Version.Engine))],
                    ct)
                .ConfigureAwait(false);

        foreach (var (methodologyId, version) in chosen)
        {
            if (!gated.Contains(version.Id))
            {
                continue;
            }

            // ⛔ C1: Id у правилах і вимогах — колонки тієї версії шаблону, де їх писали; переклад на колонки версії
            // ДОКУМЕНТА (за шляхом аркуш/таблиця/колонка) — до будь-якого зіставлення з комірками.
            var localized = await MethodologyKeyLocalizer
                .LocalizeAsync(
                    mapper, templateVersionId, [.. rulesByVersion[version.Id]], [.. inputsByVersion[version.Id]], ct)
                .ConfigureAwait(false);

            // ✎ D-578: виведені — лише колонки, яких немає в переліку методолога (його Block/Warn/Optional — виняток, Q3).
            var ownInputs = localized.RequiredInputs
                .Where(i => !i.IsMapped || ownColumns is null || ownColumns.Contains(i.ColumnDefId))
                .ToList();
            var declared = ownInputs.Where(i => i.IsMapped).Select(i => i.ColumnDefId).ToHashSet();
            IReadOnlyList<LocalizedRequiredInput> requiredInputs =
            [
                .. ownInputs,
                .. (derived.GetValueOrDefault(version.Id) ?? [])
                    .Where(c => !declared.Contains(c))
                    // ✎ Огляд H3: версія-скрипт БЕЗ правил відбору (MatchesEveryRow) — кожен рядок таблиці «в межах», а поле, яке
                    // скрипт читає лише в гілці (`if gas: row.GasFactor`), не потрібне рядкам, де гілка не виконується. Пер-рядкового
                    // обліку прочитаних полів немає (трасування вимкнене, D-565), а поле запису читання гілки не знає — тож для таких
                    // версій виведена вимога лише ПОПЕРЕДЖАЄ; Block — коли застосовність рядка задають правила.
                    // ✎ integ-ms-script-rules: поле на кожному шляху — як було; поле лише з гілки з умовою — той самий рівень, але для
                    // рядка, де гілка виконується (Guard, EvaluateRow); без умови (не розпізнано чи ще не дозаписано) — попередження.
                    .Select(c => new LocalizedRequiredInput(
                        c, c, true,
                        DerivedSeverity(
                            scriptWithoutRules.Contains(version.Id),
                            monthResolved.Contains((version.Id, c)),
                            !unconditional.Contains((version.Id, c)) && !guards.ContainsKey((version.Id, c))
                            && (!undetermined.Contains((version.Id, c)) || derivedRuleVersions.Contains(version.Id))),
                        null, Derived: true, ByMonth: monthResolved.Contains((version.Id, c)),
                        Guard: unconditional.Contains((version.Id, c)) ? null : guards.GetValueOrDefault((version.Id, c)))),
            ];

            result.Add(new ApplicableMethodology(
                labels.TryGetValue(version.Id, out var label)
                    ? label.MethodologyCode
                    : methodologyId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                localized.Rules,
                requiredInputs,
                exclusions?.GetValueOrDefault(version.Id),
                MatchesEveryRow: scriptWithoutRules.Contains(version.Id)));
        }

        return result;
    }

    /// <summary>
    /// Рівень ВИВЕДЕНОЇ вимоги (D-578) — одне місце: скрипт без правил відбору — Warn (огляд H3); ✎ P-1129-MONTHWARN (рішення
    /// людини 29.11): поле, знайдене через місячний розв'язувач річної розкладки (<c>&lt;основа&gt;_Mnn</c> / <c>cfg.MonthInputAlias</c>),
    /// — теж лише Warn (амбра «Fill in» + Issues, подання НЕ блокує); ✎ integ-ms-script-rules: поле, яке скрипт читає не на
    /// кожному шляху до виходу (гілка, <c>row.X?</c>; <c>ScriptRequiredReads</c>) або ще не визначене, — Warn; решта — Block.
    /// </summary>
    internal static RequiredInputSeverity DerivedSeverity(bool scriptWithoutRules, bool monthResolved, bool conditional = false)
        => scriptWithoutRules || monthResolved || conditional ? RequiredInputSeverity.Warn : RequiredInputSeverity.Block;

    /// <summary>
    /// ✎ D-578: колонки таблиці <paramref name="table"/>, які читає скрипт кожної версії (за кодом поля), — одним зверненням на
    /// всі версії. Версія без запису (скрипт не дозаписано), з маркером «читає будь-що» (<c>*</c> — скрипт не скомпілювався)
    /// чи без полів — без виведених вимог (лише перелік методолога). Поля за ІНШИЙ місяць і поля інших таблиць — поза межами
    /// (етап 2).
    /// </summary>
    /// <param name="versionIds">Версії методологій.</param>
    /// <param name="table">Таблиця версії шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="months">
    /// The months of the period (<see cref="MonthInputColumns.MonthsOf"/>), three for a quarter: a field of the script without a column of its own
    /// code stands for its column in each of them (<c>…_M10</c>, a link of <c>cfg.MonthInputAlias</c>), found as for the reasons of a missing input
    /// (<see cref="MonthInputColumns"/>); <c>null</c> - only the exact code.
    /// </param>
    /// <param name="snapshot">Знімок версії шаблону (псевдоніми місячних входів); <c>null</c> — лише правило суфікса.</param>
    /// <param name="monthResolved">✎ P-1129-MONTHWARN: сюди додаються (версія, колонка), знайдені ЛИШЕ через місячний розв'язувач (точне
    /// читання тієї самої колонки тією самою версією — не місячне).</param>
    /// <param name="unconditional">✎ integ-ms-script-rules: сюди додаються (версія, колонка), які скрипт читає на кожному шляху до виходу.</param>
    /// <param name="undetermined">✎ integ-ms-script-rules: сюди додаються поля, чию ознаку чи умову гілок ще не дозаписано.</param>
    /// <param name="guards">
    /// ✎ integ-ms-script-rules: сюди додаються умови гілок полів «лише в гілці» (таблиця умов версії прив'язується до колонок
    /// таблиці РАЗ на версію; розбір — кеш процесу за текстом). Нерозпізнане поле сюди не потрапляє.
    /// </param>
    internal async Task<Dictionary<int, IReadOnlyList<int>>> DerivedColumnsAsync(
        IReadOnlyCollection<int> versionIds, TableDef table, CancellationToken ct,
        IReadOnlyCollection<int>? months = null, TemplateVersionSnapshot? snapshot = null, ISet<(int Version, int Column)>? monthResolved = null,
        ISet<(int Version, int Column)>? unconditional = null,
        IDictionary<(int Version, int Column), RequiredInputGuard>? guards = null,
        ISet<(int Version, int Column)>? undetermined = null)
    {
        var result = new Dictionary<int, IReadOnlyList<int>>();
        if (versionIds.Count == 0)
        {
            return result;
        }

        // ✎ Огляд H3: лише ПОЛЯ ВВОДУ — обчислені (Calculated приходить накладенням результатів, не з комірок), формульні,
        // «лише для читання» й колонки з формулою шаблону не вимагаються: людина їх не заповнює, і рядок блокувався б назавжди.
        var formulaColumns = table.Formulas
            .Where(f => !f.IsDeleted && f.ColumnDefId is not null)
            .Select(f => f.ColumnDefId!.Value)
            .ToHashSet();
        var inputColumns = table.Columns
            .Where(c => !c.IsDeleted && !c.IsComputed && !c.IsReadOnly && !formulaColumns.Contains(c.Id))
            .GroupBy(c => c.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var ofPeriod = months ?? [];
        int? InMonth(string code, int month) => MonthInputColumns.Resolve(snapshot, table.Id, code, month, inputColumns)?.Id;

        // Month - the one the column was found for; null: the column has the code of the field.
        List<(int Id, int? Month)> ColumnsOf(string code)
            => inputColumns.TryGetValue(code, out var exact)
                ? [(exact.Id, null)]
                : [.. ofPeriod.Select(m => (Id: InMonth(code, m), Month: m)).Where(c => c.Id is not null).Select(c => (c.Id!.Value, (int?)c.Month))];
        foreach (var version in (await MemoAsync("reads", versionIds, () => methodologies.GetReadFieldsOfVersionsAsync(versionIds, ct), NarrowReads).ConfigureAwait(false))
                     .GroupBy(f => f.MethodologyVersionId))
        {
            if (version.Any(f => f.FieldCode == MethodologyReadField.AllFields))
            {
                continue;
            }

            var found = version
                .Where(f => f.FieldCode.Length > 0 && !f.OtherMonths)
                .SelectMany(f => ColumnsOf(f.FieldCode).Select(c => (Column: c, Required: f.IsConditional == false, f.Guard,
                    Undetermined: f.IsConditional is null || (f.IsConditional == true && f.Guard is null))))
                .ToList();
            foreach (var field in found.Where(f => f.Undetermined))
            {
                undetermined?.Add((version.Key, field.Column.Id));
            }

            if (guards is not null
                && Ecr.Scripting.BranchGuard.Parse(version.FirstOrDefault(f => f.FieldCode.Length == 0)?.Guard) is { } conditions)
            {
                // A condition is about one month. A column of a month goes by the conditions of its own month; one column of a longer period has no
                // such month, so a condition that reads month columns leaves it without a guard: it is asked for, and refuses nothing.
                var boundOf = new Dictionary<int, Ecr.Scripting.BranchGuard.BoundBranchGuard?>();
                Ecr.Scripting.BranchGuard.BoundBranchGuard? BoundIn(int? columnMonth)
                {
                    var month = columnMonth ?? (ofPeriod.Count == 1 ? ofPeriod.First() : 0);
                    if (boundOf.TryGetValue(month, out var known))
                    {
                        return known;
                    }

                    var differs = false;
                    var bound = conditions.Bind(code =>
                    {
                        var own = inputColumns.GetValueOrDefault(code);
                        differs |= month == 0 && own is null && ColumnsOf(code).Count > 0;
                        return (own?.Id ?? (month == 0 ? null : InMonth(code, month))) is { } id
                            ? (id, KindOf(table.Columns.FirstOrDefault(c => c.Id == id)))
                            : null;
                    });
                    return boundOf[month] = differs ? null : bound;
                }

                foreach (var field in found.Where(f => !f.Required && f.Guard is not null))
                {
                    if (Ecr.Scripting.BranchGuard.ParsePaths(field.Guard) is { } paths && BoundIn(field.Column.Month) is { } bound)
                    {
                        guards[(version.Key, field.Column.Id)] = new RequiredInputGuard(bound, paths);
                    }
                }
            }

            // ✎ integ-ms-script-rules: поле, обов'язкове на КОЖНОМУ шляху до виходу (ScriptRequiredReads, IsConditional = false), —
            // кандидат на Block; null (до дозапису) і «лише в гілці» — попередження.
            foreach (var required in found.Where(f => f.Required))
            {
                unconditional?.Add((version.Key, required.Column.Id));
            }
            var columns = found.Select(f => f.Column.Id).Distinct().Order().ToList();
            var exactIds = found.Where(f => f.Column.Month is null).Select(f => f.Column.Id).ToHashSet();
            foreach (var byMonth in found.Where(f => f.Column.Month is not null && !exactIds.Contains(f.Column.Id)))
            {
                monthResolved?.Add((version.Key, byMonth.Column.Id));
            }
            if (columns.Count > 0)
            {
                result[version.Key] = columns;
            }
        }

        return result;
    }


    /// <summary>
    /// ✎ integ-ms-script-rules: значення колонок рядка за ключем-Id (текст) — обчислюються при першому запиті й запам'ятовуються
    /// на рядок; ключ не число — колонки немає (як у словнику колонок зіставлення).
    /// </summary>
    private sealed class LazyRowValues(Func<int, string?> valueOf) : IReadOnlyDictionary<string, string?>
    {
        private Dictionary<string, string?>? seen;

        public int Count => seen?.Count ?? 0;

        public IEnumerable<string> Keys => seen?.Keys ?? Enumerable.Empty<string>();

        public IEnumerable<string?> Values => seen?.Values ?? Enumerable.Empty<string?>();

        public string? this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);

        public bool ContainsKey(string key) => TryGetValue(key, out _);

        public bool TryGetValue(string key, out string? value)
        {
            if (seen is not null && seen.TryGetValue(key, out value))
            {
                return true;
            }

            if (!int.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var columnId))
            {
                value = null;
                return false;
            }

            value = valueOf(columnId);
            (seen ??= new Dictionary<string, string?>(StringComparer.Ordinal))[key] = value;
            return true;
        }

        public IEnumerator<KeyValuePair<string, string?>> GetEnumerator()
            => (seen ?? []).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>✎ integ-ms-script-rules: як рантайм скрипта подає значення колонки (для умов гілок).</summary>
    private static Ecr.Scripting.GuardColumnKind KindOf(ColumnDef? column)
        => column is not null
            ? column.DataType switch
            {
                CellDataType.Int or CellDataType.Decimal => Ecr.Scripting.GuardColumnKind.Number,
                CellDataType.String => Ecr.Scripting.GuardColumnKind.Text,
                CellDataType.Lookup => Ecr.Scripting.GuardColumnKind.Registry,
                CellDataType.Bool => Ecr.Scripting.GuardColumnKind.Bool,
                _ => Ecr.Scripting.GuardColumnKind.Other,
            }
            : Ecr.Scripting.GuardColumnKind.Other;

    /// <summary>Значення комірки як текст — та сама умова «заповнено», що й у зіставленні правил.</summary>
    /// <remarks>
    /// ⛔ Обробляються ВСІ шість полів <c>CellValueData</c>, як і в
    /// <c>Describe()</c> (аудит 2026-09-16, §3.1). Бракувало
    /// <c>ValueDate</c>/<c>ValueUnitId</c>, і це давало два тихі дефекти
    /// одночасно. Перший: методологія позначає Date-колонку як
    /// <c>RequiredInput</c>/Block — <c>valueOf()</c> завжди бачив <c>null</c>,
    /// тож рядок БЛОКУВАВСЯ НАЗАВЖДИ (`ECR-CALC-0437` на кожній спробі), навіть
    /// коли комірка заповнена. Другий, дзеркальний: <c>MethodologyRule.MatchJson</c>
    /// визначає гілку за Date/Unit-колонкою — <c>matchValues</c> для неї завжди
    /// <c>null</c>, і правило обов'язковості тихо НЕ спрацьовувало ніколи.
    /// </remarks>
    internal static string? Text(CellValueData value)
        => value.ValueString
           ?? value.ValueNumeric?.ToString(System.Globalization.CultureInfo.InvariantCulture)
           ?? value.ValueRegistryEntryId?.ToString(System.Globalization.CultureInfo.InvariantCulture)
           ?? value.ValueBool?.ToString()
           ?? value.ValueDate?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
           ?? value.ValueUnitId?.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// ✎ 25.11: незаповнені обов'язкові входи ОДНОГО рядка, зведені по колонці (порядок — перша поява).
/// </summary>
/// <remarks>
/// Текст — мовою читача (<c>validation.methodology.requiredInput*</c>, <see cref="Validation.ValidationMessageTemplates"/>):
/// до фіксу він був українським літералом із кодом колонки за будь-якої мови інтерфейсу, а власна підказка
/// методології бралась лише англійською. Колонка — заголовком мовою читача, як у зрізі
/// (<c>GetTableSliceHandler</c>: <c>HeaderL10n.Get(language) ?? Code</c>).
/// </remarks>
internal sealed class RequiredInputCollector
{
    private readonly List<(LocalizedRequiredInput Required, List<string> Codes, bool Error, bool SaveBlocks)> columns = [];

    /// <summary>Вимога з колонкою поза версією шаблону (C1) — одне попередження на рядок.</summary>
    public bool Unmapped { get; set; }

    /// <summary>
    /// ✎ R3 F2 (AC-6): колонка статусу правила таблиці порожня в рядку з даними — Error подання (людині), без блоку збереження.
    /// </summary>
    public (int ColumnDefId, bool Error)? StatusMissing { get; set; }

    public void Add(ApplicableMethodology applied, LocalizedRequiredInput required, bool humanBatch)
    {
        // ✎ D-578: Block (і заведений, і виведений) — помилка (блокує подання); збереження комірки блокує лише ЗАВЕДЕНИЙ Block.
        var error = required.Severity == RequiredInputSeverity.Block && humanBatch;
        var saveBlocks = error && !required.Derived;
        var index = columns.FindIndex(c => c.Required.ColumnDefId == required.ColumnDefId);
        if (index < 0)
        {
            columns.Add((required, [applied.MethodologyCode], error, saveBlocks));
            return;
        }

        var entry = columns[index];
        if (!entry.Codes.Contains(applied.MethodologyCode, StringComparer.Ordinal))
        {
            entry.Codes.Add(applied.MethodologyCode);
        }

        // Будь-яка методологія з Block блокує колонку; підказка — першої, що її має.
        columns[index] = (entry.Required.HintL10n is null && required.HintL10n is not null ? required : entry.Required,
            entry.Codes, entry.Error || error, entry.SaveBlocks || saveBlocks);
    }

    private readonly List<(LocalizedRequiredInput Required, string Code)> infos = [];

    /// <summary>✎ integ-missing-inputs-optional: нейтральна підказка (Info) - порожній тип/атрибут у рядку без місячних даних; не блокує й не рахується.</summary>
    public void AddInfo(ApplicableMethodology applied, LocalizedRequiredInput required)
    {
        if (!infos.Any(i => i.Required.ColumnDefId == required.ColumnDefId))
        {
            infos.Add((required, applied.MethodologyCode));
        }
    }

    public IEnumerable<Validation.ValidationMessage> Messages(
        int tableDefId, IReadOnlyDictionary<int, ColumnDef> columnsById, string rowKey, string? language)
        => Messages(tableDefId, columnsById, rowKey, language, rendered: null);

    /// <summary>
    /// Те саме з пам'яттю відрендерених повідомлень (✎ D-577 perf): у переліку на всю таблицю повідомлення однакові для всіх
    /// рядків, окрім ключа рядка, — текст збирається раз на (колонка, методології, рівень, підказка), а не на кожен рядок.
    /// </summary>
    public IEnumerable<Validation.ValidationMessage> Messages(
        int tableDefId, IReadOnlyDictionary<int, ColumnDef> columnsById, string rowKey, string? language,
        Dictionary<(int Column, string Codes, bool Error, bool Blocks, LocalizedText? Hint), Validation.ValidationMessage>? rendered)
    {
        if (Unmapped)
        {
            yield return new Validation.ValidationMessage(
                ValidationSeverity.Warning,
                "ECR-CALC-0437",
                Validation.ValidationMessageTemplates.Render(
                    Validation.ValidationMessageTemplates.RequiredInputUnmapped, language, EmptyParams),
                tableDefId,
                rowKey,
                ColumnCode: null,
                BlocksSave: false,
                MessageKey: Validation.ValidationMessageTemplates.RequiredInputUnmapped,
                Params: EmptyParams);
        }

        if (StatusMissing is { } status && !columns.Any(c => c.Required.ColumnDefId == status.ColumnDefId))
        {
            var column = columnsById.GetValueOrDefault(status.ColumnDefId);
            var columnCode = column?.Code ?? status.ColumnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["column"] = column?.HeaderL10n?.Get(language ?? "en") ?? columnCode,
            };
            yield return new Validation.ValidationMessage(
                status.Error ? ValidationSeverity.Error : ValidationSeverity.Warning,
                "ECR-CALC-0437",
                Validation.ValidationMessageTemplates.Render(Validation.ValidationMessageTemplates.RowStatusRequired, language, parameters),
                tableDefId,
                rowKey,
                columnCode,
                BlocksSave: false,
                MessageKey: Validation.ValidationMessageTemplates.RowStatusRequired,
                Params: parameters);
        }

        foreach (var (info, code) in infos.Where(i => !columns.Any(c => c.Required.ColumnDefId == i.Required.ColumnDefId)))
        {
            var infoColumn = columnsById.GetValueOrDefault(info.ColumnDefId);
            var infoCode = infoColumn?.Code ?? info.ColumnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var infoParams = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["column"] = infoColumn?.HeaderL10n?.Get(language ?? "en") ?? infoCode,
                ["methodologies"] = code,
            };
            var infoHint = info.HintL10n?.Get(language ?? "en");
            yield return new Validation.ValidationMessage(
                ValidationSeverity.Info,
                "ECR-CALC-0437",
                infoHint ?? Validation.ValidationMessageTemplates.Render(Validation.ValidationMessageTemplates.RequiredInputOne, language, infoParams),
                tableDefId,
                rowKey,
                infoCode,
                BlocksSave: false,
                MessageKey: infoHint is null ? Validation.ValidationMessageTemplates.RequiredInputOne : null,
                Params: infoHint is null ? infoParams : null,
                Methodologies: [code]);
        }

        foreach (var (required, codes, error, blocks) in columns)
        {
            var memo = (required.ColumnDefId, string.Join('', codes), error, blocks, required.HintL10n);
            if (rendered is not null && rendered.TryGetValue(memo, out var known))
            {
                yield return known with { RowKey = rowKey };
                continue;
            }

            var column = columnsById.GetValueOrDefault(required.ColumnDefId);
            var columnCode = column?.Code
                             ?? required.ColumnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["column"] = column?.HeaderL10n?.Get(language ?? "en") ?? columnCode,
                ["methodologies"] = string.Join(", ", codes),
            };
            var key = codes.Count == 1
                ? Validation.ValidationMessageTemplates.RequiredInputOne
                : Validation.ValidationMessageTemplates.RequiredInputMany;
            var hint = required.HintL10n?.Get(language ?? "en");

            var message = new Validation.ValidationMessage(
                error ? ValidationSeverity.Error : ValidationSeverity.Warning,
                "ECR-CALC-0437",
                hint ?? Validation.ValidationMessageTemplates.Render(key, language, parameters),
                tableDefId,
                rowKey,
                columnCode,
                BlocksSave: blocks,
                MessageKey: hint is null ? key : null,
                Params: hint is null ? parameters : null,
                Methodologies: [.. codes]);
            rendered?.TryAdd(memo, message);
            yield return message;
        }
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyParams = new Dictionary<string, string>();
}

/// <summary>
/// Методологія, чия версія на дату дійсно має що перевіряти в рядку. <c>MatchesEveryRow</c> — версія-скрипт без
/// правил відбору: кожен рядок прив'язаної таблиці в її межах (рядки вибирає скрипт).
/// </summary>
public sealed record ApplicableMethodology(
    string MethodologyCode,
    IReadOnlyList<LocalizedRule> Rules,
    IReadOnlyList<LocalizedRequiredInput> RequiredInputs,
    RowExclusionRule? Exclusion,
    bool MatchesEveryRow = false)
{
    private IReadOnlyList<IReadOnlyList<KeyValuePair<string, string?>>?>? _parsedRules;

    /// <summary>✎ D-577 (perf): пари предикатів правил (<see cref="MethodologyRuleMatcher.CanonicalPairs"/>), розібрані раз.</summary>
    internal IReadOnlyList<IReadOnlyList<KeyValuePair<string, string?>>?> ParsedRules
        => _parsedRules ??= [.. Rules.Select(r => MethodologyRuleMatcher.CanonicalPairs(r.MatchJson))];
}
