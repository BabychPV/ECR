// tests/Ecr.Architecture.Tests/ProjectTemplateVersionReadGuardTests.cs
using System.Text.RegularExpressions;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// RPT-STABLE Part B: <c>Project.TemplateVersionId</c> — це «чинна/остання» версія проєкту (для НОВИХ періодів); відповідь на
/// «яка версія діє за період» дає ЛИШЕ <c>IProjectVersionTimeline</c> / <c>doc.fn_VersionOf</c> (<c>EcrDbContext.VersionOf</c>).
/// Сторож не пускає нових читачів поля поза переліком і не дає лічильникам зростати (храповик: тільки вниз).
/// </summary>
/// <remarks>
/// Перелік нижче - чесний облік: <c>Current</c> - читання, що за визначенням про чинну версію (нові періоди, автор переносу,
/// аудит, лічильники використання, прогрів кешу); <c>Debt</c> - читання, що відповідає про документ/період і ще не переведене
/// на шкалу (на проєкті з однією версією воно правильне, на проєкті з кількома - бере чинну). Мутаційний доказ: додати
/// <c>project.TemplateVersionId</c> у файл поза переліком - тест червоніє; прибрати запис, що має збіги, - теж.
/// </remarks>
public sealed partial class ProjectTemplateVersionReadGuardTests
{
    [GeneratedRegex(@"\b(project|proj|prj|p|pr)\??\.TemplateVersionId\b")]
    private static partial Regex Read();

    private enum Kind
    {
        /// <summary>Читання про ЧИННУ версію проєкту - так і задумано.</summary>
        Current,

        /// <summary>Читання про документ/період, ще не переведене на шкалу версій.</summary>
        Debt,
    }

