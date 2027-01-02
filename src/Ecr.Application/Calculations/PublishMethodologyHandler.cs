// src/Ecr.Application/Calculations/PublishMethodologyHandler.cs
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations;

/// <summary>
/// Публікація версії методології — **найнебезпечніша операція в системі**:
/// вона змінює числа, які вже подані.
/// </summary>
/// <remarks>
/// Тому тут diff **результатів** на золотому наборі, а не diff коду (ФВ-9.6):
/// змінений рядок формули нічого не каже, а змінена на 4 % емісія — каже все.
/// </remarks>
public sealed class PublishMethodologyHandler(
    ICalculationModule module,
    IMethodologyStore methodologies,
    IFormulaEngine formulaEngine,
    ICalculationBindingStore bindings,
    IUnitCatalog units,
    IUnitOfWork uow,
    IAuditWriter audit,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IRegistryStore? registryStore = null,
    IRegistryKeyStore? registryKeys = null,
    IRegistryUseStore? registryUses = null,
    IUiStringCatalog? uiCatalog = null,
    RuleCoverageHandler? ruleCoverage = null,
    IEnumerable<ICalculationModule>? modules = null,
    Scripting.ScriptPublishChecks? scriptChecks = null,
    IDependencyGraphProvider? dependencyGraph = null,
    FormulaEngineAuthoring? formulaAuthoring = null,
    // ✎ hse400-direct-ref P2 (AC-14): шаблони-джерела для перевірки DOCVALUE; без нього (ручна збірка) — перевірки немає.
    ISourceDocumentValues? sourceDocuments = null,
    // ✎ no-hardcode PR3: ребра DOCVALUE версії (шаблон, таблиця, довідник R) у cfg.FormulaDependency.
    IMethodologySourceReadStore? sourceReads = null,
    // Template batch AC-3 (D-614 20.12): range recalculation after publish; absent (manual assembly, tests) — none.
    ICalculationTrigger? recalculation = null,
    Microsoft.Extensions.Logging.ILogger<PublishMethodologyHandler>? logger = null,
    // fx-binding-change-marks-months: a binding that would alter approved months is added switched off; absent (tests) - no check.
    IBindingMonthStore? bindingMonths = null,
    // integ-recalc-self-heal (A3): the range recalculation as an intent in the publish transaction; `null` (manual assembly,
    // tests) — the old after-commit enqueue.
    IRecalcOutbox? recalcOutbox = null,
    // publish-both-at-once: null (manual assembly, tests) - no template is published beside this methodology.
    IPublicationOrder? order = null,
    // F53: an edition of a library must not make its importers read a retired registry field; null (manual assembly) - no check.
    Registries.Retirement.RegistryFieldReaders? retiredReaders = null) : IFormulaLinkRebuilder, IGoldenSetGate
{
    /// <summary>The range-recalculation intent written by the publish transaction of this request (A3).</summary>
    private RecalcIntentRef? _publishIntent;

    /// <summary>Locks the registry rows the formulas read and refuses a retired field; <c>null</c> - they read no registry.</summary>
    private Func<CancellationToken, Task>? _holdFormulaRegistries;

    /// <summary>What the publish transaction of this request marked as out of date (F46).</summary>
    private PublicationMarks? _publishMarks;

    /// <summary>Tables with results of the methodology, their calculated months in the range of the version, and the moment before they were listed.</summary>
    private sealed record PublicationMarks(IReadOnlyList<int> Tables, IReadOnlyList<CalculatedTableMonth> Months, DateTime At);

    /// <summary>Ключ попередження: комбінації значень реальних рядків, яких не зачіпає жодне правило (ФВ-13.9).</summary>
    public const string CoverageGapsWarningKey = "publish.warning.ruleCoverageGaps";

    /// <summary>Право на публікацію методології (`02-contracts.md` §9).</summary>
    /// <remarks>
    /// ⚠ Право **небезпечне** (`sec.Permission.IsDangerous = 1`): вбудованим
    /// ролям воно seed-ом не видається взагалі (ФВ-6.12, D-40). Публікація
    /// методології змінює вже подані числа, і «випадково мати» таке право не
    /// має ніхто.
    /// </remarks>
    public const string Permission = "Calculation.Publish";

    /// <summary>Публікує версію.</summary>
    /// <param name="methodologyVersionId">Версія-чернетка.</param>
    /// <param name="changeReason">Причина зміни; обов'язкова (ФВ-14.7).</param>
    /// <param name="effectiveFrom">Дата набуття чинності; обов'язкова.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Diff результатів на золотому наборі.</returns>
    /// <exception cref="NotFoundException">Версії немає.</exception>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-CALC-0409</c> — публікує автор або дата зайнята;
    /// <c>ECR-CALC-0422</c> — немає причини, дати, зеленого тесту або є цикл;
    /// <c>ECR-TMPL-4223</c> — несумісні одиниці без явного <c>CONVERT</c> (ФВ-16.7).
    /// </exception>
    public async Task<MethodologyPublicationDiff> HandleAsync(
        int methodologyVersionId, string changeReason, DateOnly? effectiveFrom, CancellationToken ct)
    {
        await Templates.ListTemplatesHandler
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401",
                "Анонімний запит не публікує методології.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var methodology = await methodologies.FindByVersionAsync(methodologyVersionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-CALC-0404",
                $"Версії методології {methodologyVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0404.version",
                    ["methodologyVersionId"] = methodologyVersionId.ToString(CultureInfo.InvariantCulture),
                });

        var version = methodology.Versions.Single(v => v.Id == methodologyVersionId);

        // ⛔ Дата набуття чинності обов'язкова і перевіряється ПЕРШОЮ. Без неї
        // версія не має місця в часі: незрозуміло, які періоди рахувати нею, а
        // які — попередньою, і `VersionOn` не має відповіді. У схемі це
        // `CK_MV_Published` (`EffectiveFrom IS NOT NULL` для опублікованої).
        if (effectiveFrom is not { } from)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Публікація версії {version.Version} без дати набуття чинності неможлива: "
                + "без неї невідомо, які періоди рахувати цією версією.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.publishNoEffectiveDate",
                    ["version"] = version.Version,
                });
        }

        // ✎ hse400-direct-ref P2 (AC-14): DOCVALUE у формулах і скрипті — шаблон, таблиця й рядок джерела (422 до золотого набору).
        await RequireValidSourceReferencesAsync(methodology, version, ct).ConfigureAwait(false);

        // ✎ MS (план 4.6): версія зі скриптом не має формул, констант, правил і правила категорії — замість
        // формульних кроків тут перевірки скрипта, матеріалізація й той самий золотий набір (через модуль скрипта).
        // Шлях формул нижче не змінений ні на рядок.
        if (version.Engine == MethodologyEngine.Script)
        {
            var scriptDiff = await PublishScriptAsync(methodology, version, changeReason, from, userId, ct).ConfigureAwait(false);
            return scriptDiff with { Recalculation = await QueueRangeRecalculationAsync(methodology, version, ct).ConfigureAwait(false) };
        }

        // ✎ P-1124-1 (24.11, «має бути тільки наш новий редакор»): формульна версія з вимкненим авторингом не
        // публікується — нова чинна версія буває лише скриптом. Наявні опубліковані формульні версії рахують далі.
        if (!FormulaEngineAuthoring.Allows(formulaAuthoring))
        {
            throw FormulaEngineAuthoring.Retired("publish", version.Version);
        }

        // ⛔ V-18: правила відбору рядків — ДО золотого набору. Версія, чиї
        // правила не збігаються ні з чим або збігаються не в тому порядку,
        // проходила б публікацію з зеленим тестом: тест рахує формули, а не те,
        // ЯКІ рядки документа до них дійдуть. Тут ловиться й те, що збережено
        // до появи перевірки при збереженні.
        await CheckRulesAsync(methodologyVersionId, ct).ConfigureAwait(false);

        // ⛔ B-13: тест без періоду — людська відмова з назвою тесту ДО прогону.
        // Доти модуль падав глибоко всередині з `ECR-PRD-0404` «Періоду 0 для
        // документа 0 не існує…» — правда, але не про те, що має виправити автор.
        // ✎ D-556: бібліотека золотого набору не має (її поведінку перевіряють набори методологій-імпортерів): тести,
        // навіть якщо вони лишилися, не проганяються й не порівнюються - рахувати бібліотеці нема що.
        var testCases = methodology.RequiresGoldenSet
            ? await methodologies.GetTestCasesAsync(methodologyVersionId, ct).ConfigureAwait(false)
            : [];
        RequireTestPeriods(testCases);

        // Diff рахується ДО публікації: після неї попередня версія вже не та,
        // що була чинною, і порівнювати стало б нема з чим.
        var previous = methodology.VersionOn(from.AddDays(-1));
        await RejectBackdatedStrictAsync(methodology, version, previous, from, ct).ConfigureAwait(false);

        // ⛔ RC14 (L2-4): статичні перевірки формул і довідників (REGFIELD/REGFIND → ECR-TMPL-4222 з
        // позицією) — ДО золотого прогону. Інакше описка в правилі категорії падала на golden як
        // `categoryRuleFailed` (#REF), а не названою відмовою з позицією.
        // ✎ MS x B179: стан «вже на циклі» - ДО того, як ApplyEvaluationOrderAsync перепише ребра методології
        // (довідники, залежності методологій): такі публікації цикл не створюють і не блокуються.
        var onCycle = await Templates.DependencyCyclePublishCheck
            .MethodologiesOnCycleAsync(dependencyGraph, [methodology.Id], ct).ConfigureAwait(false);

        var warnings = await ApplyEvaluationOrderAsync(methodology, version, from, ct)
            .ConfigureAwait(false);

        // ✎ ФВ-13.9 (AN-13): ПОКРИТТЯ (рядки без правила) на РЕАЛЬНИХ даних - тією самою матрицею, що й екран
        // покриття. Попередження, не відмова: розрив на даних - не дефект версії (рядок може свідомо не рахуватися),
        // а блок публікації через чужі дані зупинив би виправлення самої методології. ПЕРЕТИН блокує вже
        // CheckRulesAsync вище (V-18: однаковий пріоритет, «уся таблиця» попереду) - нічиї на даних після нього немає.
        var coverageWarnings = await RuleCoverageWarningsAsync(methodology, methodologyVersionId, ct)
            .ConfigureAwait(false);

        var diff = await BuildDiffAsync(methodology, version, previous, testCases, ct).ConfigureAwait(false);

        // Зелений тест — не прапорець, а факт: усі випадки золотого набору
        // зійшлися в межах допуску (ФВ-9.12, ФВ-13.7).
        var verdicts = await JudgeAsync(methodology, version, testCases, ct).ConfigureAwait(false);
        var greenTest = !methodology.RequiresGoldenSet || GoldenSet.IsGreen(verdicts, testCases);

        // ⛔ Відмова через золотий набір називає КОЖНУ розбіжність поіменно:
        // випадок, вихід, речовину й обидва числа. Домен теж її не пропустить
        // (`MethodologyVersion.Publish`), але сказати він може лише «без
        // зеленого тесту заборонено» — сутність не бачить ні результатів, ні
        // очікувань. Методолог, який отримав саму лічбу, перебирає речовини
        // руками, доки не знайде ту, що розійшлася.
        RejectRedGoldenSet(version, verdicts, greenTest);

        // Чотири очі, причина, зелений тест і незайнята дата — усе в домені:
        // правило, розкидане по обробниках, забудеться на другому виклику.
        methodology.PublishVersion(version, userId, changeReason, from, greenTest, clock.UtcNow);

        diff = await SaveFormulaPublicationAsync(methodology, version, changeReason, from, userId, diff, onCycle, ct).ConfigureAwait(false);

        // D-614 (human 20.12, template batch AC-3): the published version's range is recalculated — only the periods it is
        // valid for, never closed periods (FV-9.7) and never approved sheets (B79): both rules live in RequestManyAsync.
        // fx-publish-failed-run-counts AC-2: the outcome (queued periods, failures) goes back to the publisher.
        var recalculationOutcome = await QueueRangeRecalculationAsync(methodology, version, ct).ConfigureAwait(false);

        // ⛔ Попередження йдуть тією самою відповіддю, що й diff. Окремий
        // канал (журнал, лист) означав би, що той, хто публікує, їх не
        // побачить — а 186 попереджень у логах не прочитає ніхто.
        // ✎ L2-5: попередження diff (попередня версія не обчислилась) — до попереджень публікації.
        return diff with
        {
            Warnings = [.. diff.Warnings ?? [], .. warnings, .. coverageWarnings],
            Recalculation = recalculationOutcome,
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Той самий прохід, що й у публікації (<see cref="ApplyEvaluationOrderAsync"/>): ребра між методологіями та ребра
    /// довідників виводяться з формул версії однією й тією самою дорогою, а не другим, «схожим» кодом. Дата імпортів —
    /// дата чинності версії.
    /// </remarks>
    public async Task RebuildAsync(Methodology methodology, MethodologyVersion version, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodology);
        ArgumentNullException.ThrowIfNull(version);

        // ✎ D-571: перебудова для відкату (Script → Formulas) повертає стан, а не публікує: звірка аргументів із колонками
        // прив'язаних таблиць (0438) залежить від шаблону, який змінюється ПІСЛЯ публікації методології, і на live блокувала
        // повернення до формул, якими версія рахує досі (C05_01 V2). Решта перевірок — над незмінним вмістом версії.
        await ApplyEvaluationOrderAsync(methodology, version, version.EffectiveFrom ?? new DateOnly(2000, 1, 1), ct, rebuildOnly: true)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ФВ-13.9: розриви (комбінації значень без жодного правила) правил версії на рядках таблиць прив'язок - одне
    /// попередження з числом комбінацій і рядків.
    /// </summary>
    /// <remarks>
    /// Вікно періодів і набір проєктів - як у матриці покриття (<see cref="RuleCoverageHandler"/>): останній рік і лише
    /// проєкти, які той, хто публікує, може читати. Без права <c>Calculation.View</c> матриця недоступна - тоді й
    /// попереджень немає (дані проєктів не розкриваються через публікацію). Бібліотека й версія без правил - мовчки.
    /// </remarks>
    private async Task<IReadOnlyList<string>> RuleCoverageWarningsAsync(
        Methodology methodology, int methodologyVersionId, CancellationToken ct)
    {
        if (ruleCoverage is null || methodology.Kind == MethodologyKind.Library)
        {
            return [];
        }

        Dto.RuleCoverageDto matrix;
        try
        {
            matrix = await ruleCoverage
                .HandleAsync(methodology.Id, methodologyVersionId, tableDefId: null, periodFrom: null, periodTo: null, ct)
                .ConfigureAwait(false);
        }
        catch (AccessDeniedException)
        {
            return [];
        }

        if (matrix.Rules.Count == 0)
        {
            return [];
        }

        var strings = uiCatalog is null
            ? null
            : await uiCatalog.GetAsync(currentUser.Language, ct).ConfigureAwait(false);

        var combinations = matrix.Combinations.Where(c => c.State == Dto.RuleCoverageState.Gap).ToList();
        if (combinations.Count == 0)
        {
            return [];
        }

        const string fallback =
            "Rule coverage ({from}-{to}): {combinations} value combinations ({rows} rows) match no rule of this version "
            + "and will not be calculated. Check the coverage matrix of the version.";

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["from"] = matrix.PeriodFrom.ToString(CultureInfo.InvariantCulture),
            ["to"] = matrix.PeriodTo.ToString(CultureInfo.InvariantCulture),
            ["combinations"] = combinations.Count.ToString(CultureInfo.InvariantCulture),
            ["rows"] = combinations.Sum(c => c.Rows).ToString(CultureInfo.InvariantCulture),
        };

        return
        [
            strings is null
                ? values.Aggregate(fallback, (text, pair) => text.Replace("{" + pair.Key + "}", pair.Value, StringComparison.Ordinal))
                : Localization.UiStringResolver.Format(Localization.UiStringResolver.Resolve(strings, CoverageGapsWarningKey), values),
        ];
    }

    /// <summary>
    /// Перевіряє версію за типами й посиланнями і проставляє топологічний
    /// порядок формул (ФВ-9.4).
    /// </summary>
    /// <remarks>
    /// Порядок обчислюється саме тут, при публікації, а не в рантаймі: цикл
    /// має бути відмовою публікації, а не тихо неправильним числом. У рантаймі
    /// його вже пізно ловити — результат подано.
    /// <para>
    /// ⛔ Один прохід на всі три питання — порядок формул, типи констант і
    /// результатів, ребра між методологіями. Розділити означало б розібрати ті
    /// самі вирази тричі й дістати три відповіді на питання «що в них
    /// написано» (<c>H-3</c>).
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyList<string>> ApplyEvaluationOrderAsync(
        Methodology methodology,
        MethodologyVersion version,
        DateOnly effectiveFrom,
        CancellationToken ct,
        bool rebuildOnly = false)
    {
        var methodologyVersionId = version.Id;
        _holdFormulaRegistries = null;
        var formulas = await methodologies.GetFormulasAsync(methodologyVersionId, ct).ConfigureAwait(false);

        // ⛔ Імпорти розв'язуються НА ДАТУ набуття чинності, а не «сьогодні»:
        // версія бібліотеки вибирається тим самим правилом, що й будь-яка інша
        // (ФВ-9.3, поправка 10 директиви ПК-1 №05).
        var imports = await methodologies
            .ResolveImportsAsync(methodologyVersionId, effectiveFrom, ct)
            .ConfigureAwait(false);

        var problems = new List<PublishProblem>();
        problems.AddRange(await LibraryProblemsAsync(methodology, methodologyVersionId, ct).ConfigureAwait(false));
        problems.AddRange(imports
            .Where(library => library.MethodologyVersionId is null)
            .Select(library => PublishProblem.Of(
                "publish.problem.importNoVersion",
                $"Імпортована методологія «{library.MethodologyCode}» не має версії, чинної на "
                + $"{effectiveFrom:yyyy-MM-dd}: її формули невидимі.",
                ("code", library.MethodologyCode),
                ("date", effectiveFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))));

        if (formulas.Count == 0)
        {
            Reject(problems);

            // ⚠ Ребра прибираються і тут: версія без формул не посилається ні
            // на кого, а ті, що лишилися від попередньої редакції, тягли б
            // методологію в чергу перерахунку без жодної причини.
            await methodologies.ReplaceDependenciesAsync(methodology.Id, [], ct).ConfigureAwait(false);
            await ReplaceRegistryUsesAsync(methodology, methodologyVersionId, [], [], null, ct).ConfigureAwait(false);
            return [];
        }

        // ⚠ Незбережена формула має Id = 0, і граф зіставляється саме за Id.
        // Дві такі формули дали б «Sequence contains more than one matching
        // element» глибоко в сортуванні; тут причина названа одразу.
        if (formulas.Any(f => !f.IsPersisted))
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                "Формули версії мають бути збережені до публікації: "
                + "топологічний порядок зіставляється за ідентифікаторами.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-CALC-0422.formulasNotSaved" });
        }

        var byCode = formulas.ToDictionary(f => f.Code, f => f.Id, StringComparer.OrdinalIgnoreCase);
        var parsed = new List<ParsedFormula>(formulas.Count);
        var nodes = new List<FormulaNode>(formulas.Count);
        var dependencies = new HashSet<int>();

        foreach (var formula in formulas)
        {
            var resolution = Resolve(formula, byCode, imports, dependencies, problems);

            // ✎ 2026-11-02 (похідні аргументи): список — ПОХІДНИЙ від виразу і перезаписується тут, у версії,
            // що публікується: опублікована версія несе рівно той `ArgumentsCsv`, з якого рантайм бере маркери `?`.
            // Звірка пастки 2 (`ECR-CALC-0432`) лишається ТВЕРДЖЕННЯМ: похідний (з лексем) список і `@`-вузли
            // дерева розійтися не можуть, а якщо розійдуться — це дефект лексера/парсера, і публікація його назве.
            var derived = Ecr.Expressions.Binding.ArgumentDeclarationChecker.DeriveCsv(formula.Expression);
            if (!string.Equals(formula.ArgumentsCsv, derived, StringComparison.Ordinal))
            {
                formula.SetArguments(derived);
            }

            parsed.Add(new ParsedFormula(
                formula.Code,
                formula.ResultType,
                resolution.Root,
                Ecr.Expressions.Binding.ArgumentDeclarationChecker.Declared(derived)));

            nodes.Add(new FormulaNode(
                formula.Id,
                TableDefId: 0,
                FormulaScope.Column,
                ColumnDefId: null,
                RowDefId: null,
                resolution.Edges));
        }

        // ⛔ HSE301 L: посилання в бібліотеку ОБЧИСЛЮЄТЬСЯ — модуль рахує формулу бібліотеки в
        // контексті рядка викликача. Тож перевіряється те саме замикання, яке рахуватиме
        // прогін (`MethodologyLibraryClosure`), на дату чинності: цикл імпортів, режими,
        // область, аргументи.
        var libraries = dependencies.Count == 0
            ? null
            : await MethodologyLibraryClosure
                .LoadAsync(methodologies, formulaEngine, methodology.Id, methodologyVersionId, formulas, effectiveFrom, ct)
                .ConfigureAwait(false);

        problems.AddRange(await ImportCycleAsync(methodology, imports, effectiveFrom, ct).ConfigureAwait(false));
        problems.AddRange(LibraryProblems(version, formulas, [.. parsed.Select(p => p.Root)], byCode, libraries));
        problems.AddRange(LibraryUnresolvedReferences(libraries));

        var constants = await methodologies
            .GetConstantsAsync(methodologyVersionId, ct).ConfigureAwait(false);
        var outputs = await methodologies
            .GetOutputsAsync(methodologyVersionId, ct).ConfigureAwait(false);

        RejectExtensionFunctions(parsed, version.NumericMode);

        // ⛔ HSE301 A3a (D-175, D-176): область, видимість і «вихід раз на рядок».
        // Рушій на такій версії не впав би, а мовчки дав би коефіцієнт без речовини
        // як число рядка — тому це відмова публікації, а не помилка прогону.
        RejectScopeViolations(formulas, [.. parsed.Select(p => p.Root)], constants, outputs);

        // ⚠ Попередження НЕ валять публікацію (№05 §7): «оголошено,
        // не вжито» чинна система допускала, і ламати через це міграцію не можна.
        // Вони йдуть у відповідь публікації, а не в журнал: той, хто публікує,
        // має побачити їх у ту саму мить, а не знайти через тиждень у логах.
        var warnings = new List<string>();

        // ⛔ T2-04: тексти попереджень — мовою того, хто публікує (каталог), а не зашитою українською.
        var strings = uiCatalog is null
            ? null
            : await uiCatalog.GetAsync(currentUser.Language, ct).ConfigureAwait(false);

        // ✎ L-2: правило категорії константи — розбір, посилання, тип результату; попередження про версії
        // з кількома категоріями без правила й про Row-формули, що читають категорійні константи.
        var categoryRuleText = await methodologies
            .GetCategoryRuleAsync(methodologyVersionId, ct).ConfigureAwait(false);
        // ✎ План CONST-CATEGORY: перелік категорій — лише коли правило є (попередження про літерали без категорії).
        var categoryCodes = string.IsNullOrWhiteSpace(categoryRuleText)
            ? null
            : await methodologies.GetCategoryCodesAsync(methodologyVersionId, ct).ConfigureAwait(false);
        var categoryRule = MethodologyCategoryRuleChecks.Check(
            categoryRuleText, formulaEngine, formulas, parsed, constants, warnings, strings, categoryCodes);
        problems.AddRange(categoryRule.Problems);

        // ⛔ Лінія 1 захисту від мовчазного null: аргумент, який формула
        // вживає, мусить відповідати колонці таблиці, до якої прив'язана
        // методологія — інакше збірка (`CalculationInputBuilder`) не знайде
        // звідки його взяти, і розрахунок «успішно» порахує порожньо.
        // ⛔ HSE301 L: разом з аргументами формул бібліотеки із замикання — вони читають
        // рядок ВИКЛИКАЧА, і колонки там бракуватиме так само (у рантаймі — #ARG).
        // ✎ L-2: і `@`-аргументи правила категорії — воно читає той самий рядок.
        // ⛔ Рівень Module (модуль місячних колонок, HSE400) бере аргументи з РЯДКІВ таблиць «місяці в колонках»
        // (GCV_<простір>_<таблиця>_<RowKey>), а не з колонок прив'язаної таблиці: звірка з колонками для нього
        // хибна і після першої прив'язки блокувала б публікацію кожної наступної версії (AN-175, 11.11).
        ParsedFormula[] ruleFormulas = categoryRule.Rule is { } rule ? [rule] : [];
        if (version.Level != CalculationLevel.Module && !rebuildOnly)
        {
            await CheckArgumentColumnsAsync(
                    methodology.Id, [.. parsed, .. LibraryFormulas(libraries)], ruleFormulas, warnings, strings, ct)
                .ConfigureAwait(false);
        }

        // ⛔ V-18: невідома константа — іменна відмова, а не рядок у «N проблем».
        MethodologyPublishChecks.CheckUnknownConstants(parsed, constants);

        problems.AddRange(MethodologyPublishChecks.Check(
            parsed,
            constants,
            outputs,
            MethodologyPublishChecks.DefaultContextualArguments,
            warnings,
            strings));

        // F333: a version published before may read the header; only a new publication is refused.
        if (!rebuildOnly)
        {
            problems.AddRange(HeaderReads.Problems([.. parsed, .. ruleFormulas]));
        }

        // ⛔ C1-01 (HU-14 Q1): `Legacy` рахує `Max(0, x)` математично, а NCalc 1.3.8 округлював
        // x до цілого — попередження, а не відмова і не зміна семантики.
        IntegerMaxMinPublishChecks.Warn(parsed, version.NumericMode, warnings, strings);

        Reject(problems);

        // ⛔ RT-23b (FEATURE-REGISTRY-TABLES §5.5, перевірки 15–19): описка в довіднику, полі
        // чи ключі — відмова 422 з позицією, а не `#REF` на кожному рядку нічного прогону.
        // Після `RejectExtensionFunctions`: у `Legacy` функції довідників відхилено раніше
        // (`ECR-CALC-0433`, перевірка 21) — судити їхні поля там нема сенсу.
        // ✎ L2-4: правило категорії читає довідники тим самим текстом, що й формули (`REGFIELD(@Fuel, 'NAME')`),
        // тож його перевіряють і фіксують у `cfg.RegistryUse` разом із ними (код джерела — `CategoryRule`).
        // Одиниці (`RequireCompatibleUnits` нижче) лишаються над формулами: ключ категорії — текст.
        IReadOnlyList<ParsedFormula> registryScope = [.. parsed, .. ruleFormulas];
        // fx-registry-use-complete: the run calculates library formulas in the row of the caller, so their registries are read by this version.
        ParsedFormula[] libraryScope = [.. LibraryFormulas(libraries)];
        var registryShapes = await RegistryShapesAsync([.. registryScope, .. libraryScope], ct).ConfigureAwait(false);
        // ✎ RC14 (P3): аргумент `@Col` з Lookup-колонки прив'язаної таблиці має відомий довідник -
        // `REGFIELD(@Col, 'X')` перевіряється (4222) і пише ребро `cfg.RegistryUse`, а не мовчить.
        var argumentRegistries = registryShapes is null
            ? null
            : await MethodologyRegistryUseBuilder.ArgumentRegistriesAsync(methodology.Id, bindings, ct).ConfigureAwait(false);
        var formulaRegistries = registryShapes is null
            ? null
            : MethodologyRegistryChecks.FormulaRegistries(parsed, argumentRegistries);
        if (registryShapes is not null)
        {
            var invalid = MethodologyRegistryChecks.FindInvalidReferences(registryScope, registryShapes, warnings, argumentRegistries, strings);
            if (invalid.Count > 0)
            {
                var sees = await Registries.RegistrySight.OfAsync(access, currentUser.UserId, ct).ConfigureAwait(false);
                throw MethodologyRegistryChecks.InvalidReferences(
                    MethodologyRegistryChecks.ToldTo(invalid, registryScope, registryShapes, sees));
            }

            _holdFormulaRegistries = token => RefuseRetiredFieldReadsAsync(methodology, registryScope, libraryScope, token);
        }

        // ⛔ ФВ-16.6/16.7: т + кг без CONVERT — відмова `ECR-TMPL-4223` до
        // продуктиву. Після перевірки типів: одиниця текстової константи —
        // питання, яке не має сенсу ставити, доки вона стоїть в арифметиці.
        // ⚠ З формами довідників — одиниці полів беруть участь у перевірках (перевірка 20).
        var catalogue = await units.GetAsync(ct).ConfigureAwait(false);
        MethodologyUnitChecks.RequireCompatibleUnits(
            parsed, new MethodologyUnitContext(constants, formulas, catalogue, registryShapes, formulaRegistries));

        var ordering = formulaEngine.BuildEvaluationOrder(nodes);
        if (!ordering.IsSuccess)
        {
            var byId = formulas.ToDictionary(f => f.Id, f => f.Code);
            string NameOf(int id) => byId.TryGetValue(id, out var code)
                ? code
                : id.ToString(CultureInfo.InvariantCulture);

            // ⛔ V-18: шлях циклу ЗАМКНЕНИЙ — `[A, B, A]` (`TopologicalSorter`),
            // і `Count` рахував перший вузол двічі: «3 formula(s) involved» на
            // цикл із двох. Рахуються РІЗНІ формули, а шлях іде в текст
            // поіменно — інакше методолог шукає цикл сам.
            var path = ordering.CyclePath ?? [];
            var cycleLength = path.Distinct().Count();

            throw new BusinessRuleException(
                "ECR-TMPL-4221",
                Ecr.Expressions.Graph.CycleDescription.Describe(ordering.CyclePath, NameOf),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-4221.formulaCycle",
                    ["cycleLength"] = cycleLength.ToString(CultureInfo.InvariantCulture),
                    ["cyclePath"] = string.Join(" → ", path.Select(NameOf)),
                });
        }

        var position = 0;
        foreach (var formulaId in ordering.Order)
        {
            formulas.Single(f => f.Id == formulaId).SetEvaluationOrder(++position);
        }

        // ⛔ Ребра пишуться навіть коли їх нуль: заміна порожньою множиною
        // прибирає ті, що лишилися від попередньої редакції. Інакше граф
        // накопичує залежності, яких у виразах уже немає.
        await methodologies
            .ReplaceDependenciesAsync(methodology.Id, dependencies, ct)
            .ConfigureAwait(false);

        await ReplaceRegistryUsesAsync(methodology, methodologyVersionId, registryScope, libraryScope, registryShapes, ct, argumentRegistries)
            .ConfigureAwait(false);

        return warnings;
    }

    /// <summary>
    /// Форми довідників для перевірок 15–20; <c>null</c> — версія довідників не читає або
    /// сховищ довідників у цьому складанні немає.
    /// </summary>
    /// <remarks>
    /// ⚠ Версія без функцій довідників не робить жодного звернення до сховищ довідників:
    /// так публікація поводилась до кроку RT-23b.
    /// </remarks>
    private async Task<RegistryShapeCatalog?> RegistryShapesAsync(
        IReadOnlyList<ParsedFormula> parsed, CancellationToken ct)
    {
        if (registryStore is null || registryKeys is null || !MethodologyRegistryChecks.UsesRegistries(parsed))
        {
            return null;
        }

        return await MethodologyRegistryChecks
            .LoadShapesAsync(parsed, registryStore, registryKeys, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The formulas must not read a retired field, by the same walk as for a script (<c>RetiredFieldGuard</c>).</summary>
    private async Task RefuseRetiredFieldReadsAsync(
        Methodology methodology, IReadOnlyList<ParsedFormula> own, IReadOnlyList<ParsedFormula> library, CancellationToken ct)
    {
        var tables = (await bindings.ListAsync(methodology.Id, ct).ConfigureAwait(false) ?? []).Select(b => b.TableDefId).Distinct().ToList();
        IReadOnlyList<LookupColumn> columns = tables.Count == 0 ? [] : await bindings.ListLookupColumnsAsync(tables, ct).ConfigureAwait(false);
        await Registries.Retirement.RetiredFieldGuard.RefuseAsync(
            registryStore!,
            shapes =>
            [
                (methodology.Code, RegistryReadResolver.FieldReads(
                    RegistryReadScopeBuilder.Of(own, library), columns, shapes, methodology.Kind == MethodologyKind.Library, shapes.Codes)),
            ],
            access,
            currentUser.UserId,
            ct).ConfigureAwait(false);
    }

    /// <summary>What the edition of a library leaves wrong in its importers, in the answer and in the record of the publication (F95a, F95b).</summary>
    private async Task<MethodologyPublicationDiff> WithImporterRemarksAsync(
        MethodologyPublicationDiff diff, string library, IReadOnlyList<Registries.Retirement.ImporterRemark> remarks, CancellationToken ct)
    {
        if (remarks.Count == 0)
        {
            return diff;
        }

        var strings = uiCatalog is null
            ? null
            : await uiCatalog.GetAsync(currentUser.Language, ct).ConfigureAwait(false);
        return diff with
        {
            Warnings = [.. diff.Warnings ?? [], .. Registries.Retirement.LibraryImporterCheck.Texts(strings, library, remarks)],
        };
    }

    /// <summary>
    /// Переписує ребра <c>cfg.RegistryUse</c> версії (RT-23b, §5.8): що читає кожна формула.
    /// </summary>
    /// <remarks>
    /// ⛔ Ребра пишуться й тоді, коли їх нуль: версія, яка перестала читати довідник, не має
    /// лишати ребра попередньої редакції (RT-19 «Де використано», RT-25 свіжість).
    /// ⚠ Версія читає довідники, а форм немає (сховищ довідників у складанні немає) —
    /// ребра не чіпаються: переписати їх порожньою множиною означало б стерти правду.
    /// </remarks>
    private async Task ReplaceRegistryUsesAsync(
        Methodology methodology,
        int methodologyVersionId,
        IReadOnlyList<ParsedFormula> parsed,
        IReadOnlyList<ParsedFormula> libraryFormulas,
        RegistryShapeCatalog? shapes,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? argumentRegistries = null)
    {
        if (registryUses is null)
        {
            return;
        }

        if (shapes is null && MethodologyRegistryChecks.UsesRegistries([.. parsed, .. libraryFormulas]))
        {
            return;
        }

        var (uses, readsCallerEntries) = await MethodologyRegistryUseBuilder
            .OfFormulasAsync(methodology, methodologyVersionId, parsed, libraryFormulas, shapes, argumentRegistries, bindings, ct)
            .ConfigureAwait(false);
        await registryUses.ReplaceMethodologyUsesAsync(methodologyVersionId, uses, ct).ConfigureAwait(false);
        await registryUses
            .AddImporterUsesAsync(methodology.Id, [.. uses.Select(u => u.RegistryDefId).Distinct()], readsCallerEntries, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Відхиляє публікацію, якщо у версії з <c>NumericMode = Legacy</c> є
    /// функція ярусу <c>Extension</c> (<c>ECR-CALC-0433</c>, <c>02b</c> §8).
    /// </summary>
    /// <param name="formulas">Розібрані формули версії.</param>
    /// <param name="mode">Числовий режим версії.</param>
    /// <remarks>
    /// ⛔ Причина не в чистоті набору. <c>Legacy</c> існує рівно для того, щоб
    /// відтворити ЧИСЛА чинного рушія (NCalc 1.3.8) — а вираз, якого той
    /// обчислити не міг, за визначенням нічого не відтворює. <c>Ln</c> і
    /// <c>ifs</c> у 1.3.8 не оголошені (виміряно, <c>tests/Ecr.Legacy.Probe</c>),
    /// <c>CONVERT</c> і <c>SUBSTANCE</c> — наші власні. Формула з ними в
    /// <c>Legacy</c>-версії обіцяє звірку, якої не буде з чим робити.
    ///
    /// ⛔ Окремий код, а не <c>ECR-CALC-0422</c>: у методолога тут рівно одна
    /// правильна дія — перевести версію в <c>Strict</c> **з нової дати дії**
    /// (<c>B13</c> §8 п. 2), і зводити це до загального «версія не пройшла
    /// перевірок» означало б сховати саме ту відповідь, яка потрібна.
    ///
    /// ⛔ Перевірка стала можливою лише ПІСЛЯ того, як діалект методологій
    /// почав розбиратися за <c>DialectCatalog</c> (<c>Q-082</c>). Доти
    /// <c>TierOf</c> віддавав <c>Core</c> на будь-яке невідоме ім'я, тож
    /// <c>SWITCH</c> — функція, якої в чинному рушії немає взагалі, — проходив
    /// би цю перевірку як ядро. Сторож був би зелений із хибної причини, тобто
    /// гірший за відсутній.
    ///
    /// ⚠ Перелік, а не перша знахідка: методолог, який виправляє їх по одній
    /// за прогін, робить це стільки разів, скільки їх є.
    /// </remarks>
    private static void RejectExtensionFunctions(
        IReadOnlyList<ParsedFormula> formulas, NumericMode mode)
    {
        if (mode != NumericMode.Legacy)
        {
            return;
        }

        var found = formulas
            .Where(f => f.Root is not null)
            .SelectMany(f => Calls(f.Root!).Select(call => (Formula: f.Code, call.Name)))
            .Where(hit => !Ecr.Expressions.Functions.DialectCatalog.IsAllowedIn(hit.Name, mode))
            .Select(hit => $"«{hit.Formula}»: {hit.Name}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        if (found.Count == 0)
        {
            return;
        }

        throw new BusinessRuleException(
            "ECR-CALC-0433",
            $"Версія оголошена в режимі {NumericMode.Legacy}, тобто обіцяє відтворити числа "
            + "чинного рушія, але використовує функції, яких той не обчислює: "
            + $"{string.Join("; ", found)}. Або приберіть їх, або переведіть версію в "
            + $"{NumericMode.Strict} з нової дати дії.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0433.legacyExtensionFunction",
                ["functionCount"] = found.Count.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>
    /// ФВ-9.9: перехід у <c>Strict</c> — лише явним рішенням з нової дати дії,
    /// не заднім числом по вже порахованому (<c>ECR-CALC-0422</c>, <c>strictBackdated</c>).
    /// </summary>
    /// <remarks>
    /// Перша версія без попередньої не зачіпається: переходу немає. «Сьогодні» — за
    /// <see cref="IClock"/>, не за системним годинником.
    /// ✎ C12-03: заднє число допускається, якщо жодна з версій, чинних у вікні нової, не має
    /// рядка результату (<see cref="IMethodologyStore.AnyCalculationResultsAsync"/>).
    /// </remarks>
    private async Task RejectBackdatedStrictAsync(
        Methodology methodology, MethodologyVersion version, MethodologyVersion? previous, DateOnly from,
        CancellationToken ct)
    {
        if (previous is null
            || version.NumericMode != NumericMode.Strict
            || previous.NumericMode == NumericMode.Strict)
        {
            return;
        }

        var today = DateOnly.FromDateTime(clock.UtcNow);
        if (from > today)
        {
            return;
        }

        // ✎ C12-03: заднє число небезпечне, лише якщо воно змінює вже порахований результат.
        // Версії, чий діапазон чинності перекривається з [from, наступна дата дії), мусять
        // не мати жодного рядка результату (calc/arc, будь-який статус). Зрізи подання версій
        // не фіксують (Q-155), тож слід використання — лише результати.
        var affected = AffectedVersionIds(methodology, version, previous, from);
        if (!await methodologies.AnyCalculationResultsAsync(affected, ct).ConfigureAwait(false))
        {
            return;
        }

        throw new BusinessRuleException(
            "ECR-CALC-0422",
            $"Версія {version.Version} переводить методологію з {previous.NumericMode} у {NumericMode.Strict} "
            + $"з дати {from:yyyy-MM-dd}, яка не пізніша за сьогоднішню ({today:yyyy-MM-dd}): "
            + "Strict вмикається лише з нової дати дії, не заднім числом.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.strictBackdated",
                ["effectiveFrom"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["today"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            });
    }

    /// <summary>
    /// Версії, що були чинними хоч на частині вікна <c>[from, наступна дата дії)</c>, яке
    /// займе нова версія, і тому їхні результати вона змінила б заднім числом.
    /// </summary>
    private static List<int> AffectedVersionIds(
        Methodology methodology, MethodologyVersion version, MethodologyVersion previous, DateOnly from)
    {
        var dated = methodology.Versions
            .Where(v => !ReferenceEquals(v, version)
                        && (v.Status == TemplateVersionStatus.Published
                            || v.Status == TemplateVersionStatus.Deprecated)
                        && v.EffectiveFrom is not null)
            .ToList();

        DateOnly? windowEnd = dated
            .Where(v => v.EffectiveFrom > from)
            .Select(v => v.EffectiveFrom)
            .Min();

        var ids = new List<int> { previous.Id };
        foreach (var v in dated)
        {
            var start = v.EffectiveFrom!.Value;
            var successor = dated
                .Where(o => o.EffectiveFrom > start)
                .Select(o => o.EffectiveFrom)
                .Min();

            var startsBeforeWindowEnds = windowEnd is null || start < windowEnd;
            var endsAfterWindowStarts = successor is null || successor > from;
            if (startsBeforeWindowEnds && endsAfterWindowStarts && !ids.Contains(v.Id))
            {
                ids.Add(v.Id);
            }
        }

        return ids;
    }

    /// <summary>
    /// Перевірки області формул і видимості (HSE301 A3a, <c>D-175</c>, <c>D-176</c>).
    /// </summary>
    /// <param name="formulas">Формули версії.</param>
    /// <param name="roots">Корені розібраних виразів у тому самому порядку; <c>null</c> — не розібралася.</param>
    /// <param name="constants">Константи версії — усі кандидати.</param>
    /// <param name="outputs">Оголошені виходи версії.</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-CALC-0422</c>: <c>visibleFormulaNoUnit</c>, <c>rowScopeReferencesSubstance</c>,
    /// <c>rowOutputFromSubstanceFormula</c>.
    /// </exception>
    /// <remarks>
    /// <list type="bullet">
    /// <item>Видима формула мусить мати одиницю: вона пишеться рядком
    /// <c>calc.CalculationResult</c>, а результат без одиниці заборонений (ФВ-16.6).
    /// Текстова формула одиниці мати не може (<c>textFormulaUnit</c>), тож видимою бути
    /// теж не може — одна перевірка закриває обидва випадки.</item>
    /// <item>Row-формула не посилається на Substance-формулу своєї версії, на константу,
    /// задану хоч одним кандидатом по речовині, і не кличе <c>SUBSTANCE(…)</c>
    /// (FEATURE-HSE301-VIEW §6.1). Рушій рахує її один раз, БЕЗ речовини: такі посилання
    /// дали б <c>#REF</c> або коефіцієнт «ні для кого». ⚠ Транзитивність — наслідок,
    /// а не окремий обхід: кожна Row-формула сама посилається лише на Row-формули.</item>
    /// <item>Вихід «раз на рядок» (<c>IsPerSubstance = false</c>) мусить іти з Row-формули:
    /// у Substance-формули N значень, і яке з них — «число рядка», сказати нема як.</item>
    /// </list>
    /// ⚠ Поіменна відмова з першою знахідкою, а не рядок у переліку проблем — за зразком
    /// <c>CheckUnknownConstants</c>: ключ каталогу названо в §6.1, і клієнт показує його як є.
    /// </remarks>
    private static void RejectScopeViolations(
        IReadOnlyList<MethodologyFormula> formulas,
        IReadOnlyList<Ecr.Expressions.Ast.AstNode?> roots,
        IReadOnlyList<MethodologyConstant> constants,
        IReadOnlyList<MethodologyOutput> outputs)
    {
        foreach (var formula in formulas.Where(f => f.IsVisible && f.OutputUnitId is null))
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Формула «{formula.Code}» позначена видимою, але не має одиниці результату: "
                + "проміжне значення пишеться результатом, а результат без одиниці заборонений (ФВ-16.6).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.visibleFormulaNoUnit",
                    ["formula"] = formula.Code,
                });
        }

        var scopes = formulas.ToDictionary(f => f.Code, f => f.Scope, StringComparer.OrdinalIgnoreCase);
        var perSubstanceConstants = constants
            .Where(c => c.SubstanceEntryId is not null)
            .Select(c => c.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < formulas.Count; i++)
        {
            if (formulas[i].Scope != MethodologyFormulaScope.Row || roots[i] is not { } root)
            {
                continue;
            }

            if (SubstanceReference(root, scopes, perSubstanceConstants) is { } reference)
            {
                throw new BusinessRuleException(
                    "ECR-CALC-0422",
                    $"Формула «{formulas[i].Code}» рахується раз на рядок (Scope = Row), але посилається на "
                    + $"«{reference}», що має значення лише для речовини. Зробіть «{formulas[i].Code}» "
                    + "формулою речовини або приберіть посилання.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-CALC-0422.rowScopeReferencesSubstance",
                        ["formula"] = formulas[i].Code,
                        ["reference"] = reference,
                    });
            }
        }

        foreach (var output in outputs.Where(o => !o.IsPerSubstance))
        {
            if (scopes.TryGetValue(output.Code, out var scope) && scope != MethodologyFormulaScope.Row)
            {
                throw new BusinessRuleException(
                    "ECR-CALC-0422",
                    $"Вихід «{output.Code}» пишеться раз на рядок, але його формула рахується для кожної "
                    + "речовини: котре з її значень є числом рядка, невідомо. Зробіть формулу Row або "
                    + "пишіть вихід на кожну речовину.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-CALC-0422.rowOutputFromSubstanceFormula",
                        ["output"] = output.Code,
                    });
            }
        }
    }

    /// <summary>
    /// Перше посилання виразу, що має значення лише для речовини; <c>null</c> — таких немає.
    /// </summary>
    /// <param name="node">Вузол виразу Row-формули.</param>
    /// <param name="scopes">Області формул версії за кодом.</param>
    /// <param name="perSubstanceConstants">Коди констант, заданих хоч одним кандидатом по речовині.</param>
    private static string? SubstanceReference(
        Ecr.Expressions.Ast.AstNode node,
        Dictionary<string, MethodologyFormulaScope> scopes,
        HashSet<string> perSubstanceConstants)
    {
        // ⛔ L7-01: лівий гребінь ланцюга — рекурсія глибиною в кількість ланок.
        RuntimeHelpers.EnsureSufficientExecutionStack();

        switch (node)
        {
            case Ecr.Expressions.Ast.SymbolReferenceNode { Kind: Ecr.Expressions.Ast.SymbolKind.Formula } formula
                when scopes.TryGetValue(formula.Name, out var scope) && scope != MethodologyFormulaScope.Row:
                return "!" + formula.Name;

            case Ecr.Expressions.Ast.SymbolReferenceNode { Kind: Ecr.Expressions.Ast.SymbolKind.Constant } constant
                when perSubstanceConstants.Contains(constant.Name):
                return "CST." + constant.Name;

            case Ecr.Expressions.Ast.FunctionNode function
                when string.Equals(function.Name, "SUBSTANCE", StringComparison.OrdinalIgnoreCase):
                return "SUBSTANCE()";

            // ✎ 2026-10-13: символ «поточна речовина» — той самий клас, що й SUBSTANCE(…): Row-формула
            // рахується без речовини, і CURRENT_SUBSTANCE() там давав би #REF на кожному рядку.
            case Ecr.Expressions.Ast.FunctionNode function
                when string.Equals(function.Name, "CURRENT_SUBSTANCE", StringComparison.Ordinal):
                return "CURRENT_SUBSTANCE()";

            // ✎ 2026-10-13: застосовність речовини до рядка читає речовину проходу; у Row-формулі вона завжди TRUE
            // (нічого виключати) - тобто нічого не означає, і така формула помилка конфігурації, а не «завжди застосовна».
            case Ecr.Expressions.Ast.FunctionNode function
                when string.Equals(function.Name, "SUBSTANCE_APPLICABLE", StringComparison.Ordinal):
                return "SUBSTANCE_APPLICABLE()";

            default:
                break;
        }

        foreach (var child in Children(node))
        {
            if (SubstanceReference(child, scopes, perSubstanceConstants) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Звіряє аргументи формул версії з колонками таблиць, до яких методологію
    /// прив'язано (<c>ECR-CALC-0438</c>, лінія 1 захисту).
    /// </summary>
    /// <param name="methodologyId">
    /// Методологія-контейнер — <c>CalculationBinding</c> прив'язана саме до
    /// неї, а не до конкретної версії (вона переживає всі версії одразу).
    /// </param>
    /// <param name="formulas">Розібрані формули версії, що публікується.</param>
    /// <param name="categoryRule">
    /// Розібране правило категорії (порожньо — правила немає): його відмова — <c>ECR-CALC-0422</c>, не 0438.
    /// </param>
    /// <param name="warnings">Попередження публікації (D-OA: необов'язковий аргумент без колонки).</param>
    /// <param name="strings">Каталог текстів мовою публікуючого; <c>null</c> — англійський запас.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Методологія без жодної прив'язки перевірку пропускає мовчки: це не
    /// послаблення, а межа предмета — прив'язку заводять окремим кроком
    /// (<c>SaveCalculationBindingHandler</c>), і публікація версії без неї
    /// сьогодні законний проміжний стан («методологію ще не підключили»).
    /// Перевіряти нема з чим, доки прив'язки не існує.
    /// </remarks>
    private async Task CheckArgumentColumnsAsync(
        int methodologyId,
        IReadOnlyList<ParsedFormula> formulas,
        IReadOnlyList<ParsedFormula> categoryRule,
        ICollection<string> warnings,
        UiStringCatalog? strings,
        CancellationToken ct)
    {
        var methodologyBindings = await bindings.ListAsync(methodologyId, ct).ConfigureAwait(false);
        if (methodologyBindings.Count == 0)
        {
            return;
        }

        // D-400: колонки звіряються лише з таблицями «живої» (останньої опублікованої) версії шаблону:
        // клон копіює прив'язки, а колонка, додана лише в нову версію, у старих TableDef відсутня.
        var tableDefIds = await LiveBindingTables.ResolveAsync(bindings, methodologyBindings, ct).ConfigureAwait(false);
        var columnCodesByTable = await bindings
            .ListColumnCodesAsync(tableDefIds, ct)
            .ConfigureAwait(false);

        MethodologyPublishChecks.CheckArgumentTableColumns(formulas, columnCodesByTable);

        // R16-4: правило категорії - окремо й тим самим кодом, що й при збереженні (`PUT category-rule`):
        // ECR-CALC-0422 / categoryRuleUnknownArgument, а не 0438 формул.
        // D-OA (Q-OA-3): правило категорії успадковує необов'язкові аргументи формул версії.
        var optionalArguments = MethodologyPublishChecks.OptionalArguments(formulas);

        // D-OA (Q-OA-5): описка в імені необов'язкового аргументу не мусить ховатись — лише попередження.
        MethodologyPublishChecks.WarnOptionalWithoutColumn(optionalArguments, columnCodesByTable, warnings, strings);

        foreach (var rule in categoryRule)
        {
            MethodologyCategoryRuleChecks.CheckArgumentColumns(rule, columnCodesByTable, optionalArguments);
        }
    }

    /// <summary>Усі виклики функцій у дереві, у порядку обходу.</summary>
    /// <remarks>
    /// ⚠ Обхід власний, а не рушієвий, і це не порушення <c>H-3</c>: рушій
    /// віддає ЗАЛЕЖНОСТІ виразу, а тут питання інше — які імена функцій у
    /// ньому названо. Спільного визначення в них немає, тому й другої правди
    /// не виникає.
    /// </remarks>
    private static IEnumerable<Ecr.Expressions.Ast.FunctionNode> Calls(
        Ecr.Expressions.Ast.AstNode node)
    {
        // ⛔ L7-01: лівий гребінь ланцюга — рекурсія глибиною в кількість ланок.
        RuntimeHelpers.EnsureSufficientExecutionStack();

        if (node is Ecr.Expressions.Ast.FunctionNode function)
        {
            yield return function;
        }

        foreach (var child in Children(node))
        {
            foreach (var found in Calls(child))
            {
                yield return found;
            }
        }
    }

    /// <summary>Прямі нащадки вузла.</summary>
    private static IEnumerable<Ecr.Expressions.Ast.AstNode> Children(
        Ecr.Expressions.Ast.AstNode node)
        => node switch
        {
            Ecr.Expressions.Ast.BinaryNode binary => [binary.Left, binary.Right],
            Ecr.Expressions.Ast.UnaryNode unary => [unary.Operand],
            Ecr.Expressions.Ast.ConditionalNode conditional =>
                [conditional.Condition, conditional.WhenTrue, conditional.WhenFalse],
            Ecr.Expressions.Ast.FunctionNode function => function.Arguments,
            _ => [],
        };

    /// <summary>Відхиляє публікацію переліком проблем, якщо він непорожній.</summary>
    /// <remarks>
    /// ⚠ Перелік, а не перша помилка (02b §12): методолог, який виправляє їх по
    /// одній за прогін, робить це стільки разів, скільки їх є.
    /// <para>
    /// ⛔ F-15/B-12: <c>count</c> — РЯДКОМ. Підстановка каталогу
    /// (<c>ExceptionHandlingMiddleware</c>) бере лише рядкові значення, і
    /// <c>int</c> лишав у тексті сире <c>{count}</c>. Перелік іде окремим полем
    /// <c>problems</c> (ключ + підстановки кожного пункту) — клієнт перекладає
    /// його сам, а не отримує одне українське речення.
    /// </para>
    /// </remarks>
    private static void Reject(List<PublishProblem> problems)
    {
        if (problems.Count > 0)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                MethodologyPublishChecks.Describe(problems),
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.publishChecksFailed",
                    ["count"] = problems.Count.ToString(CultureInfo.InvariantCulture),
                    ["problems"] = problems,
                });
        }
    }

    /// <summary>Кожен тест золотого набору має справжній період (B-13).</summary>
    /// <param name="testCases">Тести версії.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-CALC-0422</c>, <c>goldenTestNoPeriod</c>.</exception>
    /// <remarks>
    /// ⚠ Тут — лише форма ключа (<c>PeriodKey.IsValid</c>: рік×100 + номер).
    /// Ключ правильної форми, якого немає в документі тесту, ловить
    /// <see cref="RunTestAsync"/> — тією самою відмовою.
    /// </remarks>
    private static void RequireTestPeriods(IReadOnlyList<MethodologyTestCase> testCases)
    {
        var broken = testCases.FirstOrDefault(t => !t.Input.PeriodKey.IsValid);
        if (broken is not null)
        {
            throw TestWithoutPeriod(broken);
        }
    }

    /// <summary>Відмова «тест не має періоду» — з назвою тесту.</summary>
    private static BusinessRuleException TestWithoutPeriod(MethodologyTestCase testCase)
        => new(
            "ECR-CALC-0422",
            $"Тест золотого набору «{testCase.Code}» не має періоду: вкажіть у вході документ і період, "
            + "що існує (periodKey — рік×100 + номер, напр. 202601). Без нього тривалість періоду "
            + "обчислити нема з чого.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.goldenTestNoPeriod",
                ["test"] = testCase.Code,
                ["periodKey"] = testCase.Input.PeriodKey.Value.ToString(CultureInfo.InvariantCulture),
                ["documentId"] = testCase.Input.DocumentId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Проганяє тест і перекладає «періоду немає» на мову тесту (B-13).</summary>
    private async Task<CalculationOutput> RunTestAsync(
        MethodologyTestCase testCase, MethodologyDescriptor descriptor, CancellationToken ct, bool flatScript = false)
    {
        try
        {
            return await ModuleFor(descriptor, flatScript)
                .ExecuteAsync(WithDescriptor(testCase.Input, descriptor), ct)
                .ConfigureAwait(false);
        }
        catch (DomainException ex) when (string.Equals(ex.ErrorCode, "ECR-PRD-0404", StringComparison.Ordinal))
        {
            throw TestWithoutPeriod(testCase);
        }
    }

    /// <summary>Предикати й узгодженість активних правил версії (V-18).</summary>
    private async Task CheckRulesAsync(int methodologyVersionId, CancellationToken ct)
    {
        var rules = await methodologies.GetRulesAsync(methodologyVersionId, ct).ConfigureAwait(false);

        foreach (var rule in rules)
        {
            MethodologyRuleChecks.RequireValidPredicate(rule.Code, rule.MatchJson);
        }

        MethodologyRuleChecks.RequireConsistentSet(
            [.. rules.Select(r => new MethodologyRuleChecks.RuleSpec(r.Code, r.MatchJson, r.Priority))]);
    }

    /// <summary>Проблеми, що випливають із природи методології (поправка 6).</summary>
    /// <remarks>
    /// ⛔ Бібліотека не рахує ні для кого: правило прив'язки на ній означає, що
    /// планувальник запускатиме її окремо, з порожнім набором аргументів, і
    /// щоночі писатиме або нулі, або помилку — залежно від формул.
    /// </remarks>
    private async Task<IEnumerable<PublishProblem>> LibraryProblemsAsync(
        Methodology methodology, int methodologyVersionId, CancellationToken ct)
    {
        if (methodology.Kind != MethodologyKind.Library)
        {
            return [];
        }

        var rules = await methodologies.GetRulesAsync(methodologyVersionId, ct).ConfigureAwait(false);

        return rules.Count == 0
            ? []
            : [PublishProblem.Of(
                "publish.problem.libraryHasRules",
                $"Методологія «{methodology.Code}» оголошена бібліотекою, але має {rules.Count} "
                + "активних правил прив'язки: бібліотека не рахує ні для кого, на її формули посилаються.",
                ("code", methodology.Code),
                ("count", rules.Count.ToString(CultureInfo.InvariantCulture)))];
    }

    /// <summary>
    /// Один прохід над виразом формули: ребра до своїх формул, ребра до чужих
    /// методологій і корінь дерева для перевірки типів.
    /// </summary>
    /// <remarks>
    /// ⛔ Посилання <c>!Name</c> резолвиться СПЕРШУ у своїй версії, потім у
    /// оголошених імпортах (поправка 10 директиви ПК-1 №05). Перше дає ребро
    /// між формулами, друге — ребро між МЕТОДОЛОГІЯМИ: формули бібліотеки
    /// рахуються в її власному <c>EvaluationOrder</c> (✎ HSE301 L — у контексті
    /// рядка викликача), і змішати їх у одному топологічному порядку означало б
    /// зіставляти ідентифікатори з різних нумерацій.
    ///
    /// ⛔ Ребра будуються з РОЗІБРАНОГО виразу, а не пошуком підрядка. Пошук
    /// підрядка — це пастка 4 директиви ПК-1 №05 §7, і вона була в нашому
    /// коді: `Expression.Contains("!" + code)` вважає, що `!k1_GasComp`
    /// містить посилання на `k1`. На чинному корпусі це 786 хибних ребер із
    /// 8474 — 9,3 %: 14 збігів серед коротких імен констант (`k1 ⊂ k10`,
    /// `a ⊂ a0`, `LHV ⊂ LHV0`, `Vch ⊂ Vchmax`) і 75 у родині складу газу
    /// (`CmHnP_GCV_C12_1 ⊂ mn4CmHnP_GCV_C12_1`).
    ///
    /// ⚠ Наслідок вади — і, отже, наслідок виправлення — стосується
    /// ІНВАЛІДАЦІЇ, а не підстановки значень. Зайве ребро не робить число
    /// неправильним: воно лише додає формулу в чергу на перерахунок. Чинна
    /// система рахує більше, ніж потрібно, а не рахує неправильно. Після цієї
    /// зміни перерахунок торкається МЕНШОЇ множини формул — це очікуваний
    /// результат, а не втрата.
    ///
    /// ⚠ Обхід AST не свій, а рушієвий (<c>H-3</c>): друге визначення того, від
    /// чого залежить формула, розійшлося б із першим, і розбіжність була б
    /// видима лише як порядок обчислення, що раптом став іншим.
    ///
    /// ⚠ Вираз, який не розбирається, ребер не дає: синтаксис — не предмет
    /// цього методу. Опублікуватися така версія однаково не зможе, бо
    /// порожній або червоний золотий набір публікацію не пропускає
    /// (<see cref="GoldenSet.IsGreen(IReadOnlyList{TestCaseVerdict}, IReadOnlyList{MethodologyTestCase})"/>).
    /// </remarks>
    private FormulaResolution Resolve(
        MethodologyFormula formula,
        Dictionary<string, int> byCode,
        IReadOnlyList<MethodologyLibrary> imports,
        HashSet<int> dependencies,
        List<PublishProblem> problems)
    {
        var parsed = formulaEngine.Parse(formula.Expression, ExpressionDialect.Methodology);
        if (parsed.Expression is null)
        {
            return new FormulaResolution([], null);
        }

        // ⚠ Знімок структури не передається: діалект методологій не має
        // посилань на комірки документа за побудовою — парсер відхиляє їх
        // окремою помилкою. Резолвити тут нічого.
        var extraction = formulaEngine.ExtractDependencies(
            parsed.Expression,
            snapshot: null,
            new DependencyContext(CurrentTableDefId: 0, CurrentRowKey: null, CurrentColumnDefId: null));

        var edges = new List<int>();

        foreach (var code in extraction.Dependencies.Select(d => d.FormulaCode))
        {
            if (code is null)
            {
                continue;
            }

            var reference = MethodologyReferenceResolver.Resolve(code, byCode, imports);

            switch (reference.Outcome)
            {
                // ⛔ Самопосилання ребром СТАЄ, і фільтра тут немає навмисно
                // (`I.21`). Він стояв тут і суперечив власному рушію:
                // `BuildEvaluationOrder` документував, що формула, залежна від
                // себе, — це цикл і публікація має його побачити (`ФВ-9.4`), а
                // саморебро до графа не доходило ніколи, тож обіцянка була
                // недосяжна.
                //
                // ⚠ Застереження знятого фільтра було правдиве — «цикл: X → X»
                // справді нічого не пояснює. Знято воно не відкиданням ребра, а
                // `CycleDescription`, який називає саме цей випадок словами.
                case MethodologyReferenceOutcome.Local:
                    edges.Add(reference.FormulaId!.Value);
                    break;

                // ⛔ Перехресне посилання дає ребро МІЖ МЕТОДОЛОГІЯМИ, а не між
                // формулами: формули бібліотеки не входять у топологічний
                // порядок цієї версії. Ребро — для інвалідації: зміна `Common`
                // тягне перерахунок `HSE400`.
                //
                // ✎ HSE301 L: заборону аудиту A3 (`importedFormulaNotEvaluated`)
                // знято — модуль обчислює формулу бібліотеки в контексті рядка
                // викликача (`GenericCalculationModule`, `LibraryRun`), а не
                // читає записаний результат бібліотеки, тож порядок прогону між
                // методологіями на число не впливає. Замикання перевіряється
                // нижче (`LibraryProblems`, `ImportCycleAsync`).
                case MethodologyReferenceOutcome.Imported:
                    dependencies.Add(reference.MethodologyId!.Value);
                    break;

                // ⛔ Неоднозначність між двома бібліотеками — відмова, а не
                // «перший за списком»: інакше число залежало б від порядку
                // рядків у `calc.MethodologyImport`.
                // ⛔ R11-L3: `ECR-CALC-0435`.
                case MethodologyReferenceOutcome.Ambiguous:
                    problems.Add(PublishProblem.Of(
                        "publish.problem.ambiguousReference",
                        $"Формула «{formula.Code}»: посилання «!{code}» знайдено у "
                        + $"{reference.Candidates.Count} імпортах ({string.Join(", ", reference.Candidates)}).",
                        ("formula", formula.Code),
                        ("name", code),
                        ("count", reference.Candidates.Count.ToString(CultureInfo.InvariantCulture)),
                        ("candidates", string.Join(", ", reference.Candidates)))
                        .WithCode(ErrorCodes.MethodologyReferenceAmbiguous));
                    break;

                // ⛔ ФВ-9.14: `FORMULA_NOT_FOUND` виявляється ПРИ ПУБЛІКАЦІЇ, а не в
                // прогоні. Тут стояв мовчазний пропуск (`default: break`): версія
                // публікувалася, а кожен прогін давав `#REF` і не писав вихід.
                case MethodologyReferenceOutcome.NotFound:
                    problems.Add(FormulaNotFound(formula.Code, code, parsed.Expression.Root));
                    break;

                default:
                    break;
            }
        }

        return new FormulaResolution(edges, parsed.Expression.Root);
    }

    /// <summary>
    /// Цикл імпортів: транзитивний обхід оголошених імпортів дійшов до власної методології
    /// (HSE301 L, <c>importCycle</c>).
    /// </summary>
    /// <param name="methodology">Методологія, що публікується.</param>
    /// <param name="imports">Її імпорти на дату чинності.</param>
    /// <param name="onDate">Дата чинності — версії бібліотек добираються на неї.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Обхід — усіх оголошених імпортів, а не лише тих, на які посилаються формули: цикл
    /// в оголошеннях — дефект конфігурації сам по собі, і перше ж нове посилання замкнуло б
    /// його і в графі залежностей. Рантайм має власний захист (<c>#CYCLE</c>), бо бібліотеку
    /// можуть перевидати вже після цієї публікації.
    /// </remarks>
    private async Task<IEnumerable<PublishProblem>> ImportCycleAsync(
        Methodology methodology, IReadOnlyList<MethodologyLibrary> imports, DateOnly onDate, CancellationToken ct)
    {
        var parents = new Dictionary<int, (int From, string Code)>();
        var visited = new HashSet<int>();
        var pending = new Queue<(MethodologyLibrary Library, int From)>(imports.Select(i => (i, methodology.Id)));

        while (pending.TryDequeue(out var item))
        {
            var (library, from) = item;

            if (library.MethodologyId == methodology.Id)
            {
                var chain = new List<string>();
                for (var id = from; id != methodology.Id; id = parents[id].From)
                {
                    chain.Add(parents[id].Code);
                }

                chain.Reverse();
                var path = string.Join(" → ", [methodology.Code, .. chain, methodology.Code]);

                return [PublishProblem.Of(
                    "publish.problem.importCycle",
                    $"Імпорти методологій утворюють цикл: {path}. Методологія не може брати власні "
                    + "формули через імпорти — розрахунок дав би #CYCLE.",
                    ("chain", path))];
            }

            if (library.MethodologyVersionId is not { } versionId || !visited.Add(versionId))
            {
                continue;
            }

            parents.TryAdd(library.MethodologyId, (from, library.MethodologyCode));

            foreach (var next in await methodologies.ResolveImportsAsync(versionId, onDate, ct).ConfigureAwait(false))
            {
                pending.Enqueue((next, library.MethodologyId));
            }
        }

        return [];
    }

    /// <summary>
    /// Проблеми замикання бібліотечних формул (HSE301 L): режими бібліотеки і область
    /// посилання з Row-формули.
    /// </summary>
    /// <param name="version">Версія, що публікується.</param>
    /// <param name="formulas">Її формули.</param>
    /// <param name="roots">Корені розібраних виразів у тому самому порядку.</param>
    /// <param name="byCode">Код своєї формули → ідентифікатор.</param>
    /// <param name="libraries">Замикання; <c>null</c> — посилань за межу версії немає.</param>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>importModeMismatch</c>: формула бібліотеки рахується в арифметиці й календарі
    /// ВИКЛИКАЧА. Інший режим бібліотеки означав би, що та сама формула дає тут інше число,
    /// ніж у самій бібліотеці, — і жоден тест бібліотеки цього не бачив.</item>
    /// <item><c>rowScopeReferencesLibrarySubstance</c>: Row-формула рахується раз на рядок,
    /// без речовини, а формула речовини бібліотеки має значення лише для речовини — те
    /// саме правило, що <c>rowScopeReferencesSubstance</c> для своїх формул.</item>
    /// </list>
    /// </remarks>
    private static IEnumerable<PublishProblem> LibraryProblems(
        MethodologyVersion version,
        IReadOnlyList<MethodologyFormula> formulas,
        IReadOnlyList<Ecr.Expressions.Ast.AstNode?> roots,
        Dictionary<string, int> byCode,
        CalculationLibraries? libraries)
    {
        if (libraries is null)
        {
            yield break;
        }

        foreach (var library in libraries.Versions.Where(
                     l => l.NumericMode != version.NumericMode || l.CalendarMode != version.CalendarMode))
        {
            yield return PublishProblem.Of(
                "publish.problem.importModeMismatch",
                $"Імпортована методологія «{library.MethodologyCode}» рахує в режимах "
                + $"{library.NumericMode}/{library.CalendarMode}, а ця версія — {version.NumericMode}/"
                + $"{version.CalendarMode}: її формули дали б тут інші числа, ніж у самій бібліотеці.",
                ("library", library.MethodologyCode),
                ("libraryNumeric", library.NumericMode.ToString()),
                ("libraryCalendar", library.CalendarMode.ToString()),
                ("numeric", version.NumericMode.ToString()),
                ("calendar", version.CalendarMode.ToString()));
        }

        var versions = libraries.Versions.ToDictionary(v => v.MethodologyVersionId);

        for (var i = 0; i < formulas.Count; i++)
        {
            if (formulas[i].Scope != MethodologyFormulaScope.Row || roots[i] is not { } root)
            {
                continue;
            }

            var names = FormulaReferences(root)
                .Select(r => r.Name)
                .Where(name => !byCode.ContainsKey(name))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var name in names)
            {
                if (!libraries.Imports.TryGetValue(name, out var link)
                    || link.IsCycle
                    || !versions.TryGetValue(link.MethodologyVersionId, out var library)
                    || library.Formulas.FirstOrDefault(
                           f => string.Equals(f.Code, name, StringComparison.OrdinalIgnoreCase)) is not { } target
                    || target.Scope == MethodologyFormulaScope.Row)
                {
                    continue;
                }

                yield return PublishProblem.Of(
                    "publish.problem.rowScopeReferencesLibrarySubstance",
                    $"Формула «{formulas[i].Code}» рахується раз на рядок, але «!{name}» методології "
                    + $"«{library.MethodologyCode}» має значення лише для речовини.",
                    ("formula", formulas[i].Code),
                    ("name", name),
                    ("library", library.MethodologyCode));
            }
        }
    }

    /// <summary>
    /// F-2 за межею версії: <c>!Name</c> у формулі бібліотеки із замикання не веде ні у формулу цієї
    /// бібліотеки, ні в її власні імпорти (AN-5).
    /// </summary>
    /// <remarks>
    /// ⛔ Замикання (<see cref="MethodologyLibraryClosure"/>) такі імена мовчки пропускає — воно
    /// лише збирає, що рахувати. Без цієї перевірки версія з <c>!Common_X</c>, чия формула
    /// посилається на неіснуюче <c>!Ghost</c>, публікувалася, а кожен прогін давав <c>#REF</c>.
    /// ⚠ Той самий ключ <c>formulaNotFound</c>, що й для власних формул: клієнт перекладає один
    /// пункт, а <c>formula</c> тут — «Бібліотека.Формула».
    /// </remarks>
    private IEnumerable<PublishProblem> LibraryUnresolvedReferences(CalculationLibraries? libraries)
    {
        if (libraries is null)
        {
            yield break;
        }

        foreach (var library in libraries.Versions)
        {
            var own = library.Formulas.Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var formula in library.Formulas)
            {
                if (formulaEngine.Parse(formula.Expression, ExpressionDialect.Methodology).Expression?.Root is not { } root)
                {
                    continue;
                }

                foreach (var name in FormulaReferences(root)
                             .Select(r => r.Name)
                             .Distinct(StringComparer.OrdinalIgnoreCase)
                             .Where(n => !own.Contains(n) && !library.Imports.ContainsKey(n)))
                {
                    yield return FormulaNotFound($"{library.MethodologyCode}.{formula.Code}", name, root);
                }
            }
        }
    }

    /// <summary>Формули замикання бібліотек як вхід перевірки аргументів.</summary>
    private IEnumerable<ParsedFormula> LibraryFormulas(CalculationLibraries? libraries)
        => MethodologyRegistryUseBuilder.LibraryFormulas(libraries, formulaEngine);

    /// <summary>
    /// Проблема «посилання <c>!Name</c> не веде ні у формулу цієї версії, ні в
    /// імпорт» (ФВ-9.14, <c>FORMULA_NOT_FOUND</c>).
    /// </summary>
    /// <param name="formulaCode">Формула, що посилається.</param>
    /// <param name="name">Ім'я після <c>!</c>.</param>
    /// <param name="root">Корінь розібраного виразу — звідти береться позиція.</param>
    private static PublishProblem FormulaNotFound(
        string formulaCode, string name, Ecr.Expressions.Ast.AstNode root)
    {
        var at = PositionOf(root, name);

        return PublishProblem.Of(
            "publish.problem.formulaNotFound",
            $"Формула «{formulaCode}»: посилання «!{name}» (позиція {at}) не веде ні у формулу цієї "
            + "версії, ні у формулу імпортованої методології — у розрахунку щоразу був би #REF.",
            ("formula", formulaCode),
            ("name", name),
            ("position", at));
    }

    /// <summary>
    /// Позиція першого входження <c>!name</c> у виразі (позиція знака <c>!</c>,
    /// як у діагностиках парсера); кілька входжень — одна проблема.
    /// </summary>
    private static string PositionOf(Ecr.Expressions.Ast.AstNode root, string name)
        => (FormulaReferences(root)
                .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                ?.Position ?? 0)
            .ToString(CultureInfo.InvariantCulture);

    /// <summary>Усі посилання <c>!Name</c> у дереві, у порядку обходу.</summary>
    private static IEnumerable<Ecr.Expressions.Ast.SymbolReferenceNode> FormulaReferences(
        Ecr.Expressions.Ast.AstNode node)
    {
        // ⛔ L7-01: лівий гребінь ланцюга — рекурсія глибиною в кількість ланок.
        RuntimeHelpers.EnsureSufficientExecutionStack();

        if (node is Ecr.Expressions.Ast.SymbolReferenceNode
            {
                Kind: Ecr.Expressions.Ast.SymbolKind.Formula,
            } symbol)
        {
            yield return symbol;
        }

        foreach (var child in Children(node))
        {
            foreach (var found in FormulaReferences(child))
            {
                yield return found;
            }
        }
    }

    /// <summary>Що дав один прохід над виразом формули.</summary>
    /// <param name="Edges">Формули цієї версії, від яких залежить ця.</param>
    /// <param name="Root">Корінь дерева для перевірки типів; <c>null</c> — не розібралося.</param>
    private sealed record FormulaResolution(List<int> Edges, Ecr.Expressions.Ast.AstNode? Root);

    /// <summary>
    /// Відхиляє публікацію переліком розбіжностей золотого набору
    /// (<c>ECR-CALC-0422</c>, <c>ФВ-9.12</c>).
    /// </summary>
    /// <param name="version">Версія, яку публікують.</param>
    /// <param name="verdicts">Вердикти всіх випадків набору.</param>
    /// <param name="greenTest">Чи зійшовся набір цілком.</param>
    /// <remarks>
    /// ⚠ Розбіжності йдуть і текстом, і в <c>details</c>: текст читає людина,
    /// а перелічити їх на екрані клієнт має зі структури, не розбираючи
    /// повідомлення на частини.
    /// </remarks>
    private static void RejectRedGoldenSet(
        MethodologyVersion version, IReadOnlyList<TestCaseVerdict> verdicts, bool greenTest)
        => RejectRedGoldenSet(version, verdicts, greenTest, GoldenSetRefusal.Publish);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Той самий прогін (<see cref="JudgeAsync"/>, модуль за рушієм версії) і ті самі вердикти, що в публікації; інші
    /// лише ключі відмови — текст «публікацію відхилено» тут був би неправдою (PSS-23).
    /// </remarks>
    public async Task RequireGreenForEngineSwitchAsync(
        Methodology methodology, MethodologyVersion version, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodology);
        ArgumentNullException.ThrowIfNull(version);

        if (!methodology.RequiresGoldenSet)
        {
            return;
        }

        var testCases = await methodologies.GetTestCasesAsync(version.Id, ct).ConfigureAwait(false);
        RequireTestPeriods(testCases);

        // ✎ D-571: золотий набір версії, що МІГРУЄ з формул, складено для формульного шляху (плаский вхід, вихід формули) — тож
        // на Script його рахує модуль скрипта на пласкому вході (GoldenSetModule.ForScript), як формули рахує Generic.
        var verdicts = await JudgeAsync(methodology, version, testCases, ct, flatScript: true).ConfigureAwait(false);
        RejectRedGoldenSet(version, verdicts, GoldenSet.IsGreen(verdicts, testCases), GoldenSetRefusal.EngineSwitch);
    }

    /// <summary>Ключі каталогу й початок речення відмови золотого набору — для публікації чи перемикання рушія.</summary>
    private sealed record GoldenSetRefusal(string Subject, string EmptyKey, string NoExpectationsKey, string DivergedKey)
    {
        public static GoldenSetRefusal Publish { get; } = new(
            "Публікацію версії",
            "err.ECR-CALC-0422.goldenSetEmpty",
            "err.ECR-CALC-0422.goldenNoExpectations",
            "err.ECR-CALC-0422.goldenSetDiverged");

        public static GoldenSetRefusal EngineSwitch { get; } = new(
            "Перемикання на Script версії",
            "err.ECR-CALC-0422.switchGoldenSetEmpty",
            "err.ECR-CALC-0422.switchGoldenNoExpectations",
            "err.ECR-CALC-0422.switchGoldenSetDiverged");
    }

    private static void RejectRedGoldenSet(
        MethodologyVersion version, IReadOnlyList<TestCaseVerdict> verdicts, bool greenTest, GoldenSetRefusal refusal)
    {
        if (greenTest)
        {
            return;
        }

        // ⛔ Порожній набір і червоний набір — різні причини відмови, і
        // зводити їх до одного тексту не можна: у першому випадку виправляти
        // треба не формулу, а відсутність тестів (`ФВ-9.12`).
        if (verdicts.Count == 0)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"{refusal.Subject} {version.Version} відхилено: золотого набору немає жодного "
                + "випадку. «Тестів немає, отже все гаразд» зробило б публікацію без перевірки "
                + "схожою на публікацію з перевіркою (ФВ-9.12).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = refusal.EmptyKey,
                    ["version"] = version.Version,
                });
        }

        // ⛔ B21: усі вердикти зелені, а набір червоний — значить, жоден випадок нічого не очікує
        // (`GoldenSet.IsGreen(verdicts, testCases)`). B54: це НЕ «набір порожній» — випадки є, тому свій ключ
        // каталогу, а випадки названо в реченні через `tests`.
        if (GoldenSet.IsGreen(verdicts))
        {
            var codes = string.Join(", ", verdicts.Select(v => v.Code));
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"{refusal.Subject} {version.Version} відхилено: {codes}: {GoldenSet.NoExpectationsReason}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = refusal.NoExpectationsKey,
                    ["version"] = version.Version,
                    ["tests"] = codes,
                });
        }

        var divergences = GoldenSet.Divergences(verdicts);
        var red = verdicts.Where(v => !v.IsGreen).ToList();

        // ⛔ F-15/B-12: `count` — рядком (інакше в тексті лишалося сире
        // `{count}`), і тексту додано НАЗВИ тестів, що розійшлися: «3 values
        // diverged» без жодного імені не давало знайти, що саме виправляти.
        throw new BusinessRuleException(
            "ECR-CALC-0422",
            $"{refusal.Subject} {version.Version} відхилено: на золотому наборі розійшлося "
            + $"величин — {divergences.Count}. {string.Join("; ", divergences)}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = refusal.DivergedKey,
                ["version"] = version.Version,
                ["count"] = divergences.Count.ToString(CultureInfo.InvariantCulture),
                ["tests"] = string.Join(", ", red.Select(v => v.Code)),
                ["goldenSet"] = red,
            });
    }

    /// <summary>Вердикти золотого набору — по одному на випадок.</summary>
    private async Task<IReadOnlyList<TestCaseVerdict>> JudgeAsync(
        Methodology methodology,
        MethodologyVersion version,
        IReadOnlyList<MethodologyTestCase> testCases,
        CancellationToken ct,
        bool flatScript = false)
    {
        // ⛔ Порівняння тут БІЛЬШЕ НЕ ЖИВЕ. Воно винесене в `GoldenSet`, бо
        // тими самими очікуваннями має міряти і прогін без запису
        // (`ФВ-13.5`): доти той проганяв ті самі тести і жодного разу не
        // звіряв їх з очікуваннями, тож людина бачила числа, але не бачила,
        // зійшлися вони чи ні — а публікація відмовляла саме тому.
        var verdicts = new List<TestCaseVerdict>();

        foreach (var testCase in testCases)
        {
            var output = await RunTestAsync(testCase, Descriptor(methodology, version), ct, flatScript)
                .ConfigureAwait(false);

            verdicts.Add(GoldenSet.Judge(testCase, output));
        }

        return verdicts;
    }

    /// <summary>Diff результатів між новою версією і попередньою чинною.</summary>
    private async Task<MethodologyPublicationDiff> BuildDiffAsync(
        Methodology methodology,
        MethodologyVersion version,
        MethodologyVersion? previous,
        IReadOnlyList<MethodologyTestCase> testCases,
        CancellationToken ct)
    {
        var changes = new List<MethodologyResultDelta>();
        var diffWarnings = new List<string>();
        UiStringCatalog? strings = null;

        if (previous is not null)
        {
            foreach (var testCase in testCases)
            {
                // Нова версія — першою: її збій валить публікацію, як і раніше.
                var after = await RunTestAsync(testCase, Descriptor(methodology, version), ct)
                    .ConfigureAwait(false);

                // ✎ L2-5: вхід золотого набору НОВОЇ версії може не годитись попередній (інший набір
                // констант/категорій, текстове правило проти REGFIELD). Diff — довідкова інформація
                // (ФВ-9.6), вердикт виносить `JudgeAsync` лише на новій, тож збій попередньої — це
                // `before` порожній («усі виходи нові») і попередження, а не відмова публікації нової.
                CalculationOutput before;
                try
                {
                    before = await RunTestAsync(testCase, Descriptor(methodology, previous), ct)
                        .ConfigureAwait(false);
                }
                catch (DomainException ex)
                {
                    strings ??= uiCatalog is null
                        ? null
                        : await uiCatalog.GetAsync(currentUser.Language, ct).ConfigureAwait(false);
                    diffWarnings.Add(PreviousNotComputedWarning(strings, testCase.Code, previous.Version, ex.ErrorCode));
                    before = new CalculationOutput(after.DocumentId, after.SourceRowKey, [], []);
                }

                // ⚠ HSE301 A3a: diff — про ВИХОДИ (`MethodologyResultDelta.OutputCode`).
                // Проміжні значення видимих формул у журнал публікації не йдуть: інакше
                // прапорець «видима» сам по собі виглядав би як зміна чисел.
                foreach (var value in after.Values.Where(v => v.Kind == CalculationResultKind.Output))
                {
                    var old = before.Values.FirstOrDefault(
                        v => v.Kind == CalculationResultKind.Output
                             && v.OutputCode == value.OutputCode
                             && v.SubstanceEntryId == value.SubstanceEntryId);

                    if (old is null || old.Value != value.Value)
                    {
                        changes.Add(new MethodologyResultDelta(
                            testCase.Code, value.OutputCode, value.SubstanceEntryId,
                            old?.Value, value.Value));
                    }
                }
            }
        }

        // ⚠ Обидва режими — ОБОВ'ЯЗКОВО в diff (ФВ-7.8, D-78). Їх зміна не
        // видно в жодному рядку формули, а числа змінюються всі: 3.3 % між
        // Actual і Fixed360 на тих самих даних.
        return new MethodologyPublicationDiff(
            version.Id,
            previous?.Id,
            new MethodologyModeChange(
                previous?.NumericMode ?? version.NumericMode, version.NumericMode),
            new MethodologyCalendarChange(
                previous?.CalendarMode ?? version.CalendarMode, version.CalendarMode),
            changes,
            diffWarnings);
    }

    /// <summary>Попередження diff: попередня версія не обчислилась на вході тесту (L2-5).</summary>
    private static string PreviousNotComputedWarning(UiStringCatalog? strings, string test, string previousVersion, string code)
    {
        const string key = "publish.warning.diffPreviousNotComputed";
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["test"] = test,
            ["previous"] = previousVersion,
            ["code"] = code,
        };

        return strings is null
            ? values.Aggregate(
                "Previous version {previous} did not calculate on test {test} ({code}), so the diff shows its outputs as new. "
                + "The verdict on the new version is unchanged.",
                (text, pair) => text.Replace("{" + pair.Key + "}", pair.Value, StringComparison.Ordinal))
            : Localization.UiStringResolver.Format(Localization.UiStringResolver.Resolve(strings, key), values);
    }

    /// <summary>
    /// Модуль, що рахує версію: для скрипта — перший із зареєстрованих, що <c>CanHandle</c> її дескриптор;
    /// для формул — той самий єдиний модуль, що й до MS.
    /// </summary>
    private ICalculationModule ModuleFor(MethodologyDescriptor descriptor, bool flatScript = false)
    {
        if (descriptor.Engine != MethodologyEngine.Script)
        {
            return module;
        }

        // Публікація версії-скрипта (редактор): золотий набір рівня Module складено в місячних колонках — модуль за CanHandle
        // (обгортка місячних колонок), як і раніше. Перемикання рушія мігрованої версії — пласкі входи формул (D-571).
        return (flatScript ? GoldenSetModule.ForScript(modules, descriptor) : modules?.FirstOrDefault(m => m.CanHandle(descriptor)))
               ?? throw new BusinessRuleException(
                   "ECR-CALC-0422",
                   $"Версія {descriptor.VersionNumber}: серед модулів розрахунку немає того, що рахує скрипти.",
                   new Dictionary<string, object?>
                   {
                       ["messageKey"] = "err.ECR-CALC-0422.scriptModuleMissing",
                       ["version"] = descriptor.VersionNumber,
                   });
    }

    /// <summary>
    /// Публікація версії зі скриптом (MS, план 4.6, 5.2): перевірки скрипта й матеріалізація, золотий набір через модуль
    /// скрипта, той самий diff результатів і аудит, що й для формул.
    /// </summary>
    /// <remarks>
    /// ⛔ Перевірки, матеріалізація, золотий набір і публікація — ОДНІЄЮ транзакцією: модуль скрипта читає виходи,
    /// речовини й прив'язки з бази, тож їх треба зберегти до прогону, а червоний набір чи відмова публікації мусять
    /// відкотити і додані прив'язки, і решту. Закриті періоди тут не перераховуються — як і для формул (ФВ-9.7).
    /// </remarks>
    /// <summary>
    /// ✎ hse400-direct-ref P2 (AC-14): <c>DOCVALUE</c> версії (формули чи скрипт) — відомий шаблон-джерело, таблиця й рядок
    /// (<see cref="MethodologySourceChecks"/>). Без <c>DOCVALUE</c> у тексті — жодного звернення.
    /// </summary>
    private async Task RequireValidSourceReferencesAsync(Methodology methodology, MethodologyVersion version, CancellationToken ct)
    {
        if (sourceDocuments is null)
        {
            return;
        }

        var roots = new List<(string Where, Ecr.Expressions.Ast.AstNode Root)>();
        if (version.Engine == MethodologyEngine.Script)
        {
            if (!Ecr.Expressions.Evaluation.SourceDocumentForms.MayUse(version.ScriptText))
            {
                return;
            }

            var compiled = Ecr.Scripting.ScriptCompiler.Compile(
                version.ScriptText!,
                new Ecr.Scripting.ScriptCompileOptions(
                    version.NumericMode, methodology.Kind == MethodologyKind.Library, IsModuleLevel: version.Level == CalculationLevel.Module));
            roots.AddRange((compiled.Script?.SourceCalls ?? []).Select(call => ("script", call)));
        }
        else
        {
            var formulas = await methodologies.GetFormulasAsync(version.Id, ct).ConfigureAwait(false);
            foreach (var formula in formulas.Where(f => Ecr.Expressions.Evaluation.SourceDocumentForms.MayUse(f.Expression)))
            {
                if (formulaEngine.Parse(formula.Expression, Ecr.Domain.Enums.ExpressionDialect.Methodology).Expression is { } parsed)
                {
                    roots.Add((formula.Code, parsed.Root));
                }
            }
        }

        if (roots.Count == 0)
        {
            return;
        }

        var sources = new Ecr.Expressions.Binding.SourceTemplateCatalog(
            await sourceDocuments.ListSourceTemplatesAsync(ct).ConfigureAwait(false));
        MethodologySourceChecks.Require(MethodologySourceChecks.Find(roots, sources));

        // ✎ no-hardcode PR3: ребра читань — у контекст публікації (зберігає її транзакція; відмова далі їх не зберігає).
        if (sourceReads is not null)
        {
            await sourceReads.ReplaceAsync(
                version.Id, Ecr.Expressions.Binding.SourceTableReads.OfAll(roots.Select(r => r.Root)), ct).ConfigureAwait(false);
        }
    }

    private async Task<MethodologyPublicationDiff> PublishScriptAsync(
        Methodology methodology,
        MethodologyVersion version,
        string changeReason,
        DateOnly from,
        int userId,
        CancellationToken ct)
    {
        if (scriptChecks is null)
        {
            throw new InvalidOperationException("Перевірки скриптів не підключено до публікації методології.");
        }

        var methodologyVersionId = version.Id;
        var testCases = methodology.RequiresGoldenSet
            ? await methodologies.GetTestCasesAsync(methodologyVersionId, ct).ConfigureAwait(false)
            : [];
        RequireTestPeriods(testCases);

        var previous = methodology.VersionOn(from.AddDays(-1));
        await RejectBackdatedStrictAsync(methodology, version, previous, from, ct).ConfigureAwait(false);

        MethodologyPublicationDiff? diff = null;
        IReadOnlyList<CalculationBinding> added = [];
        IReadOnlyList<SwitchedOffBinding> switchedOff = [];
        await uow.ExecuteInTransactionAsync(
            async token =>
            {
                // MS x B179: нові ребра скрипта (довідники, результати інших методологій, прив'язки) не мають замкнути цикл
                // залежностей документів; перевірка — після публікації й збереження в цій транзакції (відмова її відкочує).
                var onCycle = await Templates.DependencyCyclePublishCheck
                    .MethodologiesOnCycleAsync(dependencyGraph, [methodology.Id], token).ConfigureAwait(false);
                var checkedScript = await scriptChecks.RunAsync(methodology, version, from, token).ConfigureAwait(false);
                added = checkedScript.Added ?? [];
                await uow.SaveChangesAsync(token).ConfigureAwait(false);

                diff = await BuildDiffAsync(methodology, version, previous, testCases, token).ConfigureAwait(false);

                var verdicts = await JudgeAsync(methodology, version, testCases, token).ConfigureAwait(false);
                var greenTest = !methodology.RequiresGoldenSet || GoldenSet.IsGreen(verdicts, testCases);
                RejectRedGoldenSet(version, verdicts, greenTest);

                // publish-both-at-once: from here to the commit no template version is published. After the golden set, so that nobody
                // waits for it; a template version published since the first read brings its tables now.
                if (order is not null)
                {
                    await order.EnterMethodologyAsync(token).ConfigureAwait(false);
                    var followed = await scriptChecks
                        .FollowNewTablesAsync(methodology, version, from, checkedScript, token).ConfigureAwait(false);
                    if (followed is not null)
                    {
                        checkedScript = followed;
                        added = [.. added, .. followed.Added ?? []];
                    }

                    await uow.SaveChangesAsync(token).ConfigureAwait(false);
                }

                if (added.Count > 0 && bindingMonths is not null)
                {
                    switchedOff = await PublicationApprovedBindings
                        .GuardAsync(added, bindingMonths, bindings, uow, token).ConfigureAwait(false);
                    diff = await WithSwitchedOffAsync(diff, switchedOff, token).ConfigureAwait(false);
                }

                if (checkedScript.LeftForUnit.Count + checkedScript.LeftForYear.Count > 0)
                {
                    diff = await WithLeftColumnsAsync(diff, checkedScript, token).ConfigureAwait(false);
                }

                var importers = await EnterRetirementTurnAsync(methodology, from, checkedScript.HoldRetiredFields, token).ConfigureAwait(false);
                methodology.PublishVersion(version, userId, changeReason, from, greenTest, clock.UtcNow);

                // ⚠ Граф читає лише ОПУБЛІКОВАНІ версії методологій: перевірка циклу — після того, як версія стала
                // опублікованою й збереженою в цій транзакції (відмова відкочує публікацію цілком).
                await uow.SaveChangesAsync(token).ConfigureAwait(false);
                await Templates.DependencyCyclePublishCheck
                    .RefuseMethodologiesAsync(dependencyGraph, [methodology.Id], onCycle, token).ConfigureAwait(false);
                if (importers is not null)
                {
                    var profile = await access.BuildProfileAsync(userId, token).ConfigureAwait(false);
                    var remarks = await importers.EndAsync(profile, token).ConfigureAwait(false);
                    diff = await WithImporterRemarksAsync(diff, methodology.Code, remarks, token).ConfigureAwait(false);
                }

                await audit.WritePublicationEventAsync(
                    new PublicationEventRecord(
                        ChangedAt: clock.UtcNow,
                        EntityType: "calc.MethodologyVersion",
                        EntityId: methodologyVersionId,
                        ResultDiffJson: JsonSerializer.Serialize(diff),
                        ChangeReason: changeReason,
                        ChangedByUserId: userId),
                    token).ConfigureAwait(false);

                await uow.SaveChangesAsync(token).ConfigureAwait(false);
                await AddPublishIntentAsync(methodology, version, token).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        foreach (var binding in switchedOff)
        {
            PublicationApprovedBindings.Log(logger, methodology.Code, version.Version, binding);
        }

        return diff!;
    }

    /// <summary>The transaction of the formula path. It takes the same turns as the script path: the order is at <see cref="IPublicationOrder"/>.</summary>
    /// <remarks>No bindings are added here, so there are no new tables to follow and no approved months to guard.</remarks>
    private async Task<MethodologyPublicationDiff> SaveFormulaPublicationAsync(
        Methodology methodology,
        MethodologyVersion version,
        string changeReason,
        DateOnly from,
        int userId,
        MethodologyPublicationDiff calculated,
        IReadOnlySet<int> onCycle,
        CancellationToken ct)
    {
        var diff = calculated;

        // ⛔ Аудит L7-08: подія публікації й сама публікація — ОДНИМ комітом (як C4
        // у `RunCalculationHandler`). Журнал пише одразу (`AuditWriter` бере поточну
        // транзакцію, лише якщо вона є), тож без транзакції падіння `SaveChanges`
        // (дедлок, таймаут, `UQ_MethodologyDependency`) лишало в журналі
        // «опубліковано з diff», а версія — чернетка.
        await uow.ExecuteInTransactionAsync(
            async token =>
            {
                // A repeated transaction starts again from what was calculated before it.
                diff = calculated;
                if (order is not null)
                {
                    await order.EnterMethodologyAsync(token).ConfigureAwait(false);
                }

                var importers = await EnterRetirementTurnAsync(methodology, from, _holdFormulaRegistries, token).ConfigureAwait(false);
                await uow.SaveChangesAsync(token).ConfigureAwait(false);

                // ✎ MS x B179: нові ребра формул (довідники, результати інших методологій) не мають замкнути цикл
                // залежностей документів. Граф читає лише ОПУБЛІКОВАНІ версії: перевірка - ПІСЛЯ збереження публікації
                // в цій транзакції (відмова відкочує і публікацію, і подію журналу, як для скрипта).
                await Templates.DependencyCyclePublishCheck
                    .RefuseMethodologiesAsync(dependencyGraph, [methodology.Id], onCycle, token).ConfigureAwait(false);
                if (importers is not null)
                {
                    var profile = await access.BuildProfileAsync(userId, token).ConfigureAwait(false);
                    var remarks = await importers.EndAsync(profile, token).ConfigureAwait(false);
                    diff = await WithImporterRemarksAsync(diff, methodology.Code, remarks, token).ConfigureAwait(false);
                }

                // ⚠ У журнал іде diff РЕЗУЛЬТАТІВ, а не тексту формул (ФВ-9.6).
                // Змінений рядок виразу не каже нічого; змінена на 4 % емісія каже все.
                await audit.WritePublicationEventAsync(
                    new PublicationEventRecord(
                        ChangedAt: clock.UtcNow,
                        EntityType: "calc.MethodologyVersion",
                        EntityId: version.Id,
                        ResultDiffJson: JsonSerializer.Serialize(diff),
                        ChangeReason: changeReason,
                        ChangedByUserId: userId),
                    token).ConfigureAwait(false);
                await uow.SaveChangesAsync(token).ConfigureAwait(false);
                await AddPublishIntentAsync(methodology, version, token).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return diff;
    }

    /// <summary>
    /// The turn with retirements of registry fields, under the publication lock: the lock of what others import, then the registry rows the
    /// version reads, then the importers as they are before the publication is saved.
    /// </summary>
    private async Task<Registries.Retirement.LibraryImporterCheck?> EnterRetirementTurnAsync(
        Methodology methodology, DateOnly from, Func<CancellationToken, Task>? holdRetiredFields, CancellationToken ct)
    {
        // What others import also takes turns with retirements (its importers read registries its own text doesn't name). Before any
        // registry row: the order is at IPublicationOrder. Any methodology can be imported, so one that is no library is asked about.
        var isImported = methodology.Kind == MethodologyKind.Library
            || (retiredReaders is not null && await retiredReaders.IsImportedAsync(methodology.Id, ct).ConfigureAwait(false));
        if (isImported && order is not null)
        {
            await order.EnterRetiredFieldsAsync(ct).ConfigureAwait(false);
        }

        // The registry rows are locked here, after the golden set, so that entries can be saved while it runs.
        if (holdRetiredFields is not null)
        {
            await holdRetiredFields(ct).ConfigureAwait(false);
        }

        return isImported && registryStore is not null && retiredReaders is not null
            ? await Registries.Retirement.LibraryImporterCheck
                .BeginAsync(retiredReaders, registryStore, methodology.Id, methodology.Code, from, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>The columns left without a result because of their unit or because they are kept once for the year, as text for the person.</summary>
    private async Task<MethodologyPublicationDiff> WithLeftColumnsAsync(
        MethodologyPublicationDiff diff, ScriptMaterialization script, CancellationToken ct)
    {
        var strings = uiCatalog is null
            ? null
            : await uiCatalog.GetAsync(currentUser.Language, ct).ConfigureAwait(false);
        return diff with
        {
            Warnings =
            [
                .. diff.Warnings ?? [],
                .. script.LeftForUnit.Select(c => OutputColumnUnits.Warning(strings, c)),
                .. script.LeftForYear.Select(c => c.Describe(strings)),
            ],
        };
    }

    /// <summary>The switched off bindings in the answer and in the record of the publication: as data and as text for the person.</summary>
    private async Task<MethodologyPublicationDiff> WithSwitchedOffAsync(
        MethodologyPublicationDiff diff, IReadOnlyList<SwitchedOffBinding> switchedOff, CancellationToken ct)
    {
        if (switchedOff.Count == 0)
        {
            return diff;
        }

        var strings = uiCatalog is null
            ? null
            : await uiCatalog.GetAsync(currentUser.Language, ct).ConfigureAwait(false);
        return diff with
        {
            Warnings = [.. diff.Warnings ?? [], .. switchedOff.Select(b => PublicationApprovedBindings.Warning(strings, b))],
            SwitchedOffBindings = switchedOff,
        };
    }

    /// <summary>Template batch AC-3: queues the recalculation of the published version's range (never throws).</summary>
    /// <remarks>
    /// integ-recalc-self-heal (A3): with the outbox — the fast path of the intent written by the publish transaction: it only plans the
    /// work, the dispatcher queues it document by document after the response; a failure is shown AND stays pending, so it is retried.
    /// </remarks>
    private async Task<PublishRecalculationOutcome?> QueueRangeRecalculationAsync(
        Methodology methodology, MethodologyVersion version, CancellationToken ct)
    {
        // Consumed once: a later publish in the same scope never dispatches this request's intent.
        var publishIntent = _publishIntent;
        _publishIntent = null;
        if (recalcOutbox is not null && publishIntent is { } intent)
        {
            // The intent looks for the calculations that ran during the publication too, and is repeated until it is done.
            _publishMarks = null;
            var outcome = await recalcOutbox.DispatchNowAsync(intent, ct).ConfigureAwait(false);
            return outcome?.Detail as PublishRecalculationOutcome ?? new PublishRecalculationOutcome(0, 0, 0, Failed: true);
        }

        await MarkOverlappingRunAsync(methodology, version).ConfigureAwait(false);
        if (recalculation is null)
        {
            return null;
        }

        return await MethodologyPublishRecalculation.EnqueueAsync(bindings, recalculation, logger, methodology, version, ct);
    }

    /// <summary>A3: the marks of the months in the range and the intent to recalculate them, the last statements of the publish transaction.</summary>
    /// <remarks>
    /// ⛔ F46: the numbers of these months are old from the publication on, whatever becomes of the jobs. The marks come last: a calculation
    /// that began before them does not take them away. Only the intent follows them: it tells what was marked and since when, so a calculation that
    /// begins between the marks and the commit is looked for after the commit, however often that fails (G06).
    /// </remarks>
    private async Task AddPublishIntentAsync(Methodology methodology, MethodologyVersion version, CancellationToken ct)
    {
        _publishMarks = null;
        _publishIntent = null;
        if (bindingMonths is not null)
        {
            var at = clock.UtcNow;
            var tables = await bindings.ListReachedTablesAsync(methodology.Id, ct).ConfigureAwait(false);
            var months = await OverlappingRunMark
                .ListInForceAsync(bindingMonths, recalculation, tables, at, clock.UtcNow, methodology, version, ct).ConfigureAwait(false);
            var written = months.Count > 0 ? await bindingMonths.MarkPublishedAsync(tables, months, ct).ConfigureAwait(false) : 0;

            // ⛔ Only what was written: months taken for marked are asked after the commit only for the runs that began since.
            _publishMarks = new PublicationMarks(tables, written > 0 ? months : [], at);
        }

        if (recalculation is not null)
        {
            _publishIntent = await recalcOutbox
                .TryAddAsync(
                    RecalcIntents.ForMethodologyPublish(
                        methodology.Id, version.Id, _publishMarks?.At, _publishMarks?.Months.Count > 0, stored: clock.UtcNow),
                    ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Without an intent, after the commit: a calculation that ran during the publication may have read the old version, its months are marked again.
    /// Never throws: the version is published.
    /// </summary>
    private async Task MarkOverlappingRunAsync(Methodology methodology, MethodologyVersion version)
    {
        var marks = _publishMarks;
        _publishMarks = null;
        if (marks is null || marks.Tables.Count == 0 || bindingMonths is not { } store)
        {
            return;
        }

        try
        {
            await OverlappingRunMark
                .WriteAsync(
                    store, marks.Tables, marks.At, marks.Months,
                    token => OverlappingRunMark.ListInForceAsync(
                        store, recalculation, marks.Tables, marks.At, clock.UtcNow, methodology, version, token),
                    published: true)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            MethodologyPublishRecalculation.NotMarked(logger, ex, methodology.Id, version.Id);
        }
    }

    private static MethodologyDescriptor Descriptor(Methodology methodology, MethodologyVersion version)
        => new(
            methodology.Id,
            version.Id,
            methodology.Code,
            version.Version,
            version.Level,
            version.NumericMode,
            version.CalendarMode,

            // Симуляція для diff завжди без трейсу: він тут нікому не потрібен,
            // а на золотому наборі коштує пам'яті на кожен випадок.
            TraceLevel.Off,
            version.Engine);

    private static CalculationInput WithDescriptor(CalculationInput input, MethodologyDescriptor descriptor)
        => input with { Methodology = descriptor };
}

/// <summary>
/// Diff публікації: що саме зміниться в числах.
/// </summary>
/// <param name="MethodologyVersionId">Версія, яку публікують.</param>
/// <param name="PreviousVersionId">Попередня чинна; <c>null</c> — перша версія.</param>
/// <param name="Numeric">Зміна арифметичного режиму.</param>
/// <param name="Calendar">Зміна календарної конвенції.</param>
/// <param name="Changes">Розбіжності результатів на золотому наборі.</param>
/// <param name="Warnings">
/// Попередження публікації — те, що не валить її, але має бути
/// показане (№05 §7): оголошений і невжитий аргумент.
/// </param>
/// <param name="Recalculation">
/// What the publish queued for recalculation (fx-publish-failed-run-counts); <c>null</c> — no recalculation trigger
/// (manual assembly, tests).
/// </param>
/// <param name="SwitchedOffBindings">Bindings added switched off because they would alter approved months; <c>null</c> - none.</param>
public sealed record MethodologyPublicationDiff(
    int MethodologyVersionId,
    int? PreviousVersionId,
    MethodologyModeChange Numeric,
    MethodologyCalendarChange Calendar,
    IReadOnlyList<MethodologyResultDelta> Changes,
    IReadOnlyList<string>? Warnings = null,
    PublishRecalculationOutcome? Recalculation = null,
    IReadOnlyList<SwitchedOffBinding>? SwitchedOffBindings = null)
{
    /// <summary>Чи змінює публікація хоч одне число або режим.</summary>
    public bool IsSignificant
        => Changes.Count > 0 || Numeric.IsChanged || Calendar.IsChanged;
}

/// <summary>Зміна арифметичного режиму (ФВ-9.9).</summary>
/// <param name="Before">Режим попередньої версії.</param>
/// <param name="After">Режим нової.</param>
public sealed record MethodologyModeChange(NumericMode Before, NumericMode After)
{
    /// <summary>Чи змінився режим.</summary>
    public bool IsChanged => Before != After;
}

/// <summary>Зміна календарної конвенції (ФВ-16.11).</summary>
/// <param name="Before">Конвенція попередньої версії.</param>
/// <param name="After">Конвенція нової.</param>
public sealed record MethodologyCalendarChange(CalendarMode Before, CalendarMode After)
{
    /// <summary>Чи змінилася конвенція.</summary>
    public bool IsChanged => Before != After;
}

/// <summary>Одна розбіжність результату на золотому наборі.</summary>
/// <param name="TestCode">Випадок золотого набору.</param>
/// <param name="OutputCode">Вихід методології.</param>
/// <param name="SubstanceEntryId">Речовина; <c>null</c> — вихід без речовини.</param>
/// <param name="Before">Значення попередньої версії; <c>null</c> — виходу не було.</param>
/// <param name="After">Значення нової версії.</param>
public sealed record MethodologyResultDelta(
    string TestCode,
    string OutputCode,
    int? SubstanceEntryId,
    decimal? Before,
    decimal After)
{
    /// <summary>Відносна зміна; <c>null</c>, якщо порівнювати нема з чим або було нуль.</summary>
    public decimal? RelativeChange
        => Before is { } before && before != 0m ? (After - before) / before : null;

    /// <summary>Текст для журналу — стабільний і не залежний від локалі.</summary>
    public override string ToString()
        => $"{TestCode}.{OutputCode}: "
           + $"{Before?.ToString(CultureInfo.InvariantCulture) ?? "—"} → "
           + After.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// ✎ D-571: модуль, яким золотий набір ПЕРЕМИКАННЯ РУШІЯ (PSS-23) рахує мігровану версію-скрипт (публікація скрипта з редактора
/// для рівня Module лишається на обгортці місячних колонок — її золотий набір складено в місячних колонках). Золотий випадок — плаский
/// вхід версії (аргументи формул), і формульна версія будь-якого рівня рахується на ньому самим
/// <c>GenericCalculationModule</c>, без обгортки місячних колонок. Скрипт — так само: модулем скрипта рівня
/// <c>Configuration</c>, а не <c>MonthColumnArgumentsModule</c> (той чекає місячних колонок документа, тож на золотому
/// вході HSE400 давав «виходу не було» на кожен вихід, і перемикання Module-версії на Script не проходило ніколи — репетиція
/// фази W15z на копії live).
/// </summary>
public static class GoldenSetModule
{
    /// <summary>Модуль скрипта для золотого набору; <c>null</c> — серед модулів його немає.</summary>
    /// <param name="modules">Зареєстровані модулі.</param>
    /// <param name="descriptor">Дескриптор версії (<c>Engine = Script</c>, будь-який рівень).</param>
    public static ICalculationModule? ForScript(IEnumerable<ICalculationModule>? modules, MethodologyDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var flat = descriptor with { Level = CalculationLevel.Configuration };
        return modules?.FirstOrDefault(m => m.CanHandle(flat));
    }
}
