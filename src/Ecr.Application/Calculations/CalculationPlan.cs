// src/Ecr.Application/Calculations/CalculationPlan.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations;

/// <summary>
/// Розклад прогону: методології, розбиті на **пакети** залежностей.
/// </summary>
/// <remarks>
/// ⚠ Пакет — це не «група для зручності», а те, що робить бюджет досяжним.
/// Повний річний перерахунок має вкластися в 10 хвилин проти 20 у чинній
/// системі (ПРД-13, D-63), тобто «не гірше» тут не працює. Методології одного
/// пакета незалежні між собою за побудовою, отже виконуються паралельно;
/// послідовний прогін у бюджет не вкладається.
/// <para>
/// Клас **чистий**: жодного сховища, жодного часу. Розклад мусить бути
/// однаковим у прогоні, у симуляції і в тесті — інакше «те саме» обчислення
/// давало б різний порядок і різні числа на межах округлення.
/// </para>
/// </remarks>
public static class CalculationPlan
{
    /// <summary>Розбиває методології на пакети.</summary>
    /// <param name="nodes">Методології з переліком тих, від яких вони залежать.</param>
    /// <returns>Пакети в порядку виконання.</returns>
    /// <exception cref="Errors.BusinessRuleException">
    /// Цикл у залежностях — <c>ECR-TMPL-4221</c>.
    /// </exception>
    public static IReadOnlyList<CalculationBatch> Build(IReadOnlyList<CalculationNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        // ⛔ P2-1: одна версія методології, прив'язана до кількох колонок/таблиць документа,
        // приходить кількома вузлами з тим самим ключем — `ToDictionary` падав («same key already
        // added»), задача робила 4 спроби, а результатів не було. Вузли однієї версії зливаються
        // (залежності — об'єднанням): версія в розкладі одна, а всі її прив'язки виконує викликач.
        var pending = nodes
            .GroupBy(n => n.MethodologyVersionId)
            .ToDictionary(
                g => g.Key,
                g => new HashSet<int>(g
                    .SelectMany(n => n.DependsOn)
                    .Where(d => nodes.Any(x => x.MethodologyVersionId == d))));

        var batches = new List<CalculationBatch>();
        var done = new HashSet<int>();

        while (pending.Count > 0)
        {
            // Готові — ті, чиї залежності вже пораховані. Усі вони незалежні
            // між собою, і саме тому їх можна рахувати одночасно.
            var ready = pending
                .Where(p => p.Value.All(done.Contains))
                .Select(p => p.Key)
                .OrderBy(id => id)
                .ToList();

            if (ready.Count == 0)
            {
                // ⛔ Цикл — відмова, а не «порахуємо як вийде». Порядок, узятий
                // навмання, дав би числа, які змінюються між прогонами.
                var cycle = pending.Keys.Order().ToList();
                throw new Errors.BusinessRuleException(
                    "ECR-TMPL-4221",
                    "Методології утворюють цикл залежностей: "
                    + string.Join(", ", cycle),
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-4221.methodologyCycle",
                        ["cycleLength"] = cycle.Count.ToString(CultureInfo.InvariantCulture),
                        ["methodologyVersionIds"] = cycle,
                    });
            }

            batches.Add(new CalculationBatch(batches.Count, ready));

            foreach (var id in ready)
            {
                done.Add(id);
                pending.Remove(id);
            }
        }

        return batches;
    }
}

/// <summary>Методологія в розкладі прогону.</summary>
/// <param name="MethodologyVersionId">Версія, яка рахує.</param>
/// <param name="DependsOn">Версії, результати яких їй потрібні.</param>
public sealed record CalculationNode(int MethodologyVersionId, IReadOnlyList<int> DependsOn);

/// <summary>
/// Пакет розкладу: методології, що виконуються одночасно.
/// </summary>
/// <remarks>
/// ⚠ Названо «пакетом», а не «рівнем», навмисно: <c>CalculationLevel</c> у
/// цій системі вже означає **рівень драбини виразності** (конфігурація,
/// скрипт, модуль — ФВ-13.5). Два різні поняття під одним іменем читалися б
/// як одне, і питання «якого рівня ця методологія» мало б дві відповіді.
/// </remarks>
/// <param name="Ordinal">Номер пакета; нульовий не має залежностей.</param>
/// <param name="MethodologyVersionIds">Версії цього пакета.</param>
public sealed record CalculationBatch(int Ordinal, IReadOnlyList<int> MethodologyVersionIds);

