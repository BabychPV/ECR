// src/Ecr.Application/Documents/CalculationRejectionReasons.cs
using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Ast;

namespace Ecr.Application.Documents;

/// <summary>Причина відхилення рядка правилом категорії: правило, що закрило рядок, і колонки, які треба заповнити.</summary>
/// <param name="RuleCode">Правило методології, що закрило рядок; <c>null</c> — зараз жодне (рядок змінили після прогону).</param>
/// <param name="Columns">
/// Порожні колонки рядка, які згадує правило категорії (через формули й бібліотеки); обчислювана колонка шаблону
/// замінена порожньою колонкою, з якої вона рахується. Порожньо — назвати нічого (або хоч одна прихована від читача).
/// </param>
internal sealed record CalculationRejectionReason(string? RuleCode, IReadOnlyList<CalculationRejectionColumn> Columns);

/// <summary>Що назвати людині: колонку цієї таблиці або вхід, якого серед колонок таблиці немає (AN-164b).</summary>
/// <param name="Code">Код колонки (перехід на комірку) або код аргументу формули.</param>
/// <param name="Name">
/// Заголовок колонки мовами каталогу (місячна колонка — з назвою місяця періоду); ПОРОЖНІЙ (без жодної мови) — це не
/// колонка таблиці, а вхід формули: підпис «вхідні дані «код»» будує клієнт ключем каталогу.
/// </param>
/// <param name="ColumnId">Колонка; <c>null</c> — не колонка таблиці.</param>
internal sealed record CalculationRejectionColumn(string Code, LocalizedText Name, int? ColumnId);

