using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Recalculation;

/// <summary>
/// Що змінилося в іншому періоді документа: номер періоду-джерела в році, таблиця й колонка.
/// </summary>
/// <param name="SourceSequence">Номер періоду-джерела в році (<c>PeriodKey.Sequence</c>).</param>
/// <param name="TableDefId">Таблиця, у якій змінилася колонка.</param>
/// <param name="ColumnDefId">Змінена колонка.</param>
/// <param name="OwnerInput">
/// Q-17: змінено ВВЕДЕНИЙ стовпець таблиці «місяці в колонках», чиї значення читають усі екземпляри року через
/// роутер власності: читачі — формули ІНШИХ періодів із залежністю-коміркою з зсувом 0 на цю колонку.
/// </param>
public readonly record struct CrossPeriodSource(
    int SourceSequence, int TableDefId, int ColumnDefId, bool OwnerInput = false);

/// <summary>
/// Зворотний індекс МІЖПЕРІОДНИХ залежностей формул: хто читає змінену колонку з іншого періоду
/// (WW-03, закриття G2 дизайну).
/// </summary>
/// <remarks>
/// ⛔ <see cref="RecalculationPlanBuilder"/> навмисно не кладе міжперіодне ребро в зворотний індекс
/// плану: план адресує комірки ОДНОГО періоду. Без цього класу правка січня не перераховувала б
/// формулу лютого з <c>[Period:-1]</c> (і 7.0 періоду m, що читає <c>[Period:#k]</c>) — число
/// лишалося б старим без жодної помилки. Тут рахується лише «хто» і «який період»; саме
/// перерахунок — <see cref="RecalculationService.RecalculateFromOtherPeriodsAsync"/>.
/// <para>
/// ⚠ Точність — до колонки таблиці, а не до рядка: одна правка не коштує розбору рядків інших
/// періодів, а зайвий перерахунок формули дешевший за пропущений.
/// </para>
/// </remarks>
public static class CrossPeriodReaders
{
    private const byte CrossPeriodKind = 3;
    private const byte AbsoluteKind = 5;
    private const byte CellKind = 0;

    /// <summary>
    /// Номери періодів року, формули яких читають змінені колонки з періоду <paramref name="sourceSequence"/>.
    /// </summary>
    /// <param name="dependencies">Граф залежностей версії шаблону.</param>
    /// <param name="changed">Змінені колонки періоду-джерела.</param>
    /// <param name="sourceSequence">Період, у якому сталася зміна.</param>
    /// <param name="existingSequences">Періоди року, які існують у документі.</param>
    /// <returns>Номери періодів-читачів; без самого джерела.</returns>
    public static IReadOnlySet<int> ReaderSequences(
        IReadOnlyList<FormulaDependency> dependencies,
        IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed,
        int sourceSequence,
        IReadOnlyCollection<int> existingSequences)
        => ReaderSequences(dependencies, changed, [], sourceSequence, existingSequences);

    /// <summary>
    /// Q-17: номери періодів-читачів із урахуванням змінених ВВЕДЕНИХ стовпців таблиць «місяці в колонках»,
    /// чиє значення живе в одному екземплярі (власник) і читається з усіх інших через роутер власності.
    /// </summary>
    /// <param name="dependencies">Граф залежностей версії шаблону.</param>
    /// <param name="changed">Змінені колонки періоду-джерела (міжперіодні ребра зі зсувом ≠ 0).</param>
    /// <param name="routedInputs">
    /// Змінені введені стовпці таблиць із маршрутизацією: таблиця, колонка, номер місяця колонки
    /// (<c>ColumnDef.MonthNumber</c>; <c>null</c> — не-місячний стовпець, власник якого — якір року).
    /// </param>
    /// <param name="sourceSequence">Період, у якому відбувся каскад (там формули вже перераховано локально).</param>
    /// <param name="existingSequences">Періоди року, які існують у документі.</param>
    /// <returns>Months that read it; the source itself only when it reads the routed column through another month.</returns>
    /// <remarks>
    /// ⛔ Нове правило: залежність-комірка (<c>DependsOnKind = 0</c>) зі зсувом <c>null</c>/0 на змінену введену колонку
    /// робить читачем КОЖЕН наявний період року, окрім джерела. Раніше такий читач був би «сам собі»: комірку
    /// власника читали лише з власного екземпляра, а тепер значення M{m} видно у зрізі кожного екземпляра року.
    /// Виключається лише період каскаду: коли правку зроблено з перегляду іншого періоду, власник місячного
    /// стовпця (<c>MonthNumber</c>) теж серед читачів — його власний прогін не залежить від того, хто поставив каскад.
    /// <c>MonthNumber</c> тут довідковий: правило не звужується ним, бо «зайвий перерахунок дешевший за пропущений».
    /// <para>A formula that reads the column with an offset or in a fixed month: <see cref="ReadsKeptOncePerYear"/>.</para>
    /// </remarks>
    public static IReadOnlySet<int> ReaderSequences(
        IReadOnlyList<FormulaDependency> dependencies,
        IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed,
        IReadOnlyCollection<(int TableDefId, int ColumnDefId, int? MonthNumber)> routedInputs,
        int sourceSequence,
        IReadOnlyCollection<int> existingSequences)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentNullException.ThrowIfNull(routedInputs);
        ArgumentNullException.ThrowIfNull(existingSequences);