/// <summary>
/// Профіль прогону по модулях (<c>calc.CalculationRun.ModulesProfileJson</c>).
/// </summary>
/// <remarks>
/// ⚠ Заповнюється **завжди**, а не лише в діагностичному режимі. Бюджет 10
/// хвилин — вимога, а не результат заміру, і без профілю невідомо, звідки
/// брати різницю з двадцятьма (питання J-1). Очікується, що топ-5 модулів
/// дають ~80 % часу; оптимізувати треба саме їх, а не те, що здається
/// повільним.
/// </remarks>
public sealed class ModuleProfile
{
    private readonly Dictionary<string, ModuleStat> _stats = new(StringComparer.Ordinal);
    private readonly List<UnmatchedRow> _unmatched = [];
    private readonly List<RejectedRow> _rejected = [];
    private readonly List<RejectedRow> _missingInputs = [];
    private readonly Dictionary<RejectedRow, IReadOnlyList<string>> _missingArguments = [];
    private readonly List<int> _skippedUnpublished = [];
    private readonly HashSet<long> _evaluatedTables = [];
    private readonly List<StepErrorRow> _stepErrors = [];
    private readonly List<InactiveRowsSummary> _inactive = [];
    private readonly List<RowStatusInput> _rowStatuses = [];
    private readonly SortedSet<int> _foreignOwnerReads = [];
    private readonly List<HeldYearColumn> _heldYearColumns = [];
    private readonly List<CompositionRead> _compositionReads = [];
    private readonly List<HiddenOwnerNote> _hiddenOwners = [];
    private bool _hiddenGivesReason;
    private readonly SortedSet<int> _stepsRecorded = [];
    private readonly SortedSet<int> _stepsNotRecorded = [];
    private bool _traceFactKnown;
    private string? _inputsScope;
    private SheetMoments? _sheets;
    private NumbersSince? _numbersSince;
    private NumbersBeforeApproval? _numbersBeforeApproval;

    /// <summary>Ключ <c>inputsScope</c> профілю: прогін перерахував усі не затверджені прив'язки періоду документа.</summary>
    public const string DocumentInputsScope = "doc";

    /// <summary>Ключ <c>inputsScope</c> профілю для прогону області одного аркуша.</summary>
    /// <param name="sheetDefId">Аркуш області.</param>
    /// <returns>Значення ключа.</returns>
    public static string SheetInputsScope(int sheetDefId)
        => OneSheet + sheetDefId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Start of the scope of a run of one sheet; the id of the sheet follows.</summary>
    public const string OneSheet = "sheet:";

    /// <summary>
    /// ✎ integ-recalc-chain (AC-1, B79): що прогін ПЕРЕРАХУВАВ у періоді документа — <see cref="DocumentInputsScope"/> (усе, крім
    /// затверджених аркушів, які B79 не перераховує ніколи) чи <see cref="SheetInputsScope"/> (область аркуша). План кнопки року
    /// міряє входи від старту такого прогону, а не від <c>InputsAsOfUtc</c>, зниженого перенесенням: перенесене (затверджене чи
    /// поза областю) те саме натискання перенесе знову. Колонки для цього немає (міграція), тож — ключ профілю, як
    /// <c>missingInputs</c> і <c>traceSteps</c>. Немає ключа (старий прогін, прохід читача, кілька документів) — обережно,
    /// від <c>InputsAsOfUtc</c>.
    /// </summary>
    /// <param name="scope">Значення ключа.</param>
    public void RecordInputsScope(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        _inputsScope = scope;
    }

    /// <summary>✎ integ-recalc-chain: записана область входів (<see cref="RecordInputsScope"/>); <c>null</c> — немає.</summary>
    public string? InputsScope => _inputsScope;

    /// <summary>A partial run: since when the numbers of each sheet hold what was entered.</summary>
    /// <param name="sheets">The moments.</param>
    public void RecordSheets(SheetMoments sheets) => _sheets = sheets;

    /// <summary>A partial run: since when the sheets hold their own numbers and those of each other.</summary>
    /// <param name="numbers">The moments.</param>
    public void RecordNumbersSince(NumbersSince numbers) => _numbersSince = numbers;

    /// <summary>Adds <see cref="NumbersSince.First"/> to what was recorded; without a record nothing.</summary>
    /// <param name="first">The value; <c>null</c> - nothing to add.</param>
    public void RecordFirstRun(string? first)
    {
        if (first is not null)
        {
            _numbersSince = _numbersSince?.WithFirst(first);
        }
    }

    /// <summary>
    /// F419: the run kept a number all months share for an approved month. A run of the whole month gets a record of its own, a partial one adds to its record.
    /// Said anew by each attempt to make the run the current one.
    /// </summary>
    /// <param name="startedAt">Start of the run; <c>null</c> - nothing kept.</param>
    /// <param name="before">Of a partial run: since when it vouched for the month before the kept number moved that back.</param>
    public void RecordKeptNumbers(DateTime? startedAt, DateTime? before = null)
    {
        if (_numbersSince is null or { Kept: true })
        {
            _numbersSince = startedAt is { } at ? NumbersSince.OfWholeMonthWithKept(at) : null;
        }
        else if (before is { } moment)
        {
            _numbersSince = _numbersSince.WithKept(moment);
        }
    }

    /// <summary>A run of the first month of a year: when the sheets were calculated before a month of theirs was approved.</summary>
    /// <param name="numbers">The moments.</param>
    public void RecordNumbersBeforeApproval(NumbersBeforeApproval numbers) => _numbersBeforeApproval = numbers;

    /// <summary>Which columns of the month got other numbers, run by run; set before the run becomes current.</summary>
    public MonthNumbersHistory? NumbersHistory { get; set; }

