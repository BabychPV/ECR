using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Expressions;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;
using Ecr.Scripting;
using Ecr.Scripting.Parsing;

namespace Ecr.Calculations;

/// <summary>
/// Контекст обчислення скрипта на ОДИН рядок (MS, план §3.5, §3.8, §4.4, §13): поля рядка, змінні, константи,
/// мапи, власні функції, бібліотеки, агрегати над таблицями-псевдонімами, місячні колонки.
/// </summary>
/// <remarks>
/// ⛔ Власної арифметики тут немає: усе, що рахує числа, — <see cref="Evaluator"/> (вузли AST, опущені
/// компілятором) і <see cref="IEvaluationArithmetic"/> режиму версії (агрегати). Контекст лише ВІДДАЄ значення за
/// іменем і виконує хостові функції на <c>$</c> (<see cref="IHostFunctionContext"/>).
/// <para>
/// ⚠ Таблиці-псевдоніми завантажені ДО обчислення рядка (<see cref="SetAliasRows"/>): хостова функція синхронна, а
/// читання таблиць — ні.
/// </para>
/// </remarks>
internal sealed class ScriptEvaluationContext : IHostFunctionContext, IBudgetedEvaluationContext
{
    /// <summary>Найбільша глибина викликів власних функцій (план §3.7).</summary>
    internal const int MaxCallDepth = 32;

    private readonly ScriptRuntime _runtime;
    private readonly Evaluator _evaluator;
    private readonly NumericPolicy _numeric;
    private readonly TraceRecorder _trace;
    private readonly IReadOnlyDictionary<string, CalculationArgument> _arguments;
    private readonly InstanceData _instance;
    private readonly CalculationInput _input;
    private readonly bool _entryRef;
    private readonly bool _legacyText;
    private readonly bool _dates;
    private IRegistrySnapshot? _registries;

    // ✎ §5.2a: дата рядка з `registry as of` (null — речення немає або дата ще не обчислена).
    private DateOnly? _asOf;

    private readonly List<Frame> _frames = [];
    private readonly List<Dictionary<string, ExpressionValue>> _scopes = [[]];
    private readonly List<Dictionary<(string Library, string Name), ExpressionValue>> _memos = [[]];
    private readonly HashSet<(string Library, string Name)> _resolving = [];
    private readonly Stack<SubstanceFrame> _substances = new();
    private readonly Dictionary<(CompiledScript Script, string Alias), IReadOnlyList<AliasRow>> _aliasRows = [];
    private readonly Dictionary<(CompiledScript Script, string Alias), AliasRow> _currentAlias = [];
    private readonly Dictionary<string, string?> _varUnits = new(StringComparer.Ordinal);
    private readonly HashSet<string> _readFields = new(StringComparer.OrdinalIgnoreCase);
    private int _describing;
    private int _callDepth;

    // What the step being worked out read from other tables. Kept only for a run that records its steps.
    private readonly Dictionary<(CompiledScript Script, string Alias), IReadOnlyList<InstanceData>> _aliasTables = [];
    private readonly Dictionary<(CompiledScript Script, int Index), TableReadShape> _readShapes = [];
    private TableReadLog _tableReads = new();

    // What the step being worked out rests on, what each named value rests on, and the conditions the step stands under.
    private readonly bool _recordsDetail;
    private StepDependencies _dependencies = new();
    private readonly Dictionary<(string Library, string Name), StepDependencies> _dependenciesOf = [];
    private readonly List<StepDependencies> _conditions = [];
    private AstNode? _applies;

    /// <summary>
    /// ✎ Борги 27.11 (п. 4): поля рядка, які скрипт справді прочитав за ЦЕЙ прогін рядка (гілки, що виконались; виклики
    /// функцій і бібліотек) — без читань, які робить лише опис кроку для трасування (<see cref="Describe"/>).
    /// </summary>
    internal IReadOnlySet<string> ReadFields => _readFields;

    internal ScriptEvaluationContext(
        ScriptRuntime runtime,
        Evaluator evaluator,
        NumericPolicy numeric,
        TraceRecorder trace,
        CalculationBindingContext binding,
        CalculationInput input,
        IReadOnlyDictionary<string, CalculationArgument> arguments,
        InstanceData instance)
    {
        _runtime = runtime;
        _evaluator = evaluator;
        _numeric = numeric;
        _trace = trace;
        _input = input;
        _recordsDetail = trace.RecordsFailures && !input.OmitTraceDetail;
        _arguments = arguments;
        _instance = instance;
        _registries = Tracked(binding.Registries);
        _sourceDocuments = binding.SourceDocuments;
        _referenceStreams = binding.ReferenceStreams;
        _tableReasons = binding.TableReasons;
        Period = binding.Period;

        // ⛔ Правило плану §3.5: Strict, або скрипт читає довідники (знімок є) — Id запису; Legacy-числовий текст — лише Legacy.
        _entryRef = numeric.Mode == NumericMode.Strict || binding.Registries is not null;
        _legacyText = numeric.Mode == NumericMode.Legacy;

        // ✎ F1-2 (приймання b13, рішення координатора): дата Date-комірки — значенням-датою ЛИШЕ для скрипта з
        // `registry as of`; без речення рядок бачить Date-колонку так само, як до лінії (порожньою), — паритет із живими версіями.
        _dates = runtime.Program.Main.RegistryAsOf is not null;
        _frames.Add(new Frame(runtime.Program.Main, null, null));
    }