        var result = new SortedSet<int>();
        var existing = existingSequences as ISet<int> ?? new HashSet<int>(existingSequences);

        foreach (var dependency in dependencies)
        {
            if (dependency.FormulaDefId is not null && routedInputs.Any(input => ReadsRouted(dependency, input.TableDefId, input.ColumnDefId)))
            {
                result.UnionWith(existing.Where(
                    month => ReadsKeptOncePerYear(dependency.DependsOnKind, dependency.PeriodOffset, month, sourceSequence)));
            }
        }

        if (changed.Count == 0)
        {
            return result;
        }

        foreach (var dependency in dependencies)
        {
            if (dependency.FormulaDefId is null
                || dependency.PeriodOffset is not { } value
                || value == 0
                || !Matches(dependency, changed))
            {
                continue;
            }

            switch (dependency.DependsOnKind)
            {
                case CrossPeriodKind:
                    // Читач у періоді r читає r+value; джерело s ⇒ r = s − value.
                    var reader = sourceSequence - value;
                    if (reader != sourceSequence && existing.Contains(reader))
                    {
                        result.Add(reader);
                    }

                    break;

                case AbsoluteKind when value == sourceSequence:
                    // Формула шаблону — одна на всі періоди: читач — будь-який інший період року.
                    foreach (var sequence in existing)
                    {
                        if (sequence != sourceSequence)
                        {
                            result.Add(sequence);
                        }
                    }

                    break;

                default:
                    break;
            }
        }

