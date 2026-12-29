using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// Робочий процес із гранулярністю **аркуш × період** (D-38) і правилом
/// «поданий документ не редагується» (D-67).
/// </summary>
public sealed class SubmitApproveTests
{
    private const long Document = 700;
    private const int Water = 20;
    private const int Waste = 21;
    private const int Period = 202601;

    /// <summary>Єдиний екземпляр таблиці документа за цей період.</summary>
    private const long TableInstance = 500;
    private static readonly DateTime Now = new(2026, 2, 5, 10, 0, 0, DateTimeKind.Utc);

    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly IWorkflowStore _workflow = Substitute.For<IWorkflowStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly Dictionary<int, ApprovalState> _sheets = [];
    private readonly List<SubmissionSnapshotRecord> _snapshots = [];

    public SubmitApproveTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);

        // ⛔ Той самий клас дефекту, що Q-243/Q-244, тільки в ТЕСТІ:
        // `ReopenDocumentHandler` тепер виконує блокування періоду, перевірку
        // стану й запис одним замиканням через
        // `IUnitOfWork.ExecuteInTransactionAsync` (аудит 2026-09-16, §6.1).
        // Без цього налаштування NSubstitute повертає typed-default
        // (`Task.CompletedTask`) і НІКОЛИ не викликає передане замикання —
        // тести Reopen мовчки перестали б щось доводити. Тут — виклик
        // замикання НАПРАВДУ, тим самим `ct`, що йому передали.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        _sheets[Water] = new ApprovalState(Document, Water, Period);
        _sheets[Waste] = new ApprovalState(Document, Waste, Period);

        _workflow.GetOrCreateAsync(Document, Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                 .Returns(call => _sheets[call.ArgAt<int>(1)]);
        _workflow.SaveSnapshotAsync(Arg.Any<SubmissionSnapshotRecord>(), Arg.Any<CancellationToken>())
                 .Returns(call =>
                 {
                     _snapshots.Add(call.Arg<SubmissionSnapshotRecord>());
                     return (long)_snapshots.Count;
                 });
        _workflow.LockPeriodAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                 .Returns(OpenPeriod());

        // ⚠ Дозвіл за замовчуванням: предмет більшості тестів цього класу —
        // ПОДАННЯ й ПОГОДЖЕННЯ, а не склад документа. Тест на відсутній
        // аркуш підставляє `false` сам, окремо (`S-17`).
        _documents.HasSheetAsync(Document, Arg.Any<int>(), Arg.Any<CancellationToken>())
                  .Returns(true);

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(Profile());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        _access.CanSubmitAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Allow());
        _access.CanApproveAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Allow());
        _access.CanReopenAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Allow());

        _rows.GetOrphanFlagsAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<long, bool>());

        // ⚠ За замовчуванням — жодного прогону розрахунку взагалі
        // (`CalculatedAt = null`), тобто `IsStale = false`: більшість тестів
        // цього файлу не про методології, і застосовувати їм застарілість
        // навмисно не потрібно. Тест на застарілість підставляє інше значення
        // сам (`WithStaleMethodologyResults`).
        _methodologies.GetCalculationFreshnessAsync(Document, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
             .Returns(new CalculationFreshness(null, null));

        // ⚠ Звуження застарілості до аркуша з прив'язкою (наступний крок над
        // F-05): перевірка `IsStale` в `SubmitSheetHandler` тепер узагалі не
        // йде, якщо жодна таблиця аркуша не прив'язана до методології. За
        // замовчуванням тут — прив'язка Є (будь-яка таблиця), щоб наявні
        // тести на застарілість нижче лишались чинними без змін. Тест на
        // аркуш БЕЗ прив'язки підставляє порожній список сам.
        _methodologies.GetMethodologyIdsBoundToTableAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns(new List<int> { 1 });
        _methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<int> { 1 });

        // ⚠ Екземпляри таблиць і знімок структури: подання кличе валідацію
        // (`ФВ-5.4`, `W8`), а вона питає обидва. Порожній набір правил тут
        // навмисний — предмет цих тестів робочий процес, а не валідація;
        // тест про блокування підставляє правило сам.
        _rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns([new TableInstanceRef(TableInstance, Document, TableDefId: 3, TemplateVersionId: TemplateVersion, PeriodKey: Period)]);
        _rows.GetRowIdsAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, long> { ["7001001"] = 1001L });
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>()).Returns(Snapshot());

        // ⚠ S6: тіло відмови подання фільтрується межами читання того, хто
        // подає. За замовчуванням він бачить усе — у тій структурі, яку тест
        // підставив у `_metadata` сам (читається ліниво, у момент виклику).
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(async _ => ReadScopes.Everything(
                await _metadata.GetAsync(TemplateVersion, CancellationToken.None)));

        // ⚠ Ключ — `TableInstanceId` (500), а не `DocumentId`: саме так
        // адресується зріз (`ICellStore.ReadSliceAsync`). Доти обробник
        // передавав сюди `documentId`, і фікстура повторювала ту саму
        // помилку — тобто перевіряла зріз, набраний із неіснуючого
        // екземпляра таблиці.
        _cells.ReadSliceAsync(TableInstance, Arg.Any<CancellationToken>())
              .Returns(new List<CellRecord>
              {
                  new(new CellAddress(new PeriodKey(Period), 1001, 11), 3,
                      new CellValueData { ValueNumeric = 12500m }),
              });

        // ⚠ P3: подання читає зріз і рядки ПАКЕТНО (`ReadSlicesAsync`,
        // `GetRowIdsBatchAsync`). Пакетні виклики делегують до поштучних
        // підстановок вище — тести нижче й далі підставляють зріз поштучно.
        // O3c: лише з ключем партиції періоду подання — з іншим зріз порожній.
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), new PeriodKey(Period), Arg.Any<CancellationToken>())
              .Returns(call =>
              {
                  var result = new Dictionary<long, IReadOnlyList<CellRecord>>();
                  foreach (var id in call.Arg<IReadOnlyList<long>>())
                  {
                      result[id] = _cells.ReadSliceAsync(id, CancellationToken.None).GetAwaiter().GetResult();
                  }

                  return (IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>)result;
              });
        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(call =>
             {
                 var result = new Dictionary<long, IReadOnlyDictionary<string, long>>();
                 foreach (var id in call.Arg<IReadOnlyList<long>>())
                 {
                     result[id] = _rows.GetRowIdsAsync(id, call.Arg<PeriodKey>(), CancellationToken.None)
                                       .GetAwaiter().GetResult();
                 }

                 return (IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>)result;
             });
    }

    /// <summary>Версія шаблону, за якою живе документ цих тестів.</summary>
    private const int TemplateVersion = 2;

    /// <summary>Таблиця аркуша <c>Waste</c> (лише в <c>Snapshot(withWasteSheet: true)</c>).</summary>
    private const int WasteTable = 4;

    /// <summary>Третій аркуш (лише в <c>Snapshot(withAirSheet: true)</c>).</summary>
    private const int Air = 22;

    /// <summary>Таблиця аркуша <c>Air</c>.</summary>
    private const int AirTable = 5;

    /// <summary>Формула таблиці Water (3), що читає таблицю Waste (4).</summary>
    private const int WaterFormula = 90;

    /// <summary>Формула таблиці Waste (4), що читає таблицю Air (5).</summary>
    private const int WasteFormula = 91;

    /// <summary>Формула шаблону з заданим ідентифікатором.</summary>
    private static Ecr.Domain.Entities.Configuration.FormulaDef Formula(int id, int tableDefId, string expression)
    {
        var formula = new Ecr.Domain.Entities.Configuration.FormulaDef(
            tableDefId, FormulaScope.Column, expression, ExpressionDialect.Template);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(formula, id);
        return formula;
    }

    /// <summary>Ребро графа: формула читає колонку таблиці (динамічний діапазон — без рядка).</summary>
    private static Ecr.Domain.Entities.Configuration.FormulaDependency Reads(int formulaId, int tableDefId)
        => Ecr.Domain.Entities.Configuration.FormulaDependency.ForFormula(
            formulaId, dependsOnKind: 0, tableDefId, rowKey: null, columnDefId: 11,
            filterJson: null, periodOffset: null, sortOrder: 0);

    /// <summary>
    /// Знімок структури: аркуш <c>Water</c> з однією таблицею й колонкою.
    /// </summary>
    /// <param name="rule">Правило валідації таблиці; <c>null</c> — без правил.</param>
    /// <param name="requiredColumn">
    /// Колонка <c>Volume</c> обов'язкова (<c>ColumnDef.IsRequired</c>) — предмет
    /// перевірки «рядок, чиєї обов'язкової клітинки НІКОЛИ не торкались».
    /// </param>
    /// <param name="withWasteSheet">
    /// Додати аркуш <c>Waste</c> із таблицею <c>WasteTable</c> — для тестів
    /// звуження застарілості методологій до таблиць аркуша (F-05).
    /// </param>
    /// <param name="waterFormulaReadsWaste">
    /// Таблиця Water отримує формулу <c>WaterFormula</c> (ребра — у графі <c>_versions</c>).
    /// </param>
    /// <param name="withAirSheet">
    /// Третій аркуш <c>Air</c> і формула <c>WasteFormula</c> у таблиці Waste
    /// (разом із <paramref name="withWasteSheet"/>).
    /// </param>
    /// <param name="permitRegistryDefId">
    /// Додати Lookup-колонку <c>Permit</c> на цей довідник — для <c>REGFIELD</c> у правилі (D16-04).
    /// </param>
    private static Ecr.Domain.Entities.Configuration.TemplateVersionSnapshot Snapshot(
        Ecr.Domain.Entities.Configuration.ValidationRule? rule = null, bool requiredColumn = false,
        bool withWasteSheet = false, bool waterFormulaReadsWaste = false, bool withAirSheet = false,
        int? permitRegistryDefId = null)
    {
        var column = new Ecr.Domain.Entities.Configuration.ColumnDef(
            tableDefId: 3, EcrCode.Create("Volume"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Volume" }), 1, CellDataType.Decimal);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(column, 11);
        if (requiredColumn)
        {
            column.SetRequired(true);
        }

        var sheet = new Ecr.Domain.Entities.Configuration.SheetDef(
            TemplateVersion, EcrCode.Create("WATER"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Water" }), 1);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(sheet, Water);

        var table = new Ecr.Domain.Entities.Configuration.TableDef(
            sheetDefId: Water, EcrCode.Create("MAIN"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Main" }), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(table, 3);

        table.AddColumn(column);

        // Lookup-колонка `Permit` (id 12) на довідник — для REGFIELD у правилі (D16-04).
        if (permitRegistryDefId is { } registryDefId)
        {
            var permit = new Ecr.Domain.Entities.Configuration.ColumnDef(
                tableDefId: 3, EcrCode.Create("Permit"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Permit" }), 2, CellDataType.Lookup);
            typeof(Entity<int>).GetProperty("Id")!.SetValue(permit, PermitColumn);
            permit.SetLookup(registryDefId);
            table.AddColumn(permit);
        }

        if (rule is not null)
        {
            table.AddValidationRule(rule);
        }

        sheet.AddTable(table);

        // ⚠ Другий аркуш (Waste, таблиця WasteTable) — лише на запит: предмет
        // тестів звуження застарілості до таблиць аркуша (F-05). Решта тестів
        // живе з одним аркушем, як і раніше.
        List<Ecr.Domain.Entities.Configuration.SheetDef> sheets = [sheet];
        if (withWasteSheet)
        {
            var waste = new Ecr.Domain.Entities.Configuration.SheetDef(
                TemplateVersion, EcrCode.Create("WASTE"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Waste" }), 2);
            typeof(Entity<int>).GetProperty("Id")!.SetValue(waste, Waste);

            var wasteTable = new Ecr.Domain.Entities.Configuration.TableDef(
                sheetDefId: Waste, EcrCode.Create("WASTEMAIN"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Waste main" }), 1,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            typeof(Entity<int>).GetProperty("Id")!.SetValue(wasteTable, WasteTable);

            waste.AddTable(wasteTable);
            sheets.Add(waste);

            if (withAirSheet)
            {
                var air = new Ecr.Domain.Entities.Configuration.SheetDef(
                    TemplateVersion, EcrCode.Create("AIR"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Air" }), 3);
                typeof(Entity<int>).GetProperty("Id")!.SetValue(air, Air);

                var airTable = new Ecr.Domain.Entities.Configuration.TableDef(
                    sheetDefId: Air, EcrCode.Create("AIRMAIN"),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Air main" }), 1,
                    TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
                typeof(Entity<int>).GetProperty("Id")!.SetValue(airTable, AirTable);

                air.AddTable(airTable);
                sheets.Add(air);

                // Формула таблиці Waste, що читає таблицю аркуша Air.
                wasteTable.AddFormula(Formula(WasteFormula, WasteTable, "[AIR].[AIRMAIN].[Volume]"));
            }
        }

        // ⚠ Формула таблиці Water, що читає таблицю ІНШОГО аркуша (Waste) —
        // предмет крос-аркушевого замикання застарілості (F-05). Сам вираз
        // обробник не розбирає: ребра дає граф `cfg.FormulaDependency`
        // (`_versions`), вираз тут — лише для читабельності.
        if (waterFormulaReadsWaste)
        {
            table.AddFormula(Formula(WaterFormula, 3, "[WASTE].[WASTEMAIN].[Volume]"));
        }

        return new Ecr.Domain.Entities.Configuration.TemplateVersionSnapshot(
            TemplateVersion, PresentationRevision: 0, Sheets: sheets,
            ColumnsById: new Dictionary<int, Ecr.Domain.Entities.Configuration.ColumnDef> { [11] = column },
            RowsByKey: new Dictionary<(int, string), Ecr.Domain.Entities.Configuration.RowDef>());
    }

    private static AccessProfile Profile()
        => new AccessBuilder()
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Approve)
            .Permission(ReopenDocumentHandler.Permission)
            .Build();

    /// <summary>
    /// ✎ P-1201-OWNER-REOPEN: власник (режим власника) без <c>Document.Reopen</c> повертає ЗАТВЕРДЖЕНИЙ аркуш свого
    /// документа; чужий, Legacy, документ іншого проєкту, симуляція — відмова права.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутації <c>OwnsInOwnerModeAsync</c>: без <c>owner == profile.UserId</c> — червоний «чужий»; без
    /// <c>IsOwnerScoped(document.ProjectId)</c> — «проєкт Legacy»; без <c>!IsSimulation</c> — «симуляція».
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "P-1201-OWNER-REOPEN")]
    [InlineData(7, AccessBuilder.ProjectId, false, true)]
    [InlineData(99, AccessBuilder.ProjectId, false, false)]
    [InlineData(null, AccessBuilder.ProjectId, false, false)]
    [InlineData(7, AccessBuilder.ProjectId + 1, false, false)]
    [InlineData(7, AccessBuilder.ProjectId, true, false)]
    public async Task Затверджений_аркуш_без_права_повертає_лише_власник_у_режимі_власника(
        int? owner, int documentProject, bool simulation, bool allowed)
    {
        ArrangeOwner([owner], documentProject, simulation);
        ApproveSheet();

        if (allowed)
        {
            await Reopen().HandleAsync(Document, Water, Period, "Помилка", CancellationToken.None);
            Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
            return;
        }

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Reopen().HandleAsync(Document, Water, Period, "Помилка", CancellationToken.None));
        Assert.Equal("err.ECR-ACCS-0403.permission", denied.Details!["messageKey"]);
        Assert.Equal(DocumentStatus.Approved, _sheets[Water].Status);
    }

    /// <summary>Власність передали між рішенням і блокуванням: колишній власник аркуша не повертає.</summary>
    /// <remarks>⛔ Мутація: прибрати повторну перевірку власності в транзакції — червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "P-1201-OWNER-REOPEN")]
    public async Task Власність_звіряється_ще_раз_у_транзакції()
    {
        ArrangeOwner([7, 99], AccessBuilder.ProjectId, simulation: false);
        ApproveSheet();

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Reopen().HandleAsync(Document, Water, Period, "Помилка", CancellationToken.None));

        Assert.Equal("err.ECR-ACCS-0403.permission", denied.Details!["messageKey"]);
        Assert.Equal(DocumentStatus.Approved, _sheets[Water].Status);
    }

    private void ApproveSheet()
    {
        _sheets[Water].Submit(9, Now);
        _sheets[Water].Approve(9, Now);
    }

    /// <summary>Профіль без <c>Document.Reopen</c> (користувач 7) у проєкті режиму власника; власники — послідовні читання.</summary>
    private void ArrangeOwner(int?[] owners, int documentProject, bool simulation)
    {
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = 7, OwnerScopedProjects = new HashSet<int> { AccessBuilder.ProjectId } }
                .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Submit)
                .Build(simulation));
        var reads = owners
            .Select(o => new DocumentSummary(
                Document, documentProject, "DOC-OWN", DateTime.UnixEpoch, 1, new Dictionary<string, string>(), OwnerUserId: o))
            .ToArray();
        _documents.FindAsync(Document, Arg.Any<PeriodKeyFilter>(), Arg.Any<CancellationToken>())
            .Returns(reads[0], reads[1..]);
    }

    private static Period OpenPeriod(PeriodState state = PeriodState.Open)
    {
        var project = ProjectBuilder.Project();
        var periods = PeriodCalendar.Build(
            project, ProjectBuilder.Policy(), ProjectBuilder.Zone(), existing: []);

        if (state != PeriodState.Scheduled)
        {
            periods[0].TransitionTo(PeriodState.Open, Now);
        }

        if (state is PeriodState.Grace or PeriodState.Closed)
        {
            periods[0].TransitionTo(PeriodState.Grace, Now);
        }

        if (state == PeriodState.Closed)
        {
            periods[0].TransitionTo(PeriodState.Closed, Now);
        }

        return periods[0];
    }

    /// <summary>
    /// Черга сповіщень для перевірок робочого процесу.
    /// </summary>
    /// <remarks>
    /// ⚠ Підставна, але НЕ порожня: подання й затвердження зобов'язані класти
    /// подію в чергу тим самим комітом (`A7-31`), і перевірка цього має бути
    /// можливою тут, а не лише в базі.
    /// </remarks>
    private readonly INotificationOutbox _outbox = Substitute.For<INotificationOutbox>();

    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();

    /// <summary>Шапка документа — тести цього файлу її не читають.</summary>
    private readonly IDocumentHeaderStore _headers = CreateHeaderStore();

    private SubmitSheetHandler Submit(
        SheetWorkflowNotifier? notifier = null, Ecr.Application.Recalculation.ISubmitRecalculation? recalculation = null)
        => new(_cells, _rows, _workflow, _documents, _metadata, _access,
               new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
               _headers,
               _uow, _user, _clock, Substitute.For<ISheetEditGate>(),
               recalculation ?? NSubstitute.Substitute.For<Ecr.Application.Recalculation.ISubmitRecalculation>(),
               _methodologies,
               _versions,
               _registries,
               _audit,
               notifier);

    /// <summary>Довідник для <c>REGFIELD</c> у правилах (D16-04); за замовчуванням порожній.</summary>
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();

    /// <summary>
    /// Граф залежностей формул версії (<c>cfg.FormulaDependency</c>). За
    /// замовчуванням у знімку формул немає, тож обробник його й не питає.
    /// </summary>
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();

    private static IDocumentHeaderStore CreateHeaderStore()
    {
        var store = Substitute.For<IDocumentHeaderStore>();
        store.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        // ⚠ Порожня шапка за замовчуванням: більшість тестів цього файлу її не
        // читає, а SnapshotPayloadAsync (ФВ-9.4) кличе GetValuesAsync БЕЗУМОВНО
        // на кожне подання — без цього стабу NSubstitute повернув би `null`
        // замість словника, і `SnapshotPayloadAsync` падав би з NRE на
        // `.Where(...)` у кожному тесті цього файлу, не лише в тих, що про шапку.
        store.GetValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DocumentHeaderValueData>());

        // ✎ B2 L2: подання читає шапку у Id полів версії періоду — тести задають значення через `GetValuesAsync`
        // (одна версія), тож версійне читання повертає те саме.
        store.GetValuesForVersionAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => store.GetValuesAsync(call.ArgAt<long>(0), call.ArgAt<CancellationToken>(2)));
        return store;
    }

    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();

    private ApproveSheetHandler Approve() => new(_workflow, _access, _uow, _user, _clock, _audit, _documents);

    private ReopenDocumentHandler Reopen() => new(_workflow, _access, _uow, _user, _clock, _documents);

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-3.2")]
    public async Task Подання_аркуша_якого_немає_в_складі_документа_відхиляється()
    {
        // ⛔ Директива №09 §6.4, `S-17`: до цієї перевірки `POST …/submit` на
        // ДОВІЛЬНИЙ `sheetDefId` — навіть той, якого в документі ніколи не
        // було, — проходив кодом `204`. `IWorkflowStore.GetOrCreateAsync`
        // створює новий рядок стану для будь-якого ідентифікатора, а
        // `CanSubmitAsync` перевіряє права, не існування.
        const int unknownSheet = 999;
        _documents.HasSheetAsync(Document, unknownSheet, Arg.Any<CancellationToken>()).Returns(false);

        var error = await Assert.ThrowsAsync<NotFoundException>(
            () => Submit().HandleAsync(Document, unknownSheet, Period, CancellationToken.None));

        Assert.Equal("ECR-DOC-0404", error.ErrorCode);

        // Ані рядка стану, ані зрізу: відмова має спинити подання ДО того, як
        // з'явиться будь-який слід неіснуючого аркуша.
        await _workflow.DidNotReceive().GetOrCreateAsync(
            Arg.Any<long>(), unknownSheet, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Подання_НЕ_породжує_сповіщення()
    {
        // ⛔ `D-119`, рішення замовника: події черги — лише ЗБОЇ. Лист про
        // кожне подання це шум, а шум вимикають разом із корисними листами.
        //
        // ⚠ Тест лишається саме тому, що раніше тут стояла протилежна
        // перевірка: без нього постановку події легко повернути «як було».
        //
        // ✎ D-451 (рішення людини 24.10): лист «Аркуш подано» є, але ВИМКНЕНИЙ —
        // без правила матриці (стан будь-якої інсталяції після оновлення: сід
        // правил не створює) черга не отримує нічого. Повідомлювач тут
        // справжній, з тією самою чергою, — інакше тест мовчки перевіряв би
        // обробник без пошти.
        var rules = Substitute.For<INotificationDispatchStore>();
        rules.GetPlanAsync(Arg.Any<CancellationToken>())
            .Returns(new NotificationDispatchPlan("empty", [], []));
        var notifier = new SheetWorkflowNotifier(
            rules, Substitute.For<ISheetWorkflowMailStore>(), _access, _documents,
            Substitute.For<IUiStringCatalog>(), _outbox, _uow);

        await Submit(notifier).HandleAsync(Document, Water, Period, CancellationToken.None);

        // ⛔ Мутація: `SheetWorkflowNotifier.IsEnabledAsync` → `true` — рядок черги з'являється, падає.

        await _outbox.DidNotReceive().EnqueueAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // ──────────────────────────── Погодження ──────────────────────────
    // D-440 (BRIEF-1021 П.4): правило чотирьох очей (F-25, D-278) скасоване
    // безумовно — та сама людина подає й погоджує, якщо роль і грант дають
    // обидві дії. Межу тримає лише рішення доступу (`CanApproveAsync`).

    /// <summary>
    /// ⛔ Мутація: повернути заборону самопогодження в <c>ApproveSheetHandler</c> — тест червоний
    /// (403 замість <c>Approved</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-440")]
    public async Task D440_той_самий_користувач_подає_і_погоджує_аркуш()
    {
        // Той самий користувач (`_user.UserId` == 9) подає аркуш і сам його затверджує.
        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);
        Assert.Equal(9, _sheets[Water].SubmittedByUserId);

        await Approve().HandleAsync(Document, Water, Period, approved: true, reason: null, CancellationToken.None);

        Assert.Equal(DocumentStatus.Approved, _sheets[Water].Status);
        Assert.Equal(9, _sheets[Water].ApprovedByUserId);
    }

    /// <summary>
    /// UI-тест 20.11: відмова ЗАТВЕРДЖЕННЯ через відсутній грант називала «право редагувати цю комірку».
    /// Грант-причини → <c>deny.approve.NoRight</c>; інша причина лишає загальний <c>deny.&lt;Reason&gt;</c>.
    /// ⛔ Мутація: повернути <c>$"deny.{reason}"</c> для всіх — перші два рядки червоніють.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [InlineData(EditDenyReason.NoGrant, "deny.approve.NoRight")]
    [InlineData(EditDenyReason.InsufficientGrantLevel, "deny.approve.NoRight")]
    [InlineData(EditDenyReason.BusinessRule, "deny.BusinessRule")]
    public async Task Відмова_затвердження_через_грант_має_текст_дії_а_не_правки_комірки(EditDenyReason reason, string expectedKey)
    {
        _sheets[Water].Submit(userId: 9, Now);
        _access.CanApproveAsync(Arg.Any<AccessProfile>(), Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Deny(reason));

        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Approve().HandleAsync(Document, Water, Period, approved: true, reason: null, CancellationToken.None));

        Assert.Equal("err.ECR-ACCS-0403.approveDenied", error.Details!["messageKey"]);
        Assert.Equal(expectedKey, error.Details["reasonKey"]);
        Assert.Equal(reason.ToString(), error.Details["reason"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-440")]
    public async Task D440_автор_подання_без_права_погодження_як_і_раніше_отримує_відмову()
    {
        // Без ролі відмова лишається: рішення доступу (роль кроку, грант Approve) не змінилось.
        _sheets[Water].Submit(userId: 9, Now);
        _access.CanApproveAsync(Arg.Any<AccessProfile>(), Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Deny(EditDenyReason.InsufficientGrantLevel, "рівень гранту"));

        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Approve().HandleAsync(Document, Water, Period, approved: true, reason: null, CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", error.ErrorCode);
        Assert.Equal("err.ECR-ACCS-0403.approveDenied", error.Details!["messageKey"]);
        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ C-1 (D-475; PO 12.11, дослівно: «якщо є помилки то затвердити теж не можна»): помилка формули аркуша блокує
    /// й ЗАТВЕРДЖЕННЯ — 422 <c>ECR-SUB-4221</c> з <c>FORMULA-ERROR</c>, аркуш лишається <c>Submitted</c>. Без перевірки
    /// на шляху затвердження аркуш ставав <c>Approved</c>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Помилка_формули_блокує_затвердження()
    {
        _sheets[Water].Submit(userId: 999, Now);
        var recalculation = Substitute.For<Ecr.Application.Recalculation.ISubmitRecalculation>();
        recalculation
            .RecalculateSheetForSubmitAsync(Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>(), Arg.Any<long?>())
            .Returns([
                new Ecr.Application.Recalculation.FormulaErrorCell(
                    3, null, "7001001", 11, "Error", "#DIV/0", null, null, null, null),
            ]);
        var refresh = new ApprovalSnapshotRefresh(
            Substitute.For<ISheetEditGate>(), _cells, _rows, _documents, _metadata, _headers, _workflow, recalculation);
        var handler = new ApproveSheetHandler(_workflow, _access, _uow, _user, _clock, _audit, _documents, refresh);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => handler.HandleAsync(Document, Water, Period, approved: true, reason: null, CancellationToken.None));

        Assert.Equal("ECR-SUB-4221", error.ErrorCode);
        Assert.Equal(ApproveSheetHandler.FormulaErrorsMessageKey, error.Details!["messageKey"]);
        Assert.Contains("FORMULA-ERROR", System.Text.Json.JsonSerializer.Serialize(error.Details), StringComparison.Ordinal);
        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
    }

    /// <summary>NEW3: the only findings stand in a table the approver may not see: the refusal speaks of the approval and tells nothing of them.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "NEW3")]
    public async Task Hidden_findings_refuse_the_approval_in_words_about_the_approval()
    {
        _sheets[Water].Submit(userId: 999, Now);
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(async _ => DocumentReadScope.For(
                new AccessBuilder()
                    .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Approve)
                    .Deny(ResourceKind.Table, 3)
                    .Build(),
                AccessBuilder.ProjectId,
                await _metadata.GetAsync(TemplateVersion, CancellationToken.None)));
        var recalculation = Substitute.For<Ecr.Application.Recalculation.ISubmitRecalculation>();
        recalculation
            .RecalculateSheetForSubmitAsync(Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>(), Arg.Any<long?>())
            .Returns([
                new Ecr.Application.Recalculation.FormulaErrorCell(
                    3, null, "7001001", 11, "Error", "#DIV/0", null, null, null, null),
            ]);
        var refresh = new ApprovalSnapshotRefresh(
            Substitute.For<ISheetEditGate>(), _cells, _rows, _documents, _metadata, _headers, _workflow, recalculation);
        var handler = new ApproveSheetHandler(_workflow, _access, _uow, _user, _clock, _audit, _documents, refresh);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => handler.HandleAsync(Document, Water, Period, approved: true, reason: null, CancellationToken.None));

        Assert.Equal("err.ECR-SUB-4221.hiddenIssuesApprove", error.Details!["messageKey"]);
        Assert.DoesNotContain("7001001", System.Text.Json.JsonSerializer.Serialize(error.Details), StringComparison.Ordinal);
        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
    }

    /// <summary>
    /// The approval goes in two steps and the document has moved since the submission: the first step asks for the new required column
    /// already. Its refusal keeps nothing, so the second one is never reached with the column empty.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData(1, 2)]
    [InlineData(2, null)]
    public async Task Every_step_of_an_approval_asks_for_a_required_column_added_after_the_submission(int step, int? next)
    {
        const int older = 1;
        _sheets[Water].Submit(userId: 999, Now);
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>()).Returns(Snapshot(requiredColumn: true));
        _cells.ReadSliceAsync(TableInstance, Arg.Any<CancellationToken>()).Returns(new List<CellRecord>());

        var before = new TemplateBuilder { TemplateVersionId = older, NextId = 900 };
        before.Column(before.Table(before.Sheet("WATER"), "MAIN"), "Other");
        _metadata.GetAsync(older, Arg.Any<CancellationToken>()).Returns(before.Build());
        _workflow.GetLatestSnapshotKeyAsync(default, default, default, default).ReturnsForAnyArgs(((long, string)?)null);
        _workflow.FindLatestSnapshotOfSheetCodeAsync(default, default!, default, default, default).ReturnsForAnyArgs((17L, older));
        _workflow.GetSnapshotPayloadAsync(17, Arg.Any<CancellationToken>()).Returns("[]");
        _access.CurrentApprovalStepAsync(Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new ApprovalStepView(StepId: step, Ordinal: step, RoleId: 42, NextStepId: next, TotalSteps: 2));
        var refresh = new ApprovalSnapshotRefresh(
            Substitute.For<ISheetEditGate>(), _cells, _rows, _documents, _metadata, _headers, _workflow,
            Substitute.For<Ecr.Application.Recalculation.ISubmitRecalculation>());

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => new ApproveSheetHandler(_workflow, _access, _uow, _user, _clock, _audit, _documents, refresh)
                .HandleAsync(Document, Water, Period, approved: true, reason: null, CancellationToken.None));

        Assert.Equal(ApproveSheetHandler.RequiredAddedMessageKey, error.Details!["messageKey"]);
        Assert.Equal((DocumentStatus.Submitted, (int?)null), (_sheets[Water].Status, _sheets[Water].ApprovedByUserId));
    }

    /// <summary>An approval ends the decisions to leave approved values that are others now; a rejection does not.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "fx-held-back-values")]
    public async Task Approval_ends_outdated_decisions_about_waiting_values(bool approved, int times)
    {
        _sheets[Water].Submit(userId: 999, Now);
        var waiting = Substitute.For<IWaitingValueStore>();

        await new ApproveSheetHandler(_workflow, _access, _uow, _user, _clock, _audit, _documents, waitingValues: waiting)
            .HandleAsync(Document, Water, Period, approved, reason: "test", CancellationToken.None);

        await waiting.Received(times).EndDecisionsAsync(Document, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-440")]
    public async Task Погодження_подання_іншого_користувача_дозволене()
    {
        _sheets[Water].Submit(userId: 999, Now);

        await Approve().HandleAsync(Document, Water, Period, approved: true, reason: null, CancellationToken.None);

        Assert.Equal(DocumentStatus.Approved, _sheets[Water].Status);
        Assert.Equal(9, _sheets[Water].ApprovedByUserId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-440")]
    public async Task Відхилення_власного_подання_дозволене()
    {
        _sheets[Water].Submit(userId: 9, Now);

        await Approve().HandleAsync(Document, Water, Period, approved: false, reason: "помилка у сумі", CancellationToken.None);

        Assert.Equal(DocumentStatus.Rejected, _sheets[Water].Status);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Подання_аркуша_за_період_не_зачіпає_інші_аркуші()
    {
        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        // 24 аркуші рідко готові одночасно, і чекати найповільніший не має
        // сенсу (D-38).
        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        Assert.Equal(DocumentStatus.Draft, _sheets[Waste].Status);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.19")]
    public async Task Подання_з_незакритими_помилками_валідації_відхиляється()
    {
        _access.CanSubmitAsync(Arg.Any<AccessProfile>(), Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Deny(EditDenyReason.BusinessRule, "Є незакриті помилки валідації."));

        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        // ⚠ При поданні блокує БУДЬ-ЯКИЙ Error будь-якого рівня (ФВ-5.19), на
        // відміну від запису, де блокує лише комірковий (D-90): подана форма
        // йде назовні цілком, і рядковий Error у ній — це неправильний звіт.
        Assert.Equal("ECR-ACCS-0403", error.ErrorCode);
        // T1-05: причина йде ключем каталогу, щоб користувач не бачив «BusinessRule».
        Assert.Equal("deny.BusinessRule", error.Details!["reasonKey"]);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// D-285: відмова ПОДАННЯ за рівнем має власний reasonKey (текст називає право
    /// Document.Submit); інша причина лишає загальний <c>deny.&lt;Reason&gt;</c>.
    /// ⛔ Мутація: повернути <c>$"deny.{decision.Reason}"</c> для всіх — перший рядок червоніє.
    /// </summary>
    [Theory]
    [InlineData(EditDenyReason.InsufficientGrantLevel, "deny.InsufficientGrantLevel.Submit")]
    [InlineData(EditDenyReason.PeriodNotOpenYet, "deny.PeriodNotOpenYet.Submit")] // D-441 (AN-128)
    [InlineData(EditDenyReason.NoGrant, "deny.submit.NoRight")] // PM-PASS-A-P3 п.7b
    [InlineData(EditDenyReason.BusinessRule, "deny.BusinessRule")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-285")]
    public async Task Відмова_у_поданні_несе_ключ_причини_подання(EditDenyReason reason, string expectedKey)
    {
        _access.CanSubmitAsync(Arg.Any<AccessProfile>(), Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Deny(reason, "x"));

        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal(expectedKey, error.Details!["reasonKey"]);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task T1_05_Відмова_у_погодженні_несе_ключ_причини()
    {
        _access.CanApproveAsync(Arg.Any<AccessProfile>(), Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Deny(EditDenyReason.InsufficientGrantLevel, "рівень гранту"));

        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Approve().HandleAsync(Document, Water, Period, approved: true, reason: null, CancellationToken.None));

        // UI-тест 20.11: грант-причини при затвердженні мають текст дії, а не загальний «рівень доступу».
        Assert.Equal("deny.approve.NoRight", error.Details!["reasonKey"]);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Подання_створює_іммутабельний_зріз_із_версіями_і_режимами()
    {
        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        var snapshot = Assert.Single(_snapshots);

        // Зріз фіксує не лише значення, а й режими, за якими їх рахували: без
        // них «перерахувати як тоді» неможливо, і поданий звіт стає незвіряним.
        Assert.Equal(Document, snapshot.DocumentId);
        Assert.Equal(Water, snapshot.SheetDefId);

        // ⛔ Версія шаблону — СПРАВЖНЯ. Тут стояв нуль, і сам тест його не
        // перевіряв: зріз, створений заради відповіді «за якою структурою це
        // подавали», не ніс структури взагалі (директива №09 `W8` п.5).
        Assert.Equal(TemplateVersion, snapshot.TemplateVersionId);

        // ⛔ `NumericMode`/`CalendarMode` — `null`, НЕ підставні `Legacy`/
        // `Actual` (Q-155, RESOLVED). Обробник не знає чинного режиму на
        // момент подання, і писати сюди правдоподібне число замість
        // порожнечі — фальсифікація факту: воно виглядало б як зафіксований
        // вибір, якого насправді ніхто не робив.
        Assert.Null(snapshot.NumericMode);
        Assert.Null(snapshot.CalendarMode);
        Assert.Equal(Now, snapshot.SubmittedAt);
        Assert.Contains("12500", snapshot.PayloadJson, StringComparison.Ordinal);
        Assert.Equal(64, snapshot.ContentHash.Length);
    }

    /// <summary>Одне поле шапки <c>AREA</c> (тип <c>String</c>) для тестів ФВ-9.4.</summary>
    private static Ecr.Domain.Entities.Configuration.HeaderFieldDef AreaHeaderField(int id)
    {
        var field = new Ecr.Domain.Entities.Configuration.HeaderFieldDef(
            TemplateVersion, EcrCode.Create("AREA"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Area" }), 1, CellDataType.String);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(field, id);
        return field;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Подання_копіює_значення_шапки_документа_в_зріз_як_окрему_секцію()
    {
        // ⛔ За аналізом старої системи (Excel/VBA, вкладка "Contract"): подання
        // будь-якої звітної таблиці ЗАНОВО читає й ВБУДОВУЄ шапку в збережений
        // запис — знімок на момент подання, не посилання. Якщо шапку пізніше
        // змінять, уже подані звіти мають зберігати те, що було правдою тоді.
        const int AreaFieldId = 55;
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns(Snapshot() with { HeaderFields = [AreaHeaderField(AreaFieldId)] });

        _headers.GetValuesAsync(Document, Arg.Any<CancellationToken>())
                .Returns(new Dictionary<int, DocumentHeaderValueData>
                {
                    [AreaFieldId] = new() { ValueString = "Дніпровський" },
                });

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        var snapshot = Assert.Single(_snapshots);
        var header = SubmissionPayload.ReadHeader(snapshot.PayloadJson);

        Assert.Equal(new SubmissionPayloadHeaderValue("Дніпровський", null), header["AREA"]);

        // Клітинки лишаються там же, де й завжди — секція header їх не заступає.
        var cells = SubmissionPayload.Read(snapshot.PayloadJson);
        Assert.Contains(cells, c => c.Value == "12500");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Подання_без_жодного_значення_шапки_дає_порожню_секцію_header_і_не_падає()
    {
        // Поле шапки в шаблоні Є, але його ніхто не заповнював — GetValuesAsync
        // не повертає запису взагалі (той самий контракт, що для клітинок,
        // R-B4: відсутній запис ≠ явна порожнеча, але тут різниця не потрібна).
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns(Snapshot() with { HeaderFields = [AreaHeaderField(55)] });

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        var snapshot = Assert.Single(_snapshots);
        Assert.Empty(SubmissionPayload.ReadHeader(snapshot.PayloadJson));

        // ⚠ Формат лишається як до ФВ-9.4 (голий масив) — ContentHash документів
        // без заповненої шапки не зрушується попри нову можливість.
        Assert.StartsWith("[", snapshot.PayloadJson, StringComparison.Ordinal);
    }

    /// <summary>Обов'язкове поле шапки з кодом <paramref name="code"/>.</summary>
    private static Ecr.Domain.Entities.Configuration.HeaderFieldDef RequiredHeaderField(int id, string code)
    {
        var field = new Ecr.Domain.Entities.Configuration.HeaderFieldDef(
            TemplateVersion, EcrCode.Create(code),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Label of " + code }), 1, CellDataType.String);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(field, id);
        field.SetRequired(true);
        return field;
    }

    /// <summary>
    /// D-PS (варіант A, DESIGN-permit-header «Прогалина 1»): <c>HeaderFieldDef.IsRequired</c> перевірявся лише
    /// при PATCH шапки. Поле, якого ніхто не торкався, запису не має — і подання проходило з порожньою
    /// обов'язковою шапкою. Відмова — <c>ECR-HDR-0422</c> з кодами порожніх полів, без жодних значень.
    /// </summary>
    /// <remarks>Мутація: прибрати перевірку в <c>SubmitSheetHandler</c> — усі «блокує»-тести червоніють.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.4")]
    public async Task Порожня_обов_язкова_шапка_блокує_подання_кодами_полів_без_значень(bool explicitEmpty)
    {
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns(Snapshot() with
                 {
                     HeaderFields = [RequiredHeaderField(55, "PERMIT"), AreaHeaderField(56)],
                 });
        var values = new Dictionary<int, DocumentHeaderValueData>
        {
            [56] = new() { ValueString = "СекретнеЗначення" },
        };
        if (explicitEmpty)
        {
            values[55] = DocumentHeaderValueData.Empty;
        }

        _headers.GetValuesAsync(Document, Arg.Any<CancellationToken>()).Returns(values);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("ECR-HDR-0422", error.ErrorCode);
        Assert.Equal("err.ECR-HDR-0422.requiredAtSubmit", error.Details!["messageKey"]);
        var body = System.Text.Json.JsonSerializer.Serialize(error.Details);
        Assert.Contains("PERMIT", body, StringComparison.Ordinal);
        Assert.DoesNotContain("AREA", body, StringComparison.Ordinal);
        Assert.DoesNotContain("СекретнеЗначення", body, StringComparison.Ordinal);

        // fx-names-in-validation: the sentence of the refusal has the label; the codes stay in the answer.
        var shown = UiStringResolver.Parameters(MessageNames.InLanguage(error.Details, "ru"));
        Assert.Equal("PERMIT", shown["headerFieldCodes"]);
        Assert.Equal("Label of PERMIT", MessageNames.ForSentence(shown)["headerFieldCodes"]);

        Assert.Empty(_snapshots);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.4")]
    public async Task Відмова_називає_усі_порожні_обов_язкові_поля_і_лише_їх()
    {
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns(Snapshot() with
                 {
                     HeaderFields = [RequiredHeaderField(55, "PERMIT"), RequiredHeaderField(56, "REGION"), RequiredHeaderField(57, "FILLED")],
                 });
        _headers.GetValuesAsync(Document, Arg.Any<CancellationToken>())
                .Returns(new Dictionary<int, DocumentHeaderValueData> { [57] = new() { ValueString = "x" } });

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        var body = System.Text.Json.JsonSerializer.Serialize(error.Details);
        Assert.Contains("PERMIT", body, StringComparison.Ordinal);
        Assert.Contains("REGION", body, StringComparison.Ordinal);
        Assert.DoesNotContain("FILLED", body, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.4")]
    public async Task Заповнена_обов_язкова_шапка_подання_не_блокує()
    {
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns(Snapshot() with { HeaderFields = [RequiredHeaderField(55, "PERMIT")] });
        _headers.GetValuesAsync(Document, Arg.Any<CancellationToken>())
                .Returns(new Dictionary<int, DocumentHeaderValueData> { [55] = new() { ValueString = "P-1" } });

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        Assert.Single(_snapshots);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.4")]
    public async Task Видалене_обов_язкове_поле_шапки_подання_не_блокує()
    {
        var deleted = RequiredHeaderField(55, "PERMIT");
        deleted.SoftDelete(userId: 1, Now);
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns(Snapshot() with { HeaderFields = [deleted] });

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        Assert.Single(_snapshots);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.4")]
    [Trait("Requirement", "ФВ-5.19")]
    public async Task Блокувальна_помилка_валідації_відхиляє_подання()
    {
        // Правило рівня РЯДКА: `[Volume] <= 100`, а в комірці 12500.
        WithRule("[Volume] <= 100");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        // ⛔ Це те, чого подання не робило зовсім: `ValidationEngine` був
        // упорснутий і не читаний, аркуш із блокувальними помилками подавався
        // кодом 204 і йшов далі по маршруту погодження як придатний
        // (директива №09 `W8` п.5, `S-28`).
        Assert.Equal("ECR-SUB-4221", error.ErrorCode);

        // ⚠ І НІЧОГО не сталося: ні зрізу, ні зміни стану. Подання, яке
        // відмовило, але встигло заморозити зріз, лишило б документ у стані,
        // якого не було ні до, ні після.
        Assert.Empty(_snapshots);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// S6 (ФВ-6.6): блокувальна помилка лише в таблиці під забороною того, хто
    /// подає, — відмова знеособлена: ключ <c>hiddenIssues</c>, без числа, без
    /// коду правила, тексту, рядка й колонки.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЙНИЙ ДОКАЗ: віддати в тілі <c>blocking</c> замість відфільтрованого
    /// (як до цього фіксу) — червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task Блокувальна_помилка_під_забороною_подавача_знеособлена_у_відмові()
    {
        WithRule("[Volume] <= 100");
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(async _ => DocumentReadScope.For(
                new AccessBuilder()
                    .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
                    .Deny(ResourceKind.Table, 3)
                    .Build(),
                AccessBuilder.ProjectId,
                await _metadata.GetAsync(TemplateVersion, CancellationToken.None)));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("ECR-SUB-4221", error.ErrorCode);
        Assert.Equal("err.ECR-SUB-4221.hiddenIssues", error.Details!["messageKey"]);
        Assert.False(error.Details.ContainsKey("messageCount"));

        var body = System.Text.Json.JsonSerializer.Serialize(error.Details);
        Assert.DoesNotContain("CAP", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Volume", body, StringComparison.Ordinal);
        Assert.DoesNotContain("7001001", body, StringComparison.Ordinal);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
    }

    /// <summary>
    /// ✎ C-1 (рішення PO 11.11 п. 5, D-475): комірка аркуша з помилкою формули (результат прогону під блокуванням
    /// подання) блокує подання тим самим шляхом, що PERMIT-SPLIT: <c>ECR-SUB-4221 validationBlocked</c> з
    /// <c>FORMULA-ERROR</c>; стан аркуша не змінюється. Без C-1c подання проходило.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Помилка_формули_блокує_подання()
    {
        var recalculation = Substitute.For<Ecr.Application.Recalculation.ISubmitRecalculation>();
        recalculation
            .RecalculateSheetForSubmitAsync(Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>(), Arg.Any<long?>())
            .Returns([
                new Ecr.Application.Recalculation.FormulaErrorCell(
                    3, null, "7001001", 11, "Error", "#DIV/0", null, null, null, null),
            ]);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit(recalculation: recalculation).HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("ECR-SUB-4221", error.ErrorCode);
        Assert.Equal("err.ECR-SUB-4221.validationBlocked", error.Details!["messageKey"]);
        var body = System.Text.Json.JsonSerializer.Serialize(error.Details);
        Assert.Contains("FORMULA-ERROR", body, StringComparison.Ordinal);
        Assert.Contains("#DIV/0", body, StringComparison.Ordinal);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task Блокувальна_помилка_без_заборони_у_відмові_названа_регресія()
    {
        WithRule("[Volume] <= 100");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("err.ECR-SUB-4221.validationBlocked", error.Details!["messageKey"]);
        Assert.Equal("1", error.Details["messageCount"]);
        Assert.Contains("CAP", System.Text.Json.JsonSerializer.Serialize(error.Details), StringComparison.Ordinal);
    }

    /// <summary>
    /// ФВ-5.19: «Info — інформативно». Порушене правило рівня <c>Info</c> не
    /// блокує подання і не вимагає підтвердження: без <c>acknowledgeWarnings</c>
    /// аркуш подається, зріз фіксується, запису про підтвердження в аудиті нема.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЙНИЙ ДОКАЗ: у <c>SubmitSheetHandler</c> віднести <c>Info</c> до
    /// попереджень (<c>m.Severity != ValidationSeverity.Error</c> замість
    /// <c>== ValidationSeverity.Warning</c>) або до блокувальних — червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.19")]
    public async Task Інформативне_повідомлення_валідації_не_блокує_і_не_потребує_підтвердження()
    {
        WithRule("[Volume] <= 100", ValidationSeverity.Info);

        await Submit().HandleAsync(Document, Water, Period, acknowledgeWarnings: false, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        Assert.Single(_snapshots);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.4")]
    [Trait("Requirement", "ФВ-5.19")]
    public async Task Попередження_валідації_із_підтвердженням_подання_не_блокує()
    {
        // ⚠ Блокує лише `Error`. Попередження — привід подивитися, а не
        // причина не подати звіт у строк (R-B3, D-90): після підтвердження
        // (ФВ-5.19) подання проходить.
        WithRule("[Volume] <= 100", ValidationSeverity.Warning);

        await Submit().HandleAsync(Document, Water, Period, acknowledgeWarnings: true, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
    }

    /// <summary>
    /// ФВ-5.19: попередження без підтвердження — відмова з переліком і без
    /// жодного сліду (ні зрізу, ні зміни стану, ні запису аудиту).
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЙНИЙ ДОКАЗ: прибрати умову <c>!acknowledgeWarnings</c> у
    /// <c>SubmitSheetHandler</c> (кидок при будь-якому Warning не відбувається) — червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.19")]
    public async Task Попередження_без_підтвердження_відхиляє_подання_з_переліком()
    {
        WithRule("[Volume] <= 100", ValidationSeverity.Warning);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("ECR-SUB-4221", error.ErrorCode);
        Assert.Equal("err.ECR-SUB-4221.warningsNeedConfirmation", error.Details!["messageKey"]);
        Assert.Equal("1", error.Details["messageCount"]);

        var body = System.Text.Json.JsonSerializer.Serialize(error.Details);
        Assert.Contains("CAP", body, StringComparison.Ordinal);

        Assert.Empty(_snapshots);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().WriteSecurityEventAsync(Arg.Any<SecurityEventRecord>(), Arg.Any<CancellationToken>());
    }

    /// <summary>ФВ-5.19: підтверджене попередження лягає в аудит тією самою транзакцією.</summary>
    /// <remarks>
    /// ⛔ МУТАЦІЙНИЙ ДОКАЗ: прибрати блок <c>audit.WriteSecurityEventAsync</c> у
    /// <c>SubmitCoreAsync</c> — червоніє.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.19")]
    public async Task Підтверджене_попередження_пишеться_в_аудит()
    {
        WithRule("[Volume] <= 100", ValidationSeverity.Warning);

        await Submit().HandleAsync(Document, Water, Period, acknowledgeWarnings: true, CancellationToken.None);

        var evt = Assert.Single(_audit.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteSecurityEventAsync))
            .Select(c => (SecurityEventRecord)c.GetArguments()[0]!));
        Assert.Equal(SubmitSheetHandler.WarningsAcknowledgedEventType, evt.EventType);
        Assert.Equal(9, evt.ChangedByUserId);
        Assert.Contains("\"CAP\"", evt.DetailsJson, StringComparison.Ordinal);
        Assert.Contains($"\"sheetDefId\":{Water}", evt.DetailsJson, StringComparison.Ordinal);
    }

    /// <summary>ФВ-5.19: без попереджень прапор нічого не змінює й в аудит нічого не пише.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.19")]
    public async Task Підтвердження_без_попереджень_подає_і_аудиту_не_пише()
    {
        await Submit().HandleAsync(Document, Water, Period, acknowledgeWarnings: true, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        await _audit.DidNotReceive().WriteSecurityEventAsync(Arg.Any<SecurityEventRecord>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ФВ-5.19: попередження в таблиці під забороною читання не вимагає підтвердження —
    /// подавач його не бачить (припущення: підтверджують лише видиме).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.19")]
    public async Task Приховане_попередження_підтвердження_не_вимагає()
    {
        WithRule("[Volume] <= 100", ValidationSeverity.Warning);
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(async _ => DocumentReadScope.For(
                new AccessBuilder()
                    .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
                    .Deny(ResourceKind.Table, 3)
                    .Build(),
                AccessBuilder.ProjectId,
                await _metadata.GetAsync(TemplateVersion, CancellationToken.None)));

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
    }

    /// <summary>Lookup-колонка <c>Permit</c> (лише в <c>Snapshot(permitRegistryDefId: …)</c>).</summary>
    private const int PermitColumn = 12;

    [Theory]
    [InlineData(0, true)]
    [InlineData(5, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.4")]
    [Trait("Finding", "D16-04")]
    public async Task REGFIELD_у_правилі_рядка_читає_довідник_і_блокує_подання(int limit, bool blocked)
    {
        // ⛔ D16-04. Правило `Error` рівня рядка: поле `Limit` запису, на який
        // показує Lookup-комірка `Permit`, має бути додатним. Доти контекст
        // правила не мав знімка довідника (`#REF`), а Lookup-значення `long`
        // ішло в `Text` (`#VALUE`) — правило деградувало у Warning
        // `ECR-VAL-RULE`, і подання з `Limit = 0` проходило.
        const int registryDefId = 900;
        const long entryId = 5001;

        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>()).Returns(
            Snapshot(
                new Ecr.Domain.Entities.Configuration.ValidationRule(
                    tableDefId: 3, EcrCode.Create("PERMIT"), ValidationSeverity.Error, scope: 1,
                    "REGFIELD([Permit], 'Limit') > 0",
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Permit limit is zero" })),
                permitRegistryDefId: registryDefId));

        _cells.ReadSliceAsync(TableInstance, Arg.Any<CancellationToken>())
              .Returns(new List<CellRecord>
              {
                  new(new CellAddress(new PeriodKey(Period), 1001, PermitColumn), 3,
                      new CellValueData { ValueRegistryEntryId = entryId }),
              });

        RegistryTestData.PermitLimit(_registries, registryDefId, entryId, limit);

        if (blocked)
        {
            var error = await Assert.ThrowsAsync<BusinessRuleException>(
                () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

            Assert.Equal("ECR-SUB-4221", error.ErrorCode);
            Assert.Equal("1", error.Details!["messageCount"]);
            Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
        }
        else
        {
            await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

            Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        }
    }

    // ───────────── D-285: подання з Write + право Document.Submit ─────────────
    // Рішення про доступ тут НЕ підставне: `CanSubmitAsync` викликає справжній
    // `EditRules.CanSubmit` над профілем «Write + Document.Submit», тож решта
    // шляху (валідація, попередження, самопогодження) перевіряється саме для
    // цієї пари, а не для гранта Approve з `Profile()`.

    private const string SubmitRight = "Document.Submit";

    private void AsWriterWithSubmitRight()
    {
        var writer = new AccessBuilder()
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Write)
            .Permission(SubmitRight)
            .Build();
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(writer);
        _access.CanSubmitAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(call => EditRules.CanSubmit(
                   call.Arg<AccessProfile>(), AccessBuilder.Cell(), hasBlockingErrors: false));
        _access.CanApproveAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(call => EditRules.CanApprove(
                   call.Arg<AccessProfile>(), AccessBuilder.Cell(sheet: DocumentStatus.Submitted)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-285")]
    public async Task Write_з_правом_Submit_подає_чисту_форму()
    {
        AsWriterWithSubmitRight();

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        Assert.Equal(9, _sheets[Water].SubmittedByUserId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-285")]
    public async Task Write_з_правом_Submit_із_блокувальною_помилкою_422_ECR_SUB_4221()
    {
        AsWriterWithSubmitRight();
        WithRule("[Volume] <= 100");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("ECR-SUB-4221", error.ErrorCode);
        Assert.Equal("err.ECR-SUB-4221.validationBlocked", error.Details!["messageKey"]);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-285")]
    public async Task Write_з_правом_Submit_попередження_без_підтвердження_422_із_підтвердженням_проходить()
    {
        AsWriterWithSubmitRight();
        WithRule("[Volume] <= 100", ValidationSeverity.Warning);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));
        Assert.Equal("err.ECR-SUB-4221.warningsNeedConfirmation", error.Details!["messageKey"]);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);

        await Submit().HandleAsync(Document, Water, Period, acknowledgeWarnings: true, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-285")]
    [Trait("Decision", "D-278")]
    public async Task Write_з_правом_Submit_власне_подання_не_погоджує_бо_рівень_нижче_Approve()
    {
        AsWriterWithSubmitRight();
        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        // Рівень Write: відмова за рівнем (Approve потрібен окремо від права подання).
        var error = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Approve().HandleAsync(Document, Water, Period, approved: true, reason: null, CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", error.ErrorCode);
        Assert.Equal("InsufficientGrantLevel", error.Details!["reason"]);
        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
    }

    /// <summary>Підставляє знімок структури з одним правилом валідації рядка.</summary>
    private void WithRule(string expression, ValidationSeverity severity = ValidationSeverity.Error)
        => _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>()).Returns(
            Snapshot(new Ecr.Domain.Entities.Configuration.ValidationRule(
                tableDefId: 3, EcrCode.Create("CAP"), severity, scope: 1, expression,
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Volume is over the cap" }))));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-05")]
    public async Task Подання_із_застарілими_результатами_методологій_відхиляється()
    {
        // ⛔ F-05 дає `IsStale` (входи документа змінилися ПІСЛЯ прогону, що
        // дав актуальні числа) — доти ЛИШЕ візуальну позначку в сітці й
        // експорті. Подання само методологічну застарілість не перевіряло
        // (`SubmitSheetHandler` не мав жодної згадки `IsStale`), тож аркуш із
        // застарілим прив'язаним числом методології подавався так само, як і
        // свіжий. Прогін формул аркуша (`ISubmitRecalculation`) цього не
        // закриває — інший механізм (D-69).
        var calculatedAt = Now.AddHours(-2);
        var inputsChangedAt = Now.AddHours(-1);
        _methodologies.GetCalculationFreshnessAsync(Document, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
             .Returns(new CalculationFreshness(calculatedAt, inputsChangedAt));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("ECR-SUB-4221", error.ErrorCode);
        Assert.Equal("err.ECR-SUB-4221.staleMethodologyResults", error.Details!["messageKey"]);
        Assert.Equal("2026-01", error.Details.GetValueOrDefault("month")); // The page of a year shows twelve months.

        // ⚠ Ні зрізу, ні зміни стану: відмова зупиняє подання ДО того, як
        // з'явиться будь-який слід — той самий інваріант, що й для орфанів і
        // блокувальної валідації вище.
        Assert.Empty(_snapshots);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-05")]
    public async Task Подання_з_актуальними_результатами_методологій_проходить()
    {
        // ⚠ Контрольний випадок до теста вище: прогін БУВ (`CalculatedAt` не
        // null — на відміну від дефолту фікстури, де методологій не рахували
        // взагалі), але входи після нього НЕ мінялися (`InputsChangedAt =
        // null`) — числа актуальні, і подання не має відмовляти.
        _methodologies.GetCalculationFreshnessAsync(Document, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
             .Returns(new CalculationFreshness(Now.AddHours(-2), null));

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        Assert.Single(_snapshots);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-05")]
    public async Task Подання_аркуша_без_привязки_методології_ігнорує_застарілість_чужого_аркуша()
    {
        // ⛔ Аркуш Water (таблиця 3) у цьому тесті НЕ має жодної методологічної
        // прив'язки — на відміну від дефолту фікстури (конструктор), де
        // `GetMethodologyIdsBoundToTableAsync` повертає непорожній список для
        // БУДЬ-якої таблиці. Це і є сценарій звуження: сусідній аркуш того
        // самого документа+періоду застарілий, а ЦЕЙ аркуш до жодної
        // методології взагалі не причетний — застарілість чужого не повинна
        // його блокувати.
        _methodologies.GetMethodologyIdsBoundToTableAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns(new List<int>());
        _methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
             .Returns(new List<int>());
        _methodologies.GetCalculationFreshnessAsync(Document, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
             .Returns(new CalculationFreshness(Now.AddHours(-2), Now.AddHours(-1))); // IsStale = true

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        Assert.Single(_snapshots);

        // ⚠ Мутаційний доказ, сильніший за «не заблокував»: запит на
        // свіжість геть НЕ пішов. Застарілість чужого прив'язаного результату
        // цього непричетного аркуша не стосується, тож і питати про неї
        // не потрібно (реалізація мусить пропускати виклик, а не лише
        // ігнорувати його результат).
        await _methodologies.DidNotReceive()
            .GetCalculationFreshnessAsync(Document, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Два аркуші з прив'язками одного документа+періоду: входи змінилися лише
    /// в таблиці аркуша <c>Waste</c>. Підставний порт відповідає так, як
    /// відповідає справжній (<c>MethodologyStore</c>): застаріло, якщо
    /// фільтра немає (<c>null</c> — увесь документ) або фільтр містить таблицю
    /// <c>Waste</c>.
    /// </summary>
    private void WithStaleOnlyInWasteTable()
    {
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns(Snapshot(withWasteSheet: true));
        _methodologies.GetCalculationFreshnessAsync(
                Document, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var tables = call.ArgAt<IReadOnlyCollection<int>?>(2);
                return tables is null || tables.Contains(WasteTable)
                    ? new CalculationFreshness(Now.AddHours(-2), Now.AddHours(-1))
                    : new CalculationFreshness(Now.AddHours(-2), null);
            });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-05")]
    public async Task Подання_аркуша_з_привязкою_ігнорує_застарілість_привязаної_таблиці_іншого_аркуша()
    {
        // ⛔ Залишок F-05: доти аркуш З прив'язкою блокувався застарілістю
        // ЧУЖОЇ прив'язаної таблиці того самого документа+періоду — порт
        // рахував свіжість на документ×період. Тепер обробник питає лише про
        // таблиці свого аркуша.
        WithStaleOnlyInWasteTable();

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        Assert.Single(_snapshots);
        await _methodologies.Received(1).GetCalculationFreshnessAsync(
            Document, Period,
            Arg.Is<IReadOnlyCollection<int>?>(t => t != null && t.Count == 1 && t.Contains(3)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-05")]
    public async Task Подання_аркуша_чия_привязана_таблиця_застаріла_відхиляється()
    {
        // Контрольний випадок до теста вище: той самий стан, але подають
        // САМЕ аркуш, чия таблиця застаріла, — звуження не має його пропустити.
        WithStaleOnlyInWasteTable();

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Waste, Period, CancellationToken.None));

        Assert.Equal("ECR-SUB-4221", error.ErrorCode);
        Assert.Equal("err.ECR-SUB-4221.staleMethodologyResults", error.Details!["messageKey"]);
        Assert.Empty(_snapshots);
        Assert.Equal(DocumentStatus.Draft, _sheets[Waste].Status);
    }

    /// <summary>
    /// Входи змінилися лише в таблиці <paramref name="staleTable"/>; порт
    /// відповідає як справжній стор: застаріло, якщо фільтра немає або він
    /// містить цю таблицю.
    /// </summary>
    private void WithStaleOnlyIn(
        int staleTable,
        Ecr.Domain.Entities.Configuration.TemplateVersionSnapshot snapshot,
        params Ecr.Domain.Entities.Configuration.FormulaDependency[] graph)
    {
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>()).Returns(snapshot);
        _versions.ListFormulaDependenciesAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns((IReadOnlyList<Ecr.Domain.Entities.Configuration.FormulaDependency>)graph);
        _methodologies.GetCalculationFreshnessAsync(
                Document, Period, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var tables = call.ArgAt<IReadOnlyCollection<int>?>(2);
                return tables is null || tables.Contains(staleTable)
                    ? new CalculationFreshness(Now.AddHours(-2), Now.AddHours(-1))
                    : new CalculationFreshness(Now.AddHours(-2), null);
            });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-05")]
    public async Task Подання_аркуша_чия_формула_читає_застарілу_таблицю_іншого_аркуша_відхиляється()
    {
        // ⛔ Пропущене блокування після звуження до таблиць аркуша (9159a8e7).
        // Таблиця Water (прив'язана) має формульну колонку, що читає таблицю
        // аркуша Waste. Правка в Waste пише `aud.CellChange` у ЧУЖУ таблицю
        // (відсіює фільтр таблиць), а каскад переписує похідну клітинку в
        // Water з `Origin = Recalculation` (відсіює фільтр походження). Обидва
        // фільтри правильні поодинці — а разом пропускали подання Water із
        // застарілим результатом методології.
        WithStaleOnlyIn(
            WasteTable,
            Snapshot(withWasteSheet: true, waterFormulaReadsWaste: true),
            Reads(WaterFormula, WasteTable));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("ECR-SUB-4221", error.ErrorCode);
        Assert.Equal("err.ECR-SUB-4221.staleMethodologyResults", error.Details!["messageKey"]);
        Assert.Empty(_snapshots);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);

        // Питали саме замикання {Water, Waste}, а не весь документ (null).
        await _methodologies.Received(1).GetCalculationFreshnessAsync(
            Document, Period,
            Arg.Is<IReadOnlyCollection<int>?>(t => t != null && t.Count == 2 && t.Contains(3) && t.Contains(WasteTable)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-05")]
    public async Task Замикання_залежностей_транзитивне_через_проміжний_аркуш()
    {
        // Water читає Waste, Waste читає Air; змінилося лише в Air. Правка в
        // Air каскадом переписує Waste, потім Water — усе `Recalculation`.
        WithStaleOnlyIn(
            AirTable,
            Snapshot(withWasteSheet: true, waterFormulaReadsWaste: true, withAirSheet: true),
            Reads(WaterFormula, WasteTable),
            Reads(WasteFormula, AirTable));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("err.ECR-SUB-4221.staleMethodologyResults", error.Details!["messageKey"]);
        await _methodologies.Received(1).GetCalculationFreshnessAsync(
            Document, Period,
            Arg.Is<IReadOnlyCollection<int>?>(t => t != null && t.Count == 3
                && t.Contains(3) && t.Contains(WasteTable) && t.Contains(AirTable)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-05")]
    public async Task Формула_що_читає_лише_свою_таблицю_не_тягне_чужий_аркуш_у_перевірку()
    {
        // Контроль до двох тестів вище: формула в Water є, але читає лише
        // власну таблицю — застарілість Waste аркуш Water і далі не блокує
        // (звуження 9159a8e7 не скасоване).
        WithStaleOnlyIn(
            WasteTable,
            Snapshot(withWasteSheet: true, waterFormulaReadsWaste: true),
            Reads(WaterFormula, 3));

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
        await _methodologies.Received(1).GetCalculationFreshnessAsync(
            Document, Period,
            Arg.Is<IReadOnlyCollection<int>?>(t => t != null && t.Count == 1 && t.Contains(3)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Finding", "F-05")]
    public async Task Формули_без_графа_залежностей_перевіряються_по_всьому_документу()
    {
        // ⚠ Версія, для якої граф `cfg.FormulaDependency` не наповнювали:
        // формули є, що вони читають — невідомо. Звужувати за мовчанням графа
        // означало б знову пропустити крос-аркушеве читання; перевірка йде
        // по всьому документу (null), як до 9159a8e7.
        WithStaleOnlyIn(WasteTable, Snapshot(withWasteSheet: true, waterFormulaReadsWaste: true));

        await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        await _methodologies.Received(1).GetCalculationFreshnessAsync(
            Document, Period, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-3.2")]
    public async Task Подання_рядка_чию_обовязкову_клітинку_ніколи_не_редагували_відхиляється()
    {
        // ⛔ Це саме та прогалина, яку `PatchCellsHandler` не закриває:
        // `ColumnDef.IsRequired` перевіряється ЛИШЕ в момент запису значення
        // через `PATCH /cells`. Рядок, чию обов'язкову клітинку взагалі не
        // торкались редагуванням, не лишає жодного запису `doc.CellValue`
        // (ФВ-3.8) — і тому не проходить НІ через `ColumnDef.ValidateValue`,
        // ні через жодну іншу перевірку. Подання — природна точка
        // «готовність», де ця гарантія має нарешті з'явитися.
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns(Snapshot(requiredColumn: true));

        // Зріз ПОРОЖНІЙ: рядок 7001001 існує (є в `GetRowIdsAsync`, підставленому
        // в конструкторі), але жодної клітинки за нього ніколи не записували.
        _cells.ReadSliceAsync(TableInstance, Arg.Any<CancellationToken>())
              .Returns(new List<CellRecord>());

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Submit().HandleAsync(Document, Water, Period, CancellationToken.None));

        Assert.Equal("ECR-SUB-4221", error.ErrorCode);
        Assert.Empty(_snapshots);
        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-3.2")]
    public async Task Подання_рядка_з_явно_заповненою_обовязковою_клітинкою_проходить()
    {
        // Контрольний випадок для попереднього теста: та сама обов'язкова
        // колонка, але значення справді записане — подання не має чіплятися
        // до заповнених рядків.
        _metadata.GetAsync(TemplateVersion, Arg.Any<CancellationToken>())
                 .Returns(Snapshot(requiredColumn: true));

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Поданий_аркуш_не_редагується_навіть_у_стані_Grace()
    {
        var profile = new AccessBuilder()
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage).Build();

        var decision = EditRules.CanEdit(
            profile, AccessBuilder.Cell(period: PeriodState.Grace, sheet: DocumentStatus.Submitted));

        // ⚠ Grace дає час на правки НЕПОДАНИХ документів, а не право змінити
        // подану форму (D-67). Плутанина тут означала б тиху зміну чисел після
        // того, як звіт пішов.
        Assert.False(decision.IsAllowed);
        Assert.Equal(EditDenyReason.DocumentSubmitted, decision.Reason);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.20a")]
    public async Task Reopen_документа_повертає_аркуш_у_Draft_із_обовязковою_причиною()
    {
        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        await Assert.ThrowsAsync<DomainException>(
            () => Reopen().HandleAsync(Document, Water, Period, "  ", CancellationToken.None));

        await Reopen().HandleAsync(Document, Water, Period, "помилка в рядку 7001003", CancellationToken.None);

        Assert.Equal(DocumentStatus.Draft, _sheets[Water].Status);
        Assert.Equal("помилка в рядку 7001003", _sheets[Water].ReopenReason);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.20a")]
    public async Task Reopen_документа_при_закритому_періоді_відхиляється_ECR_PRD_4223()
    {
        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);
        _workflow.LockPeriodAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                 .Returns(OpenPeriod(PeriodState.Closed));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Reopen().HandleAsync(Document, Water, Period, "причина", CancellationToken.None));

        // Спершу Reopen ПЕРІОДУ, потім аркуша (ФВ-5.20a): інакше правка пішла б
        // у період, який уже віддали назовні.
        Assert.Equal("ECR-PRD-4223", error.ErrorCode);
        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Reopen_без_рішення_прив_язаного_до_документа_відхиляється()
    {
        // ⛔ Q-173 (аудит фази 2, авторизація). Глобального права
        // `Document.Reopen` НЕДОСТАТНЬО: обробник мусить питати
        // `CanReopenAsync` так само, як `Submit`/`Approve` питають
        // `CanSubmitAsync`/`CanApproveAsync` — операція, що скасовує подання,
        // не має вимагати менше за саме подання.
        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        _access.CanReopenAsync(Arg.Any<AccessProfile>(), Document, Water, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Deny(EditDenyReason.NoGrant));

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(
            () => Reopen().HandleAsync(Document, Water, Period, "причина", CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", denied.ErrorCode);
        // PM-PASS-A-P3 п.7a: ключ каталогу для локалізації `detail`.
        // UI-тест 20.11: грант → текст дії («немає права повернути у роботу»), не «редагувати комірку».
        Assert.Equal("deny.reopen.NoRight", denied.Details!["reasonKey"]);

        // ⚠ Аркуш лишається Submitted — відмова стається ДО будь-якої зміни
        // стану, не після.
        Assert.Equal(DocumentStatus.Submitted, _sheets[Water].Status);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public void Після_Reopen_зміни_позначаються_як_пізні()
    {
        // Reopen переводить період у Grace, а Grace — це і є вікно пізніх
        // правок: сам факт, що документ відкрили після закриття, має лишитися
        // в аудиті кожної зміни, а не тільки в журналі відкриття.
        var period = OpenPeriod(PeriodState.Closed);
        period.Reopen(Now.AddDays(1), "уточнення", Now);

        Assert.Equal(PeriodState.Grace, period.State);
        Assert.True(period.IsLateEditWindow);
        Assert.True(period.AllowsEditing);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "ФВ-5.20a")]
    public async Task Старий_поданий_зріз_лишається_після_повторного_подання()
    {
        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);
        await Reopen().HandleAsync(Document, Water, Period, "правка", CancellationToken.None);

        _cells.ReadSliceAsync(TableInstance, Arg.Any<CancellationToken>())
              .Returns(new List<CellRecord>
              {
                  new(new CellAddress(new PeriodKey(Period), 1001, 11), 3,
                      new CellValueData { ValueNumeric = 999m }),
              });

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        // ⚠ Зрізи НАКОПИЧУЮТЬСЯ, а не перезаписуються: старий лишається
        // Submitted назавжди і не перераховується ніколи (ФВ-9.17). Інакше
        // після правки неможливо було б показати, що саме подавали раніше.
        Assert.Equal(2, _snapshots.Count);
        Assert.Contains("12500", _snapshots[0].PayloadJson, StringComparison.Ordinal);
        Assert.Contains("999", _snapshots[1].PayloadJson, StringComparison.Ordinal);
        Assert.NotEqual(_snapshots[0].ContentHash, _snapshots[1].ContentHash);
    }

    [Fact] [Trait("Requirement", "ФВ-5.7")]
    public async Task Зріз_подання_несе_дату_булеве_й_запис_довідника()
    {
        _cells.ReadSliceAsync(TableInstance, Arg.Any<CancellationToken>())
              .Returns(new List<CellRecord>
              {
                  new(new CellAddress(new PeriodKey(Period), 1001, 11), 3, new CellValueData { ValueDate = new DateTime(2026, 1, 15) }),
                  new(new CellAddress(new PeriodKey(Period), 1001, 12), 3, new CellValueData { ValueBool = true }),
                  new(new CellAddress(new PeriodKey(Period), 1001, 13), 3, new CellValueData { ValueRegistryEntryId = 777 }),
              });

        await Submit().HandleAsync(Document, Water, Period, CancellationToken.None);

        // Доти всі три лягали в зріз як `"value":null` — нерозрізненно з порожньою клітинкою.
        var cells = SubmissionPayload.Read(Assert.Single(_snapshots).PayloadJson);
        Assert.Equal(
            [("2026-01-15T00:00:00.0000000", "date"), ("true", "bool"), ("777", "ref")],
            cells.Select(c => (c.Value, c.Type)).ToArray());
    }
}