    /// <inheritdoc />
    public EvaluationBudget? Budget { get; set; }

    /// <inheritdoc />
    public PeriodContext Period { get; }

    /// <inheritdoc />
    public IRegistrySnapshot? Registries => _registries;

    /// <inheritdoc />
    public string? CurrentSubstanceCode => _substances.TryPeek(out var top) ? top.Code : null;

    /// <inheritdoc />
    /// <remarks>✎ hse400-direct-ref P1: значення документа-джерела проєкту документа прив'язки (місяць — <c>period.Month</c>).</remarks>
    public ISourceDocumentLookup? SourceDocuments
    {
        get
        {
            // Asked only by a read of another document.
            _dependencies.MarkIncomplete();
            return _sourceDocuments;
        }
    }

    private readonly ISourceDocumentLookup? _sourceDocuments;

    /// <inheritdoc />
    /// <remarks>✎ calc-pi-2b: довідкові потоки прив'язки для <c>STREAMVALUE</c>.</remarks>
    public IReferenceStreamLookup? ReferenceStreams => _referenceStreams;

    private readonly IReferenceStreamLookup? _referenceStreams;

    private readonly IRegistryReasons? _tableReasons;

    /// <summary>
    /// ✎ DESIGN-sg-flaring §5.2a (E5): знімок довідників на дату рядка з <c>registry as of</c> — для ВСІХ читань довідників
    /// рядка (<c>REG*</c>, <c>ROW.&lt;lookup&gt;.&lt;поле&gt;</c>), і сама дата для <c>asof.*</c>.
    /// </summary>
    /// <param name="date">Бізнес-дата рядка (календар проєкту).</param>
    /// <param name="snapshot">Знімок на цю дату.</param>
    internal void UseRegistriesAsOf(DateOnly date, IRegistrySnapshot snapshot)
    {
        _asOf = date;
        _registries = Tracked(snapshot);
    }

    private IRegistrySnapshot? Tracked(IRegistrySnapshot? snapshot)
        => snapshot is not null && _recordsDetail ? new TrackedRegistries(snapshot, code => _dependencies.AddRegistry(code)) : snapshot;

    /// <summary>Таблиці-псевдоніми скрипта для поточного екземпляра.</summary>
    internal void SetAliasRows(CompiledScript script, string alias, IReadOnlyList<AliasRow> rows, IReadOnlyList<InstanceData> tables)
    {
        _aliasRows[(script, alias)] = rows;
        _aliasTables[(script, alias)] = tables;
    }

    /// <summary>The next statement starts: what was read before it is not its own.</summary>
    /// <param name="applies">When an output applies; <c>null</c> - always, or not an output.</param>
    internal void StartStatement(AstNode? applies)
    {
        _applies = applies;
        _dependencies.Clear();
        _tableReads.Clear();
    }

    /// <summary>Conditions the present statement stands under.</summary>
    internal int ConditionCount => _conditions.Count;

    /// <summary>What follows stands under the condition that was just worked out.</summary>
    internal void KeepCondition()
    {
        if (_recordsDetail)
        {
            var condition = new StepDependencies();
            condition.Add(_dependencies);
            _conditions.Add(condition);
        }
    }

    /// <summary>The end of a block: its conditions do not count for what follows.</summary>
    /// <param name="count">Conditions there were before it.</param>
    internal void LeaveConditions(int count) => _conditions.RemoveRange(count, _conditions.Count - count);

    // A name has one entry in a row, whichever block it is set in: it rests on all that any of them read.
    private void KeepDependencies(string library, string name, StepDependencies dependencies)
    {
        if (!_dependenciesOf.TryGetValue((library, name), out var known))
        {
            _dependenciesOf[(library, name)] = known = new StepDependencies();
        }

        known.Add(dependencies);
    }

    private void DependOn(string library, string name)
    {
        if (_recordsDetail && _dependenciesOf.TryGetValue((library, name), out var known))
        {
            _dependencies.Add(known);
        }
    }

    // ───── область видимості змінних ─────

    internal void PushScope() => _scopes.Add([]);

    internal void PopScope() => _scopes.RemoveAt(_scopes.Count - 1);

    internal void SetVariable(string name, ExpressionValue value, string? unitCode)
    {
        _scopes[^1][name] = value;
        _varUnits[name] = unitCode;
        if (_recordsDetail)
        {
            KeepDependencies(string.Empty, name, _dependencies);
        }
    }

    /// <summary>Вхід в ітерацію <c>foreach substance</c>: нова область й нова пам'ять бібліотечних величин.</summary>
    internal void EnterSubstance(string variable, string code, long entryId)
    {
        _substances.Push(new SubstanceFrame(variable, code, entryId));
        _memos.Add([]);
        PushScope();
    }

    internal void LeaveSubstance()
    {
        PopScope();
        _memos.RemoveAt(_memos.Count - 1);
        _substances.Pop();
    }

    // ───── IEvaluationContext ─────

    /// <inheritdoc />
    public IReadOnlyList<ExpressionValue> Read(CellReferenceNode reference)
        => [ExpressionValue.Error(ExpressionErrors.BadReference)];

    /// <inheritdoc />
    public ExpressionValue GetCell(int tableDefId, string rowKey, int columnDefId, int periodOffset)
        => ExpressionValue.Error(ExpressionErrors.BadReference);

    /// <inheritdoc />
    public IReadOnlyList<ExpressionValue> GetCellsByPredicate(int tableDefId, string filterJson, int columnDefId) => [];

