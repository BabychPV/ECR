using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;
using Ecr.Scripting;

namespace Ecr.Calculations;

/// <summary>Параметри підготовки скрипта для живого перегляду.</summary>
/// <param name="TextOverride">
/// Текст скрипта замість збереженого (чернетка в редакторі); <c>null</c> — збережений. Бібліотеки беруться з
/// матеріалізованих імпортів версії, якщо не задано <paramref name="ImportResolver"/>.
/// </param>
/// <param name="AllowShadowLibraries">
/// Паритет (план §8.4): бібліотека може бути ще на <c>Engine = Formulas</c> з тіньовим текстом — береться її тіньовий
/// текст. Типово <c>false</c>: прогін версії-скрипта вимагає бібліотек на рушії <c>Script</c>.
/// </param>
/// <param name="ImportResolver">
/// Імпорти ТЕКСТУ (<paramref name="TextOverride"/>) за бізнес-датою: незбережений <c>import X;</c> теж працює.
/// Діє лише разом із <paramref name="TextOverride"/>.
/// </param>
public sealed record ScriptPrepareOptions(
    string? TextOverride = null,
    bool AllowShadowLibraries = false,
    Func<DateOnly, CancellationToken, Task<IReadOnlyList<MethodologyLibrary>>>? ImportResolver = null)
{
    /// <summary>
    /// ✎ integ-calc-subject: межі періоду (перший і останній день, включно) для прогону БЕЗ документа (суб'єкт розрахунку,
    /// DESIGN-pi-composition-methodology §4.4); <c>null</c> — межі з періоду документа прив'язки, як і раніше.
    /// </summary>
    public PeriodBounds? PeriodBounds { get; init; }

    /// <summary>✎ integ-calc-subject: проєкт документів-джерел <c>DOCVALUE</c> прогону без документа; <c>null</c> — проєкт документа.</summary>
    public int? SourceProjectId { get; init; }

    /// <summary>
    /// ✎ AZ-1: рішення викликача про доступ до джерел даних програми (<see cref="ScriptDataSources"/>) — після завантаження
    /// програми, ДО першого читання довідників, документів-джерел і потоків; <c>null</c> — без перевірки (перерахунок).
    /// </summary>
    public Func<ScriptDataSources, CancellationToken, Task>? AuthorizeSources { get; init; }
}