/// <summary>
/// Чому рядок відхилено правилом категорії (<see cref="ICalculationIssueStore.CategoryRuleRejected"/>): виводиться під час
/// ЧИТАННЯ проблем, а не зберігається — у <c>calc.CalculationIssue</c> немає колонок для правила й колонок (без міграції,
/// рішення координатора 10.11).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Версія методології — та сама, що в прогоні й у підказках (<see cref="CalculationIssueHints"/>): опублікована, чинна на
/// кінець періоду, компаратор <see cref="MethodologyVersionKey.Currency"/>. Правило — перший збіг за пріоритетом
/// (<see cref="MethodologyRuleMatcher.Classify"/>), ключі предикатів — через <see cref="MethodologyKeyLocalizer"/> (C1).
/// </para>
/// <para>
/// ⚠ Колонки — аргументи <c>@Code</c> виразу правила категорії і формул <c>!Code</c>, до яких він веде (власних і
/// бібліотечних, транзитивно), що є колонками ЦІЄЇ таблиці й порожні в рядку. Обчислювана колонка (формула шаблону,
/// напр. <c>REGFIELD([X_Ref], 'NAME')</c>) людиною не заповнюється — замість неї називаються порожні колонки, на які
/// посилається її формула (doc 95, 10.11: <c>Land_OverhauledEngines</c> → <c>Land_OverhauledEnginesRef</c>).
/// </para>
/// <para>
/// ✎ AN-164b (аудит RC #825, doc 96): для <c>MissingInputs</c> аргументи беруться з ПРОГОНУ (профіль актуального прогону,
/// <see cref="ModuleProfile.ReadMissingArguments"/>), здогад за формулами — лише запасний шлях для старих прогонів.
/// Аргумент, якого серед колонок таблиці немає, називається входом (порожній заголовок). Таблиця «місяці в колонках»
/// читається логічним зрізом, як у прогоні, а з місячних колонок лишається тільки місяць періоду (з його назвою).
/// </para>
/// <para>
/// ✎ AN-164c (приймання F13 #834, T7b_00): місячна колонка — і та, чий код є назвою місяця (<c>January…December</c>).
/// Проблема <c>MissingInputs</c> не лишається без переліку: без аргументів прогону — входи поза колонками зі здогаду,
/// далі колонки, які читає методологія за місяць періоду (навіть заповнені), далі колонки введення місяця періоду.
/// </para>
/// <para>
/// ⛔ Безпека: хоч одна названа колонка прихована від читача — колонок немає зовсім (як у підказках).
/// </para>
/// <para>
/// ⛔ Q-17 (LAND-YEAR G5): значення рядка — ЛОГІЧНІ, як у сітці. У таблиці «місяці в колонках» колонка з іншим власником
/// (не-місячна — якір року, M{m} — період m) лежить в екземплярі ВЛАСНИКА; фізичне читання екземпляра перегляду давало
/// порожні статус і ключі правил у не-власних місяцях — правило «не збігалося», а заповнена колонка називалась порожньою.
/// Тепер, як <c>PatchCellsHandler.PlanOwnerBaselineAsync</c>: власник — <see cref="IMonthColumnRouter.ForeignColumnsAsync"/>,
/// рядок власника — той самий <c>RowKey</c>, комірки власників — у ТОМУ САМОМУ пакетному <c>ReadCellsAsync</c>; фізичне
/// введене значення чужої колонки в екземплярі перегляду «затінене», обчислене зі значенням — лишається. Значення
/// власника береться ЛИШЕ для колонки, яку читач бачить на логічній адресі І в періоді-власнику (D-214); інакше колонка
/// для правила порожня (лише звужує). Маршрутизація вимкнена, копія аркуша, таблиця поза Q-17 — читання як було, без
/// звернень до бази (таблиця «місяці в колонках» — зрізом AN-164b); інакше на таблицю +1 запит екземплярів року і по
/// 1 запиту рядків на період-власник (≤ 13), а зріз AN-164b не читається (план Q-17 його заміняє).
/// </para>
/// <para>
/// LIMIT: a months-in-columns table without that plan (a sheet copy; a version without the year layout) reads its whole slice, one statement
/// for each such table with refused rows and each month. In the answer for a year these reads are not shared between the months.
/// </para>
/// </remarks>
internal sealed class CalculationRejectionReasons(
    IRowStore rowStore,
    ICellStore cellStore,
    IMetadataCache metadata,
    IPeriodStore periods,
    IMethodologyStore methodologies,
    IFormulaEngine formulaEngine,
    IColumnPathMapper? columnMapper,
    ICalculationResultStore? results = null,
    IMonthColumnRouter? monthRouter = null,
    IUiStringCatalog? texts = null)
{
    /// <summary>Arguments of the category rules for one answer: the caller of several months keeps it for all of them.</summary>
    public RuleArguments NewArguments() => new(methodologies, formulaEngine);

    /// <summary>Скільки відхилених рядків читається одним зверненням до комірок (рядки × колонки таблиці).</summary>
    internal const int ReadChunkRows = 200;

    /// <summary>Будує причини для відхилених рядків.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="period">Період.</param>
    /// <param name="sheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
    /// <param name="rejected">Видимі проблеми виду <see cref="ICalculationIssueStore.CategoryRuleRejected"/>.</param>
    /// <param name="canReadColumn">Чи бачить читач колонку.</param>
    /// <param name="canReadColumnInOwner">
    /// Q-17: чи бачить читач колонку в періоді-власнику (межа D-214, <c>InPeriod(owner)</c>); <c>false</c> — значення
    /// власника не береться.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="cache">b27: читання, спільні для місяців однієї відповіді «за рік»; <c>null</c> — свій на виклик.</param>
    /// <param name="arguments">Arguments of the category rules, shared by the months of one answer; <c>null</c> - of this call.</param>
    /// <returns>(TableDefId, RowKey, MethodologyId) → причина; немає ключа — причину не виведено.</returns>
    public async Task<IReadOnlyDictionary<(int TableDefId, string RowKey, int? MethodologyId), CalculationRejectionReason>>
        BuildAsync(
            long documentId,
            PeriodKey period,
            long? sheetCopyId,
            IReadOnlyList<CalculationIssueRow> rejected,
            Func<int, bool> canReadColumn,
            Func<PeriodKey, int, bool> canReadColumnInOwner,
            CancellationToken ct,
            CalculationReasonsReadCache? cache = null,
            RuleArguments? arguments = null)
    {
        cache ??= new CalculationReasonsReadCache();
        arguments ??= NewArguments();
        var result = new Dictionary<(int, string, int?), CalculationRejectionReason>();
        if (rejected.Count == 0)
        {
            return result;
        }

        var bounds = await cache.PeriodBoundsAsync(periods, documentId, period.Value, ct).ConfigureAwait(false);
        if (bounds is null)
        {
            return result;
        }

        var tableIds = rejected.Select(i => i.TableDefId).Distinct().ToList();
        var instances = (await cache.TableInstancesOfPeriodAsync(rowStore, documentId, period, ct).ConfigureAwait(false))
            .Where(i => i.SheetCopyId == sheetCopyId && tableIds.Contains(i.TableDefId))
            .GroupBy(i => i.TableDefId)
            .ToDictionary(g => g.Key, g => g.First());
        if (instances.Count == 0)
        {
            return result;
        }

        var rowIds = await cache
            .RowIdsBatchAsync(rowStore, documentId, [.. instances.Values.Select(i => i.TableInstanceId)], period, ct)
            .ConfigureAwait(false);

        var methodologyIds = rejected.Select(i => i.MethodologyId).OfType<int>().Distinct().ToList();
        IReadOnlyList<MethodologyVersion> published = methodologyIds.Count == 0
            ? []
            : await cache.PublishedVersionsOfAsync(methodologies, methodologyIds, ct).ConfigureAwait(false);
        var versionOf = published
            .Where(v => v.EffectiveFrom is not null && v.EffectiveFrom <= bounds.PeriodEnd)
            .GroupBy(v => v.MethodologyId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id), MethodologyVersionKey.Currency)
                    .First().Id);

        var ruleKeysOf = new Dictionary<IReadOnlyList<CompiledMethodologyRule>, HashSet<string>>(ReferenceEqualityComparer.Instance);
        var rulesOf = cache.Rules;

        // ⚡ 10.11 (людина: «продуктивність на великих навантаженнях»): комірки відхилених рядків читаються ОДНИМ
        // зверненням на таблицю (пачками по ReadChunkRows рядків), а не по зверненню на проблему — до MaxPerTable (1000)
        // проблем на таблицю давали б 1000 запитів на одне відкриття панелі.
        var resolved = new List<(CalculationIssueRow Issue, int VersionId, TableInstanceRef Instance, long RowId)>();
        foreach (var issue in rejected)
        {
            if (issue.MethodologyId is { } methodologyId
                && versionOf.TryGetValue(methodologyId, out var versionId)
                && instances.TryGetValue(issue.TableDefId, out var instance)
                && rowIds.TryGetValue(instance.TableInstanceId, out var keys)
                && keys.TryGetValue(issue.RowKey, out var rowId))
            {
                resolved.Add((issue, versionId, instance, rowId));
            }
        }

        // Named before anything is read: the texts of all these versions come together, at the first row that needs one.
        foreach (var (issue, versionId, _, _) in resolved)
        {
            arguments.Want(versionId, bounds.PeriodEnd, issue.Kind == ICalculationIssueStore.MissingInputs);
        }

        var tablesOf = new Dictionary<int, TableDef?>();
        var snapshotsOf = new Dictionary<int, TemplateVersionSnapshot>();
        var cells = new Dictionary<CellAddress, CellValueData>();

        // ⚡ b29 issues-year-perf: комірки ВСІХ таблиць періоду читаються разом (за періодом і пачкою рядків), а не окремим
        // зверненням на кожну таблицю — розбір (хто кого затіняє) лишається по таблицях, нижче, тим самим кодом.
        var reads = new List<(OwnerReadPlan? Owners, List<CellAddress> Addresses, List<(CellAddress Owner, CellAddress Logical)> Pairs)>();
        foreach (var group in resolved.GroupBy(r => r.Instance.TableInstanceId))
        {
            var first = group.First();
            var snapshot = await metadata.GetAsync(first.Instance.TemplateVersionId, ct).ConfigureAwait(false);
            var groupTable = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == first.Issue.TableDefId);
            tablesOf[first.Issue.TableDefId] = groupTable;
            snapshotsOf[first.Issue.TableDefId] = snapshot;
            if (groupTable is null)
            {
                continue;
            }

            // Q-17 (G5): план логічного читання — ПЕРШИМ. Є план (роутер увімкнено, оригінал, у періоду перегляду є
            // колонки з іншим власником) — значення власників збираються нижче пакетним ReadCellsAsync з межею D-214
            // періоду-власника; логічний зріз декоратора (`MonthRoutedCellStore`) цієї межі не знає.
            var columnIds = groupTable.Columns.Where(c => !c.IsDeleted).Select(c => c.Id).ToList();
            var owners = await PlanOwnerReadAsync(
                    documentId, period, sheetCopyId, groupTable,
                    [.. group.Select(r => (r.RowId, r.Issue.RowKey)).Distinct()],
                    canReadColumn, canReadColumnInOwner, cache, ct)
                .ConfigureAwait(false);

            // AN-164b: «місяці в колонках» — ЛОГІЧНИЙ зріз (введені комірки з екземпляра-власника місяця), як читає прогін
            // (`CalculationInputBuilder` → `ReadSliceAsync`). Фізичні комірки перегляду тут порожні, і правило, що закрило
            // рядок у прогоні, класифікувалось би інакше («rule unknown», doc 96 @202610). ✎ G5: лише коли плану Q-17
            // немає (роутер вимкнено/відсутній, копія аркуша, період перегляду — сам власник) — тоді, як і досі.
            if (owners is null && groupTable.LayoutKind == TableLayoutKind.MonthsInColumns)
            {
                if (cache.CollectOnly)
                {
                    continue; // the pass that only collects shows no values: the slice is read once, by the pass that answers
                }

                var wanted = group.Select(r => r.RowId).ToHashSet();
                foreach (var record in await cellStore.ReadSliceAsync(first.Instance.TableInstanceId, period, ct)
                             .ConfigureAwait(false))
                {
                    if (wanted.Contains(record.Address.TableRowId))
                    {
                        cells[new CellAddress(period, record.Address.TableRowId, record.Address.ColumnDefId)] = record.Value;
                    }
                }

                continue;
            }

            foreach (var chunk in group.Select(r => r.RowId).Distinct().Chunk(ReadChunkRows))
            {
                var addresses = chunk.SelectMany(row => columnIds.Select(c => new CellAddress(period, row, c))).ToList();
                List<(CellAddress Owner, CellAddress Logical)> ownerPairs = owners is null
                    ? []
                    : [.. chunk.SelectMany(row => owners.ByRow.TryGetValue(row, out var pairs) ? pairs : [])];

                reads.Add((owners, addresses, ownerPairs));
            }
        }

        if (reads.Count > 0)
        {
            var read = await ReadBatchedAsync(
                    cache, cellStore, [.. reads.SelectMany(r => r.Addresses)], [.. reads.SelectMany(r => r.Pairs)], ct)
                .ConfigureAwait(false);

            foreach (var (owners, addresses, ownerPairs) in reads)
            {
                if (owners is null)
                {
                    foreach (var address in addresses)
                    {
                        if (read.TryGetValue(address, out var plain))
                        {
                            cells[address] = plain;
                        }
                    }

                    continue;
                }

                // Логічна розкладка, як MonthRoutedCellStore: фізичне введене значення чужої колонки затінене власником,
                // обчислене зі значенням — лишається й приховує власника. ✎ LAND-YEAR L1: чужа ОБЧИСЛЮВАНА колонка
                // версії YearWithMonthColumns затінена ЦІЛКОМ — застаріла обчислена копія перегляду власника не приховує.
                foreach (var address in addresses)
                {
                    if (read.TryGetValue(address, out var value)
                        && (!owners.Shadowed.Contains(address.ColumnDefId)
                            || (value.IsCalculated && !owners.FullyShadowed.Contains(address.ColumnDefId)
                                && MethodologyRuleMatcher.Text(value) is not null)))
                    {
                        cells[address] = value;
                    }
                }

                foreach (var (owner, logical) in ownerPairs)
                {
                    if (read.TryGetValue(owner, out var value))
                    {
                        cells.TryAdd(logical, value);
                    }
                }
            }
        }

        // ⚡ b31 issues-sql: перший прохід «за рік» лише збирає адреси комірок і пари правил — розбір робить другий прохід,
        // коли все прочитано разом (<see cref="FlushCollectedAsync"/>).
        if (cache.CollectOnly)
        {
            foreach (var (_, versionId, instance, _) in resolved)
            {
                cache.PendingRulePairs.Add((versionId, instance.TemplateVersionId));
            }

            return result;
        }

        // ⚡ Структура таблиці й джерела формул обчислюваних колонок — раз на таблицю, не на кожну з ~1000 проблем.
        var shapeOf = new Dictionary<int, (List<ColumnDef> Columns, Dictionary<string, ColumnDef> ByCode)>();
        var sourcesOf = new Dictionary<(int Table, int Column, int? Formula), List<ColumnDef>>();
        var formulasOf = new Dictionary<int, ILookup<int?, FormulaDef>>();
        IReadOnlyDictionary<(long TableInstanceId, string RowKey, int? MethodologyId), IReadOnlyList<string>>? runArguments = null;

        // AN-164b: місячна колонка іншого місяця, ніж період, людині не потрібна — прогін її не читав.
        // AN-164c + months-by-data: the month of a column is its binding. The code as the name of a month (January…December) is the last
        // fallback of the message, only for a table that binds no column to a month.
        var month = period.Value % 100;
        var monthNames = await MonthNamesAsync(snapshotsOf.Values, ct).ConfigureAwait(false);
        var bound = new Dictionary<int, bool>();
        bool BindsMonths(ColumnDef column)
        {
            if (!bound.TryGetValue(column.TableDefId, out var binds))
            {
                binds = tablesOf.GetValueOrDefault(column.TableDefId)?.Columns.Any(c => !c.IsDeleted && c is { IsMonthColumn: true, MonthNumber: not null }) == true;
                bound[column.TableDefId] = binds;
            }

            return binds;
        }

        int? MonthOf(ColumnDef column)
            => BindsMonths(column) ? (column.IsMonthColumn ? column.MonthNumber : null) : MonthByName(column.Code, monthNames);

        bool OtherMonth(ColumnDef column)
            => MonthOf(column) is { } number && month is >= 1 and <= 12 && number != month;

        // ⚠ Колонка без заголовка — підпис кодом: порожній заголовок у відповіді означає «вхід поза колонками».
        // Заголовок, що вже називає місяць, другої назви не дістає.
        LocalizedText LabelOf(ColumnDef column)
            => column.HeaderL10n.Values.Count == 0
                ? new LocalizedText(new Dictionary<string, string> { ["en"] = column.Code })
                : column.IsMonthColumn && month is >= 1 and <= 12
                ? new LocalizedText(column.HeaderL10n.Values.ToDictionary(
                    v => v.Key,
                    v => NamesMonth(v.Value, month, v.Key, monthNames)
                        ? v.Value
                        : $"{v.Value} · {Permits.Validity.PermitMonthCoverage.MonthName(month, v.Key)}",
                    StringComparer.OrdinalIgnoreCase))
                : column.HeaderL10n;

        if (cache.PrefetchPeriodRows)
        {
            await PrimeRulesAsync([.. resolved.Select(r => (r.VersionId, r.Instance.TemplateVersionId))], rulesOf, ct).ConfigureAwait(false);
        }

        foreach (var (issue, versionId, instance, rowId) in resolved)
        {
            if (tablesOf.GetValueOrDefault(issue.TableDefId) is not { } table)
            {
                continue;
            }

            if (!shapeOf.TryGetValue(table.Id, out var shape))
            {
                var all = table.Columns.Where(c => !c.IsDeleted).ToList();
                shape = (all, all
                    .GroupBy(c => c.Code, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase));
                shapeOf[table.Id] = shape;
            }

            var (columns, byCode) = shape;
            var tableSnapshot = snapshotsOf.GetValueOrDefault(table.Id);
            string TextOf(ColumnDef column)
                => cells.TryGetValue(new CellAddress(period, rowId, column.Id), out var value)
                    ? MethodologyRuleMatcher.Text(value)?.Trim() ?? string.Empty
                    : string.Empty;

            // 1. Правило, що закрило рядок (перший збіг за пріоритетом, як у прогоні).
            if (!rulesOf.TryGetValue((versionId, instance.TemplateVersionId), out var compiled))
            {
                var rules = (await methodologies.GetRulesAsync(versionId, ct).ConfigureAwait(false))
                    .Where(r => r.IsActive)
                    .OrderBy(r => r.Priority)
                    .ToList();
                var localized = await MethodologyKeyLocalizer
                    .LocalizeAsync(columnMapper, instance.TemplateVersionId, rules, requiredInputs: null, ct)
                    .ConfigureAwait(false);
                compiled = MethodologyRuleMatcher.Compile(Displayed(localized.Predicates, rules));
                rulesOf[(versionId, instance.TemplateVersionId)] = compiled;
            }

            // ⚡ b32: предикат дивиться лише у ключі своїх пар (`Matches`: відсутній ключ = не збіг, як і раніше) — значення решти
            // колонок (сотні на таблицю «місяці в колонках» × кожна проблема) у словник не кладемо.
            if (!ruleKeysOf.TryGetValue(compiled, out var ruleKeys))
            {
                ruleKeysOf[compiled] = ruleKeys = [.. compiled.Where(r => r.Pairs is not null).SelectMany(r => r.Pairs!).Select(p => p.Key)];
            }

            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var column in columns)
            {
                var key = column.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (ruleKeys.Contains(key))
                {
                    values[key] = TextOf(column) is { Length: > 0 } text ? text : null;
                }
            }

            var ruleCode = MethodologyRuleMatcher.Classify(compiled, values).Winner?.Code;

            // 2. Порожні колонки, які згадує правило категорії. AN-164: рядок без входів (`MissingInputs`) — порожні
            //    колонки, які читають формули версії (будь-яка з них могла б дати значення).
            //    AN-164b: для `MissingInputs` — САМЕ ті аргументи, яких бракувало рядку в прогоні (профіль прогону,
            //    `ModuleProfile.ReadMissingArguments`); здогад за формулами — лише коли прогін їх не записав (старий прогін).
            var allFormulas = issue.Kind == ICalculationIssueStore.MissingInputs;
            IReadOnlyList<string>? fromRun = null;
            if (allFormulas)
            {
                runArguments ??= await RunArgumentsAsync(documentId, period, cache, ct).ConfigureAwait(false);
                fromRun = runArguments.GetValueOrDefault((instance.TableInstanceId, issue.RowKey, issue.MethodologyId));
            }

            List<string> argumentList = fromRun is not null
                ? [.. fromRun]
                : [.. await arguments.OfAsync(versionId, bounds.PeriodEnd, allFormulas, ct).ConfigureAwait(false)];
            var named = new List<ColumnDef>();
            var inputs = new List<string>();
            Collect(onlyEmpty: true, nonColumnInputs: fromRun is not null);

            // AN-164c (приймання F13 #834, doc 96 T7b_00 S1_6/S2_7/S3_9 → columns = null): рядок, закритий правилом без
            // жодного значення, мусить назвати, що заповнити. Прогону з аргументами може не бути (аркушний перерахунок
            // іншого аркуша лишив проблеми таблиці від попереднього прогону, а профіль актуального прогону їх не має), а
            // здогад за формулами для T7b_00 не дає жодної колонки таблиці (аргументи формули — не колонки; місяці названо
            // January…December). Тоді — по черзі, доки є що назвати:
            //   1) аргументи, яких серед колонок таблиці немає, — входами (рядок їх не має за побудовою: аргумент = код
            //      колонки, CalculationInputBuilder);
            //   2) колонки, які читає методологія за місяць періоду, навіть заповнені (що перевірити);
            //   3) колонки введення місяця періоду (місячні або названі місяцем), спершу порожні.
            if (allFormulas && named.Count == 0 && inputs.Count == 0)
            {
                Collect(onlyEmpty: true, nonColumnInputs: true);
            }

            if (allFormulas && named.Count == 0 && inputs.Count == 0)
            {
                Collect(onlyEmpty: false, nonColumnInputs: true);
            }

            if (allFormulas && named.Count == 0 && inputs.Count == 0)
            {
                var monthInputs = columns
                    .Where(c => month is >= 1 and <= 12 && MonthOf(c) == month && !c.IsComputed && !c.IsReadOnly)
                    .ToList();
                var empty = monthInputs.Where(c => TextOf(c).Length == 0).ToList();
                named.AddRange(empty.Count > 0 ? empty : monthInputs);
            }

            void Collect(bool onlyEmpty, bool nonColumnInputs)
            {
                foreach (var argument in argumentList)
                {
                    // ✎ missing-input month alias (doc 96, Land 1.0.20.0): аргумент річної розкладки — псевдонім місячного
                    // входу (`cfg.MonthInputAlias`) або основа колонки `<X>_M<mm>` (скрипт, §13.2) — це колонка місяця
                    // періоду, а не «вхід поза колонками»: людина має побачити, ЯКУ комірку заповнити.
                    var column = byCode.GetValueOrDefault(argument)
                        ?? MonthInputColumns.Resolve(tableSnapshot, table.Id, argument, month, byCode);
                    if (column is null)
                    {
                        // Аргумент, якого серед колонок таблиці немає (не та таблиця, довідник, похідний) — вхід.
                        if (nonColumnInputs)
                        {
                            inputs.Add(argument);
                        }

                        continue;
                    }

                    // ms-bindings-month-metadata: a result of another methodology is calculated, nobody can fill it.
                    if (column.DataType == CellDataType.Calculated || OtherMonth(column) || (onlyEmpty && TextOf(column).Length > 0))
                    {
                        continue;
                    }

                    // Обчислювана колонка: людина заповнює джерела її формули. Джерела вже заповнені — колонка
                    // порахується наступним перерахунком, називати нічого (сама вона лише для читання). Місячні джерела —
                    // лише місяця періоду: формула шаблону бере один із 12 (doc 96 @202610: «Running hours per month» ×12).
                    if (!formulasOf.TryGetValue(table.Id, out var byColumn))
                    {
                        formulasOf[table.Id] = byColumn = table.Formulas.Where(f => !f.IsDeleted).ToLookup(f => f.ColumnDefId);
                    }

                    var formula = FormulaOfCell(table, byColumn, issue.RowKey, column);
                    if (!sourcesOf.TryGetValue((table.Id, column.Id, formula?.Id), out var sources))
                    {
                        sources = [.. TemplateSources(formula, column, byCode)];
                        sourcesOf[(table.Id, column.Id, formula?.Id)] = sources;
                    }

                    named.AddRange(sources.Count > 0
                        ? sources.Where(s => !OtherMonth(s) && (!onlyEmpty || TextOf(s).Length == 0))
                        : [column]);
                }
            }

            var distinct = named.DistinctBy(c => c.Id).OrderBy(c => c.Ordinal).ThenBy(c => c.Id).ToList();

            // ⛔ Прихована колонка — жодної (див. remarks класу), і входів теж: перелік або повний, або порожній.
            result[(issue.TableDefId, issue.RowKey, issue.MethodologyId)] = new CalculationRejectionReason(
                ruleCode,
                distinct.All(c => canReadColumn(c.Id))
                    ?
                    [
                        .. distinct.Select(c => new CalculationRejectionColumn(c.Code, LabelOf(c), c.Id)),
                        .. inputs.Distinct(StringComparer.OrdinalIgnoreCase)
                            .Select(code => new CalculationRejectionColumn(code, new LocalizedText(), null)),
                    ]
                    : []);
        }

        return result;
    }

    /// <summary>
    /// ⚡ b31 issues-sql: після першого проходу «за рік» — комірки всіх місяців ОДНИМ зверненням і правила всіх зібраних
    /// пар версій разом (раніше — звернення на місяць).
    /// </summary>
    public async Task FlushCollectedAsync(CalculationReasonsReadCache cache, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cache);
        await cache.FlushCellsAsync(cellStore, ct).ConfigureAwait(false);
        await PrimeRulesAsync([.. cache.PendingRulePairs], cache.Rules, ct).ConfigureAwait(false);
        cache.PendingRulePairs.Clear();
    }

    /// <summary>
    /// ⚡ b30 issues-speed: правила версій, яких відповідь «за рік» ще не компілювала, — ОДНИМ читанням правил усіх версій і ОДНИМ
    /// перекладом колонок на версію шаблону (раніше: 3 звернення на кожну пару «версія методології × версія шаблону», на
    /// doc 96 — 33 пари у першому місяці). Результат той самий, що й поштучно: <c>GetRulesOfVersionsAsync</c> віддає ті самі
    /// активні правила в порядку Priority, Id; <see cref="PrefetchedColumnMapper"/> дає ту саму підмножину відповідників.
    /// </summary>
    private async Task PrimeRulesAsync(
        IReadOnlyList<(int Version, int TemplateVersion)> pairs,
        Dictionary<(int Version, int TemplateVersion), IReadOnlyList<CompiledMethodologyRule>> rulesOf,
        CancellationToken ct)
    {
        var pending = pairs.Distinct().Where(p => !rulesOf.ContainsKey(p)).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        var all = await methodologies.GetRulesOfVersionsAsync([.. pending.Select(p => p.Version).Distinct()], ct)
            .ConfigureAwait(false);
        var byVersion = all.GroupBy(r => r.MethodologyVersionId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var perTemplate in pending.GroupBy(p => p.TemplateVersion))
        {
            var columnIds = perTemplate
                .Select(p => p.Version).Distinct()
                .SelectMany(v => byVersion.GetValueOrDefault(v) ?? [])
                .SelectMany(r => MethodologyRuleMatcher.ColumnIds(r.MatchJson));
            var mapper = await PrefetchedColumnMapper.CreateAsync(columnMapper, perTemplate.Key, columnIds, ct).ConfigureAwait(false);
            foreach (var pair in perTemplate)
            {
                IReadOnlyList<MethodologyRule> rules = byVersion.GetValueOrDefault(pair.Version) ?? [];
                var localized = await MethodologyKeyLocalizer
                    .LocalizeAsync(mapper, pair.TemplateVersion, rules, requiredInputs: null, ct)
                    .ConfigureAwait(false);
                rulesOf[pair] = MethodologyRuleMatcher.Compile(Displayed(localized.Predicates, rules));
            }
        }
    }

    /// <summary>
    /// ✎ integ-ms-script-rules: код правила для людини — текст умови для правила, виведеного з <c>where</c> скрипта
    /// (<see cref="MethodologyRule.DisplayCode"/>), інакше код правила.
    /// </summary>
    private static IEnumerable<RulePredicate> Displayed(IEnumerable<RulePredicate> predicates, IEnumerable<MethodologyRule> rules)
    {
        var display = rules
            .Where(r => r.IsDerived)
            .GroupBy(r => r.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().DisplayCode, StringComparer.Ordinal);
        return display.Count == 0
            ? predicates
            : predicates.Select(p => display.TryGetValue(p.Code, out var text) ? p with { Code = text } : p);
    }

    /// <summary>Language of the codes: a column code is Latin.</summary>
    private const string CodeLanguage = "en";

    /// <summary>
    /// Names of the months from the language resources (<c>periods.month.N</c>, in memory) in the languages of the headers and in the
    /// language of the codes; without resources there are none.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string[]>> MonthNamesAsync(
        IEnumerable<TemplateVersionSnapshot> snapshots, CancellationToken ct)
    {
        var result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (texts is null)
        {
            return result;
        }

        var languages = snapshots.Distinct()
            .SelectMany(s => s.Sheets).SelectMany(s => s.Tables).SelectMany(t => t.Columns)
            .Where(c => c.IsMonthColumn)
            .SelectMany(c => c.HeaderL10n.Values.Keys)
            .Append(CodeLanguage)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var language in languages)
        {
            var strings = (await texts.GetAsync(language, ct).ConfigureAwait(false)).Strings;
            result[language] =
            [
                .. Enumerable.Range(1, 12).Select(
                    m => strings.GetValueOrDefault(string.Create(CultureInfo.InvariantCulture, $"periods.month.{m}")) ?? string.Empty),
            ];
        }

        return result;
    }

    /// <summary>Whether the header already has the month as a word, full or short.</summary>
    private static bool NamesMonth(string header, int month, string language, IReadOnlyDictionary<string, string[]> monthNames)
    {
        var full = monthNames.GetValueOrDefault(language)?[month - 1];
        var brief = Permits.Validity.PermitMonthCoverage.MonthName(month, language);
        return new string([.. header.Select(ch => char.IsLetter(ch) ? ch : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(word => string.Equals(word, full, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(word, brief, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Month by the column code: the name of the month or its first three letters; otherwise <c>null</c>.</summary>
    private static int? MonthByName(string code, IReadOnlyDictionary<string, string[]> monthNames)
    {
        var names = monthNames.GetValueOrDefault(CodeLanguage) ?? [];
        for (var i = 0; i < names.Length; i++)
        {
            if (names[i].Length >= 3
                && (string.Equals(code, names[i], StringComparison.OrdinalIgnoreCase)
                    || string.Equals(code, names[i][..3], StringComparison.OrdinalIgnoreCase)))
            {
                return i + 1;
            }
        }

        return null;
    }

    /// <summary>
    /// ⚡ b29 issues-year-perf: комірки всіх таблиць періоду — пачками по <see cref="ReadChunkRows"/> рядків ПЕРІОДУ перегляду
    /// (разом із комірками їхніх власників; той самий розмір пачки, що й при читанні по таблиці). Рядок належить одній
    /// таблиці, тож пачка не змішує чужих комірок, а сховище читає по одному запиту на період пачки.
    /// </summary>
    private static async Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadBatchedAsync(
        CalculationReasonsReadCache cache, ICellStore cellStore, IReadOnlyList<CellAddress> addresses,
        IReadOnlyList<(CellAddress Owner, CellAddress Logical)> pairs, CancellationToken ct)
    {
        var result = new Dictionary<CellAddress, CellValueData>();
        foreach (var rows in addresses.Select(a => a.TableRowId).Distinct().Chunk(ReadChunkRows))
        {
            var wanted = rows.ToHashSet();
            var batch = addresses.Where(a => wanted.Contains(a.TableRowId))
                .Concat(pairs.Where(p => wanted.Contains(p.Logical.TableRowId)).Select(p => p.Owner))
                .ToList();
            foreach (var (address, value) in await cache.ReadCellsAsync(cellStore, batch, ct).ConfigureAwait(false))
            {
                result[address] = value;
            }
        }

        return result;
    }

    /// <summary>
    /// AN-164b: аргументи, яких бракувало рядкам у прогоні, — з профілю актуального прогону документа за період (той
    /// самий прогін, що записав проблеми). Немає сховища чи профілю — порожньо (читання візьме здогад за формулами).
    /// </summary>
    private async Task<IReadOnlyDictionary<(long TableInstanceId, string RowKey, int? MethodologyId), IReadOnlyList<string>>>
        RunArgumentsAsync(long documentId, PeriodKey period, CalculationReasonsReadCache cache, CancellationToken ct)
    {
        var run = results is null
            ? null
            : await cache.CurrentRunProfileAsync(results, documentId, period.Value, ct).ConfigureAwait(false);

        return ModuleProfile.ReadMissingArguments(run?.ModulesProfileJson, documentId);
    }

    /// <summary>Q-17: як читати логічні значення рядків однієї таблиці.</summary>
    /// <param name="Shadowed">Колонки з іншим власником: їхнє введене фізичне значення в екземплярі перегляду затінене.</param>
    /// <param name="ByRow">Рядок перегляду → пари (адреса у власника, логічна адреса) — лише видимих читачеві колонок.</param>
    /// <param name="FullyShadowed">
    /// ✎ LAND-YEAR L1: з <paramref name="Shadowed"/> — обчислювані колонки версії, де <see cref="IMonthColumnRouter.RoutesComputedVersion"/>:
    /// затінене ВСЕ, і обчислена копія перегляду теж (як <c>MonthRoutedCellStore</c>); значення — лише з власника.
    /// </param>
    private sealed record OwnerReadPlan(
        IReadOnlySet<int> Shadowed,
        IReadOnlyDictionary<long, List<(CellAddress Owner, CellAddress Logical)>> ByRow,
        IReadOnlySet<int> FullyShadowed);

    /// <summary>
    /// Q-17 (G5): план логічного читання таблиці «місяці в колонках» у періоді, що не володіє частиною колонок
    /// (див. remarks класу). <c>null</c> — читання фізичне, як було (без звернень до бази за вимкненого роутера).
    /// </summary>
    private async Task<OwnerReadPlan?> PlanOwnerReadAsync(
        long documentId,
        PeriodKey period,
        long? sheetCopyId,
        TableDef table,
        IReadOnlyList<(long RowId, string RowKey)> rows,
        Func<int, bool> canReadColumn,
        Func<PeriodKey, int, bool> canReadColumnInOwner,
        CalculationReasonsReadCache cache,
        CancellationToken ct)
    {
        // RS: копії аркушів Q-17 не маршрутизуються — їхні значення в їхніх комірках.
        if (monthRouter is not { Enabled: true } || sheetCopyId is not null || !monthRouter.AppliesToTable(table))
        {
            return null;
        }

        // ✎ B2 (A-2): версія ПЕРІОДУ перегляду — таблиця (`table`) зі знімка версії екземпляра цього періоду, тож і ознака
        // «обчислювані колонки маршрутизуються» (`RoutesComputedVersion`) мусить бути тієї самої версії, а не чинної.
        var document = await monthRouter.GetDocumentAsync(documentId, period, ct).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        var foreign = (await monthRouter.ForeignColumnsAsync(document, table, period, ct).ConfigureAwait(false))
            .Where(f => f.OwnerPeriod != period)
            .ToList();
        if (foreign.Count == 0)
        {
            return null;
        }

        var byRow = new Dictionary<long, List<(CellAddress Owner, CellAddress Logical)>>();

        // ⛔ Лише звужує: значення власника — тільки колонкам, видимим на логічній адресі І в періоді-власнику.
        var readable = foreign
            .Where(f => canReadColumn(f.Column.Id) && canReadColumnInOwner(f.OwnerPeriod, f.Column.Id))
            .ToList();
        if (readable.Count > 0)
        {
            var instances = (await cache
                    .InstancesOfTableInYearAsync(rowStore, documentId, table.Id, period.Year, ct)
                    .ConfigureAwait(false))
                .Where(i => i.SheetCopyId is null)
                .GroupBy(i => i.PeriodKey)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var byOwner in readable.GroupBy(f => f.OwnerPeriod).OrderBy(g => g.Key.Value))
            {
                if (!instances.TryGetValue(byOwner.Key.Value, out var instance))
                {
                    continue; // екземпляра власника немає — у сітці ці колонки порожні
                }

                var ownerRows = await cache.RowIdsAsync(rowStore, documentId, instance.TableInstanceId, byOwner.Key, ct).ConfigureAwait(false);
                foreach (var (rowId, rowKey) in rows)
                {
                    if (!ownerRows.TryGetValue(rowKey, out var ownerRowId))
                    {
                        continue;
                    }

                    if (!byRow.TryGetValue(rowId, out var pairs))
                    {
                        byRow[rowId] = pairs = [];
                    }

                    foreach (var column in byOwner)
                    {
                        pairs.Add((new CellAddress(byOwner.Key, ownerRowId, column.Column.Id),
                            new CellAddress(period, rowId, column.Column.Id)));
                    }
                }
            }
        }

        var routesComputed = monthRouter.RoutesComputedVersion(document.TemplateVersionId);
        return new OwnerReadPlan(
            foreign.Select(f => f.Column.Id).ToHashSet(),
            byRow,
            routesComputed ? foreign.Where(f => f.OwnerComputes).Select(f => f.Column.Id).ToHashSet() : []);
    }

<<<<<<< C:/Users/User/AppData/Local/Temp/claude/s/721534072600/scratchpad/crr.cs
    /// <summary>The live formulas of a table by the cell they write: the rows are read once, not for each formula and issue.</summary>
    /// <param name="Cells">Formulas of a cell or a row, by the key of the row; without a column - of the whole row.</param>
    /// <param name="Columns">Formulas of a column.</param>
    private sealed record TableFormulas(ILookup<(string RowKey, int? Column), FormulaDef> Cells, ILookup<int?, FormulaDef> Columns)
=======
    /// <summary>
    /// Аргументи <c>@Code</c> правила категорії версії разом із формулами, до яких воно веде; з
    /// <paramref name="allFormulas"/> (AN-164, <see cref="ICalculationIssueStore.MissingInputs"/>) — усіх формул версії.
    /// </summary>
    private async Task<IReadOnlySet<string>> RuleArgumentsAsync(
        int versionId, DateOnly onDate, bool allFormulas, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rule = allFormulas ? null : await methodologies.GetCategoryRuleAsync(versionId, ct).ConfigureAwait(false);
        if (!allFormulas && string.IsNullOrWhiteSpace(rule))
        {
            return found;
        }

        var own = await methodologies.GetFormulasAsync(versionId, ct).ConfigureAwait(false);
        var formulas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var formula in own)
        {
            formulas.TryAdd(formula.Code, formula.Expression);
        }

        // Власна формула перекриває бібліотечну з тим самим кодом (так розв'язує `!Name` і модуль).
        foreach (var library in await methodologies.GetLibraryContentsAsync(versionId, onDate, ct).ConfigureAwait(false))
        {
            foreach (var formula in library.Formulas)
            {
                formulas.TryAdd(formula.Code, formula.Expression);
            }
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        if (allFormulas)
        {
            foreach (var formula in own)
            {
                visited.Add(formula.Code);
                pending.Push(formula.Expression);
            }
        }
        else
        {
            pending.Push(rule!);
        }

        while (pending.Count > 0)
        {
            if (formulaEngine.Parse(pending.Pop(), ExpressionDialect.Methodology).Expression?.Root is not { } root)
            {
                continue;
            }

            foreach (var symbol in Symbols(root))
            {
                if (symbol.Kind == SymbolKind.Argument)
                {
                    found.Add(symbol.Name);
                }
                else if (symbol.Kind == SymbolKind.Formula
                         && visited.Add(symbol.Name)
                         && formulas.TryGetValue(symbol.Name, out var expression))
                {
                    pending.Push(expression);
                }
            }
        }

        return found;
    }

    /// <summary>The formula that writes the cell: of the cell or of the row, otherwise of the column; the publication refuses two for one cell.</summary>
    /// <param name="table">Table.</param>
    /// <param name="byColumn">Its live formulas by column; those of a row without a column are under <c>null</c>.</param>
    /// <param name="rowKey">Row.</param>
    /// <param name="column">Column.</param>
    private static FormulaDef? FormulaOfCell(TableDef table, ILookup<int?, FormulaDef> byColumn, string rowKey, ColumnDef column)
>>>>>>> C:/Users/User/AppData/Local/Temp/claude/s/721534072600/scratchpad/crr.old
    {
        var ofRows = column.DataType is CellDataType.Calculated or CellDataType.Lookup or CellDataType.Unit ? [] : byColumn[null];
        return byColumn[column.Id].Concat(ofRows)
                   .FirstOrDefault(f => f.Scope != FormulaScope.Column && Recalculation.FormulaOutputs.RowKeyOf(table, f) == rowKey)
               ?? byColumn[column.Id].FirstOrDefault(f => f.Scope == FormulaScope.Column);
    }

    /// <summary>Колонки цього рядка, з яких рахується обчислювана колонка шаблону (посилання <c>[Code]</c> її формули).</summary>
    private IEnumerable<ColumnDef> TemplateSources(
        FormulaDef? formula, ColumnDef column, Dictionary<string, ColumnDef> byCode)
    {
        if (formula is null
            || formulaEngine.Parse(formula.Expression, formula.Dialect).Expression?.Root is not { } root)
        {
            yield break;
        }

        foreach (var reference in Nodes(root).OfType<CellReferenceNode>())
        {
            if (reference.SheetCode is null
                && reference.TableCode is null
                && reference.PeriodOffset == 0
                && byCode.TryGetValue(reference.ColumnSelector, out var source)
                && source.Id != column.Id)
            {
                yield return source;
            }
        }
    }

    internal static IEnumerable<SymbolReferenceNode> Symbols(AstNode node) => Nodes(node).OfType<SymbolReferenceNode>();

    /// <summary>Усі вузли дерева в порядку обходу.</summary>
    private static IEnumerable<AstNode> Nodes(AstNode node)
    {
        // ⛔ L7-01: лівий гребінь ланцюга — рекурсія глибиною в кількість ланок.
        RuntimeHelpers.EnsureSufficientExecutionStack();

        yield return node;

        IEnumerable<AstNode> children = node switch
        {
            BinaryNode binary => [binary.Left, binary.Right],
            UnaryNode unary => [unary.Operand],
            ConditionalNode conditional => [conditional.Condition, conditional.WhenTrue, conditional.WhenFalse],
            FunctionNode function => function.Arguments,
            _ => [],
        };

        foreach (var child in children)
        {
            foreach (var found in Nodes(child))
            {
                yield return found;
            }
        }
    }
}