    /// <inheritdoc />
    public ExpressionValue GetConstant(string name) => ExpressionValue.Error(ExpressionErrors.BadReference);

    /// <inheritdoc />
    /// <remarks>Without a document (an event of PI) there is no header: an error, not an empty value.</remarks>
    public ExpressionValue GetHeader(string name)
    {
        var value = Header?.Get(name) ?? ExpressionValue.Error(ExpressionErrors.BadReference);
        if (_describing == 0 && value.Type == ExpressionValueType.Null)
        {
            _emptyHeaderFields.Add(name);
        }

        return value;
    }

    /// <summary>The header of the document; <c>null</c> - not read, or there is no document.</summary>
    internal DocumentHeader? Header { get; set; }

    /// <summary>Header fields this row asked for that hold nothing.</summary>
    internal IReadOnlyCollection<string> EmptyHeaderFields => _emptyHeaderFields;

    private readonly HashSet<string> _emptyHeaderFields = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ExpressionValue GetRegistryField(long registryEntryId, string fieldCode)
        => _registries is { } snapshot
            ? snapshot.GetField(registryEntryId, fieldCode)
            : ExpressionValue.Error(ExpressionErrors.BadReference);

    /// <inheritdoc />
    public ExpressionValue Convert(ExpressionValue value, string fromUnitCode, string toUnitCode)
        => _runtime.Units.Convert(value, fromUnitCode, toUnitCode);

    /// <inheritdoc />
    public ExpressionValue GetArgument(string name) => RowField(name, key: false);

    /// <inheritdoc />
    public ExpressionValue GetFormulaResult(string name)
    {
        var frame = _frames[^1];

        if (frame.Parameters is not null && frame.Parameters.TryGetValue(name, out var parameter))
        {
            return parameter;
        }

        if (frame.Library is null)
        {
            if (FindVariable(name) is { } variable)
            {
                return variable;
            }
        }
        else if (frame.Script.Statements.OfType<VarStatement>().FirstOrDefault(s => s.Name == name) is { } own)
        {
            return LibraryVariable(frame.Library, own);
        }
        else if (frame.Script.Params.Contains(name, StringComparer.Ordinal))
        {
            return ImporterVariable(name);
        }

        if (frame.Script.Constants.TryGetValue(name, out var constant))
        {
            return constant.Scalar ?? ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        // `S.code` — код речовини поточної ітерації.
        if (name.EndsWith(".code", StringComparison.Ordinal))
        {
            var variableName = name[..^5];
            foreach (var substance in _substances)
            {
                if (substance.Variable == variableName)
                {
                    return ExpressionValue.Text(substance.Code);
                }
            }
        }

        var dot = name.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0 && FindLibrary(frame, name[..dot]) is { } library)
        {
            var member = name[(dot + 1)..];
            if (library.Script.Constants.TryGetValue(member, out var libraryConstant))
            {
                return libraryConstant.Scalar ?? ExpressionValue.Error(ExpressionErrors.BadValue);
            }

            if (library.Script.Statements.OfType<VarStatement>().FirstOrDefault(s => s.Name == member) is { } statement)
            {
                return LibraryVariable(library, statement);
            }
        }

        return ExpressionValue.Error(ExpressionErrors.BadReference);
    }