    private static readonly Dictionary<string, (int Max, Kind Kind)> Allowed = new(StringComparer.Ordinal)
    {
        // Єдине місце, де поле читається для відповіді «яка версія» (разом із SQL-функцією doc.fn_VersionOf).
        ["src/Ecr.Infrastructure/Persistence/ProjectVersionTimelineService.cs"] = (1, Kind.Current),

        // Автор/виконавець переносу: джерело переносу = чинна версія; запис нової чинної версії.
        // ✎ B74 P3 (D-576): обробник бере версію пари (проєкт, шаблон) зі сховища - читань у ньому немає.
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.cs"] = (2, Kind.Current),

        // direct-ref P4: «чи жива виведена версія шаблону» — чинна версія незаархівованого проєкту (поряд — пара і шкала періодів).
        ["src/Ecr.Infrastructure/Persistence/SourceBindingDropSql.cs"] = (1, Kind.Current),

        // G10: only the main template of the project, for a document that names none; no version is asked.
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.SwitchedMonth.cs"] = (1, Kind.Current),

        // Нові документи/періоди й аудит - за чинною версією.
        ["src/Ecr.Application/Documents/GetDocumentTemplateHandler.cs"] = (1, Kind.Current),
        ["src/Ecr.Application/Periods/ReopenPeriodHandler.cs"] = (1, Kind.Current),
        ["src/Ecr.Application/Periods/SetCurrentPeriodHandler.cs"] = (1, Kind.Current),
        // UAT 08.11: версія в записі журналу переходу стану / видалення проєкту — та сама мітка, що в PeriodStateJob.
        ["src/Ecr.Application/Periods/PeriodStateCatchUp.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Persistence/ProjectStore.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Jobs/PeriodStateJob.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Jobs/ConsistencyCheckJob.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Startup/MetadataWarmup.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Persistence/TemplateVersionStore.cs"] = (5, Kind.Current),     // лічильники «проєкти на версії»
        ["src/Ecr.Infrastructure/Persistence/DocumentStore.cs"] = (9, Kind.Current),         // «версія за замовчуванням» переліку/картки; +2 (D-474): її розкладка тим самим підзапитом
        ["src/Ecr.Infrastructure/Persistence/SheetEditGate.cs"] = (1, Kind.Current),            // без періоду - чинна версія
        ["src/Ecr.Infrastructure/Persistence/CollectionStore.cs"] = (1, Kind.Current),          // збір пише в чинну версію
        ["src/Ecr.Infrastructure/Persistence/SourceEventMapStore.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Persistence/ApprovalQueueStore.cs"] = (3, Kind.Current),       // + ознака MultiVersion у тому ж запиті
        ["src/Ecr.Infrastructure/Security/ResourceNameResolver.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Security/EffectiveAccessStore.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Persistence/EntriesUnderCodesOfToday.cs"] = (1, Kind.Current), // F188: the template of a project whose documents name none
        ["src/Ecr.Infrastructure/Persistence/MonthColumnRouter.cs"] = (1, Kind.Current),        // сімейство року іде однією версією (правило січня)

        // ✎ RPT-STABLE B2: колишній борг переведено на шкалу; лишились лише читання, що за визначенням про чинну версію.
        // Черга «До погодження» / «Повернуті»: чинна версія - лише запасна гілка для проєкту з однією версією
        // (MultiVersion = false) або без шкали; інакше VersionOfAsync(проєкт, період подання).
        ["src/Ecr.Application/Workflow/ApprovalQueue/ListMyApprovalQueueHandler.cs"] = (1, Kind.Current),
        ["src/Ecr.Application/Workflow/ReturnedSheets/ListMyReturnedSheetsHandler.cs"] = (1, Kind.Current),


        // AccessDecisionService: (1) знімки читання документа/правок - обʼєднання ВСІХ версій шкали (чинна + ознака Multi,
        // ProjectReadSnapshotAsync), 3 запити × 2 читання; (2) дійсність надання учасника - зріз за КОДАМИ аркуша/таблиці, а
        // гранти скопійовано на нові Id переносом (FinishSql), тож чинна версія достатня. ✎ D2 (B155, 16.11): роль
        // ОСТАННЬОГО кроку маршруту (повернення затвердженого) тепер, як і поточний крок, - версія ПЕРІОДУ шаблону
        // документа (RouteScopeAsync), тож читання чинної версії тут стало на одне менше.
        ["src/Ecr.Infrastructure/Security/AccessDecisionService.cs"] = (7, Kind.Current),

        // Months in rows ask for the TEMPLATE of a document that has none written down yet, not for the version of a month: it is that of the
        // project's main version, a move stays within a template, and the start fills the empty ones by the same rule (99-epilogue.sql).
        ["src/Ecr.Infrastructure/Persistence/RowMonthFill.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Persistence/RowMonthFillDoubts.cs"] = (1, Kind.Current),
        ["src/Ecr.Infrastructure/Jobs/MonthRowsCheck.cs"] = (2, Kind.Current),

        // Which PROJECTS have a version of the asked tables: the main one, the current one of a pair and every line of the timeline together.
        // It narrows the documents that are looked up; which month stands on which version is answered by the instances of its tables.
        ["src/Ecr.Infrastructure/Persistence/BindingMonthStore.cs"] = (1, Kind.Current),
        // The same question about a source document without a template of its own: which template, not which version of a month.
        ["src/Ecr.Infrastructure/Jobs/SourceCascadePendingGate.cs"] = (2, Kind.Current),
        // The same question about the documents that read a changed registry: only those of a template with such a formula are asked.
        ["src/Ecr.Infrastructure/Jobs/RegistryMonthMarks.cs"] = (1, Kind.Current),
        // F342: which PROJECTS stand on the target version: the main one, the current one of a pair and every step of the timeline together.
        ["src/Ecr.Infrastructure/Persistence/CellBindingCarryStore.cs"] = (1, Kind.Current),
    };

    [Fact]
    [Trait("Requirement", "RPT-STABLE")]
    public void Версію_проєкту_читають_лише_перелічені_файли_і_лічильники_не_ростуть()
    {
        // ✎ RPT-STABLE B2: борг закрито - нові записи Debt не допускаються (лише Current з причиною).
        Assert.DoesNotContain(Allowed, a => a.Value.Kind == Kind.Debt);

        var root = RepositoryRoot();
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains("/Migrations/", StringComparison.Ordinal)
                || relative.Contains("/obj/", StringComparison.Ordinal)
                || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }

            var count = Read().Count(File.ReadAllText(file));
            if (count > 0)
            {
                found[relative] = count;
            }
        }

        var unlisted = found.Where(f => !Allowed.ContainsKey(f.Key)).Select(f => $"{f.Key} ({f.Value})").ToList();
        Assert.True(
            unlisted.Count == 0,
            "Нове читання Project.TemplateVersionId поза переліком. Версію ПЕРІОДУ дає IProjectVersionTimeline.VersionOfAsync "
            + "(у запиті - EcrDbContext.VersionOf(projectId, periodKey)); справді «чинну» версію - додай файл у Allowed як Current "
            + "з причиною:\n  " + string.Join("\n  ", unlisted));

        var grown = found.Where(f => Allowed.TryGetValue(f.Key, out var a) && f.Value > a.Max)
            .Select(f => $"{f.Key}: {f.Value} > {Allowed[f.Key].Max}").ToList();
        Assert.True(grown.Count == 0, "Лічильник читань зріс (храповик лише вниз):\n  " + string.Join("\n  ", grown));

        var stale = Allowed.Where(a => !found.TryGetValue(a.Key, out var c) || c < a.Value.Max)
            .Select(a => $"{a.Key}: дозволено {a.Value.Max}, є {found.GetValueOrDefault(a.Key)}").ToList();
        Assert.True(stale.Count == 0, "Читань побільшало-менше, ніж у переліку - зменш Max/прибери запис (храповик):\n  " + string.Join("\n  ", stale));
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
    // ✎ B2 L5 (план B2 §4, D-589…D-594): версія шаблону ДОКУМЕНТА без періоду. Після переносу «з місяця X» період < X живе
    // на старій версії, тож «чинна версія» для рішення про період — неправда. Чотири правила, кожне зі своїм переліком
    // «файл → максимум → причина» (той самий храповик, що вище: новий файл, більше або менше входжень — червоно).
    // ⚠ На відміну від правила вище, тут коментарі (//, /* */, SQL --) вирізаються до пошуку: рахується код і текст SQL.
    // ⚠ Межа першого правила: голий стовпець у сирому SQL без псевдоніма (`SELECT CurrentTemplateVersionId FROM
    // doc.ProjectTemplate`, писар переносу й «чи вживається версія» у TemplateVersionDiscardStore) вираз не бачить.
    // Причина з позначкою «⚠ B2-leftover» — читання, яке за змістом мало б іти за періодом, але в гілці B2 не переведене
    // (перелік — у docs/release-notes/b2-from-month.md, «Не перевірено»). Такий запис прибирається разом із виправленням.
    // ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Правило 1: <c>.CurrentTemplateVersionId</c> — чинна версія пари проєкт × шаблон.</summary>
    private static readonly Dictionary<string, (int Max, string Reason)> CurrentPairVersionReads = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Application/Documents/CreateDocumentHandler.cs"] = (2, "новий документ створюється на чинній версії пари"),
        ["src/Ecr.Application/Documents/GetDocumentTemplateHandler.cs"] = (1, "шаблон для створення нового документа — чинна версія"),
        ["src/Ecr.Application/Projects/CloneProjectHandler.cs"] = (2, "клон проєкту приєднує шаблони з їхньою чинною версією (запис)"),
        ["src/Ecr.Application/Projects/Rollover/ProjectSuccessorFactory.cs"] = (1, "проєкт наступного року приєднує шаблони з чинною версією пари попередника (запис; рішення 18-A)"),
        ["src/Ecr.Infrastructure/Notifications/ProjectRolloverRecipientStore.cs"] = (1, "лист «чернетку створено» (етап 6): чи опубліковано версію новішу за чинну версію пари — лише примітка"),
        ["src/Ecr.Application/Projects/ProjectTemplateHandlers.cs"] = (3, "адмін-екран шаблонів проєкту: пара і її чинна версія; журнал відʼєднання"),
        ["src/Ecr.Infrastructure/DocumentDependencies/DependencyGraphProvider.cs"] = (2, "версії відкритих періодів — кроки шкали; чинна лише запасна для пари без кроку"),
        ["src/Ecr.Infrastructure/Jobs/ConsistencyCheckJob.cs"] = (1, "живі версії: основна, чинна пари і ВСІ версії шкали (B2 L3, знахідка 11)"),
        ["src/Ecr.Infrastructure/Persistence/BindingMonthStore.cs"] = (1, "проєкти, що мають версію цих таблиць: основна, чинна пари і ВСІ версії шкали разом; місяці — через екземпляри"),
        ["src/Ecr.Infrastructure/Persistence/CellBindingCarryStore.cs"] = (1, "F342: which PROJECTS stand on the target version: the main one, the current one of a pair and every step of the timeline together"),
        ["src/Ecr.Infrastructure/Persistence/CollectionStore.cs"] = (1, "проєкти, що вживають колонку: без екземплярів — за чинною версією; старі версії — через екземпляри"),
        ["src/Ecr.Infrastructure/Persistence/DocumentStore.cs"] = (8, "версія за замовчуванням картки/переліку без періоду й ознака Multi; реалізація GetTemplateVersionIdAsync; запасна чинна для шкали"),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.cs"] = (2, "автор переносу: джерело — чинна версія пари; пари на версії"),
        ["src/Ecr.Infrastructure/Persistence/MonthColumnRouter.cs"] = (1, "GetDocumentAsync без періоду — лише записувачі (правило 3)"),
        ["src/Ecr.Infrastructure/Persistence/ProjectTemplateStore.cs"] = (2, "сховище самої пари: читає і віддає її чинну версію"),
        ["src/Ecr.Infrastructure/Persistence/ProjectVersionTimelineService.cs"] = (1, "шкала: запасна чинна версія, коли кроку немає"),
        ["src/Ecr.Infrastructure/Persistence/SheetEditGate.cs"] = (1, "замок структури без періоду — чинна версія; з періодом — fn_TemplateVersionOf"),
        ["src/Ecr.Infrastructure/Persistence/SourceBindingDropSql.cs"] = (1, "живі версії: основна, чинна пари і шкала (doc.ProjectTemplateVersion)"),
        ["src/Ecr.Infrastructure/Persistence/SourceEventMapStore.cs"] = (1, "адмін-екран відображення подій: відображення живе на Id чинної версії (B-read, переклад у L3)"),
        ["src/Ecr.Infrastructure/Persistence/TemplateVersionStore.cs"] = (5, "лічильники «документи/проєкти на версії»: чинна АБО версія зі шкали (B2 L1)"),
        ["src/Ecr.Infrastructure/Security/AccessDecisionService.cs"] = (7, "типова версія документа: знімки — обʼєднання версій шкали (Multi), делегатор — версія періоду (B2 L4)"),
        ["src/Ecr.Infrastructure/Security/EffectiveAccessStore.cs"] = (1, "діагностика доступу: версії пар і шкали проєкту (B2 L1)"),
        ["src/Ecr.Infrastructure/Security/ResourceNameResolver.cs"] = (1, "аркуші для нових надань (за кодом) — аркуші чинних версій приєднаних шаблонів"),
        ["src/Ecr.Infrastructure/Startup/MetadataWarmup.cs"] = (1, "прогрів кешу метаданих чинних версій"),
    };

    /// <summary>Правило 2: <c>IDocumentStore.GetTemplateVersionIdAsync(documentId, ct)</c> — версія документа без періоду.</summary>
    private static readonly Dictionary<string, (int Max, string Reason)> PeriodlessDocumentVersionReads = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Application/Ports/IDocumentStore.cs"] = (2, "оголошення порту і типова реалізація GetTemplateVersionIdForPeriodAsync для двійників у тестах"),
        ["src/Ecr.Infrastructure/Persistence/DocumentStore.cs"] = (1, "реалізація порту"),
        ["src/Ecr.Application/Documents/DocumentPeriodVersion.cs"] = (1, "запасна гілка: версії періоду немає — чинна"),
        ["src/Ecr.Application/Documents/DocumentHeaderHandlers.cs"] = (2, "шапка документа — без періоду (екран шапки самого документа)"),
        ["src/Ecr.Application/Documents/DocumentVersionHandlers.cs"] = (1, "живий стан шапки (рівень документа) у кодах полів; порівняння зі зрізом — за кодом"),
        ["src/Ecr.Application/Documents/EditAssignments/EditAssignmentHandlers.cs"] = (2, "перелік передач без періоду (+ знімки інших версій шкали, B2 L4); передача без періоду"),
        ["src/Ecr.Application/Documents/DocumentSheetCopyHandler.cs"] = (2, "IsCopyableAsync і EnqueueSheetNameRecalculationAsync — аркуш складу документа на чинній версії (звідти код аркуша); версія кожного періоду для SHEETNAME — зі шкали пари"),
        ["src/Ecr.Application/Permits/History/PermitHistoryHandlers.cs"] = (1, "сегменти дозволу лежать на Id чинної версії — джерело перекладу у версію періоду (B2 L2)"),
        ["src/Ecr.Application/Permits/History/PermitHistorySupport.cs"] = (2, "запис історії дозволу шапки — рівень документа; сегменти шапки на Id полів чинної версії; RowSegmentTarget.ResolveAsync — чинна версія як ціль перекладу Id сегментів рядка (сегменти після переносу лежать на чинній версії)"),
        ["src/Ecr.Infrastructure/Jobs/FirstEditWarmer.cs"] = (1, "прогрів плану запиту (документа немає)"),
    };

    /// <summary>Правило 3: старий підпис <c>IMonthColumnRouter.GetDocumentAsync(documentId, ct)</c> — чинна версія.</summary>
    private static readonly Dictionary<string, (int Max, string Reason)> PeriodlessRouterDocumentReads = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Persistence/MonthColumnRouter.cs"] = (1, "сам маршрутизатор: невалідний період — як виклик без періоду"),
        ["src/Ecr.Application/Documents/CreateRowHandler.cs"] = (1, "записувач: дзеркало рядка в році — лише ProjectId і якір"),
        ["src/Ecr.Application/Documents/DeleteRowHandler.cs"] = (1, "записувач: ворота дзеркального видалення рядка"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.MonthRouting.cs"] = (3, "записувач: базовий стан gate-у, дзеркало рядків, власники введених колонок"),
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs"] = (1, "записувач (інтеграція): власники введених колонок"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.PermitValidity.cs"] = (1, "the writer asks again what its routing has asked: only the project is read, not the version"),
        ["src/Ecr.Infrastructure/Jobs/SharedMonthColumns.cs"] = (1, "whether the setting applies to the document at all; the version of the answer is not read"),
        ["src/Ecr.Infrastructure/Persistence/RowStore.cs"] = (1, "записувач: дзеркала рядків якоря в новому екземплярі; таблиці — AppliesToTable"),
    };

    /// <summary>Правило 4: <c>new MonthRoutingDocument(</c> — лише маршрутизатор (версія періоду, A-2).</summary>
    private static readonly Dictionary<string, (int Max, string Reason)> RoutingDocumentCreations = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Persistence/MonthColumnRouter.cs"] = (3, "єдине місце: без періоду, з періодом, з екземпляра"),
    };

    [Fact]
    [Trait("Requirement", "B2")]
    public void Чинну_версію_пари_CurrentTemplateVersionId_читають_лише_перелічені_файли()
        => AssertPeriodless(
            CurrentPairVersion(),
            CurrentPairVersionReads,
            path => path.StartsWith("src/Ecr.Infrastructure/Persistence/Configurations/", StringComparison.Ordinal)
                    || path == "src/Ecr.Domain/Entities/Documents/ProjectTemplate.cs",
            "Нове читання CurrentTemplateVersionId (чинна версія пари) поза переліком. Версію ПЕРІОДУ дає "
            + "DocumentPeriodVersion.GetAsync / IProjectVersionTimeline.VersionOfAsync(проєкт, шаблон, період), у запиті — "
            + "EcrDbContext.TemplateVersionOf; справді чинну версію — додай файл у CurrentPairVersionReads з причиною:");

    [Fact]
    [Trait("Requirement", "B2")]
    public void Версію_документа_без_періоду_GetTemplateVersionIdAsync_читають_лише_перелічені_файли()
        => AssertPeriodless(
            PeriodlessDocumentVersion(),
            PeriodlessDocumentVersionReads,
            _ => false,
            "Нове читання версії документа без періоду (IDocumentStore.GetTemplateVersionIdAsync). Де період відомий — "
            + "DocumentPeriodVersion.GetAsync(documents, documentId, periodKey, ct); шапка у версії періоду — "
            + "IDocumentHeaderStore.GetValuesForVersionAsync; склад і стани — PeriodSheetScope. Без періоду за змістом — додай "
            + "файл у PeriodlessDocumentVersionReads з причиною:");

    [Fact]
    [Trait("Requirement", "B2")]
    public void Старий_підпис_маршрутизатора_GetDocumentAsync_без_періоду_лише_в_перелічених_файлах()
        => AssertPeriodless(
            PeriodlessRouterDocument(),
            PeriodlessRouterDocumentReads,
            _ => false,
            "Новий виклик IMonthColumnRouter.GetDocumentAsync(documentId, ct) (версія ЧИННА) поза переліком. Де період відомий — "
            + "GetDocumentAsync(documentId, period, ct) (версія ПЕРІОДУ, B2 L4); без періоду — лише записувач, з причиною в "
            + "PeriodlessRouterDocumentReads:");

    [Fact]
    [Trait("Requirement", "B2")]
    public void MonthRoutingDocument_створює_лише_маршрутизатор()
        => AssertPeriodless(
            RoutingDocumentCreation(),
            RoutingDocumentCreations,
            _ => false,
            "MonthRoutingDocument створюється поза MonthColumnRouter: версію документа для маршрутизації дає лише "
            + "IMonthColumnRouter.GetDocumentAsync(documentId, period, ct) / ResolveInstancesAsync (версія періоду):");

    [Theory]
    [Trait("Requirement", "B2")]
    [InlineData("current", "var v = pt.CurrentTemplateVersionId;", 1)]
    [InlineData("current", "SELECT pt.CurrentTemplateVersionId FROM doc.ProjectTemplate pt -- pt.CurrentTemplateVersionId", 1)]
    [InlineData("current", "/// <c>ProjectTemplate.CurrentTemplateVersionId</c>\nint CurrentTemplateVersionId,", 0)]
    [InlineData("current", "/* x.CurrentTemplateVersionId */ var y = 1;", 0)]
    [InlineData("period", "var v = await documents.GetTemplateVersionIdAsync(documentId, ct);", 1)]
    [InlineData("period", "var v = await documents.GetTemplateVersionIdForPeriodAsync(documentId, p, ct);", 0)]
    [InlineData("period", "// documents.GetTemplateVersionIdAsync(documentId, ct)\nvar y = 1;", 0)]
    [InlineData("router", "var d = await router.GetDocumentAsync(documentId, ct);", 1)]
    [InlineData("router", "var d = await monthRouter.GetDocumentAsync(context.Instance.DocumentId, ct);", 1)]
    [InlineData("router", "var d = await router.GetDocumentAsync(documentId, period, ct);", 0)]
    [InlineData("router", "var d = await router.GetDocumentAsync(documentId, new PeriodKey(p), ct);", 0)]
    [InlineData("router", "public Task<MonthRoutingDocument?> GetDocumentAsync(long documentId, CancellationToken ct);", 0)]
    [InlineData("router", "/// <see cref=\"GetDocumentAsync(long, CancellationToken)\"/>", 0)]
    [InlineData("routingDocument", "var d = new MonthRoutingDocument(1, 2, 3);", 1)]
    [InlineData("routingDocument", "MonthRoutingDocument document = found;", 0)]
    public void Сканер_читань_без_періоду_бачить_код_і_не_бачить_коментарів(string rule, string text, int expected)
        => Assert.Equal(expected, PeriodlessHits(RuleOf(rule), text).Count);

    private static Regex RuleOf(string rule) => rule switch
    {
        "current" => CurrentPairVersion(),
        "period" => PeriodlessDocumentVersion(),
        "router" => PeriodlessRouterDocument(),
        "routingDocument" => RoutingDocumentCreation(),
        _ => throw new ArgumentOutOfRangeException(nameof(rule), rule, "Невідоме правило."),
    };

    private static void AssertPeriodless(
        Regex pattern, Dictionary<string, (int Max, string Reason)> allowed, Func<string, bool> skip, string hint)
    {
        Assert.DoesNotContain(allowed, a => string.IsNullOrWhiteSpace(a.Value.Reason));

        var found = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var file in SourceTree.Production())
        {
            if (skip(file.Path))
            {
                continue;
            }

            var hits = PeriodlessHits(pattern, file.Text);
            if (hits.Count > 0)
            {
                found[file.Path] = hits;
            }
        }

        var unlisted = found.Where(f => !allowed.ContainsKey(f.Key))
            .Select(f => $"{f.Key}: рядки {string.Join(",", f.Value)}").ToList();
        Assert.True(unlisted.Count == 0, hint + "\n  " + string.Join("\n  ", unlisted));

        var grown = found.Where(f => allowed.TryGetValue(f.Key, out var a) && f.Value.Count > a.Max)
            .Select(f => $"{f.Key}: {f.Value.Count} > {allowed[f.Key].Max} (рядки {string.Join(",", f.Value)})").ToList();
        Assert.True(grown.Count == 0, "Лічильник читань зріс (храповик лише вниз):\n  " + string.Join("\n  ", grown) + "\n" + hint);

        var stale = allowed.Where(a => (found.GetValueOrDefault(a.Key)?.Count ?? 0) < a.Value.Max)
            .Select(a => $"{a.Key}: дозволено {a.Value.Max}, є {found.GetValueOrDefault(a.Key)?.Count ?? 0}").ToList();
        Assert.True(stale.Count == 0, "Читань поменшало - зменш Max/прибери запис (храповик):\n  " + string.Join("\n  ", stale));
    }

    /// <summary>Номери рядків збігів <paramref name="pattern"/> у тексті без коментарів (//, /* */, SQL --).</summary>
    internal static List<int> PeriodlessHits(Regex pattern, string text)
    {
        // Коментарі - пробілами тієї ж довжини, переноси рядків зберігаються: номери рядків лишаються точними.
        var clean = PeriodlessComment().Replace(text, m => new string(m.Value.Select(c => c == '\n' ? '\n' : ' ').ToArray()));
        return [.. pattern.Matches(clean).Select(m => 1 + clean.AsSpan(0, m.Index).Count('\n'))];
    }

    [GeneratedRegex(@"\.CurrentTemplateVersionId\b")]
    private static partial Regex CurrentPairVersion();

    [GeneratedRegex(@"\bGetTemplateVersionIdAsync\s*\(")]
    private static partial Regex PeriodlessDocumentVersion();

    // Рівно два прості аргументи (`documentId, ct`): виклик із періодом має третій, оголошення — тип перед іменем.
    [GeneratedRegex(@"\bGetDocumentAsync\s*\(\s*[\w.]+\s*,\s*\w+\s*\)")]
    private static partial Regex PeriodlessRouterDocument();

    [GeneratedRegex(@"\bnew\s+MonthRoutingDocument\s*\(")]
    private static partial Regex RoutingDocumentCreation();

    // Той самий вирізувач, що в ProjectTemplateVersionB74GuardTests: `//` не після `:` / лапок / слова, `/* */`, `--` з
    // пробілом або кінцем рядка (не `i--`).
    [GeneratedRegex(@"(?<![:""'\w/])//[^\r\n]*|/\*[\s\S]*?\*/|(?<![\w)\]'""\-])--(?=[ \t\r\n]|$)[^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex PeriodlessComment();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Немає Ecr.sln.");
    }
}