/// <summary>
/// Модуль розрахунку версій методологій на рушії <see cref="MethodologyEngine.Script"/> (MS, план §4.4).
/// </summary>
/// <remarks>
/// ⛔ Числа — лише <see cref="Evaluator"/> і арифметика режиму версії; кроки, маскування <c>Legacy</c>, масштаби й
/// округлення виходів — <see cref="CalculationSteps"/> (той самий код, що в <see cref="GenericCalculationModule"/>).
/// Модуль нічого не пише в базу: результат повертається, запис робить <c>CalculationOutputWriter</c>.
/// <para>
/// ⚠ Модуль розв'язується зі scope гілки пакета й живе рівно стільки, скільки гілка; усе, що не залежить від
/// рядка, лежить у <see cref="ScriptRuntime"/> (на прив'язку), який несе <see cref="CalculationBindingContext"/>.
/// </para>
/// </remarks>
public sealed class ScriptCalculationModule(
    Evaluator evaluator,
    IMethodologyStore methodologies,
    ScriptProgramCache programs,
    CalendarContext calendar,
    IUnitCatalog unitCatalog,
    IPeriodStore periods,
    ICalculationBindingStore bindingStore,
    IRowStore rows,
    ICellStore cells,
    IMetadataCache metadata,
    CalculationInputBuilder inputBuilder,
    ICalculationResultStore results,
    ScriptRunContext? runContext = null,
    IRegistryStore? registryStore = null,
    IRegistrySnapshotLoader? registryLoader = null,
    IScriptRuntimeStore? scriptStore = null,
    CalculationLimits? limits = null,
    IMonthColumnRouter? monthRouter = null,
    ISourceDocumentValues? sourceDocuments = null,
    ICalcSubjectReferenceRows? referenceRows = null) : ICalculationModule
{
    private readonly ScriptProgramLoader _loader = new(methodologies, programs);
    private readonly Evaluator _strict = evaluator.WithArithmetic(EvaluationArithmetics.For(NumericMode.Strict));
    private readonly Evaluator _legacy = evaluator.WithArithmetic(EvaluationArithmetics.For(NumericMode.Legacy));
    private readonly CalculationLimits _limits = limits ?? new CalculationLimits();
    private UnitCatalogTables? _units;

    /// <summary>
    /// Бюджет кроків ОДНОГО рядка на всі його оператори (PSS-21) — з конфігурації,
    /// <see cref="CalculationLimits.MaxRowEvaluationSteps"/> (типово <see cref="CalculationLimits.DefaultMaxRowEvaluationSteps"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Діє і в перерахунку, і в перегляді; детермінований (рахується робота, а не час). Рядок, що вичерпав бюджет,
    /// отримує <c>#BUDGET</c> на кожен наступний оператор — та сама помилка кроку, що й за стелю одного оператора.
    /// </remarks>
    public int MaxRowEvaluationSteps => _limits.MaxRowEvaluationSteps;

    /// <inheritdoc />
    public string Code => "script";

    /// <inheritdoc />
    public CalculationLevel Level => CalculationLevel.Configuration;

    /// <inheritdoc />
    public bool CanHandle(MethodologyDescriptor methodology)
    {
        ArgumentNullException.ThrowIfNull(methodology);

        return methodology.Level == CalculationLevel.Configuration && methodology.Engine == MethodologyEngine.Script;
    }

    /// <inheritdoc />
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology, long documentId, PeriodKey periodKey, CancellationToken ct)
        => PrepareAsync(methodology, documentId, periodKey, registries: null, ct);

    /// <inheritdoc />
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology,
        long documentId,
        PeriodKey periodKey,
        RegistrySnapshotCache? registries,
        CancellationToken ct)
        => PrepareAsync(methodology, documentId, periodKey, registries, options: null, ct);

    /// <summary>
    /// Читає все, що не залежить від рядка: програму з бібліотеками, склад версії, період, довідники, одиниці,
    /// Id записів <c>entry()</c> (план §4.4).
    /// </summary>
    /// <param name="methodology">Версія методології.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="registries">Кеш знімків довідників прогону; <c>null</c> — власний на цю прив'язку.</param>
    /// <param name="options">Параметри живого перегляду (текст замість збереженого); <c>null</c> — немає.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="Domain.Abstractions.DomainException">
    /// <c>ECR-CALC-0422</c>: скрипта немає, він не компілюється або бібліотека недоступна.
    /// </exception>
    public async Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology,
        long documentId,
        PeriodKey periodKey,
        RegistrySnapshotCache? registries,
        ScriptPrepareOptions? options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodology);

        // ✎ DESIGN-calc-speedup P4: незмінне для опублікованої версії (склад, програма з бібліотеками на дату, межі періоду
        // документа) — у задачі перерахунку раз на задачу (JobCachedAsync), а не на кожну прив'язку × період.
        var versionId = methodology.MethodologyVersionId;
        // ✎ integ-calc-subject: прогін без документа несе межі періоду сам — документа, з якого їх читати, немає.
        var period = options?.PeriodBounds is { } bounds
            ? calendar.Build(
                bounds.PeriodStart, bounds.PeriodEnd, methodology.CalendarMode, periodKey.Value / 100, (byte)(periodKey.Value % 100))
            : await JobCachedAsync(
                    Key("period", documentId, periodKey.Value, methodology.CalendarMode),
                    () => CalculationSteps.PeriodAsync(periods, calendar, methodology, documentId, periodKey, ct))
                .ConfigureAwait(false);

        // `period.Month` of a script is a month of the calendar. The number of the period is one only in a project of months: 2 is also April-June.
        if (period.Sequence != period.Start.Month)
        {
            period = calendar.Build(period.Start, period.End, period.Mode, period.Year, (byte)period.Start.Month);
        }

        var program = await LoadProgramAsync(methodology, period.End, options, ct).ConfigureAwait(false);
        var script = program.Main;

        // ⛔ AZ-1: живий перегляд проганяє текст викликача, а текст сам називає, що читати (довідники, DOCVALUE, STREAMVALUE).
        // Рішення про доступ — ДО першого читання і над тим, що справді буде прочитано (програма з бібліотеками на дату
        // періоду, а не аналіз тексту на дату версії): інакше значення вже в пам'яті, і лишається сподіватися на фільтр.
        if (options?.AuthorizeSources is { } authorize)
        {
            var sources = await DataSourcesAsync(methodology.MethodologyId, program, documentId, period.Year, options, ct)
                .ConfigureAwait(false);
            await authorize(sources, ct).ConfigureAwait(false);
        }

        var substances = await JobCachedAsync(Key("substances", versionId), () => methodologies.GetSubstancesAsync(versionId, ct))
            .ConfigureAwait(false);
        var outputs = await JobCachedAsync(Key("outputs", versionId), () => methodologies.GetOutputsAsync(versionId, ct))
            .ConfigureAwait(false);
        var scales = await JobBatchedReads.OutputScalesAsync(bindingStore, methodology.MethodologyId, ct).ConfigureAwait(false);

        // Код речовини → Id запису: лише коли скрипт має foreach substance.
        IReadOnlyDictionary<long, string>? substanceCodes = null;
        IReadOnlyDictionary<string, long>? substanceIds = null;
        if (script.Substances.Count > 0)
        {
            substanceCodes = await JobCachedAsync(
                    Key("substanceCodes", versionId), () => methodologies.GetSubstanceCodesAsync(versionId, ct))
                .ConfigureAwait(false);
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, code) in substanceCodes)
            {
                map.TryAdd(code, id);
            }

            substanceIds = map;
        }

        var (snapshot, dated) = await RegistriesAsync(methodology.MethodologyId, program, period, registries, ct).ConfigureAwait(false);
        var units = await UnitsAsync(ct).ConfigureAwait(false);
        var entries = await EntriesAsync(program, ct).ConfigureAwait(false);

        // ✎ hse400-direct-ref P1: DOCVALUE — документ-джерело ПРОЄКТУ документа прив'язки за рік періоду (явний документ
        // прогону; тест-кейс без документа — «немає проєкту», AC-10). Скрипт без DOCVALUE — нуль звернень.
        IReadOnlyCollection<string> sourceTemplates =
            [.. ScriptRuntime.AllScripts(program).SelectMany(s => s.SourceTemplates).Distinct(StringComparer.OrdinalIgnoreCase)];
        var sourceValues = options?.SourceProjectId is { } sourceProject
            ? await Application.Recalculation.SourceDocumentLookups.ForProjectAsync(
                    sourceDocuments, sourceProject, sourceTemplates, period.Year, ct)
                .ConfigureAwait(false)
            : await Application.Recalculation.SourceDocumentLookups.ForDocumentAsync(
                    sourceDocuments, documentId, sourceTemplates, period.Year, ct)
                .ConfigureAwait(false);

        // ✎ calc-pi-2b: STREAMVALUE — рядки довідкових потоків із літералів скрипта й бібліотек до кінця періоду (останній
        // день включно). Скрипт без STREAMVALUE чи без сховища потоків — нуль звернень (STREAMVALUE дає null).
        var referenceStreams = await ReferenceStreamsAsync(program, period, ct).ConfigureAwait(false);

        var runtime = new ScriptRuntime(
            program,
            new ScriptDataAccess(rows, cells, metadata, inputBuilder, methodologies, results, scriptStore, runContext, _limits, monthRouter),
            methodology,
            documentId,
            periodKey,
            new PeriodBounds(period.Start, period.End),
            units.Table,
            units.Codes,
            units.Ids,
            entries)
        {
            DatedRegistries = dated,
        };

        return new CalculationBindingContext(
            methodology,
            documentId,
            periodKey,
            [],
            substances,
            outputs,
            period,
            scales ?? EmptyScales,
            EmptyConstants,
            snapshot,
            Libraries: null,
            CategoryRule: null,
            substanceCodes,
            KnownCategories: null,
            script,
            substanceIds,
            runtime,
            SourceDocuments: sourceValues)
        {
            ReferenceStreams = referenceStreams,
            OutputUnits = await JobBatchedReads
                .OutputUnitsAsync(bindingStore, unitCatalog, methodology.MethodologyId, ct).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// ✎ calc-pi-2b: довідкові потоки прив'язки — коди з <c>CompiledScript.ReferenceStreams</c> скрипта й бібліотек, рядки з
    /// часом до кінця періоду. ✎ P4: у задачі перерахунку — раз на (потоки, кінець періоду).
    /// </summary>
    private async Task<IReferenceStreamLookup?> ReferenceStreamsAsync(
        LoadedProgram program, Ecr.Expressions.PeriodContext period, CancellationToken ct)
    {
        string[] codes = [.. ScriptRuntime.AllScripts(program)
            .SelectMany(s => s.ReferenceStreams)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)];
        if (codes.Length == 0 || referenceRows is null)
        {
            return null;
        }

        var until = period.End.AddDays(1).ToDateTime(TimeOnly.MinValue);
        return await JobCachedAsync<IReferenceStreamLookup>(
                Key("referenceStreams", string.Join(',', codes).ToUpperInvariant(), until.ToString("O", CultureInfo.InvariantCulture)),
                async () => PreparedReferenceStreams.Build(
                    codes, await referenceRows.ReadAsync(codes, until, ct).ConfigureAwait(false)))
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CalculationOutput> ExecuteAsync(CalculationInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var context = await PrepareAsync(input.Methodology, input.DocumentId, input.PeriodKey, ct).ConfigureAwait(false);
        return await ExecuteAsync(context, input, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CalculationOutput> ExecuteAsync(
        CalculationBindingContext binding, CalculationInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(input);

        // ✎ CALC-ENGINE-PERF 18.12 (крок 8): поза живим переглядом величини рядка (detail) нікому не потрібні — не збираємо.
        return (await ExecuteCoreAsync(binding, input, ScriptRunLimits.Default, collectDetail: false, ct).ConfigureAwait(false)).Output;
    }

    /// <summary>
    /// Те саме, що <see cref="ExecuteAsync(CalculationBindingContext, CalculationInput, CancellationToken)"/>, і ще
    /// перелік усіх величин рядка (<c>var</c>, <c>visible var</c>, <c>output</c>, по речовинах) — для живого перегляду.
    /// </summary>
    /// <param name="binding">Контекст прив'язки з <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, RegistrySnapshotCache?, ScriptPrepareOptions?, CancellationToken)"/>.</param>
    /// <param name="input">Вхід рядка.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<(CalculationOutput Output, IReadOnlyList<ScriptValue> Values)> ExecuteDetailedAsync(
        CalculationBindingContext binding, CalculationInput input, CancellationToken ct)
        => ExecuteDetailedAsync(binding, input, ScriptRunLimits.Default, ct);

    /// <summary>
    /// Те саме, що <see cref="ExecuteDetailedAsync(CalculationBindingContext, CalculationInput, CancellationToken)"/>, з
    /// межами запиту понад бюджет рядка (PSS-21): спільний бюджет кроків і стеля величин живого перегляду.
    /// </summary>
    /// <param name="binding">Контекст прив'язки з <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, RegistrySnapshotCache?, ScriptPrepareOptions?, CancellationToken)"/>.</param>
    /// <param name="input">Вхід рядка.</param>
    /// <param name="limits">Межі прогону.</param>
    /// <param name="ct">Токен скасування: перевіряється й між операторами скрипта.</param>
    public Task<(CalculationOutput Output, IReadOnlyList<ScriptValue> Values)> ExecuteDetailedAsync(
        CalculationBindingContext binding, CalculationInput input, ScriptRunLimits limits, CancellationToken ct)
        => ExecuteCoreAsync(binding, input, limits, collectDetail: true, ct);

    private async Task<(CalculationOutput Output, IReadOnlyList<ScriptValue> Values)> ExecuteCoreAsync(
        CalculationBindingContext binding, CalculationInput input, ScriptRunLimits limits, bool collectDetail, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(limits);

        // ⛔ Контекст і рядок мусять бути з ОДНІЄЇ прив'язки (дефект D-112: число лишилось би правдоподібним).
        if (binding.Methodology.MethodologyVersionId != input.Methodology.MethodologyVersionId
            || binding.DocumentId != input.DocumentId
            || binding.PeriodKey != input.PeriodKey)
        {
            throw new ArgumentException(
                $"Binding context (version {binding.Methodology.MethodologyVersionId}, document "
                + $"{binding.DocumentId}, period {binding.PeriodKey.Value}) does not match the row "
                + $"(version {input.Methodology.MethodologyVersionId}, document {input.DocumentId}, "
                + $"period {input.PeriodKey.Value}).",
                nameof(binding));
        }

        if (binding.Script is not { } script || binding.ScriptRuntime is not ScriptRuntime runtime)
        {
            throw new ArgumentException(
                "Binding context was not prepared by the script module (no Script or ScriptRuntime).", nameof(binding));
        }

        var version = input.Methodology;
        var numeric = new NumericPolicy(version.NumericMode);
        var instance = await runtime.InstanceAsync(input.TableInstanceId, ct).ConfigureAwait(false);

        // Вхід рядка + результати інших методологій як значення колонок Calculated (§13.9).
        var arguments = ScriptRuntime.ArgumentsOf(
            input.Arguments, instance.Calculated.GetValueOrDefault(input.SourceRowKey ?? string.Empty));

        // Таблиці-псевдоніми — до обчислення: хостова функція синхронна.
        var tables = new List<(CompiledScript Owner, string Alias, AliasRows Rows)>();
        foreach (var owner in ScriptRuntime.AllScripts(runtime.Program))
        {
            foreach (var alias in owner.Tables.Keys)
            {
                tables.Add((owner, alias, await runtime.AliasRowsAsync(owner, alias, instance, ct).ConfigureAwait(false)));
            }
        }

        // A row added after the approval of a sheet that is read counts in a number of the year, not in one of the month. A script that
        // fills columns of both kinds goes over the row twice, and each output is taken from the pass with its own rows. An output that fills
        // no column stands in the results of the month and counts as one of the month.
        var ofYear = tables.Exists(t => t.Rows.HasLate)
            ? await runtime.OutputsOfYearAsync(instance.Reference, ct).ConfigureAwait(false)
            : OutputsOfYear.None;
        ScriptRowPass pass;
        if (ofYear.Codes.Count == 0)
        {
            pass = Run(wholeYear: false);
        }
        else if (!ofYear.FillsMonthsToo && script.Outputs.All(o => ofYear.Codes.Contains(o.Code)))
        {
            pass = Run(wholeYear: true);
        }
        else
        {
            pass = Run(wholeYear: false).With(Run(wholeYear: true), ofYear.Codes);
        }

        var (values, detail, trace, readFields) = pass;

        var output = new CalculationOutput(
            input.DocumentId,
            input.SourceRowKey,
            values,
            [.. trace.Steps.Select(s => new CalculationTraceStep(
                s.Order, s.Code, s.Expression, s.Value, s.Error, s.Masked, input.OmitTraceDetail ? null : s.ToJson(),
                s.SubstanceEntryId))],
            ReadArguments(input, trace),
            input.TableInstanceId > 0 ? input.TableInstanceId : (long?)null)
        {
            // Рядок без жодного значення — назвати обов'язкові поля, яких бракує (інакше тихий нуль).
            // ✎ D-578 (Q2, рішення людини 26.11: «бракує даних — не 0»): і рядок, що дав ЧАСТИНУ виходів, — коли хоч одного
            // виходу немає, а поле, яке читає скрипт, порожнє, — рядок теж отримує названу проблему MissingInputs.
            // ✎ Борги 27.11 (п. 4, звуження огляду M3): названо лише порожні обов'язкові поля, які скрипт СПРАВДІ ПРОЧИТАВ за цей
            // прогін рядка (гілки, що виконались), — не всі порожні поля рядка. Межа: облік — на прогін рядка, а не на вихід
            // (вихід не зв'язаний статично з полями, а змінні — з полями, які вони читали), тож поле, прочитане для вже
            // порахованого виходу, теж названо (у формул — лише поля відсутнього виходу, GenericCalculationModule).
            MissingArguments = script.Outputs.Count > 0 && AnyOutputAbsent(script.Outputs.Select(o => o.Code), values)
                ? MissingArgumentsOf(runtime.Program, arguments, readFields)
                : null,
            StepError = trace.FirstFailure is { } failure
                ? new CalculationStepError(failure.Code, failure.Error, trace.FailedStepCount, trace.AllFailuresAreMissingArgument)
                : null,
        };

        return (output, (IReadOnlyList<ScriptValue>?)detail ?? []);

        ScriptRowPass Run(bool wholeYear)
        {
            var steps = new TraceRecorder(version.TraceLevel);
            var results = new List<CalculationOutputValue>();
            var all = collectDetail ? new List<ScriptValue>() : null;
            var context = new ScriptEvaluationContext(
                runtime,
                version.NumericMode == NumericMode.Legacy ? _legacy : _strict,
                numeric,
                steps,
                binding,
                input,
                arguments,
                instance);
            foreach (var (owner, alias, read) in tables)
            {
                context.SetAliasRows(owner, alias, wholeYear ? read.All : read.OfMonth, read.Table);
            }

            new ScriptRowRun(context, runtime, binding, input, numeric, steps, results, all, limits, MaxRowEvaluationSteps, ct).Run();
            return new ScriptRowPass(results, all, steps, context.ReadFields);
        }
    }

    /// <summary>What one pass of the script over a row gave.</summary>
    /// <param name="Values">Results.</param>
    /// <param name="Detail">All values, for the preview; <c>null</c> - not collected.</param>
    /// <param name="Trace">Steps and failed outputs.</param>
    /// <param name="ReadFields">Fields of the row that were read.</param>
    private sealed record ScriptRowPass(
        List<CalculationOutputValue> Values, List<ScriptValue>? Detail, TraceRecorder Trace, IReadOnlySet<string> ReadFields)
    {
        /// <summary>
        /// The same row with some outputs of another pass. Only those: the steps of the values in between stay the ones of this pass.
        /// </summary>
        /// <param name="other">The other pass.</param>
        /// <param name="outputs">The outputs that are taken from it.</param>
        public ScriptRowPass With(ScriptRowPass other, IReadOnlySet<string> outputs)
        {
            var trace = new TraceRecorder(Trace.Level);
            trace.TakeOver(Trace, code => !outputs.Contains(code));
            trace.TakeOver(other.Trace, outputs.Contains);
            return new ScriptRowPass(
                [.. Values.Where(v => !outputs.Contains(v.OutputCode)), .. other.Values.Where(v => outputs.Contains(v.OutputCode))],
                Detail is null || other.Detail is null
                    ? null
                    : [.. Detail.Where(v => !outputs.Contains(v.Name)), .. other.Detail.Where(v => outputs.Contains(v.Name))],
                trace,
                new HashSet<string>(ReadFields.Concat(other.ReadFields), StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Методології, чиї РЕЗУЛЬТАТИ читає скрипт: колонки <c>Calculated</c> власної таблиці й таблиць-псевдонімів, прив'язані
    /// до виходів інших методологій (MS, план §13.9). Версійний зріз <see cref="ReadsBindingsAsync"/>.
    /// </summary>
    /// <param name="methodology">Версія-скрипт.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці прив'язки.</param>
    /// <param name="onDate">Бізнес-дата: кінець періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатори методологій (без самої себе).</returns>
    public async Task<IReadOnlySet<int>> ReadsMethodologyIdsAsync(
        MethodologyDescriptor methodology, long tableInstanceId, DateOnly onDate, CancellationToken ct)
        => (await ReadsBindingsAsync(methodology, tableInstanceId, onDate, ct).ConfigureAwait(false))
            .Select(r => r.MethodologyId)
            .ToHashSet();

    /// <summary>
    /// Точні читання результатів: пари (методологія-джерело, екземпляр таблиці), чиї числа прив'язка скрипта читає
    /// колонками <c>Calculated</c> — власної таблиці й таблиць-псевдонімів (MS, план §13.9). Число колонки, прив'язаної
    /// до виходу методології M, лежить у результатах прив'язки (M, екземпляр цієї таблиці), тож порядок розрахунку й
    /// цикли будуються на цих парах, а не на цілих версіях.
    /// </summary>
    /// <param name="methodology">Версія-скрипт.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці прив'язки.</param>
    /// <param name="onDate">Бізнес-дата: кінець періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Пари (методологія, екземпляр), без власної методології.</returns>
    public async Task<IReadOnlySet<(int MethodologyId, long TableInstanceId)>> ReadsBindingsAsync(
        MethodologyDescriptor methodology, long tableInstanceId, DateOnly onDate, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodology);

        var program = await LoadProgramAsync(methodology, onDate, options: null, ct).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var monthly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var script in ScriptRuntime.AllScripts(program))
        {
            foreach (var field in script.RowFields)
            {
                names.Add(field.Name);
                if (field.IsMonthly)
                {
                    monthly.Add(field.Name);
                }
            }
        }

        var own = await InstanceOfAsync(tableInstanceId, ct).ConfigureAwait(false);
        var wanted = new HashSet<(int TableDefId, int ColumnDefId, long InstanceId)>();

        async Task AddAsync(TableInstanceRef instance, HashSet<string> columnNames, HashSet<string> monthlyNames)
        {
            var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
            foreach (var column in TemplateStructureIndex.For(snapshot).Columns(instance.TableDefId))
            {
                if (!column.IsDeleted && column.DataType == CellDataType.Calculated
                    && ScriptRuntime.IsRead(column, snapshot, columnNames, monthlyNames))
                {
                    wanted.Add((column.TableDefId, column.Id, instance.TableInstanceId));
                }
            }
        }

        await AddAsync(own, names, monthly).ConfigureAwait(false);

        var aliasScripts = ScriptRuntime.AllScripts(program).Where(s => s.Tables.Count > 0).ToList();
        if (aliasScripts.Count > 0)
        {
            // ✎ CALC-ENGINE-PERF (крок 6): екземпляри документа за період — раз на задачу, не на кожну скриптову прив'язку.
            var instances = await JobCachedAsync(
                    Key("instances", own.DocumentId, own.PeriodKey),
                    () => rows.GetTableInstancesAsync(own.DocumentId, new PeriodKey(own.PeriodKey), ct))
                .ConfigureAwait(false);
            foreach (var instance in instances)
            {
                var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
                var code = ScriptRuntime.TableCodeOf(snapshot, instance.TableDefId);
                foreach (var script in aliasScripts)
                {
                    foreach (var (alias, tableRef) in script.Tables)
                    {
                        if (string.Equals(tableRef.TableCode, code, StringComparison.OrdinalIgnoreCase)
                            && script.TableColumns.TryGetValue(alias, out var columns))
                        {
                            await AddAsync(
                                    instance,
                                    columns.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
                                    columns.Where(c => c.IsMonthly).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase))
                                .ConfigureAwait(false);
                        }
                    }
                }
            }
        }

        if (wanted.Count == 0)
        {
            return new HashSet<(int, long)>();
        }

        var bindings = await methodologies
            .GetColumnResultBindingsAsync([.. wanted.Select(w => w.TableDefId).Distinct()], ct)
            .ConfigureAwait(false);

        var reads = new HashSet<(int MethodologyId, long TableInstanceId)>();
        foreach (var binding in bindings.Where(b => b.MethodologyId != methodology.MethodologyId))
        {
            foreach (var read in wanted.Where(w => w.TableDefId == binding.TableDefId && w.ColumnDefId == binding.ColumnDefId))
            {
                reads.Add((binding.MethodologyId, read.InstanceId));
            }
        }

        return reads;
    }

    /// <summary>Код таблиці екземпляра — для повідомлень оркестратора (цикл читання результатів).</summary>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<string> TableCodeOfInstanceAsync(long tableInstanceId, CancellationToken ct)
    {
        var instance = await InstanceOfAsync(tableInstanceId, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        return ScriptRuntime.TableCodeOf(snapshot, instance.TableDefId);
    }

    /// <summary>
    /// ✎ b29 recalc-whole-doc (AC-1): назва аркуша, якому належить таблиця екземпляра, — для повідомлення про цикл (людина
    /// бачить аркуші, а не коди таблиць). Назва англійською (мова повідомлень сервера), інакше будь-яка, інакше код аркуша.
    /// </summary>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<string> SheetNameOfInstanceAsync(long tableInstanceId, CancellationToken ct)
    {
        var instance = await InstanceOfAsync(tableInstanceId, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var sheet = snapshot.Sheets.FirstOrDefault(s => s.Tables.Any(t => t.Id == instance.TableDefId));
        if (sheet is null)
        {
            return string.Empty;
        }

        var name = sheet.NameL10n.Get("en") ?? sheet.NameL10n.Values.Values.FirstOrDefault();
        return string.IsNullOrWhiteSpace(name) ? sheet.Code : name;
    }

    // ───── допоміжне ─────

    private static readonly IReadOnlyDictionary<string, byte?> EmptyScales =
        new Dictionary<string, byte?>(StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<MethodologyConstant>> EmptyConstants =
        new Dictionary<string, IReadOnlyList<MethodologyConstant>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>✎ D-578 (Q2): хоч один оголошений вихід рядок не дав (усі — і нуль значень — теж «відсутні»).</summary>
    internal static bool AnyOutputAbsent(IEnumerable<string> outputCodes, IReadOnlyCollection<CalculationOutputValue> values)
    {
        var produced = values.Select(v => v.OutputCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return outputCodes.Any(code => !produced.Contains(code));
    }

    private static List<string>? MissingArgumentsOf(
        LoadedProgram program, Dictionary<string, CalculationArgument> arguments, IReadOnlySet<string> read)
    {
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var script in ScriptRuntime.AllScripts(program))
        {
            foreach (var field in script.RowFields)
            {
                // Місячне звернення розв'язується в рантаймі (§13.2): статично його не перевірити.
                if (field.IsOptional || field.IsMonthly || !read.Contains(field.Name) || !seen.Add(field.Name))
                {
                    continue;
                }

                if (!arguments.TryGetValue(field.Name, out var argument)
                    || (argument.Value is null && string.IsNullOrWhiteSpace(argument.ValueString) && argument.EntryId is null
                        && (argument.ValueDate is null || program.Main.RegistryAsOf is null)))
                {
                    missing.Add(field.Name);
                }
            }
        }

        return missing.Count == 0 ? null : missing;
    }

    private static List<CalculationArgument> ReadArguments(CalculationInput input, TraceRecorder trace)
    {
        var read = trace.Steps
            .SelectMany(s => s.Detail?.Inputs ?? [])
            .Where(i => i.Kind == TraceInputKind.Argument && !i.ByMonthOnly)
            .Select(i => i.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return read.Count == 0
            ? []
            : [.. input.Arguments
                .Where(a => read.Contains(a.ArgumentCode))
                .DistinctBy(a => a.ArgumentCode, StringComparer.OrdinalIgnoreCase)];
    }

    private async Task<UnitCatalogTables> UnitsAsync(CancellationToken ct)
        => _units ??= await JobCachedAsync(
                "units",
                async () => UnitCatalogTables.Build(await unitCatalog.GetAsync(ct).ConfigureAwait(false)))
            .ConfigureAwait(false);

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 6): екземпляр таблиці (документ, період, таблиця, версія шаблону — незмінні для Id) — у
    /// задачі раз на екземпляр, а не на кожну прив'язку; поза задачею — як було.
    /// </summary>
    private Task<TableInstanceRef> InstanceOfAsync(long tableInstanceId, CancellationToken ct)
        => JobCachedAsync(Key("instance", tableInstanceId), () => rows.ResolveTableInstanceAsync(tableInstanceId, ct));

    /// <summary>✎ DESIGN-calc-speedup P4: значення з кешу задачі перерахунку; поза задачею — прочитане щоразу, як до кроку.</summary>
    private static Task<T> JobCachedAsync<T>(string key, Func<Task<T>> load)
        => CalculationJobCache.Current is { } job ? job.GetOrAddAsync("script|" + key, load) : load();

    private static string Key(string kind, params object[] parts)
        => kind + "|" + string.Join('|', parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture)));

    /// <summary>
    /// Програма версії з бібліотеками на дату. ✎ P4: у задачі — раз на (версія, дата) для збереженого тексту (і для
    /// Prepare, і для <see cref="ReadsBindingsAsync"/>, які раніше вантажили її двічі); текст живого перегляду — щоразу.
    /// </summary>
    private Task<LoadedProgram> LoadProgramAsync(
        MethodologyDescriptor methodology, DateOnly onDate, ScriptPrepareOptions? options, CancellationToken ct)
    {
        var allowShadow = options?.AllowShadowLibraries ?? false;
        Task<LoadedProgram> Load()
            => _loader.LoadAsync(methodology, onDate, options?.TextOverride, options?.ImportResolver, ct, allowShadow);

        return options?.TextOverride is null && options?.ImportResolver is null
            ? JobCachedAsync(
                Key("program", methodology.MethodologyVersionId, onDate.ToString("O", CultureInfo.InvariantCulture), allowShadow,
                    methodology.Code, methodology.VersionNumber, methodology.NumericMode, methodology.Level),
                Load)
            : Load();
    }

    /// <summary>
    /// Id записів <c>entry()</c> версії й бібліотек: код довідника → код запису → Id. Нерозв'язаний запис у таблицю
    /// не потрапляє, і вираз дає <c>#REF</c>, а умова вибору рядків — «тексту немає».
    /// </summary>
    private async Task<Dictionary<string, long>> EntriesAsync(LoadedProgram program, CancellationToken ct)
    {
        var entries = new Dictionary<string, long>(StringComparer.Ordinal);
        if (registryStore is null)
        {
            return entries;
        }

        var refs = ScriptRuntime.AllScripts(program)
            .SelectMany(s => s.RegistryEntries)
            .DistinctBy(e => ScriptRuntime.EntryKey(e.RegistryCode, e.EntryCode), StringComparer.Ordinal)
            .ToList();

        // ✎ DESIGN-calc-speedup P4: у задачі — пакетом (один запит описів + один на довідник) і раз на набір посилань на
        // задачу; записи довідника можуть змінитися між задачами, тому лише на задачу, не на процес.
        if (CalculationJobCache.Current is { } job)
        {
            if (refs.Count == 0)
            {
                return entries;
            }

            var key = "script|entries|" + string.Join(
                ';', refs.Select(e => ScriptRuntime.EntryKey(e.RegistryCode, e.EntryCode)).Order(StringComparer.Ordinal));
            var found = await job
                .GetOrAddAsync(key, () => EntriesBatchAsync(registryStore, [.. refs.Select(e => (e.RegistryCode, e.EntryCode))], ct))
                .ConfigureAwait(false);
            return new Dictionary<string, long>(found, StringComparer.Ordinal);
        }

        var definitions = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in refs)
        {
            if (!definitions.TryGetValue(entry.RegistryCode, out var definitionId))
            {
                definitionId = (await registryStore.FindDefinitionAsync(entry.RegistryCode, ct).ConfigureAwait(false))?.Id;
                definitions[entry.RegistryCode] = definitionId;
            }

            if (definitionId is { } id
                && await registryStore.FindEntryByCodeAsync(id, entry.EntryCode, ct).ConfigureAwait(false) is { } found)
            {
                entries[ScriptRuntime.EntryKey(entry.RegistryCode, entry.EntryCode)] = found.Id;
            }
        }

        return entries;
    }

    /// <summary>
    /// ✎ DESIGN-calc-speedup P4: те саме, що поодинокий шлях <see cref="EntriesAsync"/> (<c>FindDefinitionAsync</c> +
    /// <c>FindEntryByCodeAsync</c> на кожне посилання), пакетом: описи — одним запитом, записи — одним на довідник. Коди
    /// порівнюються без урахування регістру — так їх порівнює колація бази в поодинокому шляху.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, long>> EntriesBatchAsync(
        IRegistryStore registryStore, IReadOnlyList<(string RegistryCode, string EntryCode)> refs, CancellationToken ct)
    {
        var entries = new Dictionary<string, long>(StringComparer.Ordinal);
        var registryCodes = refs.Select(r => r.RegistryCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var definitions = await JobBatchedReads.RegistryIdsAsync(registryStore, registryCodes, ct).ConfigureAwait(false);

        foreach (var registry in refs
                     .Where(r => definitions.ContainsKey(r.RegistryCode))
                     .GroupBy(r => definitions[r.RegistryCode]))
        {
            var found = (await registryStore
                    .FindEntriesByCodesAsync(registry.Key, [.. registry.Select(r => r.EntryCode)], ct)
                    .ConfigureAwait(false) ?? [])
                .GroupBy(e => e.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
            foreach (var (registryCode, entryCode) in registry)
            {
                if (found.TryGetValue(entryCode, out var id))
                {
                    entries[ScriptRuntime.EntryKey(registryCode, entryCode)] = id;
                }
            }
        }

        return entries;
    }

    private static List<string> RegistryCodesOf(IEnumerable<CompiledScript> scripts)
        => [.. scripts
            .SelectMany(s => s.RegistryCodes)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Id довідників знімка: названі кодами й довідники колонок Lookup методології.</summary>
    private async Task<IReadOnlyList<int>> ResolveRegistryIdsAsync(int methodologyId, List<string> codes, CancellationToken ct)
    {
        IEnumerable<int> named = codes.Count == 0
            ? []
            : (await JobBatchedReads.RegistryIdsAsync(registryStore!, codes, ct).ConfigureAwait(false)).Values;

        // REGFIELD(row.Lookup, 'NAME') читає запис, що прийшов Lookup-колонкою, — довідники цих колонок
        // ідуть у той самий знімок (аудит L7-06).
        var lookups = await JobBatchedReads.LookupRegistryIdsAsync(bindingStore, methodologyId, ct).ConfigureAwait(false);
        return [.. named.Concat(lookups).Distinct().Order()];
    }

    /// <summary>
    /// ✎ AZ-1: джерела, які прочитає <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, RegistrySnapshotCache?, ScriptPrepareOptions?, CancellationToken)"/>,
    /// за тими самими умовами, що й самі читання нижче (немає сховища — немає й читання, отже й джерела).
    /// </summary>
    private async Task<ScriptDataSources> DataSourcesAsync(
        int methodologyId, LoadedProgram program, long documentId, int year, ScriptPrepareOptions options, CancellationToken ct)
    {
        var scripts = ScriptRuntime.AllScripts(program).ToList();

        IReadOnlyList<int> registryIds = scripts.Any(s => s.NeedsRegistries) && registryStore is not null && registryLoader is not null
            ? await ResolveRegistryIdsAsync(methodologyId, RegistryCodesOf(scripts), ct).ConfigureAwait(false)
            : [];

        string[] templates = [.. scripts.SelectMany(s => s.SourceTemplates).Distinct(StringComparer.OrdinalIgnoreCase)];
        IReadOnlyList<long>? documents = [];
        if (templates.Length > 0 && sourceDocuments is not null)
        {
            var project = options.SourceProjectId
                ?? (documentId > 0 ? await sourceDocuments.ProjectOfDocumentAsync(documentId, ct).ConfigureAwait(false) : null);
            if (project is { } projectId and > 0)
            {
                var all = new List<long>();
                foreach (var template in templates)
                {
                    // ⛔ Читач, що не вміє назвати документи, дає null — і весь набір null: викликач відмовляє, а не пропускає.
                    if (await sourceDocuments.SourceDocumentIdsAsync(projectId, template, year, ct).ConfigureAwait(false) is not { } ids)
                    {
                        documents = null;
                        break;
                    }

                    all.AddRange(ids);
                }

                documents = documents is null ? null : [.. all.Distinct().Order()];
            }
        }

        string[] streams = referenceRows is null
            ? []
            : [.. scripts.SelectMany(s => s.ReferenceStreams).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

        return new ScriptDataSources(registryIds, templates, documents, streams);
    }

    /// <summary>Знімок довідників скрипта й бібліотек — раз на прив'язку (шлях <c>GenericCalculationModule.RegistriesAsync</c>).</summary>
    /// <remarks>
    /// ✎ DESIGN-sg-flaring §5.2a (E4): скрипт із <c>registry as of</c> бере ДЖЕРЕЛО знімків (одне читання БД на набір
    /// довідників за прогін, спільне для документів через <see cref="RegistrySnapshotCache"/>); типовий знімок прив'язки —
    /// з того самого джерела на кінець періоду, знімок рядка — на дату рядка, раз на інтервал чинності.
    /// </remarks>
    private async Task<(IRegistrySnapshot? Snapshot, Ecr.Application.Registries.DatedRegistrySnapshots? Dated)> RegistriesAsync(
        int methodologyId,
        LoadedProgram program,
        Expressions.PeriodContext period,
        RegistrySnapshotCache? cache,
        CancellationToken ct)
    {
        var scripts = ScriptRuntime.AllScripts(program).ToList();
        if (!scripts.Any(s => s.NeedsRegistries) || registryStore is null || registryLoader is null)
        {
            return (null, null);
        }

        var codes = RegistryCodesOf(scripts);

        Task<IReadOnlyList<int>> ResolveAsync() => ResolveRegistryIdsAsync(methodologyId, codes, ct);

        var ids = cache is null
            ? await ResolveAsync().ConfigureAwait(false)
            : await cache.GetOrResolveRegistryIdsAsync(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{methodologyId}|script|{string.Join(',', codes.Select(c => c.ToUpperInvariant()))}"),
                    ResolveAsync)
                .ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return (null, null);
        }

        var runCache = cache ?? new RegistrySnapshotCache(registryAsOfUtc: null);
        if (program.Main.RegistryAsOf is not null)
        {
            var dated = await runCache.GetOrLoadSourceAsync(ids, registryLoader, ct).ConfigureAwait(false);
            return (dated.Get(period.End), dated);
        }

        // Бізнес-дата — останній день ПЕРІОДУ, а не «сьогодні» (§5.7).
        return (await runCache.GetOrLoadAsync(ids, period.End, registryLoader, ct).ConfigureAwait(false), null);
    }
}