    /// <summary>Записує виконання одного модуля.</summary>
    /// <param name="moduleCode">Код модуля.</param>
    /// <param name="elapsed">Витрачений час.</param>
    /// <param name="rows">Скільки рядків оброблено.</param>
    public void Record(string moduleCode, TimeSpan elapsed, int rows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleCode);

        var stat = _stats.TryGetValue(moduleCode, out var existing)
            ? existing
            : new ModuleStat(moduleCode, TimeSpan.Zero, 0, 0);

        _stats[moduleCode] = stat with
        {
            Elapsed = stat.Elapsed + elapsed,
            Rows = stat.Rows + rows,
            Calls = stat.Calls + 1,
        };
    }

    /// <summary>Домішує статистику іншого профілю (напр. іншого документа) у цей.</summary>
    /// <remarks>
    /// ⚠ Не через <see cref="Record"/> у циклі: той рахує кожен виклик як
    /// один (<c>Calls + 1</c>), тож так узятий чужий <c>Calls</c> загубився б,
    /// якщо модуль у джерелі викликався більш ніж раз. Тут складаються
    /// сирі лічильники обох профілів (Q-151/Q-162: перерахунок кількох
    /// документів в одному прогоні зводить їхні профілі в один).
    /// </remarks>
    public void Merge(ModuleProfile other)
    {
        ArgumentNullException.ThrowIfNull(other);

        _unmatched.AddRange(other._unmatched);
        _rejected.AddRange(other._rejected);
        _missingInputs.AddRange(other._missingInputs);
        _stepErrors.AddRange(other._stepErrors);
        _inactive.AddRange(other._inactive);
        _heldYearColumns.AddRange(other._heldYearColumns);
        _compositionReads.AddRange(other._compositionReads);
        _hiddenOwners.AddRange(other._hiddenOwners);
        _hiddenGivesReason |= other._hiddenGivesReason;
        _rowStatuses.AddRange(other._rowStatuses);
        foreach (var (row, arguments) in other._missingArguments)
        {
            _missingArguments.TryAdd(row, arguments);
        }

        _evaluatedTables.UnionWith(other._evaluatedTables);
        _foreignOwnerReads.UnionWith(other._foreignOwnerReads);
        if (other._traceFactKnown)
        {
            RecordTraceSteps(other._stepsRecorded, other._stepsNotRecorded);
        }

        RecordSkippedUnpublished(other._skippedUnpublished);

        foreach (var stat in other._stats.Values)
        {
            var existing = _stats.TryGetValue(stat.Code, out var found)
                ? found
                : new ModuleStat(stat.Code, TimeSpan.Zero, 0, 0);

            _stats[stat.Code] = existing with
            {
                Elapsed = existing.Elapsed + stat.Elapsed,
                Rows = existing.Rows + stat.Rows,
                Calls = existing.Calls + stat.Calls,
            };
        }
    }

    /// <summary>Статистика по модулях, від найповільнішого.</summary>
    public IReadOnlyList<ModuleStat> Stats
        => _stats.Values.OrderByDescending(s => s.Elapsed).ToList();

    /// <summary>Чи є хоч один запис.</summary>
    public bool IsEmpty => _stats.Count == 0;

    /// <summary>Рядки, яким не підійшло жодне правило жодної прив'язки таблиці (L-4).</summary>
    public IReadOnlyList<UnmatchedRow> UnmatchedRows => _unmatched;

    /// <summary>Записує рядки без правила.</summary>
    /// <param name="rows">Рядки без правила.</param>
    public void RecordUnmatched(IEnumerable<UnmatchedRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        _unmatched.AddRange(rows);
    }

    /// <summary>
    /// Екземпляри таблиць, чиї рядки прохід зіставив з правилами (AN-69), зокрема без жодного рядка без правила.
    /// У JSON профілю не потрапляє: потрібні лише для заміни <c>calc.CalculationIssue</c> у транзакції завершення.
    /// </summary>
    public IReadOnlyCollection<long> EvaluatedTables => _evaluatedTables;

    /// <summary>Записує екземпляри таблиць, чиї рядки зіставлено з правилами.</summary>
    /// <param name="tableInstanceIds">Екземпляри таблиць.</param>
    public void RecordEvaluatedTables(IEnumerable<long> tableInstanceIds)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        _evaluatedTables.UnionWith(tableInstanceIds);
    }

    /// <summary>
    /// Прибирає діагностику рядків (без правила, відхилені) і позначку «таблицю зіставлено» для таблиць, які прохід бачив
    /// не всіма прив'язаними методологіями (решта перенесена з попереднього прогону): їхні проблеми лишаються від
    /// останнього повного проходу, а не замінюються неповними.
    /// </summary>
    /// <param name="tableInstanceIds">Екземпляри таблиць.</param>
    public void ExcludeTables(IReadOnlySet<long> tableInstanceIds)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);

        _unmatched.RemoveAll(r => tableInstanceIds.Contains(r.TableInstanceId));
        _rejected.RemoveAll(r => tableInstanceIds.Contains(r.TableInstanceId));
        _missingInputs.RemoveAll(r => tableInstanceIds.Contains(r.TableInstanceId));
        _stepErrors.RemoveAll(e => tableInstanceIds.Contains(e.Row.TableInstanceId));
        _compositionReads.RemoveAll(r => tableInstanceIds.Contains(r.Row.TableInstanceId));
        _hiddenOwners.RemoveAll(n => tableInstanceIds.Contains(n.Row.TableInstanceId));
        _inactive.RemoveAll(t => tableInstanceIds.Contains(t.TableInstanceId));
        _rowStatuses.RemoveAll(r => tableInstanceIds.Contains(r.TableInstanceId));
        foreach (var row in _missingArguments.Keys.Where(r => tableInstanceIds.Contains(r.TableInstanceId)).ToList())
        {
            _missingArguments.Remove(row);
        }

        _evaluatedTables.ExceptWith(tableInstanceIds);
    }

    /// <summary>
    /// ✎ LAND-YEAR L2b: періоди-власники, чиї результати цей прогін читав методологіями-скриптами (колонки <c>Calculated</c>
    /// з чужим власником). Число читача залежить від прогону періоду-власника — див. <c>RecalculationJob</c>.
    /// </summary>
    public IReadOnlyCollection<int> ForeignOwnerReads => _foreignOwnerReads;

    /// <summary>Записує періоди-власники, чиї результати читав прогін.</summary>
    /// <param name="ownerPeriods">Ключі періодів-власників.</param>
    public void RecordForeignOwnerReads(IEnumerable<int> ownerPeriods)
    {
        ArgumentNullException.ThrowIfNull(ownerPeriods);

        _foreignOwnerReads.UnionWith(ownerPeriods);
    }

    /// <summary>Columns of the whole year whose new numbers were not written, because an approved month shows them. Not in the JSON.</summary>
    public IReadOnlyList<HeldYearColumn> HeldYearColumns => _heldYearColumns;

    /// <summary>Records held columns (<see cref="HeldYearResults"/>).</summary>
    /// <param name="columns">Columns where a number would be another one.</param>
    public void RecordHeldYearColumns(IEnumerable<HeldYearColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);

        _heldYearColumns.AddRange(HeldYearColumn.PerColumn(columns).OrderBy(c => c.TableInstanceId).ThenBy(c => c.ColumnCode, StringComparer.Ordinal));
    }

    /// <summary>Wrong gas compositions the tables were calculated with, a bounded number for each table. Not in the JSON.</summary>
    public IReadOnlyList<CompositionRead> CompositionReads => _compositionReads;

    /// <summary>Records the wrong gas compositions read (<see cref="CompositionRead.PerTable"/>).</summary>
    /// <param name="reads">All reads of a document.</param>
    public void RecordCompositionReads(IEnumerable<CompositionRead> reads)
        => _compositionReads.AddRange(CompositionRead.PerTable(reads));

    /// <summary>What the tables were told about hidden owners: one entry for each table and note. Not in the JSON.</summary>
    public IReadOnlyList<HiddenOwnerNote> HiddenOwners => _hiddenOwners;

    /// <summary>Records what was told about hidden owners (<see cref="HiddenOwnerNote.PerTable"/>).</summary>
    /// <param name="notes">All notes of a document.</param>
    public void RecordHiddenOwners(IEnumerable<HiddenOwnerNote> notes) => _hiddenOwners.AddRange(HiddenOwnerNote.PerTable(notes));

    /// <summary>Key of the position of the switch in the profile; written only when it is on.</summary>
    public const string HiddenGivesReasonKey = "hiddenGivesReason";

    /// <summary>What a stored profile has in it when its run was calculated with the switch on.</summary>
    public const string HiddenGivesReasonOn = "\"" + HiddenGivesReasonKey + "\":true";

    /// <summary>Records the position of the switch the run calculates with (<see cref="HiddenOwnerRules.SettingKey"/>).</summary>
    /// <param name="on">On.</param>
    public void RecordHiddenGivesReason(bool on) => _hiddenGivesReason = on;

    /// <summary>
    /// Методології, привʼязки яких пропущено, бо жодної версії не опубліковано (G14). Сортовано, без дублікатів.
    /// </summary>
    public IReadOnlyList<int> SkippedUnpublishedMethodologies => _skippedUnpublished;

    /// <summary>Записує методології без опублікованих версій, пропущені в прогоні.</summary>
    /// <param name="methodologyIds">Ідентифікатори методологій.</param>
    public void RecordSkippedUnpublished(IEnumerable<int> methodologyIds)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);

        foreach (var id in methodologyIds)
        {
            if (!_skippedUnpublished.Contains(id))
            {
                _skippedUnpublished.Add(id);
            }
        }

        _skippedUnpublished.Sort();
    }

    /// <summary>Рядки, яким правило категорії версії не дало ключа категорії (L2-6).</summary>
    public IReadOnlyList<RejectedRow> RejectedRows => _rejected;

    /// <summary>Записує рядки, відхилені правилом категорії.</summary>
    /// <param name="rows">Відхилені рядки.</param>
    public void RecordRejected(IEnumerable<RejectedRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        _rejected.AddRange(rows);
    }

    /// <summary>
    /// AN-164: рядки, які правило методології закрило, але які не дали жодного значення, бо формулам бракує аргументів
    /// (немає комірки чи вона порожня) — без них такий рядок був тихим нулем (Land doc 96, LTD-A41).
    /// </summary>
    public IReadOnlyList<RejectedRow> MissingInputRows => _missingInputs;

    /// <summary>Записує рядки без жодного значення через відсутні аргументи формул (AN-164).</summary>
    /// <param name="rows">Рядки.</param>
    public void RecordMissingInputs(IEnumerable<RejectedRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        _missingInputs.AddRange(rows);
    }

    /// <summary>
    /// AN-164b: аргументи формул, яких бракувало рядку в ЦЬОМУ прогоні (<c>CalculationOutput.MissingArguments</c>), — їх
    /// читання проблем називає людині замість здогаду за формулами (у <c>calc.CalculationIssue</c> для них колонки немає,
    /// міграція заборонена — тож вони йдуть у <c>ModulesProfileJson</c>, ключ <c>missingInputs</c>).
    /// </summary>
    /// <param name="row">Рядок (той самий, що в <see cref="RecordMissingInputs"/>).</param>
    /// <param name="arguments">Коди аргументів <c>@Code</c> у порядку формул.</param>
    public void RecordMissingArguments(RejectedRow row, IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(arguments);

        if (arguments.Count > 0)
        {
            _missingArguments.TryAdd(row, arguments);
        }
    }

    /// <summary>B66: рядки, у яких крок методики впав з помилкою (<c>#VALUE</c>, <c>#ARG</c>…), — по одному на рядок.</summary>
    public IReadOnlyList<StepErrorRow> StepErrorRows => _stepErrors;

    /// <summary>Записує рядки з помилками кроків (B66).</summary>
    /// <param name="rows">Рядки.</param>
    public void RecordStepErrors(IEnumerable<StepErrorRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        _stepErrors.AddRange(rows);
    }

    /// <summary>B66: таблиці з рядками, відсіяними фільтром активності (D-425), — по одному підсумку на таблицю.</summary>
    public IReadOnlyList<InactiveRowsSummary> InactiveTables => _inactive;

    /// <summary>Записує підсумки відсіяних фільтром активності рядків (B66).</summary>
    /// <param name="tables">Підсумки таблиць.</param>
    public void RecordInactive(IEnumerable<InactiveRowsSummary> tables)
    {
        ArgumentNullException.ThrowIfNull(tables);

        _inactive.AddRange(tables);
    }

    /// <summary>
    /// ✎ R3 F2 (AC-8, AC-9): per row × methodology outcome of the pass (counted / excluded inactive / excluded empty status)
    /// for every evaluated table — stored in <c>calc.CalculationRowStatus</c> in the switch transaction. Not in the JSON.
    /// </summary>
    public IReadOnlyList<RowStatusInput> RowStatuses => _rowStatuses;

    /// <summary>Records row outcomes of the pass (R3 F2).</summary>
    /// <param name="rows">Row outcomes.</param>
    public void RecordRowStatuses(IEnumerable<RowStatusInput> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        _rowStatuses.AddRange(rows);
    }

    /// <summary>
    /// ✎ D-565 (PERF-03): ФАКТ прогону — методології, чиї кроки трейсу цей прогін записав (прапор «трасувати проміжні
    /// кроки» був увімкнений у момент прогону) і чиї — ні. Читачі (інструменти, панель проблем) беруть саме його, а не
    /// поточне значення прапора: прапор, увімкнений ПІСЛЯ прогону, не робить відсутні кроки «нулем помилок».
    /// </summary>
    /// <param name="recorded">Методології, чиї кроки записано.</param>
    /// <param name="notRecorded">Методології, чиї кроки НЕ записано.</param>
    /// <remarks>
    /// ⚠ Методологія в обох множинах (кілька проходів прогону з прапором, зміненим між ними) лишається лише в
    /// «не записано»: обережніша відповідь «оцінити не можна», а не «кроків немає — отже помилок немає».
    /// </remarks>
    public void RecordTraceSteps(IEnumerable<int> recorded, IEnumerable<int> notRecorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(notRecorded);

        _traceFactKnown = true;
        _stepsNotRecorded.UnionWith(notRecorded);
        _stepsRecorded.UnionWith(recorded);
        _stepsRecorded.ExceptWith(_stepsNotRecorded);
    }

    /// <summary>✎ D-565: методології прогону, чиї кроки записано.</summary>
    public IReadOnlyCollection<int> StepsRecorded => _stepsRecorded;

    /// <summary>✎ D-565: методології прогону, чиї кроки НЕ записано (трасування вимкнено).</summary>
    public IReadOnlyCollection<int> StepsNotRecorded => _stepsNotRecorded;

    /// <summary>Аргументи, яких бракувало рядку (AN-164b); <c>null</c> — не записано.</summary>
    /// <param name="row">Рядок.</param>
    public IReadOnlyList<string>? MissingArgumentsOf(RejectedRow row) => _missingArguments.GetValueOrDefault(row);

    /// <summary>Скільки аргументів одного рядка без входів зберігається в профілі (AN-164b).</summary>
    public const int MissingArgumentsKept = 24;

    /// <summary>Скільки ключів рядків без правила зберігається на документ у профілі (D14).</summary>
    public const int UnmatchedKeysKept = 10;

    /// <summary>Профіль як JSON для <c>ModulesProfileJson</c>.</summary>
    /// <remarks>
    /// Порядок від найповільнішого навмисно: файл читає людина, і перший рядок
    /// має відповідати на питання «куди пішов час».
    /// <para>
    /// ✎ D14: корінь — об'єкт <c>{"modules":[…],"unmatched":[…]}</c>, а не масив модулів, як було.
    /// <c>unmatched</c> — по одному запису на документ, у якого є рядки без правила: кількість і до
    /// <see cref="UnmatchedKeysKept"/> ключів; значень комірок немає навмисно. Ключа немає, коли таких рядків
    /// немає. Старі прогони в базі лишаються масивом — <see cref="ReadUnmatched"/> читає обидві форми.
    /// </para>
    /// </remarks>
    public string ToJson()
    {
        var modules = Stats.Select(s => new
        {
            module = s.Code,
            ms = s.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
            rows = s.Rows,
            calls = s.Calls,
        }).ToList();

        var unmatched = _unmatched
            .GroupBy(r => r.DocumentId)
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                documentId = g.Key,
                count = g.Count(),
                rows = g.OrderBy(r => r.TableInstanceId).ThenBy(r => r.RowNumber)
                    .Take(UnmatchedKeysKept)
                    .Select(r => new { tableInstanceId = r.TableInstanceId, rowNumber = r.RowNumber, rowKey = r.RowKey })
                    .ToList(),
            })
            .ToList();

        // ✎ 10.11 (doc 95): рядки, відхилені правилом категорії, рахуються в підсумку прогону — без них «rows: 0» не
        // відрізнявся від «нічого рахувати». Лише кількість на документ; адреси й причини — у calc.CalculationIssue.
        var rejected = _rejected
            .GroupBy(r => r.DocumentId)
            .OrderBy(g => g.Key)
            .Select(g => new { documentId = g.Key, count = g.Count() })
            .ToList();

        // AN-164b: аргументи, яких бракувало рядкам без входів, — з прогону, а не здогадом при читанні. Лише коди
        // аргументів (не значення комірок); до MaxPerTable рядків на таблицю, як і самі проблеми.
        var missingInputs = _missingInputs
            .Where(_missingArguments.ContainsKey)
            .DistinctBy(r => (r.DocumentId, r.TableInstanceId, r.RowKey, r.MethodologyId))
            .GroupBy(r => r.DocumentId)
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                documentId = g.Key,
                rows = g.GroupBy(r => r.TableInstanceId)
                    .SelectMany(t => t.OrderBy(r => r.RowNumber).Take(ICalculationIssueStore.MaxPerTable))
                    .Select(r => new
                    {
                        tableInstanceId = r.TableInstanceId,
                        rowKey = r.RowKey,
                        methodologyId = r.MethodologyId,
                        arguments = _missingArguments[r].Take(MissingArgumentsKept).ToList(),
                    })
                    .ToList(),
            })
            .ToList();

        var root = new Dictionary<string, object> { ["modules"] = modules };
        if (unmatched.Count > 0)
        {
            root["unmatched"] = unmatched;
        }

        if (rejected.Count > 0)
        {
            root["rejected"] = rejected;
        }

        if (missingInputs.Count > 0)
        {
            root["missingInputs"] = missingInputs;
        }

        // ✎ D-565: факт прогону «чиї кроки записано» — ЗАВЖДИ, коли прогін рахував методології (і порожні переліки):
        // присутність ключа відрізняє прогін після D-565 від старого, у якому кроки писались за TraceLevel версії.
        if (_traceFactKnown)
        {
            root["traceSteps"] = new { recorded = _stepsRecorded.ToList(), notRecorded = _stepsNotRecorded.ToList() };
        }

        // Only when it is on: the profile of a run with the switch off stays as it was.
        if (_hiddenGivesReason)
        {
            root[HiddenGivesReasonKey] = true;
        }

        if (_inputsScope is not null)
        {
            root["inputsScope"] = _inputsScope;
        }

        if (_sheets is not null)
        {
            root[SheetMoments.ProfileKey] = _sheets.ToProfile();
        }

        if (_numbersSince is not null)
        {
            root[NumbersSince.ProfileKey] = _numbersSince.ToProfile();
        }

        if (_numbersBeforeApproval is not null)
        {
            root[NumbersBeforeApproval.ProfileKey] = _numbersBeforeApproval.ToProfile();
        }

        if (NumbersHistory is { } numbers)
        {
            root[MonthNumbersHistory.ProfileKey] = numbers.ToProfile();
        }

        return JsonSerializer.Serialize(root);
    }

    /// <summary>
    /// H20: key of the last calculation that gave the same rows as the run already had. That calculation left no run of its own; the number it
    /// would have had says which month was calculated later. The key is written with the switch and never by <see cref="ToJson"/>.
    /// </summary>
    public const string ConfirmedRunKey = "confirmedRun";

    /// <summary>The number of the run by which its month is compared with other months: of its last calculation.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="profileJson">Its stored profile.</param>
    public static long LastCalculationOf(long runId, string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
        {
            return runId;
        }

        try
        {
            using var doc = JsonDocument.Parse(profileJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty(ConfirmedRunKey, out var confirmed)
                   && confirmed.ValueKind == JsonValueKind.Number
                   && confirmed.TryGetInt64(out var id)
                ? Math.Max(runId, id)
                : runId;
        }
        catch (JsonException)
        {
            return runId;
        }
    }

    /// <summary>✎ integ-recalc-chain: ключ <c>inputsScope</c> збереженого профілю (<see cref="RecordInputsScope"/>).</summary>
    /// <param name="profileJson">Збережений профіль.</param>
    /// <returns><c>null</c> — ключа немає, старий формат чи зіпсований JSON.</returns>
    public static string? ReadInputsScope(string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(profileJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("inputsScope", out var scope)
                   && scope.ValueKind == JsonValueKind.String
                ? scope.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// AN-164b: аргументи, яких бракувало рядкам без входів документа в прогоні (<see cref="RecordMissingArguments"/>).
    /// </summary>
    /// <param name="profileJson">Збережений профіль; <c>null</c>, старий формат чи зіпсований JSON — порожньо.</param>
    /// <param name="documentId">Документ.</param>
    /// <returns>(TableInstanceId, RowKey, MethodologyId) → коди аргументів.</returns>
    public static IReadOnlyDictionary<(long TableInstanceId, string RowKey, int? MethodologyId), IReadOnlyList<string>>
        ReadMissingArguments(string? profileJson, long documentId)
    {
        var result = new Dictionary<(long, string, int?), IReadOnlyList<string>>();
        if (string.IsNullOrWhiteSpace(profileJson))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(profileJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("missingInputs", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("documentId", out var id)
                    || id.GetInt64() != documentId
                    || !item.TryGetProperty("rows", out var rows)
                    || rows.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var row in rows.EnumerateArray())
                {
                    var methodology = row.GetProperty("methodologyId");
                    result.TryAdd(
                        (row.GetProperty("tableInstanceId").GetInt64(),
                         row.GetProperty("rowKey").GetString() ?? string.Empty,
                         methodology.ValueKind == JsonValueKind.Number ? methodology.GetInt32() : null),
                        [.. row.GetProperty("arguments").EnumerateArray().Select(a => a.GetString() ?? string.Empty)
                            .Where(a => a.Length > 0)]);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException
                                       or FormatException)
        {
            // Профіль — діагностика: зіпсований запис дає «аргументів не записано» (читання візьме здогад за формулами).
            result.Clear();
        }

        return result;
    }

    /// <summary>
    /// ✎ D-565: факт прогону «чиї кроки трейсу записано» з <c>ModulesProfileJson</c> (ключ <c>traceSteps</c>).
    /// </summary>
    /// <param name="profileJson">Збережений профіль.</param>
    /// <returns>
    /// <c>null</c> — факту немає: прогін до D-565 (кроки писались за <c>TraceLevel</c> версії), старий формат профілю
    /// чи зіпсований JSON.
    /// </returns>
    public static TraceStepsFact? ReadTraceSteps(string? profileJson)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(profileJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("traceSteps", out var fact)
                || fact.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            static HashSet<int> Ids(JsonElement fact, string name)
                => fact.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                    ? [.. list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Number).Select(e => e.GetInt32())]
                    : [];

            return new TraceStepsFact(Ids(fact, "recorded"), Ids(fact, "notRecorded"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Читає з <c>ModulesProfileJson</c> рядки без правила ОДНОГО документа (D14).</summary>
    /// <param name="profileJson">Збережений профіль; <c>null</c>, масив старого формату й некоректний JSON дають <c>null</c>.</param>
    /// <param name="documentId">Документ.</param>
    /// <returns>Кількість і до <see cref="UnmatchedKeysKept"/> ключів; <c>null</c> — рядків без правила немає.</returns>
    public static UnmatchedSummary? ReadUnmatched(string? profileJson, long documentId)
    {
        if (string.IsNullOrWhiteSpace(profileJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(profileJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("unmatched", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("documentId", out var id)
                    || id.ValueKind != JsonValueKind.Number
                    || id.GetInt64() != documentId
                    || !item.TryGetProperty("count", out var count)
                    || count.GetInt32() <= 0)
                {
                    continue;
                }

                var rows = new List<UnmatchedRow>();
                if (item.TryGetProperty("rows", out var rowList) && rowList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var row in rowList.EnumerateArray())
                    {
                        rows.Add(new UnmatchedRow(
                            row.GetProperty("tableInstanceId").GetInt64(),
                            row.GetProperty("rowNumber").GetInt32(),
                            row.GetProperty("rowKey").GetString() ?? string.Empty,
                            documentId));
                    }
                }

                return new UnmatchedSummary(count.GetInt32(), rows);
            }

            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException
                                       or FormatException)
        {
            // Профіль — діагностика: зіпсований запис не повинен ламати читання документа.
            return null;
        }
    }
}

/// <summary>Рядки документа без правила в профілі прогону (D14).</summary>
/// <param name="Count">Скільки рядків документа не закрило жодне правило.</param>
/// <param name="Rows">До <see cref="ModuleProfile.UnmatchedKeysKept"/> рядків за зростанням таблиці й номера.</param>
public sealed record UnmatchedSummary(int Count, IReadOnlyList<UnmatchedRow> Rows);

/// <summary>Час і обсяг одного модуля в прогоні.</summary>
/// <param name="Code">Код модуля.</param>
/// <param name="Elapsed">Сумарний час.</param>
/// <param name="Rows">Оброблено рядків.</param>
/// <param name="Calls">Скільки разів викликано.</param>
public sealed record ModuleStat(string Code, TimeSpan Elapsed, int Rows, int Calls);

/// <summary>✎ D-565: які методології прогону записали кроки трейсу (факт прогону, не поточний прапор).</summary>
/// <param name="Recorded">Методології, чиї кроки записано.</param>
/// <param name="NotRecorded">Методології, чиї кроки не записано (трасування було вимкнено).</param>
public sealed record TraceStepsFact(IReadOnlySet<int> Recorded, IReadOnlySet<int> NotRecorded)
{
    /// <summary>Чи записав прогін кроки методології: <c>false</c> — ні (оцінити кроками не можна), <c>true</c> — так.</summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <remarks>Методологія, якої прогін не рахував (перенесена чи не прив'язана), — «не записано»: кроків у неї немає.</remarks>
    public bool StepsRecorded(int methodologyId) => Recorded.Contains(methodologyId) && !NotRecorded.Contains(methodologyId);
}

/// <summary>Рядок таблиці, якому не підійшло жодне правило (діагностика «No matching rule»).</summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="RowNumber">Номер рядка, з 1, у порядку створення (за <c>TableRow.Id</c>).</param>
/// <param name="RowKey">Публічний ключ рядка.</param>
/// <param name="DocumentId">Документ прогону (D14): прогін проєкту зводить профілі багатьох документів в один.</param>
/// <param name="MethodologyId">Методологія (не версія) прив'язки таблиці (AN-69); <c>null</c> — невідома. У профіль не пишеться.</param>
public sealed record UnmatchedRow(
    long TableInstanceId, int RowNumber, string RowKey, long DocumentId = 0, int? MethodologyId = null);

/// <summary>
/// Рядок, відхилений правилом категорії (L2-6): ключ категорії не отримано (порожній, помилка обчислення,
/// не текст). Рядок не рахується; решта рядків прив'язки рахується як звичайно.
/// </summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="RowNumber">Номер рядка, з 1, у порядку створення (за <c>TableRow.Id</c>).</param>
/// <param name="RowKey">Публічний ключ рядка. Значень комірок і назв колонок тут немає навмисно.</param>
/// <param name="DocumentId">Документ прогону; прогін проєкту зводить профілі багатьох документів в один.</param>
/// <param name="MethodologyId">Методологія (не версія), чиє правило категорії відхилило рядок; <c>null</c> — невідома.</param>
public sealed record RejectedRow(
    long TableInstanceId, int RowNumber, string RowKey, long DocumentId = 0, int? MethodologyId = null);

/// <summary>B66: рядок, у якому крок методики впав з помилкою (не <c>#NULL</c>) — одна проблема на рядок.</summary>
/// <param name="Row">Адреса рядка (та сама форма, що в відхилених).</param>
/// <param name="StepCode">Перший невдалий крок.</param>
/// <param name="ErrorCode">Його код помилки.</param>
/// <param name="FailedSteps">Скільки різних кроків рядка впало.</param>
public sealed record StepErrorRow(RejectedRow Row, string StepCode, string ErrorCode, int FailedSteps);

/// <summary>
/// B66: підсумок таблиці — рядки, відсіяні фільтром активності методики (D-425) і не закриті жодною іншою прив'язкою.
/// </summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="FirstRowNumber">Номер першого такого рядка, з 1.</param>
/// <param name="FirstRowKey">Ключ першого такого рядка.</param>
/// <param name="Count">Скільки рядків таблиці відсіяно.</param>
/// <param name="DocumentId">Документ прогону.</param>
/// <param name="MethodologyId">Методологія прив'язки (найменший Id); <c>null</c> — невідома.</param>
public sealed record InactiveRowsSummary(
    long TableInstanceId, int FirstRowNumber, string FirstRowKey, int Count, long DocumentId = 0, int? MethodologyId = null);