    /// <summary>
    /// Значення <c>param</c> бібліотеки (§3.8): змінна ІМПОРТЕРА з тим самим ім'ям, видима в місці обчислення
    /// (від найвужчої області: у <c>foreach substance</c> змінна блоку важливіша за верхню); немає — <c>null</c>.
    /// Для <c>Category</c> (як у старому рушії) бібліотека бачить категорію ПОТОЧНОЇ речовини, якщо в області є
    /// <c>SubstanceCategory</c>.
    /// </summary>
    private ExpressionValue ImporterVariable(string name)
    {
        if (name == "Category" && FindVariable("SubstanceCategory") is { } perSubstance)
        {
            return perSubstance;
        }

        return FindVariable(name) ?? ExpressionValue.Null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A variable of the calculated script that has one <c>var</c>, or a constant of it. Inside a function or a library a name may be a parameter, and
    /// what was given to it is not known here.
    /// </remarks>
    public AstNode? StandsFor(string name)
    {
        var frame = _frames[^1];
        if (frame.Library is not null || frame.Parameters is not null)
        {
            return null;
        }

        var given = VariablesOf(frame.Script.Statements).Where(v => v.Name == name).Take(2).ToList();
        return given.Count switch
        {
            0 => frame.Script.Constants.GetValueOrDefault(name)?.Scalar is { } constant ? new LiteralNode(constant.Value, constant.Type) : null,
            1 => given[0].Expr,
            _ => null,
        };
    }

    private static IEnumerable<VarStatement> VariablesOf(IEnumerable<ScriptStatement> statements)
        => statements.SelectMany(s => s switch
        {
            VarStatement variable => [variable],
            IfStatement branch => VariablesOf(branch.Then.Statements.Concat(branch.Else?.Statements ?? [])),
            ForeachSubstanceStatement loop => VariablesOf(loop.Body.Statements),
            _ => (IEnumerable<VarStatement>)[],
        });

    private ExpressionValue? FindVariable(string name)
    {
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].TryGetValue(name, out var variable))
            {
                DependOn(string.Empty, name);
                return variable;
            }
        }

        return null;
    }

    private LibraryProgram? FindLibrary(Frame frame, string alias)
    {
        var libraries = frame.Library?.Imports ?? _runtime.Program.Libraries;
        return libraries.GetValueOrDefault(alias);
    }

    /// <summary>
    /// Ліниве обчислення величини бібліотеки в контексті рядка, що імпортує: результат запам'ятовується в межах
    /// поточної області (рядок або ітерація речовини), крок пишеться в трейс із джерелом (§3.8).
    /// </summary>
    private ExpressionValue LibraryVariable(LibraryProgram library, VarStatement statement)
    {
        var key = (library.Code, statement.Name);
        var memo = _memos[^1];
        if (memo.TryGetValue(key, out var known))
        {
            DependOn(library.Code, statement.Name);
            return known;
        }

        if (!_resolving.Add(key))
        {
            return ExpressionValue.Error(ExpressionErrors.RuntimeCycle);
        }

        // The value of the library is a step of its own, worked out in the middle of another one.
        var outerReads = _tableReads;
        var outerDependencies = _dependencies;
        if (_recordsDetail)
        {
            _tableReads = new TableReadLog();
            _dependencies = new StepDependencies();
        }

        _frames.Add(new Frame(library.Script, library, null));
        try
        {
            var result = Evaluate(statement.Expr, Budget);
            var stored = CalculationSteps.FinishStep(
                statement.Name,
                statement.SourceText,
                result,
                _numeric,
                _trace,
                visible: false,
                new TraceSource(library.Code, library.VersionId),
                (context: this, expression: statement.Expr, unit: statement.UnitCode),
                static state => state.context.Describe(state.expression, state.unit));
            memo[key] = stored;
            return stored;
        }
        finally
        {
            _frames.RemoveAt(_frames.Count - 1);
            _resolving.Remove(key);
            _tableReads = outerReads;
            if (_recordsDetail)
            {
                KeepDependencies(library.Code, statement.Name, _dependencies);
                outerDependencies.Add(_dependencies);
            }

            _dependencies = outerDependencies;
        }
    }

    // ───── обчислення вузлів ─────

    /// <summary>Обчислює вузол Evaluator-ом із наданим бюджетом (або новим, якщо його немає).</summary>
    internal ExpressionValue Evaluate(AstNode node, EvaluationBudget? budget)
        => _evaluator.Evaluate(
            node, this, ExpressionDialect.Methodology, budget ?? new EvaluationBudget(Evaluator.MaxEvaluationSteps));

    // ───── поля рядка ─────

    private ExpressionValue RowField(string name, bool key)
    {
        if (_describing == 0)
        {
            _readFields.Add(name);
        }

        DependOnCell(_instance, name);
        var optional = _runtime.IsOptionalField(_frames[^1].Script, name);
        if (!_arguments.TryGetValue(name, out var argument))
        {
            return optional ? ExpressionValue.Null : ExpressionValue.Error(ExpressionErrors.ArgumentNotFound);
        }

        // Запис комірки є, але порожній, — `null` без помилки (так само, як `@X` у старому рушії); `#ARG` лише тоді, коли
        // аргументу немає зовсім (ScriptEvaluationContext, §3.5: «є, але порожнє» і «немає» — різні стани).
        return key
            ? CalculationSteps.ToValue(argument, entryRef: true, legacyNumericText: false, dates: _dates)
            : CalculationSteps.ToValue(argument, _entryRef, _legacyText, dates: _dates);
    }

    private void DependOnCell(InstanceData table, string column)
    {
        if (_recordsDetail)
        {
            _dependencies.Add(table.Reference.TableInstanceId, column);
        }
    }

    private static bool TryMonth(ExpressionValue value, out int month)
    {
        month = 0;
        if (value.AsNumber() is not { } number || number != decimal.Truncate(number) || number < 1 || number > 12)
        {
            return false;
        }

        month = (int)number;
        return true;
    }

    // ───── хостові функції ─────

    /// <inheritdoc />
    public bool TryInvokeHost(
        string name, IReadOnlyList<ExpressionValue> args, EvaluationBudget budget, out ExpressionValue result)
    {
        switch (name)
        {
            case "$lookup":
                result = Lookup(args);
                return true;

            case "$stripSpaces":
                result = StripSpaces(args);
                return true;

            case "$key":
                result = args.Count == 1 && args[0].Value is string field
                    ? RowField(field, key: true)
                    : ExpressionValue.Error(ExpressionErrors.BadValue);
                return true;

            case "$entry":
                result = args.Count == 2 && args[0].Value is string registry && args[1].Value is string entry
                    ? _runtime.EntryId(registry, entry) is { } id
                        ? ExpressionValue.Number(id)
                        : ExpressionValue.Error(ExpressionErrors.BadReference)
                    : ExpressionValue.Error(ExpressionErrors.BadValue);
                return true;

            case "$periodEndKey":
                result = ExpressionValue.Number((Period.End.Year * 10000) + (Period.End.Month * 100) + Period.End.Day);
                return true;

            case "$month":
                result = Month(args);
                return true;

            case "$asof":
                result = AsOf(args);
                return true;

            case "$cell":
                result = Cell(args);
                return true;

            case "$cellMonth":
                result = CellMonth(args);
                return true;

            case "$agg":
                result = args.Count == 1 && args[0].AsNumber() is { } index
                    // The rows of the other table are not among the inputs of the step.
                    ? Aggregate((int)index, budget).WithoutMiss()
                    : ExpressionValue.Error(ExpressionErrors.BadValue);
                return true;

            default:
                if (name.StartsWith("$call:", StringComparison.Ordinal))
                {
                    result = Call(name[6..], args, budget);
                    return true;
                }

                result = default;
                return false;
        }
    }

    /// <summary><c>asof.Date</c> / <c>asof.Month</c> / <c>asof.Year</c> — дата рядка з <c>registry as of</c> (§5.2a).</summary>
    private ExpressionValue AsOf(IReadOnlyList<ExpressionValue> args)
    {
        if (_asOf is not { } date)
        {
            return ExpressionValue.Null;
        }

        return args is [{ Value: string property }]
            ? property switch
            {
                "Date" => ExpressionValue.Date(date.ToDateTime(TimeOnly.MinValue)),
                "Month" => ExpressionValue.Number(date.Month),
                "Year" => ExpressionValue.Number(date.Year),
                _ => ExpressionValue.Error(ExpressionErrors.BadValue),
            }
            : ExpressionValue.Error(ExpressionErrors.BadValue);
    }

    private ExpressionValue Month(IReadOnlyList<ExpressionValue> args)
    {
        if (args.Count != 3 || args[0].Value is not string field)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        if (!TryMonth(args[1], out var month) || _instance.MonthColumn(field, month) is not { } column)
        {
            return ExpressionValue.Error(ExpressionErrors.ArgumentNotFound);
        }

        DependOnCell(_instance, column);
        var optional = args[2].Value is true;
        if (_arguments.TryGetValue(column, out var argument))
        {
            return CalculationSteps.ToValue(argument, _entryRef, _legacyText, dates: _dates);
        }

        return optional ? ExpressionValue.Null : ExpressionValue.Error(ExpressionErrors.ArgumentNotFound);
    }

    private ExpressionValue Cell(IReadOnlyList<ExpressionValue> args)
    {
        if (args.Count != 2 || args[0].Value is not string alias || args[1].Value is not string column
            || !_currentAlias.TryGetValue((_frames[^1].Script, alias), out var row))
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        return CellValue(row, column);
    }

    private ExpressionValue CellMonth(IReadOnlyList<ExpressionValue> args)
    {
        if (args.Count != 3 || args[0].Value is not string alias || args[1].Value is not string column
            || !_currentAlias.TryGetValue((_frames[^1].Script, alias), out var row))
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        return TryMonth(args[2], out var month) && row.Instance.MonthColumn(column, month) is { } code
            ? CellValue(row, code)
            : ExpressionValue.Error(ExpressionErrors.ArgumentNotFound);
    }

    private ExpressionValue CellValue(AliasRow row, string column)
    {
        DependOnCell(row.Instance, column);
        if (!row.Arguments.TryGetValue(column, out var argument))
        {
            // Колонки в таблиці немає взагалі — #ARG; є, але комірка порожня — null (агрегат її пропускає).
            return row.Instance.ColumnCodes.Contains(column)
                ? ExpressionValue.Null
                : ExpressionValue.Error(ExpressionErrors.ArgumentNotFound);
        }

        return CalculationSteps.ToValue(argument, _entryRef, _legacyText, dates: _dates);
    }

    /// <summary>
    /// <c>StripSpaces(текст)</c>: текст без жодного пробільного символу (<c>char.IsWhiteSpace</c>) — так старий рушій
    /// зводить ключ категорії перед перевіркою «відомих категорій». Помилка й <c>null</c> проходять як є, не-текст
    /// лишається собою (тип результату правила категорії перевіряють далі).
    /// </summary>
    private static ExpressionValue StripSpaces(IReadOnlyList<ExpressionValue> args)
    {
        if (args.Count != 1)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var value = args[0];
        return value is { Type: ExpressionValueType.Text, Value: string text }
            ? ExpressionValue.Text(string.Concat(text.Where(ch => !char.IsWhiteSpace(ch))))
            : value;
    }

    private ExpressionValue Lookup(IReadOnlyList<ExpressionValue> args)
    {
        if (args.Count < 2 || args[0].Value is not string mapName)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var frame = _frames[^1];
        var constants = frame.Script.Constants;
        var key = mapName;
        var dot = mapName.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0 && !constants.ContainsKey(mapName) && FindLibrary(frame, mapName[..dot]) is { } library)
        {
            constants = library.Script.Constants;
            key = mapName[(dot + 1)..];
        }

        if (!constants.TryGetValue(key, out var current))
        {
            return ExpressionValue.Error(ExpressionErrors.BadReference);
        }

        for (var i = 1; i < args.Count; i++)
        {
            var text = KeyText(args[i]);
            if (text is null || current.Map is null || !current.Map.TryGetValue(text, out var next))
            {
                return ExpressionValue.Error(ExpressionErrors.NotAvailable);
            }

            current = next;
        }

        return current.Scalar ?? ExpressionValue.Error(ExpressionErrors.NotAvailable);
    }

    private static string? KeyText(ExpressionValue value)
        => value.Type switch
        {
            ExpressionValueType.Text => (string)value.Value!,
            ExpressionValueType.Number => value.AsNumber() is { } number ? ScriptNumbers.KeyText(number) : null,
            _ => null,
        };

    private ExpressionValue Call(string name, IReadOnlyList<ExpressionValue> args, EvaluationBudget budget)
    {
        var frame = _frames[^1];
        ScriptFunction? function = null;
        LibraryProgram? library = frame.Library;
        var script = frame.Script;

        if (!script.Functions.TryGetValue(name, out function))
        {
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            if (dot > 0 && FindLibrary(frame, name[..dot]) is { } target
                && target.Script.Functions.TryGetValue(name[(dot + 1)..], out function))
            {
                library = target;
                script = target.Script;
            }
        }

        if (function is null || function.Parameters.Count != args.Count || _callDepth >= MaxCallDepth)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var parameters = new Dictionary<string, ExpressionValue>(function.Parameters.Count, StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            parameters[function.Parameters[i]] = args[i];
        }

        _frames.Add(new Frame(script, library, parameters));
        _callDepth++;
        try
        {
            // Inside a function a parameter looks like a named formula, and what was given to it is not known here.
            return Evaluate(function.Body, budget).WithoutMiss();
        }
        finally
        {
            _callDepth--;
            _frames.RemoveAt(_frames.Count - 1);
        }
    }

    // ───── агрегати (§13.1) ─────

    private ExpressionValue Aggregate(int index, EvaluationBudget budget)
    {
        var script = _frames[^1].Script;
        if (index < 0 || index >= script.Aggregates.Count)
        {
            return ExpressionValue.Error(ExpressionErrors.BadValue);
        }

        var aggregate = script.Aggregates[index];
        var slot = (script, aggregate.TableAlias);
        if (!_aliasRows.TryGetValue(slot, out var rows))
        {
            return ExpressionValue.Error(ExpressionErrors.BadReference);
        }

        if (_recordsDetail)
        {
            foreach (var table in _aliasTables[slot])
            {
                _dependencies.Add(table.Reference.TableInstanceId);
            }
        }

        // The document has no such table, which is not the same as a table without a fitting row.
        if (aggregate.Kind is AggregateKind.Sum or AggregateKind.Count or AggregateKind.Any && _aliasTables[slot].Count == 0
            && _tableReasons?.TableMissing(aggregate.Kind == AggregateKind.Sum, described: _describing > 0) == true)
        {
            return ExpressionValue.NotFound(new RegistryMiss(string.Empty, [], RegistryMissCause.NoTable));
        }

        var value = Aggregate(aggregate, slot, rows, budget, out var taken, out var last);
        NoteTableRead(script, index, aggregate, value, taken, last);
        return value;
    }

    /// <param name="aggregate">Aggregate.</param>
    /// <param name="slot">Its table.</param>
    /// <param name="rows">Rows of the table.</param>
    /// <param name="budget">Budget.</param>
    /// <param name="taken">Rows that counted; one for the first value found.</param>
    /// <param name="last">The last of them.</param>
    private ExpressionValue Aggregate(
        AggregateInfo aggregate, (CompiledScript Script, string Alias) slot, IReadOnlyList<AliasRow> rows, EvaluationBudget budget,
        out int taken, out AliasRow? last)
    {
        taken = 0;
        last = null;
        var arithmetic = _numeric.Arithmetic;
        var had = _currentAlias.TryGetValue(slot, out var outer);
        try
        {
            var count = 0;
            ExpressionValue? accumulated = null;
            var any = false;

            foreach (var row in rows)
            {
                _currentAlias[slot] = row;

                if (aggregate.Where is not null)
                {
                    var condition = Evaluate(aggregate.Where, budget);
                    if (condition.IsError)
                    {
                        return condition;
                    }

                    if (condition.Type != ExpressionValueType.Boolean || condition.Value is not true)
                    {
                        continue;
                    }
                }

                taken++;
                last = row;
                if (aggregate.Kind == AggregateKind.Count)
                {
                    count++;
                    continue;
                }

                if (aggregate.Kind == AggregateKind.Any)
                {
                    any = true;
                    break;
                }

                var value = Evaluate(aggregate.Value!, budget);
                if (value.IsError)
                {
                    return value;
                }

                if (value.IsNull)
                {
                    continue;
                }

                count++;
                switch (aggregate.Kind)
                {
                    case AggregateKind.First:
                        taken = 1;
                        return value;

                    case AggregateKind.Sum or AggregateKind.Avg:
                        if (value.Type != ExpressionValueType.Number)
                        {
                            return ExpressionValue.Error(ExpressionErrors.BadValue);
                        }

                        accumulated = accumulated is { } sum ? arithmetic.Binary(sum, value, BinaryOperator.Add) : value;
                        if (accumulated.Value.IsError)
                        {
                            return accumulated.Value;
                        }

                        break;

                    default:
                        if (accumulated is not { } best)
                        {
                            accumulated = value;
                            break;
                        }

                        var order = Compare(best, value, arithmetic);
                        if (order is null)
                        {
                            return ExpressionValue.Error(ExpressionErrors.BadValue);
                        }

                        if (aggregate.Kind == AggregateKind.Min ? order > 0 : order < 0)
                        {
                            accumulated = value;
                        }

                        break;
                }
            }

            return aggregate.Kind switch
            {
                AggregateKind.Count => ExpressionValue.Number(count),
                AggregateKind.Any => ExpressionValue.Boolean(any),
                AggregateKind.Sum => accumulated ?? ExpressionValue.Number(0m),
                AggregateKind.Avg => accumulated is { } total
                    ? arithmetic.Binary(total, ExpressionValue.Number(count), BinaryOperator.Divide)
                    : ExpressionValue.Null,
                _ => accumulated ?? ExpressionValue.Null,
            };
        }
        finally
        {
            if (had)
            {
                _currentAlias[slot] = outer!;
            }
            else
            {
                _currentAlias.Remove(slot);
            }
        }
    }

    /// <summary>
    /// Notes what an aggregate read, for the step that asked. A run that records no steps pays nothing, and the answer and its budget are the
    /// same with and without it.
    /// </summary>
    private void NoteTableRead(CompiledScript script, int index, AggregateInfo aggregate, ExpressionValue value, int rows, AliasRow? last)
    {
        if (_describing > 0 || !_recordsDetail || _aliasTables[(script, aggregate.TableAlias)] is not { Count: > 0 } tables)
        {
            return;
        }

        if (rows == 1 && last is not null)
        {
            tables = [last.Instance];
        }

        if (!_readShapes.TryGetValue((script, index), out var shape))
        {
            _readShapes[(script, index)] = shape = TableReadShape.Of(script, aggregate);
        }

        var columns = CodesOf(shape.Values, tables);
        var conditions = CodesOf(shape.Conditions, tables);
        foreach (var table in tables)
        {
            // Also of a table without rows, whose cells nobody has read.
            foreach (var column in columns.Concat(conditions).Where(table.ColumnCodes.Contains))
            {
                DependOnCell(table, column);
            }
        }

        var only = rows == 1 && aggregate.Value is not null ? last : null;
        var unitId = only is not null && columns.Count == 1 && aggregate.Value is FunctionNode { Name: "$cell" or "$cellMonth" }
            ? only.Arguments.GetValueOrDefault(columns[0])?.UnitId
            : null;
        _tableReads.Note(script, index, new TraceTableRead(
            [.. tables.Select(t => t.Reference.TableInstanceId)],
            columns,
            conditions,
            rows,
            only?.RowKey,
            TableReadLog.Shortened(Format(value)),
            unitId is { } id ? _runtime.UnitCodes.GetValueOrDefault(id) : null));
    }

    /// <summary>Codes of the columns a read takes: for a read by month the column of that month, or the name of the field when no month is known.</summary>
    private List<string> CodesOf(IReadOnlyList<(string Column, AstNode? Month)> columns, IReadOnlyList<InstanceData> tables)
    {
        var codes = new List<string>(columns.Count);
        foreach (var (column, monthOf) in columns)
        {
            List<string> own = monthOf is not null && IsPlain(monthOf) && TryMonth(EvaluateAside(monthOf), out var month)
                ? [.. tables.Select(t => t.MonthColumn(column, month)).OfType<string>()]
                : [];
            foreach (var code in own.DefaultIfEmpty(column))
            {
                if (!codes.Contains(code, StringComparer.OrdinalIgnoreCase))
                {
                    codes.Add(code);
                }
            }
        }

        return codes;
    }

    /// <summary>Evaluates for the record only: no field counts as read, and the budget of the row is not touched.</summary>
    private ExpressionValue EvaluateAside(AstNode node)
    {
        _describing++;
        try
        {
            return Evaluate(node, new EvaluationBudget(Evaluator.MaxEvaluationSteps));
        }
        finally
        {
            _describing--;
        }
    }

    /// <summary>
    /// Whether a month can be worked out once more for the record: not one that depends on the row of the table, and not one that would work out
    /// a value of a library, which is a step. One too deep to look through is not worked out again.
    /// </summary>
    private bool IsPlain(AstNode month)
        => RuntimeHelpers.TryEnsureSufficientExecutionStack() && month switch
        {
            LiteralNode or PeriodPropertyNode or SymbolReferenceNode { Kind: SymbolKind.Argument } => true,
            SymbolReferenceNode { Kind: SymbolKind.Formula } symbol
                => _frames[^1].Library is null && !symbol.Name.Contains('.', StringComparison.Ordinal),
            UnaryNode unary => IsPlain(unary.Operand),
            BinaryNode binary => IsPlain(binary.Left) && IsPlain(binary.Right),
            _ => false,
        };

    private static int? Compare(ExpressionValue left, ExpressionValue right, IEvaluationArithmetic arithmetic)
    {
        if (left.Type == ExpressionValueType.Number && right.Type == ExpressionValueType.Number)
        {
            return arithmetic.CompareNumbers(left, right);
        }

        return left.Type == ExpressionValueType.Text && right.Type == ExpressionValueType.Text
            ? string.CompareOrdinal((string)left.Value!, (string)right.Value!)
            : null;
    }

    // ───── деталі кроку для трейсу ─────

    /// <summary>
    /// Деталі кроку: імена, які читає вираз, з їхніми значеннями й одиницями (форма JSON та сама, що в формул).
    /// </summary>
    internal TraceDetail Describe(AstNode expression, string? unitCode)
    {
        _describing++;
        try
        {
            var detail = _tableReads.AddTo(DescribeCore(expression, unitCode));
            if (!_recordsDetail)
            {
                return detail;
            }

            var all = new StepDependencies();
            all.Add(_dependencies);
            _conditions.ForEach(all.Add);
            detail = detail with { Registries = all.ToRegistryRecord() };
            if (!(TableReadShape.TellsMore(expression) || (_applies is not null && TableReadShape.TellsMore(_applies))))
            {
                return detail;
            }

            return detail with { Depends = all.ToRecord() };
        }
        finally
        {
            _describing--;
        }
    }

    private TraceDetail DescribeCore(AstNode expression, string? unitCode)
    {
        var inputs = new List<TraceInput>();
        var seen = new HashSet<(TraceInputKind, string)>();
        var pending = new Stack<AstNode>();
        pending.Push(expression);

        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case SymbolReferenceNode { Kind: SymbolKind.Argument } symbol:
                    AddArgument(inputs, seen, symbol.Name, node, shownOnly: false);
                    break;

                case SymbolReferenceNode { Kind: SymbolKind.Formula } symbol when seen.Add((TraceInputKind.Formula, symbol.Name)):
                    var isConstant = _frames[^1].Script.Constants.ContainsKey(symbol.Name);
                    inputs.Add(new TraceInput(
                        isConstant ? TraceInputKind.Constant : TraceInputKind.Formula,
                        symbol.Name,
                        Format(Evaluate(node, new EvaluationBudget(Evaluator.MaxEvaluationSteps))),
                        isConstant
                            ? _frames[^1].Script.Constants[symbol.Name].UnitCode
                            : _varUnits.GetValueOrDefault(symbol.Name)));
                    break;

                case SymbolReferenceNode { Kind: SymbolKind.Header } symbol when seen.Add((TraceInputKind.Header, symbol.Name)):
                    inputs.Add(new TraceInput(
                        TraceInputKind.Header,
                        DocumentHeader.NameOf(symbol.Name),
                        Format(Evaluate(node, new EvaluationBudget(Evaluator.MaxEvaluationSteps))),
                        null));
                    break;

                case PeriodPropertyNode period when seen.Add((TraceInputKind.Period, period.Property)):
                    inputs.Add(new TraceInput(
                        TraceInputKind.Period,
                        period.Property,
                        Format(Evaluate(node, new EvaluationBudget(Evaluator.MaxEvaluationSteps))),
                        null));
                    break;

                case BinaryNode binary:
                    pending.Push(binary.Right);
                    pending.Push(binary.Left);
                    break;

                case UnaryNode unary:
                    pending.Push(unary.Operand);
                    break;

                case FunctionNode function:
                    if ((function.Name is "$key" or "$month") && function.Arguments.Count > 0
                        && function.Arguments[0] is LiteralNode { Value: string field })
                    {
                        var column = function.Name == "$month" ? MonthColumnOf(field, function) : null;
                        AddArgument(inputs, seen, column ?? field, function, shownOnly: function.Name == "$month");
                    }
                    else if (function.Name == "$lookup" && function.Arguments.Count > 0
                             && function.Arguments[0] is LiteralNode { Value: string map }
                             && seen.Add((TraceInputKind.Constant, map)))
                    {
                        inputs.Add(new TraceInput(
                            TraceInputKind.Constant,
                            map,
                            Format(Evaluate(function, new EvaluationBudget(Evaluator.MaxEvaluationSteps))),
                            null));
                    }

                    for (var i = function.Arguments.Count - 1; i >= 0; i--)
                    {
                        pending.Push(function.Arguments[i]);
                    }

                    break;

                default:
                    break;
            }
        }

        return new TraceDetail(unitCode, inputs);
    }

    /// <summary>The column a read by month takes: every month is an input of its own. <c>null</c> - there is none, the step names the field.</summary>
    private string? MonthColumnOf(string field, FunctionNode read)
        => read.Arguments.Count > 1
           && TryMonth(Evaluate(read.Arguments[1], new EvaluationBudget(Evaluator.MaxEvaluationSteps)), out var month)
            ? _instance.MonthColumn(field, month)
            : null;

    private void AddArgument(
        List<TraceInput> inputs, HashSet<(TraceInputKind, string)> seen, string name, AstNode node, bool shownOnly)
    {
        if (!seen.Add((TraceInputKind.Argument, name)))
        {
            // Read by its code too: it takes its place there, so the plain inputs of a formula have one order whichever month was asked for.
            var known = shownOnly ? -1 : inputs.FindIndex(i => i.ShownOnly && i.Code == name);
            if (known >= 0)
            {
                var input = inputs[known];
                inputs.RemoveAt(known);
                inputs.Add(input with { ShownOnly = false });
            }

            return;
        }

        _arguments.TryGetValue(name, out var argument);
        inputs.Add(new TraceInput(
            TraceInputKind.Argument,
            name,
            Format(Evaluate(node, new EvaluationBudget(Evaluator.MaxEvaluationSteps))),
            argument?.UnitId is { } unitId ? _runtime.UnitCodes.GetValueOrDefault(unitId) : null,
            new TraceCell(_input.TableInstanceId, _input.SourceRowKey, name),
            ShownOnly: shownOnly));
    }

    /// <summary>Значення для трейсу й живого перегляду.</summary>
    internal static string? Format(ExpressionValue value)
        => value.Type switch
        {
            ExpressionValueType.Null => null,
            ExpressionValueType.Error => value.ErrorCode,
            ExpressionValueType.Number => value.AsNumber() is { } number
                ? TraceJson.Format(number)
                : value.AsDouble()?.ToString("R", CultureInfo.InvariantCulture),
            ExpressionValueType.Boolean => (bool)value.Value! ? "true" : "false",
            ExpressionValueType.Date => ((DateTime)value.Value!).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            _ => value.Value as string,
        };

    private sealed record Frame(CompiledScript Script, LibraryProgram? Library, Dictionary<string, ExpressionValue>? Parameters);

    private sealed record SubstanceFrame(string Variable, string Code, long EntryId);
}
