using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Calculations;

/// <summary>Готує аргументи для методології з даних документа.</summary>
public sealed class CalculationInputBuilder(
    ICellStore cellStore,
    IMetadataCache metadata,
    IRowStore rows,

    // ✎ C-5 (рішення PO 11.11): дефолти колонок для незаповнених комірок (власне читання; зріз зіставлення вже доповнено).
    Application.Recalculation.ColumnDefaultValues? defaults = null)
{
    /// <summary>
    /// PSS-08: кеш читань фази методологій поточного виклику оркестратора; <c>null</c> — кожне читання йде в сховище
    /// (перегляд, паритет, золоті тести). Ставить оркестратор на екземпляр зі scope гілки.
    /// </summary>
    internal MethodologyPhaseReadCache? PhaseReads { get; set; }

    /// <summary>Будує входи для набору рядків одним пакетом.</summary>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="rowKeys">Рядки, які рахуємо.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="methodology">Версія методології, яку виконують.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="read">
    /// Зріз і ключі рядків, уже прочитані зіставленням правил (<see cref="RowMatchOutcome.Read"/>, AN-13 D4);
    /// беруться, лише якщо це той самий екземпляр і той самий період, інакше — власне читання.
    /// </param>
    /// <param name="dates">
    /// Dates of the period: a value kept by month is an argument only of a period of that month. <c>null</c> - the caller has months only.
    /// </param>
    /// <remarks>
    /// ⚠ Пакетність принципова: читання по рядку не вкладається в бюджет
    /// 10 хвилин на річний перерахунок. Один <c>ReadSliceAsync</c> на таблицю,
    /// один <c>GetRowIdsAsync</c> — і жодного запиту в циклі; з <paramref name="read"/> — жодного.
    /// </remarks>
    public async Task<IReadOnlyList<CalculationInput>> BuildAsync(
        long tableInstanceId,
        IReadOnlyList<string> rowKeys,
        PeriodKey periodKey,
        MethodologyDescriptor methodology,
        CancellationToken ct,
        TableSliceRead? read = null,
        PeriodBounds? dates = null)
    {
        ArgumentNullException.ThrowIfNull(rowKeys);
        ArgumentNullException.ThrowIfNull(methodology);

        if (rowKeys.Count == 0)
        {
            return [];
        }

        // ✎ PSS-08: з PhaseReads (прогін оркестратора) екземпляр, зріз і рядки — з кешу виклику, а не на кожну прив'язку.
        var reads = PhaseReads;
        var instance = reads is null
            ? await rows.ResolveTableInstanceAsync(tableInstanceId, ct).ConfigureAwait(false)
            : await reads.InstanceAsync(tableInstanceId, () => rows.ResolveTableInstanceAsync(tableInstanceId, ct)).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        // O3c: період САМОГО екземпляра (не параметр `periodKey`) — той самий
        // зріз, що без ключа, але з ключем партиції замість пошуку по всіх.
        var instancePeriod = new PeriodKey(instance.PeriodKey);
        var reusable = read is not null && read.TableInstanceId == tableInstanceId && read.PeriodKey == instancePeriod;
        var slice = reusable
            ? read!.Cells
            : reads is null
                ? await cellStore.ReadSliceAsync(tableInstanceId, instancePeriod, ct).ConfigureAwait(false)
                : await reads.SliceAsync(tableInstanceId, instancePeriod, () => cellStore.ReadSliceAsync(tableInstanceId, instancePeriod, ct)).ConfigureAwait(false);
        var rowIds = reusable && read!.PeriodKey == periodKey
            ? read.RowIds
            : reads is null
                ? await rows.GetRowIdsAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false)
                : await reads.RowIdsAsync(tableInstanceId, periodKey, () => rows.GetRowIdsAsync(tableInstanceId, periodKey, ct)).ConfigureAwait(false);
        if (!reusable && defaults is not null)
        {
            // ✎ C-5: аргумент `@Col` незаповненої комірки — дефолт колонки, як у правилі й формулах (02b §6.3).
            slice = await InputDefaults.CompleteAsync(defaults, rows, reads, instance, slice, rowIds, ct).ConfigureAwait(false);
        }

        var byRow = slice
            .GroupBy(c => c.Address.TableRowId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // ✎ LAND-YEAR L2a: псевдоніми місячних входів (`cfg.MonthInputAlias`, лише версії YearWithMonthColumns) — аргумент
        // `@Alias` прогону місяця m бере значення місячної колонки m. Місяць — з дат періоду, не з його номера; псевдонімів
        // немає — жодної роботи. A quarter has several months and nobody says which of them is meant: it gets no value.
        var month = dates is null ? periodKey.Sequence : dates.SingleMonth;
        var aliases = month is >= 1 and <= 12
            ? snapshot.MonthInputAliasesFor(instance.TableDefId, month.Value)
            : [];

        // ✎ integ-missing-inputs-optional: «місячні дані» = псевдоніми з РЕДАГОВНОЮ колонкою (конфігурація шаблону, не імена);
        // немає жодного редаговного - усі псевдоніми (напр. лише розрахункові Volume/Concentration).
        IReadOnlySet<string>? activityAliases = null;
        if (aliases.Count > 0)
        {
            // ⛔ ms-bindings-month-metadata: a link may lead to a result column too. A result is not entered, so it says nothing about
            // whether the row has data of the month.
            var entered = aliases
                .Where(a => !snapshot.ColumnsById.TryGetValue(a.ColumnDefId, out var column)
                            || column.DataType != Domain.Enums.CellDataType.Calculated)
                .ToList();
            var editable = entered
                .Where(a => snapshot.ColumnsById.TryGetValue(a.ColumnDefId, out var column) && !column.IsReadOnly)
                .Select(a => a.Alias)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            activityAliases = editable.Count > 0
                ? editable
                : entered.Select(a => a.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var inputs = new List<CalculationInput>(rowKeys.Count);

        foreach (var rowKey in rowKeys)
        {
            if (!rowIds.TryGetValue(rowKey, out var rowId))
            {
                continue;
            }

            var arguments = byRow.TryGetValue(rowId, out var cells)
                ? cells
                    .Where(c => snapshot.ColumnsById.ContainsKey(c.Address.ColumnDefId))
                    .Select(c => new CalculationArgument(
                        // ⚠ Ім'я аргументу — це КОД колонки, а не її ідентифікатор: формула
                        // методології пише `@Jan`, і зіставлення за числом зробило б її
                        // залежною від конкретного шаблону, тобто непереносною.
                        snapshot.ColumnsById[c.Address.ColumnDefId].Code,
                        c.Value.ValueNumeric,
                        c.Value.ValueString,

                        // Одиниця береться з КОМІРКИ, якщо вона там є
                        // (ФВ-16.8), інакше з колонки. Значення зберігається в
                        // одиниці джерела — конверсія на межі, не в сховищі
                        // (ФВ-16.10, D-79).
                        c.Value.ValueUnitId ?? snapshot.ColumnsById[c.Address.ColumnDefId].UnitId,

                        // Id запису з `Lookup`-комірки — `EntryRef` для `REGFIND`,
                        // `REGFIELD`, `ROW.X = @Arg` (§5.3). Інша комірка його не має.
                        //
                        // ✎ L2-3: id віддається ЗАВЖДИ. Чи бачить його ФОРМУЛА, вирішує
                        // `GenericCalculationModule.ToValue` за режимом: у `Legacy` формули
                        // лишаються побітно такими, як до RT-23a (D-161), а ПРАВИЛО
                        // категорії бачить id в обох режимах (розширення D-161).
                        c.Value.ValueRegistryEntryId,

                        // ✎ DESIGN-sg-flaring §5.2a: дата `Date`-комірки (час події) — для `registry as of` і `row.X`
                        // скрипта; рушій формул її не читає.
                        c.Value.ValueDate))
                    .ToList()
                : [];

            if (aliases.Count > 0 && cells is not null)
            {
                arguments = WithAliases(arguments, cells, aliases, snapshot);
            }

            inputs.Add(new CalculationInput(
                methodology,
                instance.DocumentId,
                tableInstanceId,
                periodKey,
                rowKey,
                // AN-5: похідні аргументи події факела (Total/Duration/FlareUnitMode/…) — лише для рядка
                // події й лише там, де колонки з тим самим кодом немає; нових запитів нема.
                FlareEventArguments.Derive(arguments))
            {
                ActivityAliases = activityAliases,
                TableDefId = instance.TableDefId,
            });
        }

        return inputs;
    }

    /// <summary>
    /// ✎ LAND-YEAR L2a: додає аргументи псевдонімів місяця прогону — ім'я псевдоніма, значення комірки його колонки в
    /// цьому рядку (той самий вигляд аргументу, що й для колонки: одиниця комірки або колонки, id запису довідника).
    /// </summary>
    /// <remarks>
    /// Незаповнена колонка-ціль — аргументу немає (як і для незаповненої колонки). Ім'я, що вже є серед аргументів (код
    /// живої колонки), не перекривається: публікація таке відхиляє (<c>monthInputAliasInvalid</c>), а тут перемагає
    /// колонка — правда комірки важливіша за псевдонім.
    /// </remarks>
    private static List<CalculationArgument> WithAliases(
        List<CalculationArgument> arguments,
        List<CellRecord> cells,
        IReadOnlyList<Domain.Entities.Configuration.MonthInputAlias> aliases,
        Domain.Entities.Configuration.TemplateVersionSnapshot snapshot)
    {
        var names = arguments.Select(a => a.ArgumentCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byColumn = new Dictionary<int, CellRecord>(cells.Count);
        foreach (var cell in cells)
        {
            byColumn.TryAdd(cell.Address.ColumnDefId, cell);
        }

        foreach (var alias in aliases)
        {
            if (names.Contains(alias.Alias) || !byColumn.TryGetValue(alias.ColumnDefId, out var cell))
            {
                continue;
            }

            names.Add(alias.Alias);
            arguments.Add(new CalculationArgument(
                alias.Alias,
                cell.Value.ValueNumeric,
                cell.Value.ValueString,
                cell.Value.ValueUnitId
                    ?? (snapshot.ColumnsById.TryGetValue(alias.ColumnDefId, out var column) ? column.UnitId : null),
                cell.Value.ValueRegistryEntryId,

                // ✎ SGF AC-5 (огляд b13, F1-3): дата Date-колонки місяця доходить і через псевдонім — інакше
                // `registry as of row.<Псевдонім>` відхиляв би КОЖЕН рядок як «дата порожня». Скрипт без речення її не бачить
                // (F1-2), рушій формул не читає.
                cell.Value.ValueDate));
        }

        return arguments;
    }
}