        return result;
    }

    /// <summary>
    /// Формули періоду-читача <paramref name="readerSequence"/>, що читають наведені зміни, плюс усі
    /// їхні залежні в межах періоду; без знімків.
    /// </summary>
    /// <param name="dependencies">Граф залежностей версії шаблону.</param>
    /// <param name="sources">Що змінилося в інших періодах.</param>
    /// <param name="readerSequence">Період, що перераховується.</param>
    /// <param name="plan">План цього періоду (залежні формули, порядок, знімки).</param>
    /// <param name="liveFormulas">Формули версії, які існують (не видалені).</param>
    /// <returns>Формули у порядку обчислення.</returns>
    public static List<int> Targets(
        IReadOnlyList<FormulaDependency> dependencies,
        IReadOnlyCollection<CrossPeriodSource> sources,
        int readerSequence,
        RecalculationPlan plan,
        IEnumerable<int> liveFormulas)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(liveFormulas);

        var live = liveFormulas as ISet<int> ?? new HashSet<int>(liveFormulas);
        return WithDependents(DirectlyAffected(dependencies, sources, readerSequence, live), plan);
    }

    /// <summary>The formulas and everything that is calculated from them within the month, in the order of evaluation; no snapshots.</summary>
    internal static List<int> WithDependents(HashSet<int> affected, RecalculationPlan plan)
    {
        // Транзитивне розкриття — те саме, що в `RecalculationService.Plan`: формула, яка читає
        // результат брудної формули, теж брудна.
        var growing = true;
        while (growing)
        {
            growing = false;
            foreach (var formulaId in affected.ToList())
            {
                foreach (var dependent in plan.DependentsOfFormula(formulaId))
                {
                    if (affected.Add(dependent))
                    {
                        growing = true;
                    }
                }
            }
        }

        var ordered = affected.Where(id => !plan.IsSnapshot(id)).ToList();
        ordered.Sort((a, b) => plan.EvaluationOrder(a).CompareTo(plan.EvaluationOrder(b)));

        return ordered;
    }

    /// <summary>
    /// L1 (затримка перерахунку): чи матиме період-читач <paramref name="readerSequence"/> хоч одну ціль —
    /// тобто чи варто ставити задачу. Це ТОЙ САМИЙ відбір, що й <see cref="Targets"/> (спільний
    /// <see cref="DirectlyAffected"/>), без плану: транзитивні залежні лише ДОДАЮТЬ цілі до прямих, тож порожні
    /// прямі цілі ⇒ порожній <see cref="Targets"/> ⇒ задача повернулася б з <c>written = 0</c>.
    /// </summary>
    /// <param name="dependencies">Граф залежностей версії шаблону ПЕРІОДУ-ЧИТАЧА.</param>
    /// <param name="sources">Що змінилося в інших періодах.</param>
    /// <param name="readerSequence">Період-читач.</param>
    /// <param name="liveFormulaTables">Живі (не видалені) формули версії → таблиця формули.</param>
    /// <param name="presentTables">Таблиці, що мають екземпляр у періоді-читачі.</param>
    /// <returns><c>true</c>, якщо хоч одна пряма ціль живе в таблиці, яка є в періоді-читачі.</returns>
    /// <remarks>
    /// ⛔ Таблиця формули без екземпляра в періоді: <c>RecalculationService</c> такої цілі не пише
    /// («рахувати нема куди»), тому вона не робить період читачем. Безпечно лише ДО того, як
    /// відкинути період; версії з Rollup/Check (<c>HasActiveRollupOrCheck</c>) викликач не відсікає взагалі.
    /// </remarks>
    public static bool HasTargets(
        IReadOnlyList<FormulaDependency> dependencies,
        IReadOnlyCollection<CrossPeriodSource> sources,
        int readerSequence,
        IReadOnlyDictionary<int, int> liveFormulaTables,
        IReadOnlySet<int> presentTables)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(liveFormulaTables);
        ArgumentNullException.ThrowIfNull(presentTables);

        var live = new HashSet<int>(liveFormulaTables.Keys);

        return DirectlyAffected(dependencies, sources, readerSequence, live)
            .Any(id => presentTables.Contains(liveFormulaTables[id]));
    }

    /// <summary>Формули, що напряму читають зміни інших періодів (до транзитивного розкриття).</summary>
    private static HashSet<int> DirectlyAffected(
        IReadOnlyList<FormulaDependency> dependencies,
        IReadOnlyCollection<CrossPeriodSource> sources,
        int readerSequence,
        ISet<int> live)
    {
        var affected = new HashSet<int>();

        foreach (var dependency in dependencies)
        {
            if (dependency.FormulaDefId is not { } formulaId || !live.Contains(formulaId))
            {
                continue;
            }

            // Q-17: a column that one month keeps for the whole year.
            if (sources.Any(s => s.OwnerInput
                                 && ReadsKeptOncePerYear(dependency.DependsOnKind, dependency.PeriodOffset, readerSequence, s.SourceSequence)
                                 && ReadsRouted(dependency, s.TableDefId, s.ColumnDefId)))
            {
                affected.Add(formulaId);
                continue;
            }

            if (dependency.PeriodOffset is not { } value || value == 0)
            {
                continue;
            }

            foreach (var source in sources)
            {
                if (source.OwnerInput)
                {
                    continue;
                }

                var readsSource = dependency.DependsOnKind switch
                {
                    CrossPeriodKind => readerSequence + value == source.SourceSequence,
                    AbsoluteKind => value == source.SourceSequence && readerSequence != source.SourceSequence,
                    _ => false,
                };

                if (readsSource
                    && dependency.TableDefId == source.TableDefId
                    && ReadsColumn(dependency, source.ColumnDefId))
                {
                    affected.Add(formulaId);
                    break;
                }
            }
        }

        return affected;
    }

    /// <summary>
    /// Змінені колонки, які хоч одна формула читає через міжперіодне ребро, — те, що варто нести
    /// в задачу періоду-читача (решта нічого там не змінить).
    /// </summary>
    /// <param name="dependencies">Граф залежностей версії шаблону.</param>
    /// <param name="changed">Змінені колонки періоду-джерела.</param>
    /// <returns>Підмножина <paramref name="changed"/>.</returns>
    public static List<(int TableDefId, int ColumnDefId)> ReadAcrossPeriods(
        IReadOnlyList<FormulaDependency> dependencies,
        IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(changed);

        var result = new List<(int TableDefId, int ColumnDefId)>();
        foreach (var column in changed)
        {
            foreach (var dependency in dependencies)
            {
                if (dependency.FormulaDefId is not null
                    && dependency.DependsOnKind is CrossPeriodKind or AbsoluteKind
                    && dependency.PeriodOffset is not null and not 0
                    && dependency.TableDefId == column.TableDefId
                    && ReadsColumn(dependency, column.ColumnDefId))
                {
                    result.Add(column);
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Whether a formula of the month <paramref name="reader"/> reads a column that one month keeps for the whole year, after an edit on the page of
    /// <paramref name="source"/>.
    /// </summary>
    /// <param name="kind"><c>FormulaDependency.DependsOnKind</c>.</param>
    /// <param name="offset"><c>FormulaDependency.PeriodOffset</c>: the offset, or the number of the fixed month.</param>
    /// <param name="reader">Number of the month in the year.</param>
    /// <param name="source">Number of the month where the pass of the edit ran.</param>
    /// <remarks>
    /// ⛔ The page of every month shows the same value, so <c>[Period:-1]</c> and <c>[Period:#k]</c> give it whatever the offset is: not only the month
    /// after the source reads the change. The month of the source is a reader as well: its own pass follows only the formulas that read its own page.
    /// </remarks>
    public static bool ReadsKeptOncePerYear(byte kind, short? offset, int reader, int source)
        => kind switch
        {
            CellKind => offset is null or 0 && reader != source,
            CrossPeriodKind => offset is { } value && value != 0 && reader + value >= 1, // Before the first month there is another year.
            AbsoluteKind => offset is not null and not 0,
            _ => false,
        };

    /// <summary>Whether the dependency reads the routed column; one without a column reads the whole table.</summary>
    private static bool ReadsRouted(FormulaDependency dependency, int tableDefId, int columnDefId)
        => dependency.TableDefId == tableDefId
           && (dependency.DependsOnKind == CellKind
               ? dependency.ColumnDefId is null || dependency.ColumnDefId == columnDefId
               : ReadsColumn(dependency, columnDefId));

    /// <summary>
    /// Q-17: the changed columns kept once a year that a formula reads: on the page of its own month, with an offset, or in a fixed month. They are
    /// worth carrying to the months that read them.
    /// </summary>
    /// <param name="dependencies">Граф залежностей версії шаблону.</param>
    /// <param name="routedInputs">Змінені введені стовпці таблиць «місяці в колонках».</param>
    /// <returns>Підмножина <paramref name="routedInputs"/>.</returns>
    public static List<(int TableDefId, int ColumnDefId, int? MonthNumber)> ReadsRoutedInput(
        IReadOnlyList<FormulaDependency> dependencies,
        IReadOnlyCollection<(int TableDefId, int ColumnDefId, int? MonthNumber)> routedInputs)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(routedInputs);

        var result = new List<(int TableDefId, int ColumnDefId, int? MonthNumber)>();
        foreach (var input in routedInputs)
        {
            foreach (var dependency in dependencies)
            {
                if (dependency.FormulaDefId is not null
                    && (dependency.DependsOnKind == CellKind
                        ? dependency.PeriodOffset is null or 0
                        : dependency.DependsOnKind is CrossPeriodKind or AbsoluteKind && dependency.PeriodOffset is not null and not 0)
                    && ReadsRouted(dependency, input.TableDefId, input.ColumnDefId))
                {
                    result.Add(input);
                    break;
                }
            }
        }

        return result;
    }

    private static bool Matches(
        FormulaDependency dependency, IReadOnlyCollection<(int TableDefId, int ColumnDefId)> changed)
    {
        foreach (var (tableDefId, columnDefId) in changed)
        {
            if (dependency.TableDefId == tableDefId && ReadsColumn(dependency, columnDefId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// ✎ C-11: чи читає ребро колонку. Предикатне посилання (<c>RowKey = null</c>, <c>FilterJson</c>) читає рядки за
    /// УМОВОЮ, колонок якої в графі немає (<c>RecalculationReadScope</c>), — тож його будить будь-яка колонка його
    /// таблиці (зайвий перерахунок дешевший за пропущений).
    /// </summary>
    private static bool ReadsColumn(FormulaDependency dependency, int columnDefId) => dependency.ReadsColumn(columnDefId);
}
