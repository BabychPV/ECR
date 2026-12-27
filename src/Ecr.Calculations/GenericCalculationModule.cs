using System.Collections.Concurrent;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Parsing;

namespace Ecr.Calculations;

/// <summary>
/// Generic-модуль: виконує методологію, задану **даними** — формулами,
/// константами і речовинами (ФВ-9.1).
/// </summary>
/// <remarks>
/// Мета — «generic плюс явний список винятків», а не доведення універсальності
/// (ФВ-9.3). Якщо після класифікації 44 методологій рівень 2 потрібен більш ніж
/// для 5 — проблема не в методологіях, а в граматиці рівня 1: дешевше
/// розширити граматику, ніж плодити скрипти.
/// </remarks>
/// <param name="formulaEngine">Рушій виразів.</param>
/// <param name="methodologies">Склад версій методологій.</param>
/// <param name="constants">Вибір константи серед кандидатів.</param>
/// <param name="calendar">Календарний контекст періоду.</param>
/// <param name="unitCatalog">Довідник одиниць.</param>
/// <param name="periods">Межі періодів.</param>
/// <param name="bindingStore">Масштаби колонок-приймачів.</param>
/// <param name="registryStore">
/// Коди довідників → ідентифікатори (RT-23a). ⚠ Необов'язковий, як і
/// <paramref name="registryLoader"/>: методологія без функцій довідників їх не потребує,
/// і стенди, що збирають модуль вручну, не мусять їх знати.
/// </param>
/// <param name="registryLoader">Завантажувач знімка довідників (RT-22).</param>
/// <param name="sourceDocuments">✎ hse400-direct-ref P1: документ-джерело свого проєкту для <c>DOCVALUE</c>; <c>null</c> — «немає проєкту».</param>
public sealed class GenericCalculationModule(
    IFormulaEngine formulaEngine,
    IMethodologyStore methodologies,
    ConstantResolver constants,
    CalendarContext calendar,
    IUnitCatalog unitCatalog,
    IPeriodStore periods,
    ICalculationBindingStore bindingStore,
    IRegistryStore? registryStore = null,
    IRegistrySnapshotLoader? registryLoader = null,
    ISourceDocumentValues? sourceDocuments = null) : ICalculationModule
{
    private UnitTable? _units;

    /// <summary>Id одиниці → код: трейс називає одиниці кодами (§7.2), а рядок несе Id.</summary>
    private Dictionary<int, string> _unitCodes = [];

    /// <inheritdoc />
    public string Code => "generic";

    /// <inheritdoc />
    public CalculationLevel Level => CalculationLevel.Configuration;

    /// <inheritdoc />
    /// <remarks>
    /// Рівень перевіряється тут, а склад формул — при публікації: розбирати
    /// вирази на кожен рядок означало б платити парсером мільйони разів за
    /// відповідь, яка не змінюється в межах версії.
    /// </remarks>
    public bool CanHandle(MethodologyDescriptor methodology)
    {
        ArgumentNullException.ThrowIfNull(methodology);

        // MS: версії-скрипти рахує окремий модуль; цей лишається для формульних.
        return methodology.Level == CalculationLevel.Configuration
               && methodology.Engine == MethodologyEngine.Formulas;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Без кешу прогону (одиночний виклик — публікація, симуляція) знімок довідників
    /// читається на ПОТОЧНИЙ момент: прогону, чий <c>RegistryAsOfUtc</c> треба
    /// відтворити, тут немає.
    /// </remarks>
    public Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology, long documentId, PeriodKey periodKey, CancellationToken ct)
        => PrepareAsync(methodology, documentId, periodKey, registries: null, ct);

    /// <inheritdoc />
    public async Task<CalculationBindingContext> PrepareAsync(
        MethodologyDescriptor methodology,
        long documentId,
        PeriodKey periodKey,
        RegistrySnapshotCache? registries,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodology);

        // ✎ CALC-ENGINE-PERF 18.12 (крок 5): склад опублікованої версії незмінний — у задачі перерахунку раз на версію
        // (JobCachedAsync, як у скриптового модуля), а не на кожну прив'язку × документ × період. Поза задачею — як було.
        var versionId = methodology.MethodologyVersionId;
        var formulas = await JobCachedAsync("formulas", versionId, () => methodologies.GetFormulasAsync(versionId, ct), ct)
            .ConfigureAwait(false);
        var substances = await JobCachedAsync("substances", versionId, () => methodologies.GetSubstancesAsync(versionId, ct), ct)
            .ConfigureAwait(false);
        var outputs = await JobCachedAsync("outputs", versionId, () => methodologies.GetOutputsAsync(versionId, ct), ct)
            .ConfigureAwait(false);

        // ⛔ Константи версії — ОДНИМ запитом тут, а не запитом на рядок ×
        // речовину × код у `ExecuteAsync` (аудит P1). Вибір кандидата лишається
        // тим самим правилом `ConstantResolver`, лише в пам'яті. Регістр коду —
        // без різниці, як і в запиті за кодом, що стояв тут раніше (колація БД).
        var constants = await JobCachedAsync("constants", versionId, () => methodologies.GetConstantsAsync(versionId, ct), ct)
            .ConfigureAwait(false);
        var constantsByCode = constants
            .GroupBy(c => c.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<MethodologyConstant>)g.OrderBy(c => c.Id).ToList(),
                StringComparer.OrdinalIgnoreCase);

        // ⚠ Порядок беремо з EvaluationOrder — він топологічний із Publish
        // (ФВ-9.4). Сортувати граф тут заборонено: порядок мусить бути тим
        // самим, за яким версію перевірили тестами, а не тим, який вийде
        // сьогодні.
        // ⛔ Аудит L7-02: у чернетки порядку ще немає (EvaluationOrder = 0 до
        // публікації), а золотий прогін і симуляція рахують саме її. Порядок
        // `Id` — це порядок створення, і формула, що читає пізніше створену,
        // отримувала `#REF`. Граф тут — той самий, що запише публікація.
        var ordered = Application.Calculations.MethodologyFormulaOrder.IsUnordered(formulas)
            ? Application.Calculations.MethodologyFormulaOrder.Topological(formulas, formulaEngine)
            : formulas.OrderBy(f => f.EvaluationOrder).ThenBy(f => f.Id).ToList();

        // ✎ L-2: правило категорії константи — раз на прив'язку, тим самим проходом, що й константи.
        // Порожній рядок = правила немає (так само відповідає і підставна заглушка сховища).
        var categoryRule = await JobCachedAsync("categoryRule", versionId, () => methodologies.GetCategoryRuleAsync(versionId, ct), ct)
            .ConfigureAwait(false);


        var period = await CalculationSteps.PeriodAsync(periods, calendar, methodology, documentId, periodKey, ct).ConfigureAwait(false);

        // ⛔ HSE301 L: формули імпортованих методологій, на які версія посилається
        // транзитивно, — ТУТ, раз на прив'язку, з версією бібліотеки, чинною на бізнес-дату
        // (кінець періоду, та сама вісь, що в констант і довідників). Версія без посилань
        // за межу своїх формул не коштує жодного запиту.
        var libraries = await Application.Calculations.MethodologyLibraryClosure
            .LoadAsync(
                methodologies, formulaEngine, methodology.MethodologyId, methodology.MethodologyVersionId,
                ordered, period.End, ct)
            .ConfigureAwait(false);

        // ✎ LP-07 (форма B): коди записів речовин — лише коли є правило категорії і речовини: без ключа
        // суфікс не має до чого дописуватися, і зайвого запиту версія без правила не коштує.
        // ✎ 2026-10-13: ті самі коди читає символ `CURRENT_SUBSTANCE()` — тож запит потрібен і версії,
        // у чиїх формулах (або формулах бібліотек) він є; решта версій запиту не коштують.
        var substanceCodes = substances.Count > 0
            && (!string.IsNullOrWhiteSpace(categoryRule)
                || UsesCurrentSubstance([.. ordered, .. libraries?.Versions.SelectMany(v => v.Formulas) ?? []]))
            ? await JobCachedAsync("substanceCodes", versionId, () => methodologies.GetSubstanceCodesAsync(versionId, ct), ct)
                .ConfigureAwait(false)
            : null;
        // ⚠ Масштаб колонок-приймачів читається ТУТ, разом зі складом версії:
        // він однаковий для всієї прив'язки, а `ExecuteAsync` кличуть на кожен
        // рядок (`CAL-06`). Питання йде за `MethodologyId`, а не за версією:
        // `cfg.CalculationBinding` належить шаблону і переживає всі версії
        // методології одразу.
        var scales = await JobBatchedReads
            .OutputScalesAsync(bindingStore, methodology.MethodologyId, ct)
            .ConfigureAwait(false);

        // ⛔ RT-23a (`D-162`): знімок довідників — ТУТ, раз на прив'язку, і довідник
        // одиниць теж. Після підготовки обчислення рядків не звертається до сховищ
        // жодного разу: ні `REGSUM` на 34 рядках складу, ні `CONVERT`.
        // ⚠ Бібліотечні формули рахуються в тому самому рядку, тож їхні довідники — у тому
        // самому знімку.
        var snapshot = await RegistriesAsync(
                methodology.MethodologyId,
                [.. ordered, .. libraries?.Versions.SelectMany(v => v.Formulas) ?? []],
                period,
                registries,
                categoryRule,
                ct)
            .ConfigureAwait(false);
        await UnitsAsync(ct).ConfigureAwait(false);

        // ✎ hse400-direct-ref P1: DOCVALUE — документ-джерело ПРОЄКТУ документа прив'язки за рік періоду; шаблони — з
        // літералів формул версії (текстова ознака відсікає розбір у версіях без DOCVALUE).
        var sourceValues = await Application.Recalculation.SourceDocumentLookups.ForDocumentAsync(
                sourceDocuments,
                documentId,
                Application.Recalculation.SourceDocumentLookups.TemplateCodes(ordered
                    .Where(f => SourceDocumentForms.MayUse(f.Expression))
                    .Select(f => formulaEngine.Parse(f.Expression, ExpressionDialect.Methodology).Expression?.Root)),
                period.Year,
                ct)
            .ConfigureAwait(false);

        return new CalculationBindingContext(
            methodology, documentId, periodKey, ordered, substances, outputs, period,
            scales ?? EmptyScales, constantsByCode, snapshot, libraries,
            string.IsNullOrWhiteSpace(categoryRule) ? null : categoryRule,
            substanceCodes,
            string.IsNullOrWhiteSpace(categoryRule) ? null : KnownCategoriesOf(constants, libraries),
            SourceDocuments: sourceValues)
        {
            OutputUnits = await JobBatchedReads
                .OutputUnitsAsync(bindingStore, unitCatalog, methodology.MethodologyId, ct).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// ✎ CALC-ENGINE-PERF (крок 5): значення версії з кешу задачі перерахунку; поза задачею — прочитане щоразу, як до кроку.
    /// </summary>
    private static Task<T> JobCachedAsync<T>(string kind, int versionId, Func<Task<T>> load, CancellationToken ct)
        => CalculationJobCache.Current is { } job
            ? job.GetOrAddAsync(
                "generic|" + kind + "|" + versionId.ToString(System.Globalization.CultureInfo.InvariantCulture), load, ct)
            : load();

    /// <summary>
    /// ✎ F13 RC #806 (doc 95): категорії констант версії й бібліотек — без <c>Common</c> і пробілів; <c>null</c> — таких
    /// немає (усі константи спільні, ключ на вибір не впливає). Із уже прочитаних констант — жодного запиту.
    /// </summary>
    private static HashSet<string>? KnownCategoriesOf(
        IReadOnlyList<MethodologyConstant> constants, CalculationLibraries? libraries)
    {
        var known = constants
            .Concat(libraries?.Versions.SelectMany(v => v.Constants.Values.SelectMany(c => c)) ?? [])
            .Select(c => c.Category)
            .Where(c => !string.IsNullOrWhiteSpace(c)
                        && !string.Equals(c, MethodologyConstant.CommonCategory, StringComparison.Ordinal))
            .Select(c => StripSpaces(c!))
            .ToHashSet(StringComparer.Ordinal);

        return known.Count == 0 ? null : known;
    }

    /// <summary>Чи веде ключ правила категорії хоч до однієї категорії констант (точно або як <c>{ключ}_{код}</c>).</summary>
    private static bool IsKnownCategory(IReadOnlySet<string> known, string key)
    {
        var bare = StripSpaces(key);
        if (known.Contains(bare))
        {
            return true;
        }

        var prefix = bare + "_";
        return known.Any(c => c.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static string StripSpaces(string value) => string.Concat(value.Where(ch => !char.IsWhiteSpace(ch)));

    /// <summary>Чи кличе якась із формул символ <c>CURRENT_SUBSTANCE()</c>.</summary>
    /// <param name="formulas">Формули версії й бібліотек.</param>
    /// <remarks>
    /// ⚠ Груба текстова перевірка (без розбору): хибне спрацювання коштує одного зайвого запиту
    /// кодів речовин, а пропуск — #REF на кожній речовині; тому лише так, без залежності від розбору.
    /// </remarks>
    private static bool UsesCurrentSubstance(IEnumerable<MethodologyFormula> formulas)
        => formulas.Any(f => f.Expression.Contains("CURRENT_SUBSTANCE", StringComparison.Ordinal));
    /// <summary>
    /// Знімок довідників, які читають формули версії, на кінець періоду.
    /// </summary>
    /// <remarks>
    /// ⚠ Перелік довідників — з тексту формул (перший літерал <c>REGFIND</c>/<c>REGONE</c>/
    /// агрегатів), цілі <c>Lookup</c>-полів (<c>ROW.COMPONENT.MW</c>) дочитує сам
    /// завантажувач. <c>cfg.RegistryUse</c> пише публікація лише з кроку RT-23b; коли він
    /// є, перелік варто брати звідти — відповідь та сама, але без розбору.
    ///
    /// ⚠ Формули без функцій довідників — жодного звернення до сховищ і <c>null</c>: так
    /// поводився модуль до кроку, і саме так лишаються побітно незмінними версії
    /// <c>Legacy</c>, де ці функції не публікуються взагалі (<c>ECR-CALC-0433</c>).
    ///
    /// ⚠ Невідомий код довідника (опис видалили після публікації) просто не
    /// потрапляє в перелік: формула отримає <c>#REF</c> на рядку, а не виняток на
    /// всю прив'язку.
    /// </remarks>
    private async Task<IRegistrySnapshot?> RegistriesAsync(
        int methodologyId,
        IReadOnlyList<MethodologyFormula> formulas,
        Expressions.PeriodContext period,
        RegistrySnapshotCache? cache,
        string? categoryRule,
        CancellationToken ct)
    {
        // ✎ L2-4: правило категорії константи читає довідники тим самим текстом, що й формули
        // (`REGFIELD(@Fuel, 'NAME')`): без нього знімок = null і правило давало #REF на кожному рядку.
        var expressions = formulas.Select(f => f.Expression)
            .Concat(string.IsNullOrWhiteSpace(categoryRule) ? [] : [categoryRule]);
        var codes = RegistryCodes(expressions, out var readsEntryFields);
        if ((codes.Count == 0 && !readsEntryFields) || registryStore is null || registryLoader is null)
        {
            return null;
        }

        async Task<IReadOnlyList<int>> ResolveAsync()
        {
            IEnumerable<int> named = codes.Count == 0
                ? []
                : (await JobBatchedReads.RegistryIdsAsync(registryStore, codes, ct).ConfigureAwait(false)).Values;

            // ⛔ Аудит L7-06: `REGFIELD(@Stream, 'NAME')` читає запис, що прийшов
            // аргументом із Lookup-колонки, — коду довідника в тексті немає. Довідники
            // цих колонок ідуть у той самий знімок, інакше кожен рядок дає `#REF`.
            IReadOnlyList<int> lookups = readsEntryFields
                ? await JobBatchedReads.LookupRegistryIdsAsync(bindingStore, methodologyId, ct).ConfigureAwait(false)
                : [];
            return [.. named.Concat(lookups).Distinct().Order()];
        }

        // ⚠ Рев'ю AN-38, P3-7: у прогоні перелік — раз на методологію й набір кодів, а не
        // на кожен документ. Ключ містить і методологію (Lookup-колонки її прив'язок), і
        // коди (бібліотеки на іншу дату можуть дати інший набір).
        var ids = cache is null
            ? await ResolveAsync().ConfigureAwait(false)
            : await cache.GetOrResolveRegistryIdsAsync(
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{methodologyId}|{readsEntryFields}|{string.Join(',', codes.Select(c => c.ToUpperInvariant()).Order(StringComparer.Ordinal))}"),
                    ResolveAsync)
                .ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return null;
        }

        // ⛔ Бізнес-дата — останній день ПЕРІОДУ, а не «сьогодні»: перерахунок
        // минулого року бачить склад, чинний тоді (§5.7, та сама вісь, що в констант).
        return await (cache ?? new RegistrySnapshotCache(registryAsOfUtc: null))
            .GetOrLoadAsync(ids, period.End, registryLoader, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Коди довідників, які формули версії називають літералом.</summary>
    /// <param name="expressions">Вирази формул версії й бібліотек і правило категорії (L2-4).</param>
    /// <param name="readsEntryFields">Чи є <c>REGFIELD</c> — поле запису, чий довідник
    /// літералом не названо (аргумент <c>@Arg</c> із Lookup-колонки).</param>
    private HashSet<string> RegistryCodes(IEnumerable<string> expressions, out bool readsEntryFields)
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readsEntryFields = false;

        foreach (var expression in expressions)
        {
            var parsed = formulaEngine.Parse(expression, ExpressionDialect.Methodology);
            if (!parsed.IsSuccess || parsed.Expression is null)
            {
                continue;
            }

            var pending = new Stack<Expressions.Ast.AstNode>();
            pending.Push(parsed.Expression.Root);
            while (pending.TryPop(out var node))
            {
                switch (node)
                {
                    case Expressions.Ast.FunctionNode function:
                        if (string.Equals(function.Name, RegistryForms.Field, StringComparison.OrdinalIgnoreCase))
                        {
                            readsEntryFields = true;
                        }

                        if (function.Arguments.Count > 0
                            && (RegistryForms.RowScopeNames.Contains(function.Name)
                                || string.Equals(function.Name, RegistryForms.Find, StringComparison.OrdinalIgnoreCase)
                                // ✎ 2026-10-13: довідник застосовності - перший літерал SUBSTANCE_APPLICABLE.
                                || string.Equals(function.Name, "SUBSTANCE_APPLICABLE", StringComparison.Ordinal))
                            && Expressions.Binding.ReferenceResolver.RegistryCodeLiteral(function.Arguments[0]) is { } code)
                        {
                            codes.Add(code);
                        }

                        foreach (var argument in function.Arguments)
                        {
                            pending.Push(argument);
                        }

                        break;

                    case Expressions.Ast.BinaryNode binary:
                        pending.Push(binary.Left);
                        pending.Push(binary.Right);
                        break;

                    case Expressions.Ast.UnaryNode unary:
                        pending.Push(unary.Operand);
                        break;

                    case Expressions.Ast.ConditionalNode conditional:
                        pending.Push(conditional.Condition);
                        pending.Push(conditional.WhenTrue);
                        pending.Push(conditional.WhenFalse);
                        break;

                    default:
                        break;
                }
            }
        }

        return codes;
    }

    /// <summary>Порожній словник масштабів — усі виходи беруть замовчування.</summary>
    private static readonly IReadOnlyDictionary<string, byte?> EmptyScales =
        new Dictionary<string, byte?>(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<CalculationOutput> ExecuteAsync(CalculationInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        var context = await PrepareAsync(input.Methodology, input.DocumentId, input.PeriodKey, ct)
            .ConfigureAwait(false);

        return await ExecuteAsync(context, input, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CalculationOutput> ExecuteAsync(
        CalculationBindingContext binding, CalculationInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(input);

        // ⛔ Контекст і рядок мусять бути з ОДНІЄЇ прив'язки. Без цієї
        // перевірки помилка викликача (контекст, підготовлений для іншої
        // версії, іншого документа чи іншого періоду) не проявилася б ніяк:
        // рядок порахувався б чужими формулами або поділився б на дні чужого
        // періоду, і число лишилося б правдоподібним. Саме такий клас дефекту
        // `D-112` вже коштував утричі завищених `г/с`.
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

        var version = input.Methodology;
        var numeric = new NumericPolicy(version.NumericMode);
        var trace = new TraceRecorder(version.TraceLevel);

        var ordered = binding.Formulas;
        var substances = binding.Substances;
        var outputs = binding.Outputs;
        var period = binding.Period;

        // ⛔ D-161: формули `Legacy` не бачать `EntryRef` (побітно як до RT-23a); `Strict` — бачать.
        // ✎ D-426: виняток — `Legacy`-версія, що читає довідники (`binding.Registries` є лише тоді, коли
        // формули версії/бібліотек кличуть REG*): `REGFIELD(@Lookup, 'NAME')` потребує id запису. Версії
        // без REG* лишаються побітно як були.
        var entryRef = numeric.Mode == NumericMode.Strict || binding.Registries is not null;
        var arguments = input.Arguments.ToDictionary(
            a => a.ArgumentCode, a => CalculationSteps.ToValue(a, entryRef, legacyNumericText: numeric.Mode == NumericMode.Legacy),
            StringComparer.OrdinalIgnoreCase);

        // ⛔ D-OA: необов'язковий аргумент (`Name?` у списку формули версії чи бібліотеки) без комірки в рядку
        // стає `null`, а не `#ARG` — рівно те, що вже дає наявна порожня комірка. Не-optional аргумент без
        // комірки лишається `#ARG` (другий рубіж 0438). Словник спільний для версії, правила категорії й
        // бібліотек (union-семантика, дизайн R4).
        var optionalArguments = OptionalArguments.Of(ordered, binding.Libraries);
        OptionalArguments.Fill(arguments, optionalArguments);

        var values = new List<CalculationOutputValue>();
        var units = await UnitsAsync(ct).ConfigureAwait(false);

        // ⛔ HSE301 A3a (D-176, V-7): Row-формули — ОДИН раз на рядок, до циклу
        // речовин; у циклі вони видимі як `!Code`. Порядок усередині кожної групи —
        // `EvaluationOrder`, а Row-формула за перевіркою публікації не посилається на
        // Substance-формулу (`rowScopeReferencesSubstance`), тож обчислити всі Row
        // першими — це той самий топологічний порядок.
        // ⚠ Типова область — `Substance`: для версії без жодної Row-формули група
        // порожня, і цикл нижче робить побітно те саме, що робив до кроку.
        var rowFormulas = ordered.Where(f => f.Scope == MethodologyFormulaScope.Row).ToList();
        var substanceFormulas = ordered.Where(f => f.Scope != MethodologyFormulaScope.Row).ToList();
        var outputCodes = outputs
            .Select(o => o.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Формули версії за кодом — трейс бере з них одиницю входу `!Formula` (§7.2).
        var formulasByCode = new Dictionary<string, MethodologyFormula>(StringComparer.OrdinalIgnoreCase);
        foreach (var formula in ordered)
        {
            formulasByCode.TryAdd(formula.Code, formula);
        }

        // A recorded step says which registries it rests on.
        var tracked = trace.RecordsFailures && !input.OmitTraceDetail ? new FormulaRegistries() : null;
        var registries = tracked is null ? binding.Registries : tracked.Track(binding.Registries);

        // ⛔ HSE301 L: бібліотечні формули рахуються в контексті ЦЬОГО рядка — Row-формули
        // бібліотеки до Row-формул версії, формули речовини — на початку кожної речовини.
        var library = binding.Libraries is { } libraries
            ? new LibraryRun(this, libraries, input, arguments, period, units, registries, tracked, numeric, trace)
            : null;

        library?.AddInputUnits(formulasByCode);

        // ⛔ Константи Row-формул резолвляться БЕЗ речовини: константа, задана по
        // речовинах, у Row-формулі — відмова публікації, а не «коефіцієнт першої».
        //
        // ✎ L-2: Row-фаза БЕЗ категорії (`category: null`) — вона й раніше була «спільною»; ключ категорії
        // дає правило версії ПІСЛЯ Row-формул (нижче), а константи самого правила (`CST.k1_…`) читаються тут,
        // у Row-контексті, теж без категорії.
        var categoryRule = binding.CategoryRule is { } ruleText ? ParseCategoryRule(ruleText) : null;
        var rowConstantUnits = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        var rowConstants = ResolveConstants(
            version.MethodologyVersionId, rowFormulas, substanceEntryId: null, period, binding.Constants, rowConstantUnits,
            category: null, extraCodes: categoryRule?.ConstantCodes);
        var rowContext = new MethodologyEvaluationContext(
            period,
            arguments,
            rowConstants,
            units,
            registries,
            library is null ? null : name => library.Resolve(name, rowPhase: true))
        {
            Tracked = tracked,
            SourceDocuments = binding.SourceDocuments,
        };
        var rowScope = new TraceScope(input, formulasByCode, rowConstantUnits, SubstanceEntryId: null);

        library?.EvaluateRow();

        foreach (var formula in rowFormulas)
        {
            rowContext.SetFormulaResult(formula.Code, Evaluate(formula, rowContext, numeric, trace, rowScope));
        }

        // ✎ L-2 (B13 §4.1, крок 3): категорія константи — раз на рядок, ПІСЛЯ Row-формул (правило бачить
        // `@`, `!Row` і `CST.` без категорії) і ДО циклу речовин. Усе, що рахується далі, резолвить
        // константи з цим ключем. Версія без правила дає `null` — побітно як до L-2.
        // ✎ L2-3 (розширення D-161): ПРАВИЛО категорії бачить id запису довідника (`EntryRef`) для `Lookup`-аргументів
        // у ОБОХ режимах; формули `Legacy` лишаються без нього. Окремий контекст — ті самі константи й `!Row`-результати,
        // але аргументи з `EntryRef`. У `Strict` аргументи вже ті самі — контекст не дублюємо.
        var ruleContext = rowContext;
        var ruleArgumentValues = arguments;
        if (categoryRule is not null && numeric.Mode != NumericMode.Strict)
        {
            var ruleArguments = input.Arguments.ToDictionary(
                a => a.ArgumentCode, a => CalculationSteps.ToValue(a, entryRef: true, legacyNumericText: false), StringComparer.OrdinalIgnoreCase);
            OptionalArguments.Fill(ruleArguments, optionalArguments);
            ruleArgumentValues = ruleArguments;
            ruleContext = new MethodologyEvaluationContext(
                period,
                ruleArguments,
                rowConstants,
                units,
                registries,
                library is null ? null : name => library.Resolve(name, rowPhase: true))
            {
                Tracked = tracked,
            };
            foreach (var formula in rowFormulas)
            {
                ruleContext.TakeFormulaResult(formula.Code, rowContext);
            }
        }

        var categoryKey = categoryRule is null
            ? null
            : EvaluateCategoryRule(categoryRule, ruleContext, numeric, trace);

        // ✎ F13 RC #806 (doc 95): порожня «Overhauled engines» давала ключ «_A» — не помилку, а ключ, якого немає серед
        // категорій версії; константи категорії ставали #REF, рядок давав 0 результатів без жодної проблеми. Тепер це
        // відмова рядка того самого виду (categoryRuleFailed) — проблема CategoryRuleRejected з колонками, що її причина.
        if (categoryKey is not null
            && binding.KnownCategories is { } known
            && !IsKnownCategory(known, categoryKey))
        {
            throw new Domain.Abstractions.DomainException(
                "ECR-CALC-0422",
                $"Правило категорії «{categoryRule!.Text}» дало ключ «{categoryKey}», якого немає серед категорій версії.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.categoryRuleFailed",
                    ["expression"] = categoryRule.Text,
                    ["reason"] = $"unknown category key {categoryKey}",
                });
        }

        library?.SetCategory(categoryKey);

        // Рівень рядка: виходи «раз на рядок» і проміжні значення видимих Row-формул.
        foreach (var output in outputs.Where(o => !o.IsPerSubstance))
        {
            CalculationSteps.EmitValue(values, version, binding, input.TableDefId, numeric, trace, output.Code, rowContext.GetFormulaResult(output.Code),
                 output.UnitId, substance: null, CalculationResultKind.Output);
        }

        foreach (var formula in VisibleIntermediates(rowFormulas, outputCodes))
        {
            CalculationSteps.EmitValue(values, version, binding, input.TableDefId, numeric, trace, formula.Code, rowContext.GetFormulaResult(formula.Code),
                 formula.OutputUnitId!.Value, substance: null, CalculationResultKind.Intermediate);
        }

        // ⛔ Для КОЖНОЇ речовини — власний прогін. Константи резолвляться за
        // речовиною, тому спільний контекст дав би всім речовинам коефіцієнт
        // тієї, яку порахували першою (ФВ-9.1).
        // ⚠ Фільтра «активних» немає: речовина або входить у версію, або ні
        // (`calc`-частина `Q-027`). «Вимкнена» речовина означала б, що версія
        // рахує не те, що в ній записано.
        var targets = substances
            .OrderBy(s => s.Ordinal)
            .Cast<MethodologySubstance?>()
            .ToList();

        // Методологія без речовин теж рахується: не всі виходи прив'язані до
        // речовини (об'єм, витрата). Один прогін із substance = null.
        if (targets.Count == 0)
        {
            targets.Add(null);
        }

        var perSubstanceOutputs = outputs.Where(o => o.IsPerSubstance).ToList();
        var substanceIntermediates = VisibleIntermediates(substanceFormulas, outputCodes);

        foreach (var substance in targets)
        {
            var constantUnits = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
            string? substanceCode = null;
            if (substance is not null && binding.SubstanceCodes is { } codesById)
            {
                substanceCode = codesById.GetValueOrDefault(substance.SubstanceEntryId);
            }

            // ✎ 2026-10-13 (застосовність речовини на рядок, 02b): правило, що читає SUBSTANCE_APPLICABLE, у циклі
            // речовин обчислюється ще раз - З кодом речовини. Порожній ключ = речовина до рядка не застосовна:
            // прохід пропускається (виходів і помилок немає), решта речовин рахуються. Ключ категорії цієї речовини -
            // результат цього проходу (звичайно збігається з рядковим).
            var substanceCategory = categoryKey;
            if (categoryRule is { AppliesPerSubstance: true } && substanceCode is not null)
            {
                trace.EnterSubstance(substance?.SubstanceEntryId);

                var perSubstance = new MethodologyEvaluationContext(
                    period, ruleArgumentValues, rowConstants, units, registries,
                    library is null ? null : name => library.Resolve(name, rowPhase: true),
                    currentSubstanceCode: substanceCode)
                {
                    Tracked = tracked,
                };
                foreach (var formula in rowFormulas)
                {
                    perSubstance.TakeFormulaResult(formula.Code, rowContext);
                }

                substanceCategory = EvaluateSubstanceCategoryRule(categoryRule, perSubstance, numeric, trace);
                if (substanceCategory is null)
                {
                    trace.Step("SubstanceNotApplicable", substanceCode, value: null);
                    continue;
                }

                library?.SetCategory(substanceCategory);
            }

            var resolved = ResolveConstants(
                version.MethodologyVersionId, substanceFormulas, substance?.SubstanceEntryId, period, binding.Constants,
                constantUnits, substanceCategory, substanceCode: substanceCode);

            var context = new MethodologyEvaluationContext(
                period, arguments, resolved, units, registries,
                library is null ? null : name => library.Resolve(name, rowPhase: false),
                currentSubstanceCode: substanceCode)
            {
                Tracked = tracked,
                SourceDocuments = binding.SourceDocuments,
            };
            var scope = new TraceScope(input, formulasByCode, constantUnits, substance?.SubstanceEntryId);

            // Кроки цієї речовини — з її адресою: за нею крок знаходить свій результат.
            trace.EnterSubstance(substance?.SubstanceEntryId);

            // Бібліотечні формули речовини — з константами бібліотеки на ЦЮ речовину.
            library?.EvaluateSubstance(substance?.SubstanceEntryId, substanceCode);

            // Row-результати — готові, не перераховуються: саме заради цього D-176.
            foreach (var formula in rowFormulas)
            {
                context.TakeFormulaResult(formula.Code, rowContext);
            }

            foreach (var formula in substanceFormulas)
            {
                var value = Evaluate(formula, context, numeric, trace, scope);
                context.SetFormulaResult(formula.Code, value);
            }

            foreach (var output in perSubstanceOutputs)
            {
                CalculationSteps.EmitValue(values, version, binding, input.TableDefId, numeric, trace, output.Code, context.GetFormulaResult(output.Code),
                     output.UnitId, substance, CalculationResultKind.Output);
            }

            foreach (var formula in substanceIntermediates)
            {
                CalculationSteps.EmitValue(values, version, binding, input.TableDefId, numeric, trace, formula.Code, context.GetFormulaResult(formula.Code),
                     formula.OutputUnitId!.Value, substance, CalculationResultKind.Intermediate);
            }
        }

        // ⛔ У БД не пишемо (D-69): результат повертається, запис робить
        // CalculationOutputWriter. Інакше нічний перерахунок писав би десятки
        // мільйонів рядків у партиції документів.
        return new CalculationOutput(
            input.DocumentId,
            input.SourceRowKey,
            values,
            trace.Steps
                .Select(s => new CalculationTraceStep(
                    s.Order, s.Code, s.Expression, s.Value, s.Error, s.Masked, input.OmitTraceDetail ? null : s.ToJson(),
                    s.SubstanceEntryId))
                .ToList(),
            ReadArguments(input, trace),

            // D-401: екземпляр таблиці йде в результат; невалідний (0 — золоті набори без екземпляра) = невідомий.
            input.TableInstanceId > 0 ? input.TableInstanceId : (long?)null)
        {
            // AN-164: рядок без жодного значення — назвати аргументи, яких бракує (інакше тихий нуль).
            // ✎ D-578 (Q2): і рядок з частиною виходів — коли хоч одного виходу немає (розбір формул лише тоді, не на кожен рядок).
            // ✎ Огляд M3: лише аргументи ВІДСУТНІХ виходів (їхні формули й проміжні, транзитивно) — поле, яке читає лише
            // вихід, що вже є, рядок не винить.
            MissingArguments = outputs.Count > 0 && ScriptCalculationModule.AnyOutputAbsent(outputs.Select(o => o.Code), values)
                ? MissingArgumentsOf(
                    ordered, binding.Libraries, arguments, optionalArguments, input.Arguments,
                    AbsentOutputs(outputs.Select(o => o.Code), values))
                : null,

            // B66: вихід без результату через помилку — проблема рядка StepError (раніше лише трейс, а на Off — ніде).
            StepError = trace.FirstFailure is { } failure
                ? new CalculationStepError(failure.Code, failure.Error, trace.FailedStepCount, trace.AllFailuresAreMissingArgument)
                : null,
        };
    }

    /// <summary>
    /// AN-164: аргументи <c>@Code</c> формул версії й бібліотек, яких рядок не має (немає комірки, порожня або <c>#ARG</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Кличеться лише для рядка, якому бракує хоч одного виходу; розбір формули — раз на вираз (✎ огляд M3, кеш модуля),
    /// а не на кожен рядок. Лише формули відсутніх виходів (транзитивно). Порядок — порядок формул, без повторів.
    /// </remarks>
    private List<string>? MissingArgumentsOf(
        IReadOnlyList<MethodologyFormula> formulas,
        CalculationLibraries? libraries,
        Dictionary<string, ExpressionValue> arguments,
        IReadOnlySet<string> optionalArguments,
        IReadOnlyList<CalculationArgument> raw,
        IReadOnlyCollection<string> absentOutputs)
    {
        // ✎ D-571: заповнена Lookup-комірка (лише id запису) у Legacy для формули — null (D-161), але вона НЕ відсутня: за нею
        // правило й відібрало рядок, і скрипт її відсутньою не називає (розбіжність паритету C07_07_01 на копії live).
        var filledLookups = raw.Where(a => a.EntryId is not null).Select(a => a.ArgumentCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<MethodologyFormula> all = [.. formulas.Concat(libraries?.Versions.SelectMany(v => v.Formulas) ?? [])];
        var reachable = ReachableFrom(all, absentOutputs);
        foreach (var formula in all.Where(f => reachable is null || reachable.Contains(f.Code)))
        {
            foreach (var reference in ReferencesOf(formula.Expression))
            {
                // ✎ D-556: необов'язковий аргумент (`Name?` в ArgumentsCsv) за визначенням може бути порожнім і НЕ є «відсутнім
                // входом»: інакше рядок, якому просто не підійшла гілка, називав виною поле, яке методологія дозволила
                // не заповнювати, а скрипт (`row.X?`) мовчав - 504 розбіжності діагностики C11_10 у колі 3.
                if (reference.Kind == TraceInputKind.Argument
                    && !optionalArguments.Contains(reference.Code)
                    && !filledLookups.Contains(reference.Code)
                    && seen.Add(reference.Code)
                    && (!arguments.TryGetValue(reference.Code, out var value) || value.IsNull
                        || value.ErrorCode == Expressions.ExpressionErrors.ArgumentNotFound
                        || (value.Type == Expressions.Ast.ExpressionValueType.Text
                            && string.IsNullOrWhiteSpace(value.Value as string))))
                {
                    missing.Add(reference.Code);
                }
            }
        }

        return missing.Count == 0 ? null : missing;
    }

    /// <summary>✎ Огляд M3: розібрані посилання формули — раз на вираз (модуль живе прогін), а не на кожен рядок.</summary>
    private readonly ConcurrentDictionary<string, (TraceInputKind Kind, string Code)[]> _references = new(StringComparer.Ordinal);

    private (TraceInputKind Kind, string Code)[] ReferencesOf(string expression)
        => _references.GetOrAdd(expression, e =>
        {
            var parsed = formulaEngine.Parse(e, ExpressionDialect.Methodology);
            return parsed.IsSuccess && parsed.Expression is not null
                ? [.. ReferenceCollector.Collect(parsed.Expression.Root).Select(r => (r.Kind, r.Code))]
                : [];
        });

    /// <summary>Коди оголошених виходів, яких рядок не дав.</summary>
    private static List<string> AbsentOutputs(IEnumerable<string> outputCodes, IReadOnlyCollection<CalculationOutputValue> values)
    {
        var produced = values.Select(v => v.OutputCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. outputCodes.Where(code => !produced.Contains(code))];
    }

    /// <summary>
    /// ✎ Огляд M3: формули, від яких залежать відсутні виходи (транзитивно через <c>!Formula</c>); <c>null</c> — невідомо (вихід
    /// без формули чи посилання на формулу поза переліком), тоді — усі формули, як доти.
    /// </summary>
    private HashSet<string>? ReachableFrom(IReadOnlyList<MethodologyFormula> formulas, IReadOnlyCollection<string> absentOutputs)
    {
        var byCode = new Dictionary<string, MethodologyFormula>(StringComparer.OrdinalIgnoreCase);
        foreach (var formula in formulas)
        {
            byCode.TryAdd(formula.Code, formula);
        }

        var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(absentOutputs);
        while (pending.Count > 0)
        {
            var code = pending.Pop();
            if (!byCode.TryGetValue(code, out var formula))
            {
                return null;
            }

            if (!reachable.Add(formula.Code))
            {
                continue;
            }

            foreach (var (kind, referenced) in ReferencesOf(formula.Expression))
            {
                if (kind == TraceInputKind.Formula)
                {
                    pending.Push(referenced);
                }
            }
        }

        return reachable;
    }

    /// <summary>
    /// Аргументи рядка, які прочитали ЗАПИСАНІ кроки, — майбутні рядки
    /// <c>calc.CalculationInput</c> (§7.1).
    /// </summary>
    /// <remarks>
    /// ⛔ Не всі колонки рядка, а лише ті, на які посилаються формули кроків трейсу: вхід
    /// існує, щоб пояснити крок, і без кроку пояснювати нічого. Так обсяг входів іде за
    /// рівнем трейсу (ЗБР-3): на <c>Off</c> кроків немає — немає й входів; на
    /// <c>ErrorsOnly</c> — лише входи видимих і невдалих кроків.
    ///
    /// ⚠ Аргумент, якого в рядку немає (<c>#ARG</c>), входом не стає: значення в нього
    /// немає, а «порожнє» збрехало б, що комірка існувала.
    /// </remarks>
    private static List<CalculationArgument> ReadArguments(CalculationInput input, TraceRecorder trace)
    {
        var read = trace.Steps
            .SelectMany(s => s.Detail?.Inputs ?? [])
            .Where(i => i.Kind == TraceInputKind.Argument)
            .Select(i => i.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return read.Count == 0
            ? []
            : [.. input.Arguments
                .Where(a => read.Contains(a.ArgumentCode))
                .DistinctBy(a => a.ArgumentCode, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Видимі формули групи, які пишуться як проміжні значення (<c>D-175</c>, V-6).
    /// </summary>
    /// <remarks>
    /// ⛔ Формула, чий код — оголошений вихід, проміжним НЕ пишеться: вихід уже лягає
    /// рядком з тим самим <c>OutputCode</c>, і другий рядок (<c>Intermediate</c>)
    /// подвоїв би число в сітці, яка сумує рядки за кодом (<c>CalculatedCellOverlay</c>).
    /// Так <c>M_t</c> — «видимий і вихід» (§6.3) — лягає рівно один раз.
    ///
    /// ⚠ Формула без одиниці не пишеться: результат без одиниці заборонений (ФВ-16.6),
    /// а видиму формулу без одиниці не пропускає публікація (<c>visibleFormulaNoUnit</c>).
    /// Сюди така доходить лише з чернетки — у симуляції.
    /// </remarks>
    private static List<MethodologyFormula> VisibleIntermediates(
        IReadOnlyList<MethodologyFormula> formulas, HashSet<string> outputCodes)
        => [.. formulas.Where(f => f.IsVisible && f.OutputUnitId is not null && !outputCodes.Contains(f.Code))];

    /// <summary>Довідник одиниць, прочитаний раз на прогін.</summary>
    /// <remarks>
    /// ⚠ Кешується в екземплярі модуля, який живе один прогін. Похід у базу на
    /// кожну конверсію дав би мільйони запитів на річний перерахунок і сам
    /// собою вибрав би бюджет 10 хвилин.
    /// </remarks>
    private async Task<UnitTable> UnitsAsync(CancellationToken ct)
    {
        if (_units is not null)
        {
            return _units;
        }

        var snapshot = await unitCatalog.GetAsync(ct).ConfigureAwait(false);
        var table = new UnitTable();

        var codes = new Dictionary<int, string>();
        foreach (var unit in snapshot.Units.Values)
        {
            table.Add(unit.Code, unit.DimensionId, unit.FactorToBase, unit.OffsetToBase);
            codes.TryAdd(unit.Id, unit.Code);
        }

        // ⛔ Z2-05: похідні одиниці (швидкості) - зі своїми чисельником і знаменником, щоб `CONVERT` швидкості у
        // швидкість не ішов через заокруглений `FactorToBase` (`Sm3_per_h` = 1/3600 до 18 знаків).
        foreach (var (key, unitId) in snapshot.Derived)
        {
            var bar = key.IndexOf('|', StringComparison.Ordinal);
            if (bar > 0
                && int.TryParse(key.AsSpan(0, bar), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var numeratorId)
                && int.TryParse(key.AsSpan(bar + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var denominatorId)
                && codes.TryGetValue(unitId, out var rateCode)
                && codes.TryGetValue(numeratorId, out var numeratorCode)
                && codes.TryGetValue(denominatorId, out var denominatorCode))
            {
                table.AddRate(rateCode, numeratorCode, denominatorCode);
            }
        }

        _unitCodes = codes;
        _units = table;
        return table;
    }

    /// <summary>Обчислює одну формулу і фіксує крок у трейсі.</summary>
    private ExpressionValue Evaluate(
        MethodologyFormula formula,
        MethodologyEvaluationContext context,
        NumericPolicy numeric,
        TraceRecorder trace,
        TraceScope scope)
    {
        // ⚠ HSE301 L: крок бібліотечної формули несе джерело (методологію й версію), а її
        // «видимість» тут не діє — видима формула Common є проміжним значенням Common, а не
        // викликача, і на ErrorsOnly пишеться лише тоді, коли не порахувалася.
        var source = scope.Source;
        var visible = formula.IsVisible && source is null;

        var parsed = formulaEngine.Parse(formula.Expression, ExpressionDialect.Methodology);
        if (!parsed.IsSuccess || parsed.Expression is null)
        {
            // Нерозібрана формула в опублікованій версії — дефект публікації,
            // але тут це помилка-ЗНАЧЕННЯ: один зламаний рядок не має валити
            // прогін на мільйон рядків.
            trace.Failed(formula.Code, formula.Expression, "#VALUE", source: source);
            return ExpressionValue.Error("#VALUE");
        }

        // ⛔ Режим версії передається явно (`I.7`): без нього рушій рахував
        // `Legacy` у `decimal`, де ані `NaN`, ані нескінченності не існує, —
        // тобто маскувати ніже було б нічого.
        var outer = context.Tracked?.Begin();
        try
        {
            var result = formulaEngine
                .Evaluate(parsed.Expression, context, numeric.Mode)
                .Value;

            return CalculationSteps.FinishStep(
                formula.Code,
                formula.Expression,
                result,
                numeric,
                trace,
                visible,
                source,
                (module: this, formula, parsed: parsed.Expression, context, numeric, scope),
                static state => state.module.Describe(
                    state.formula, state.parsed, state.context, state.numeric, state.scope));
        }
        finally
        {
            if (context.Tracked is { } tracked)
            {
                context.KeepRegistries(formula.Code, tracked.End(outer));
            }
        }
    }

    /// <summary>Що формула прочитала: одиниця результату й входи для <c>TraceJson</c> v1.</summary>
    /// <remarks>
    /// ⛔ Значення входу — тим САМИМ рушієм у тому САМОМУ контексті, що й формула
    /// (рішення V-8, <c>D-177</c>): вузол посилання обчислюється як вираз. Власне
    /// читання аргументу чи властивості періоду тут було б другою семантикою, і трейс
    /// пояснював би не те число, яке пішло в результат.
    /// </remarks>
    private TraceDetail Describe(
        MethodologyFormula formula,
        ParsedExpression parsed,
        MethodologyEvaluationContext context,
        NumericPolicy numeric,
        TraceScope scope)
    {
        var inputs = new List<TraceInput>();

        foreach (var reference in ReferenceCollector.Collect(parsed.Root))
        {
            var value = FormatValue(formulaEngine.Evaluate(parsed with { Root = reference.Node }, context, numeric.Mode).Value);

            inputs.Add(reference.Kind switch
            {
                TraceInputKind.Argument => new TraceInput(
                    reference.Kind,
                    reference.Code,
                    value,
                    UnitCode(scope.Input.Arguments
                        .FirstOrDefault(a => string.Equals(a.ArgumentCode, reference.Code, StringComparison.OrdinalIgnoreCase))
                        ?.UnitId),
                    new TraceCell(scope.Input.TableInstanceId, scope.Input.SourceRowKey, reference.Code)),

                TraceInputKind.Constant => new TraceInput(
                    reference.Kind,
                    reference.Code,
                    value,
                    UnitCode(scope.ConstantUnits.GetValueOrDefault(reference.Code)),
                    SubstanceEntryId: scope.SubstanceEntryId),

                TraceInputKind.Formula => new TraceInput(
                    reference.Kind,
                    reference.Code,
                    value,
                    UnitCode(scope.Formulas.TryGetValue(reference.Code, out var source) ? source.OutputUnitId : null)),

                _ => new TraceInput(reference.Kind, reference.Code, value, null, PeriodOffset: reference.PeriodOffset),
            });
        }

        // After the inputs: another formula may be worked out only when it is described.
        return new TraceDetail(UnitCode(formula.OutputUnitId), inputs, Registries: context.Tracked?.ToRecord());
    }

    /// <summary>Код одиниці за Id; невідома одиниця — <c>null</c>, а не вигаданий код.</summary>
    private string? UnitCode(int? unitId)
        => unitId is { } id && _unitCodes.TryGetValue(id, out var code) ? code : null;

    /// <summary>Значення входу текстом — так, як його записує <c>TraceJson</c> v1.</summary>
    private static string? FormatValue(ExpressionValue value)
        => value.Type switch
        {
            Expressions.Ast.ExpressionValueType.Null => null,
            Expressions.Ast.ExpressionValueType.Error => value.ErrorCode,
            Expressions.Ast.ExpressionValueType.Number => value.AsNumber() is { } number
                ? TraceJson.Format(number)
                : value.AsDouble()?.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            Expressions.Ast.ExpressionValueType.Boolean => (bool)value.Value! ? "true" : "false",
            Expressions.Ast.ExpressionValueType.Date =>
                ((DateTime)value.Value!).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            _ => value.Value as string,
        };

    /// <summary>Звідки трейс кроку бере адресу входів і їхні одиниці.</summary>
    /// <param name="Input">Рядок, що рахується.</param>
    /// <param name="Formulas">Формули версії за кодом.</param>
    /// <param name="ConstantUnits">Одиниці розв'язаних констант цієї речовини.</param>
    /// <param name="SubstanceEntryId">Речовина; <c>null</c> — рівень рядка.</param>
    /// <param name="Source">Бібліотека, чия формула рахується (HSE301 L); <c>null</c> — своя версія.</param>
    private sealed record TraceScope(
        CalculationInput Input,
        IReadOnlyDictionary<string, MethodologyFormula> Formulas,
        IReadOnlyDictionary<string, int?> ConstantUnits,
        long? SubstanceEntryId,
        TraceSource? Source = null);

    /// <summary>
    /// Бібліотечні формули одного рядка (HSE301 L): контексти бібліотек на рівні рядка й
    /// на поточну речовину.
    /// </summary>
    /// <remarks>
    /// ⛔ Формула бібліотеки рахується в контексті РЯДКА ВИКЛИКАЧА: аргументи — рядка
    /// викликача, константи — версії БІБЛІОТЕКИ (з кандидатами на поточну речовину),
    /// посилання — у просторі імен бібліотеки (своя формула бібліотеки, потім її імпорти).
    /// Арифметика — викликача: різні режими публікація не пропускає (<c>importModeMismatch</c>).
    /// <para>
    /// ⚠ Область — та сама модель, що у версії (<c>D-176</c>): Row-формула бібліотеки
    /// рахується один раз на рядок, і контекст речовини бере її готовою; формула речовини —
    /// у кожної речовини своя. Порядок — власний <c>EvaluationOrder</c> бібліотеки: формули
    /// замикання вже в ньому, а посилання в іншу бібліотеку добирається на вимогу.
    /// </para>
    /// <para>
    /// ⚠ Цикл (<see cref="LibraryLink.IsCycle"/> або повторне ім'я в контексті) — <c>#CYCLE</c>,
    /// а не рекурсія: бібліотеку могли перевидати з посиланням назад після публікації.
    /// </para>
    /// </remarks>
    private sealed class LibraryRun(
        GenericCalculationModule module,
        CalculationLibraries libraries,
        CalculationInput input,
        IReadOnlyDictionary<string, ExpressionValue> arguments,
        Expressions.PeriodContext period,
        UnitTable units,
        Expressions.Evaluation.IRegistrySnapshot? registries,
        FormulaRegistries? tracked,
        NumericPolicy numeric,
        TraceRecorder trace)
    {
        private readonly Dictionary<int, CalculationLibrary> _versions =
            libraries.Versions.ToDictionary(v => v.MethodologyVersionId);

        private readonly Dictionary<int, MethodologyEvaluationContext> _row = [];
        private Dictionary<int, MethodologyEvaluationContext> _substance = [];
        private long? _substanceId;
        private string? _substanceCode;
        private string? _category;

        /// <summary>
        /// Ключ категорії рядка (L-2) для констант бібліотек у фазі речовини; Row-фаза категорії не має.
        /// </summary>
        /// <param name="category">Ключ з правила версії викликача; <c>null</c> — правила немає.</param>
        /// <remarks>
        /// ⚠ Ключ задає ВЕРСІЯ ВИКЛИКАЧА, а не бібліотека: ті самі рядок і категорія, що в самого
        /// рядка. Константа бібліотеки без такої категорії (або без категорії взагалі, або «Common»)
        /// резолвиться як і для версії викликача.
        /// </remarks>
        public void SetCategory(string? category) => _category = category;

        /// <summary>Куди веде <c>!Code</c> викликача за межу його версії; <c>null</c> — нікуди.</summary>
        /// <param name="name">Ім'я після <c>!</c>.</param>
        /// <param name="rowPhase">Питає контекст рядка (а не речовини).</param>
        public ExpressionValue? Resolve(string name, bool rowPhase)
            => libraries.Imports.TryGetValue(name, out var link) ? Follow(link, name, rowPhase) : null;

        /// <summary>Одиниці бібліотечних формул — для входу <c>!Code</c> у трейсі кроку викликача.</summary>
        /// <param name="formulasByCode">Формули викликача за кодом; своя формула не перекривається.</param>
        public void AddInputUnits(Dictionary<string, MethodologyFormula> formulasByCode)
        {
            foreach (var (name, link) in libraries.Imports)
            {
                if (!link.IsCycle
                    && _versions.TryGetValue(link.MethodologyVersionId, out var library)
                    && Find(library, name) is { } formula)
                {
                    formulasByCode.TryAdd(name, formula);
                }
            }
        }

        /// <summary>Row-формули замикання — один раз на рядок, до Row-формул викликача.</summary>
        public void EvaluateRow()
        {
            foreach (var library in libraries.Versions)
            {
                foreach (var formula in library.Formulas.Where(f => f.Scope == MethodologyFormulaScope.Row))
                {
                    Context(library, rowPhase: true).GetFormulaResult(formula.Code);
                }
            }
        }

        /// <summary>Формули речовини замикання — на початку кожної речовини.</summary>
        /// <param name="substanceEntryId">Речовина; <c>null</c> — версія без речовин.</param>
        /// <param name="substanceCode">Код запису речовини для суфікса категорії (форма B); <c>null</c> — немає.</param>
        public void EvaluateSubstance(long? substanceEntryId, string? substanceCode = null)
        {
            _substanceId = substanceEntryId;
            _substanceCode = substanceCode;
            _substance = [];

            foreach (var library in libraries.Versions)
            {
                foreach (var formula in library.Formulas.Where(f => f.Scope != MethodologyFormulaScope.Row))
                {
                    Context(library, rowPhase: false).GetFormulaResult(formula.Code);
                }
            }
        }

        private ExpressionValue Follow(LibraryLink link, string name, bool rowPhase)
        {
            if (link.IsCycle)
            {
                return ExpressionValue.Error(Expressions.ExpressionErrors.RuntimeCycle);
            }

            return _versions.TryGetValue(link.MethodologyVersionId, out var library)
                ? Context(library, rowPhase).GetFormulaResult(name)
                : ExpressionValue.Error(Expressions.ExpressionErrors.BadReference);
        }

        private MethodologyEvaluationContext Context(CalculationLibrary library, bool rowPhase)
        {
            var contexts = rowPhase ? _row : _substance;
            if (!contexts.TryGetValue(library.MethodologyVersionId, out var context))
            {
                context = Create(library, rowPhase);
                contexts[library.MethodologyVersionId] = context;
            }

            return context;
        }

        private MethodologyEvaluationContext Create(CalculationLibrary library, bool rowPhase)
        {
            var substance = rowPhase ? null : _substanceId;
            var group = library.Formulas
                .Where(f => (f.Scope == MethodologyFormulaScope.Row) == rowPhase)
                .ToList();

            // ⛔ Константи — версії бібліотеки, а не викликача: той самий код у Common і в
            // HSE400 — різні коефіцієнти, і формула Common рахується своїм.
            var constantUnits = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
            var constants = module.ResolveConstants(
                library.MethodologyVersionId, group, substance, period, library.Constants, constantUnits,
                rowPhase ? null : _category,
                substanceCode: rowPhase ? null : _substanceCode);

            var scope = new TraceScope(
                input,
                library.Formulas.DistinctBy(f => f.Code, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(f => f.Code, StringComparer.OrdinalIgnoreCase),
                constantUnits,
                substance,
                new TraceSource(library.MethodologyCode, library.MethodologyVersionId));

            MethodologyEvaluationContext context = null!;
            context = new MethodologyEvaluationContext(
                period, arguments, constants, units, registries,
                name => ResolveIn(library, context, scope, rowPhase, name),
                currentSubstanceCode: rowPhase ? null : _substanceCode)
            {
                Tracked = tracked,
            };

            return context;
        }

        /// <summary>Ім'я в просторі бібліотеки: своя формула, потім її імпорти.</summary>
        private ExpressionValue? ResolveIn(
            CalculationLibrary library,
            MethodologyEvaluationContext context,
            TraceScope scope,
            bool rowPhase,
            string name)
        {
            if (Find(library, name) is not { } formula)
            {
                return library.Imports.TryGetValue(name, out var link) ? Follow(link, name, rowPhase) : null;
            }

            var isRow = formula.Scope == MethodologyFormulaScope.Row;

            // Row-результат — один на рядок: контекст речовини бере його готовим.
            if (isRow && !rowPhase)
            {
                return Context(library, rowPhase: true).GetFormulaResult(name);
            }

            // Формула речовини поза речовиною — #REF, як і у версії викликача (публікація
            // таке посилання з Row-формули не пропускає).
            if (!isRow && rowPhase)
            {
                return null;
            }

            return module.Evaluate(formula, context, numeric, trace, scope);
        }

        private static MethodologyFormula? Find(CalculationLibrary library, string name)
            => library.Formulas.FirstOrDefault(f => string.Equals(f.Code, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Правило категорії версії, розібране раз на рядок разом із кодами його констант.</summary>
    /// <param name="Text">Вираз як він записаний у версії.</param>
    /// <param name="Expression">Розібраний вираз; <c>null</c> — розбір не вдався (причина в <paramref name="ParseError"/>).</param>
    /// <param name="ParseError">Повідомлення розбору англійською; <c>null</c>, якщо розібрано.</param>
    /// <param name="ConstantCodes">Коди <c>CST.</c> у виразі — їх треба резолвити в Row-контексті.</param>
    private sealed record ParsedCategoryRule(
        string Text,
        ParsedExpression? Expression,
        string? ParseError,
        IReadOnlyCollection<string> ConstantCodes)
    {
        /// <summary>
        /// Правило читає <c>SUBSTANCE_APPLICABLE</c> - у циклі речовин воно обчислюється для кожної речовини.
        /// </summary>
        /// <remarks>
        /// ⚠ Груба текстова ознака (як <c>UsesCurrentSubstance</c>): хибне спрацювання коштує зайвого обчислення
        /// правила на речовину, а функція без речовини дає <c>TRUE</c> і ключ не змінює.
        /// </remarks>
        public bool AppliesPerSubstance => Text.Contains("SUBSTANCE_APPLICABLE", StringComparison.Ordinal);
    }

    /// <summary>Розбирає правило категорії діалектом Methodology.</summary>
    /// <param name="text">Вираз правила версії.</param>
    /// <returns>Розібране правило; помилку розбору віддає <see cref="EvaluateCategoryRule"/> відмовою рядка.</returns>
    private ParsedCategoryRule ParseCategoryRule(string text)
    {
        var parsed = formulaEngine.Parse(text, ExpressionDialect.Methodology);
        if (!parsed.IsSuccess || parsed.Expression is null)
        {
            return new ParsedCategoryRule(
                text, null, parsed.Diagnostics.Count > 0 ? parsed.Diagnostics[0].Message : "unparseable expression", []);
        }

        return new ParsedCategoryRule(text, parsed.Expression, null, [.. Walk(parsed.Expression.Root)]);
    }

    /// <summary>
    /// Чи це відмова правила категорії для РЯДКА (<c>ECR-CALC-0422 categoryRuleFailed</c>): оркестратор
    /// відхиляє лише цей рядок, а не весь документ (L2-6). Модуль і далі кидає виняток — публікація й
    /// симуляція показують його як є.
    /// </summary>
    /// <param name="error">Виняток модуля.</param>
    internal static bool IsCategoryRuleRowFailure(Ecr.Domain.Abstractions.DomainException error)
    {
        ArgumentNullException.ThrowIfNull(error);

        return error.ErrorCode == "ECR-CALC-0422"
            && error.Details is { } details
            && details.TryGetValue("messageKey", out var key)
            && key as string == "err.ECR-CALC-0422.categoryRuleFailed";
    }

    /// <summary>
    /// Обчислює правило категорії в Row-контексті рядка й повертає ключ (L-2).
    /// </summary>
    /// <param name="rule">Розібране правило версії.</param>
    /// <param name="rowContext">Row-контекст: аргументи, `!Row`-формули, `CST.` без категорії.</param>
    /// <param name="numeric">Числова політика версії.</param>
    /// <param name="trace">Трейс рядка.</param>
    /// <param name="emptyIsNotApplicable">
    /// Прохід речовини (SUBSTANCE_APPLICABLE): порожній текст - не відмова, а «не застосовується» (<c>null</c>).
    /// </param>
    /// <returns>Непорожній ключ категорії; <c>null</c> - лише за <paramref name="emptyIsNotApplicable"/>.</returns>
    /// <exception cref="Ecr.Domain.Abstractions.DomainException">
    /// <c>ECR-CALC-0422</c> (<c>categoryRuleFailed</c>) — вираз не розібрано, дав помилку, порожнє
    /// значення чи не текст.
    /// </exception>
    /// <remarks>
    /// ⛔ Відмова РЯДКА, а не підміна на `null`: з `null` рушій повернувся б до `constantAmbiguous` (у
    /// кращому разі) або взяв би не ту категорію (у гіршому) — той самий клас мовчазної помилки, що
    /// старе «Category have nothing». Виняток того самого коду й виду, що й `constantAmbiguous`.
    /// </remarks>
    private string? EvaluateCategoryRule(
        ParsedCategoryRule rule, MethodologyEvaluationContext rowContext, NumericPolicy numeric, TraceRecorder trace,
        bool emptyIsNotApplicable = false)
    {
        static Ecr.Domain.Abstractions.DomainException Failed(ParsedCategoryRule rule, string reason)
            => new(
                "ECR-CALC-0422",
                $"Правило категорії «{rule.Text}» не дало ключа категорії: {reason}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.categoryRuleFailed",
                    ["expression"] = rule.Text,
                    ["reason"] = reason,
                });

        if (rule.Expression is null)
        {
            throw Failed(rule, rule.ParseError ?? "unparseable expression");
        }

        var tracked = rowContext.Tracked;
        var outer = tracked?.Begin();
        var value = formulaEngine.Evaluate(rule.Expression, rowContext, numeric.Mode).Value;
        tracked?.FollowRule(tracked.End(outer));

        if (value.IsError)
        {
            throw Failed(rule, value.ErrorCode ?? "#VALUE");
        }

        var key = value.Type == Expressions.Ast.ExpressionValueType.Text ? (value.Value as string)?.Trim() : null;
        if (emptyIsNotApplicable && value.Type == Expressions.Ast.ExpressionValueType.Text && string.IsNullOrEmpty(key))
        {
            return null;
        }

        if (string.IsNullOrEmpty(key))
        {
            throw Failed(
                rule,
                value.Type == Expressions.Ast.ExpressionValueType.Text || value.IsNull
                    ? "empty key"
                    : $"result is {value.Type}, text expected");
        }

        // Крок «ключ категорії» — лише на Full: успішний крок без числа в `ErrorsOnly` не пишеться.
        trace.Step(
            CalculationStepRecord.CategoryRuleCode, $"{rule.Text}{CalculationStepRecord.KeyMark}{key}", value: null,
            detail: tracked is null ? null : new TraceDetail(null, [], Registries: tracked.ToRecord()));

        return key;
    }

    /// <summary>
    /// Правило категорії для РЕЧОВИНИ проходу (02b «Застосовність речовини до рядка»): ключ або <c>null</c> - речовина
    /// до рядка не застосовна.
    /// </summary>
    /// <param name="rule">Розібране правило версії.</param>
    /// <param name="context">Row-контекст рядка з кодом речовини проходу.</param>
    /// <param name="numeric">Числова політика версії.</param>
    /// <param name="trace">Трейс рядка.</param>
    /// <returns>Непорожній ключ; <c>null</c> - порожній текст (правило само сказало «не застосовується»).</returns>
    /// <exception cref="Ecr.Domain.Abstractions.DomainException">
    /// <c>ECR-CALC-0422</c> (<c>categoryRuleFailed</c>) - помилка виразу чи не текст: це відмова, а не пропуск.
    /// </exception>
    /// <remarks>
    /// ⛔ Помилка НЕ є «не застосовується»: зіпсоване правило мовчки прибрало б усі речовини рядка. Порожній ключ у
    /// Row-фазі вже відмовив рядку до цього проходу (там функція дає <c>TRUE</c>), тож тут він - рішення довідника.
    /// </remarks>
    private string? EvaluateSubstanceCategoryRule(
        ParsedCategoryRule rule, MethodologyEvaluationContext context, NumericPolicy numeric, TraceRecorder trace)
        => EvaluateCategoryRule(rule, context, numeric, trace, emptyIsNotApplicable: true);

    /// <summary>Резолвить усі константи, згадані у формулах, для однієї речовини.</summary>
    /// <remarks>
    /// ⛔ Без походу в базу: кандидати прочитано в <see cref="PrepareAsync(MethodologyDescriptor, long, PeriodKey, RegistrySnapshotCache, CancellationToken)"/>
    /// (аудит P1), тут — лише вибір у пам'яті.
    /// </remarks>
    private Dictionary<string, ExpressionValue> ResolveConstants(
        int methodologyVersionId,
        IReadOnlyList<MethodologyFormula> formulas,
        long? substanceEntryId,
        Expressions.PeriodContext period,
        IReadOnlyDictionary<string, IReadOnlyList<MethodologyConstant>> candidatesByCode,
        Dictionary<string, int?> resolvedUnits,
        string? category,
        IReadOnlyCollection<string>? extraCodes = null,
        string? substanceCode = null)
    {
        var resolved = new Dictionary<string, ExpressionValue>(StringComparer.OrdinalIgnoreCase);

        var codes = ConstantCodes(formulas);
        if (extraCodes is not null)
        {
            codes.UnionWith(extraCodes);
        }

        foreach (var code in codes)
        {
            var constant = constants.Resolve(
                candidatesByCode.TryGetValue(code, out var candidates) ? candidates : [],
                methodologyVersionId,
                code,
                // ✎ L-2: ключ категорії рядка з правила версії; `null` — правила немає або Row-фаза.
                category,
                substanceEntryId,

                // ⚠ Дата періоду, а не «сьогодні»: константа темпоральна, і
                // перерахунок минулого року цього року має брати коефіцієнт,
                // чинний тоді (ФВ-16.5).
                period.End,
                substanceCode);

            // ⛔ Текстова константа підставляється ТЕКСТОМ, а не числом
            // (поправка 2-біс директиви ПК-1 №05). У корпусі ~90 констант
            // стоять операндом порівняння —
            // `if(@Land_Category = CST.k1_CategorySelection_, …)`; спроба
            // зробити з `'Summer'` число дала б помилку обчислення на кожному
            // рядку, де категорія збігається.
            if (constant is { } found)
            {
                resolved[code] = found.Number is { } number
                    ? ExpressionValue.Number(number)
                    : ExpressionValue.Text(found.Text ?? string.Empty);

                // Одиниця — лише для трейсу (§7.2): у вираз константа йде числом.
                resolvedUnits[code] = found.UnitId;
            }
        }

        return resolved;
    }

    /// <summary>Коди констант, згадані у виразах версії.</summary>
    /// <remarks>
    /// Витягуються з тексту, а не з окремого списку: список довелося б
    /// підтримувати руками, і формула з новою константою мовчки читала б
    /// <c>#REF</c>.
    /// </remarks>
    private HashSet<string> ConstantCodes(IReadOnlyList<MethodologyFormula> formulas)
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var formula in formulas)
        {
            var parsed = formulaEngine.Parse(formula.Expression, ExpressionDialect.Methodology);
            if (!parsed.IsSuccess || parsed.Expression is null)
            {
                continue;
            }

            foreach (var code in Walk(parsed.Expression.Root))
            {
                codes.Add(code);
            }
        }

        return codes;
    }

    /// <summary>Обхід дерева у пошуку <c>CST.Code</c>.</summary>
    /// <remarks>
    /// ⛔ L7-01: явним стеком, а не рекурсією. Рекурсивні вкладені ітератори були
    /// найдорожчим обходом продукту за стеком (~0,56 КБ на рівень лівого гребеня
    /// ланцюга — більше 1 МБ на найдовшому дозволеному ланцюгу) і квадратичними за
    /// часом: кожен код проходив угору крізь усі рівні над собою. Порядок кодів не
    /// важливий — споживач складає їх у множину.
    /// </remarks>
    private static IEnumerable<string> Walk(Expressions.Ast.AstNode root)
    {
        var pending = new Stack<Expressions.Ast.AstNode>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case Expressions.Ast.SymbolReferenceNode { Kind: Expressions.Ast.SymbolKind.Constant } symbol:
                    yield return symbol.Name;
                    break;

                case Expressions.Ast.BinaryNode binary:
                    pending.Push(binary.Right);
                    pending.Push(binary.Left);
                    break;

                case Expressions.Ast.UnaryNode unary:
                    pending.Push(unary.Operand);
                    break;

                case Expressions.Ast.ConditionalNode conditional:
                    pending.Push(conditional.WhenFalse);
                    pending.Push(conditional.WhenTrue);
                    pending.Push(conditional.Condition);
                    break;

                case Expressions.Ast.FunctionNode function:
                    for (var i = function.Arguments.Count - 1; i >= 0; i--)
                    {
                        pending.Push(function.Arguments[i]);
                    }

                    break;

                default:
                    break;
            }
        }
    }
}
