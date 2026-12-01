using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>Пакетна зміна комірок — найгарячіший шлях запису.</summary>
public sealed partial class PatchCellsTests
{
    private const long TableInstance = 500;
    private const int Period = 202601;
    private const int VolumeColumnId = 11;
    private const int RegistryLinkColumnId = 12;
    private const int SiteLinkColumnId = 13;
    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();

    /// <summary>Сховище документів — через нього йде «дотик» документа (`H-23d`).</summary>
    private readonly IDocumentStore _documents = Substitute.For<IDocumentStore>();

    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();

    /// <summary>Шапка документа — тести цього файлу її не читають.</summary>
    private readonly IDocumentHeaderStore _headers = CreateHeaderStore();

    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();

    /// <summary>Читач журналу — джерело автора й часу чужої правки (`BE-06`).</summary>
    private readonly IAuditReader _auditReader = Substitute.For<IAuditReader>();
    private readonly IBackgroundJobScheduler _jobs = Substitute.For<IBackgroundJobScheduler>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();

    /// <summary>Блокування аркуша — `C3b` перевіряє, ЯКЕ з двох бере батч.</summary>
    private readonly ISheetEditGate _gate = Substitute.For<ISheetEditGate>();

    public PatchCellsTests()
    {
        var column = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Volume"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Volume" }), 1, CellDataType.Decimal);
        SetId(column, VolumeColumnId);

        // ⛔ Директива registry-lookup, PR A2: колонка Lookup, потрібна лише
        // для перевірки посилання на неіснуючий запис довідника.
        var registryLinkColumn = new ColumnDef(
            tableDefId: 3, EcrCode.Create("RegistryLink"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Registry link" }), 2,
            CellDataType.Lookup);
        registryLinkColumn.SetLookup(registryDefId: 1);
        SetId(registryLinkColumn, RegistryLinkColumnId);

        // HSE401: Lookup-колонка з фільтром рівня `level=SITE`.
        var siteLinkColumn = new ColumnDef(
            tableDefId: 3, EcrCode.Create("SiteLink"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Site link" }), 3,
            CellDataType.Lookup);
        siteLinkColumn.SetLookup(registryDefId: 1, "level=SITE");
        SetId(siteLinkColumn, SiteLinkColumnId);

        // ⚠ Q-148: PatchCellsHandler тепер шукає TableDef у Sheets, щоб
        // перевірити RowMode/MaxDynamicRows на створення рядка. Dynamic —
        // щоб тести, які не про Q-148, і далі вільно створювали рядки.
        var sheet = new SheetDef(
            templateVersionId: 2, EcrCode.Create("Water"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Water" }), 1);

        var table = new TableDef(
            sheetDefId: 1, EcrCode.Create("Main"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Main" }), 1,
            TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(table, 3);
        table.AddColumn(column);
        table.AddColumn(registryLinkColumn);
        table.AddColumn(siteLinkColumn);
        sheet.AddTable(table);

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: 2, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: new Dictionary<int, ColumnDef>
            {
                [VolumeColumnId] = column,
                [RegistryLinkColumnId] = registryLinkColumn,
                [SiteLinkColumnId] = siteLinkColumn,
            },
            RowsByKey: new Dictionary<(int, string), RowDef>());

        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _rows.ResolveTableInstanceAsync(TableInstance, Arg.Any<CancellationToken>())
             .Returns(new TableInstanceRef(TableInstance, DocumentId: 700, TableDefId: 3, TemplateVersionId: 2, PeriodKey: Period));
        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(snapshot);

        // ⚠ Таблиця без прив'язаної методології — найчастіший випадок і
        // fast-path gate-у обов'язкових вхідних колонок (директива «обов'язкові
        // вхідні колонки методології»): без цього налаштування поведінка тестів,
        // які не про методологію, лишається РІВНО такою, як до gate-у.
        _methodologies.GetMethodologyIdsBoundToTableAsync(3, Arg.Any<CancellationToken>())
                       .Returns(Task.FromResult<IReadOnlyList<int>>([]));
        // ⚠ `WR-04` п. 3: стан рядків до запису — одним `GetRowsAsync`;
        // `GetRowVersionsAsync` лишається джерелом версій для відповіді.
        _rows.GetRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(RowStates(("7001001", 1001L, "0x0A")));
        _rows.GetRowVersionsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, string> { ["7001001"] = "0x0A" });
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(Profile());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        // S6: межі читання — «бачить усе»; про заборони — DenyReadTests (Api).
        _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(async _ => ReadScopes.Everything(await _metadata.GetAsync(2, CancellationToken.None)));
        // ⛔ Тут стояв ПОРОЖНІЙ словник, і всі тести нижче проходили — бо
        // обробник трактував відсутність рішення про доступ як ДОЗВІЛ
        // (`DIRECTIVE-14-ARCH.md`, `DAT-04`; `S-15` частини 1). Після
        // виправлення з 31 тесту цього файлу впало **20**: саме стільки їх
        // спиралося на дефект, навіть не знаючи про нього.
        //
        // ⚠ Тепер передумова названа явно: рішення на адреси, які тести
        // чіпають, ІСНУЮТЬ і дозволяють. Це не послаблення перевірки, а
        // повернення їй предмета — заборону підставляє той тест, що про неї.
        // ⚠ WR-03: `EnsureAccessAsync` тепер запитує лише адреси батчу через
        // `CanEditCellsAsync`, не весь зріз через `CanEditSliceAsync`.
        _access.CanEditCellsAsync(
                   Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(),
                   Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<CellAddress, EditDecision>
               {
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, VolumeColumnId)] = EditDecision.Allow(),
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, RegistryLinkColumnId)] = EditDecision.Allow(),
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, SiteLinkColumnId)] = EditDecision.Allow(),
               });

        // ⚠ Створення за замовчуванням ДОЗВОЛЕНЕ: тести, які не про права, не
        // мають падати на правах. Заборону підставляє той тест, який про неї.
        //
        // ⛔ Порожній словник тут був би пасткою: обробник мусить трактувати
        // відсутність рішення як ВІДМОВУ, інакше повертається рівно той дефект,
        // який ці тести закривають, — «рішення немає, отже можна».
        _access.CanCreateRowsAsync(
                   Arg.Any<AccessProfile>(), TableInstance,
                   Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
               .Returns(call => NewRows(call.ArgAt<IReadOnlyCollection<string>>(2), EditDecision.Allow(), EditDecision.Allow()));

        // ⛔ Q-243: PersistChangesAsync тепер виконує весь блок через
        // IUnitOfWork.ExecuteInTransactionAsync(Func<CancellationToken, Task>, ...).
        // Без цього налаштування NSubstitute повертає typed-default
        // (Task.CompletedTask) і НІКОЛИ не викликає передане замикання — тобто
        // жодна з перевірок нижче (cellStore.ApplyAsync, аудит, SaveChanges)
        // не виконалась би НАСПРАВДІ, і тести мовчки перестали б щось
        // доводити. Тут — виклик замикання НАПРАВДУ, тим самим ct, що йому
        // передали (те, що атомарність/rollback дотримані на РЕАЛЬНому
        // DbContext — доводить `PatchCellsAtomicityTests` в
        // Ecr.Infrastructure.Tests проти реального SQL Server, не тут).
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        // ⛔ Директива registry-lookup, PR A2: за замовчуванням усе, про що
        // питають, «існує» — тести, які не про Lookup-посилання, не мають
        // падати на новій перевірці. Той тест, що про неї, підставляє інше.
        // ⚠ `C7`: «існує» тепер означає ще й «придатний» — запис того
        // довідника, що в колонці (`SetLookup(1)`), активний, без меж чинності.
        _registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                   .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(0)
                       .Select(id => new RegistryEntryStanding(id, 1, true, false, null, null))
                       .ToList());
    }

    /// <summary>Стан рядків таблиці так, як його віддає <c>IRowStore.GetRowsAsync</c>.</summary>
    private static IReadOnlyList<RowState> RowStates(params (string Key, long Id, string Version)[] rows)
        => [.. rows.Select(r => new RowState(r.Key, r.Id, r.Version, IsOrphaned: false))];

    private static void SetId(ColumnDef column, int id)
        => typeof(Ecr.Domain.Abstractions.Entity<int>)
            .GetProperty("Id")!.SetValue(column, id);

    private static AccessProfile Profile() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p1", UserId = 9, SecurityStamp = "s",
        Permissions = new HashSet<string> { "Registry.View", "Document.View" /* PT-8 */ },  Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(), RoleIds = new HashSet<int>()
    };

    private PatchCellsHandler Handler()
        => new(_cells, _rows, _documents, _periods, _metadata, _access,
               new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
               _methodologies, _registries, _headers, _audit, _auditReader, _jobs, _uow, _user, _clock,
               _gate, Units(), columnMapper: _columnMapper, rowExclusion: _exclusionOverride ?? (_rowActivity is null ? null : new Ecr.Application.Calculations.RowExclusion.RowExclusionProvider(_methodologies, _rowActivity)), preview: _preview,
               monthRouter: _monthRouter);

    /// <summary>HSE401: синхронний перегляд рядково-локальних формул; <c>null</c> - перегляду немає.</summary>
    private Ecr.Application.Recalculation.IRowLocalPreview? _preview;

    /// <summary>D-425: фільтр активності рядків методології; <c>null</c> — фільтра немає.</summary>
    private IRowActivityFilterSource? _rowActivity;

    /// <summary>C1: переклад Id колонок методології на колонки версії документа; <c>null</c> — Id локальні.</summary>
    private IColumnPathMapper? _columnMapper;

    /// <summary>Колонка 12 версії-джерела відповідає колонці <paramref name="local"/> версії документа (<c>null</c> — немає).</summary>
    private void CloneMapsCategoryTo(int? local)
    {
        var mapper = Substitute.For<IColumnPathMapper>();
        mapper.MapToVersionAsync(Arg.Any<IReadOnlyCollection<int>>(), 2, Arg.Any<CancellationToken>())
            .Returns(local is { } id ? new Dictionary<int, int> { [12] = id } : new Dictionary<int, int>());
        _columnMapper = mapper;
    }

    private static IDocumentHeaderStore CreateHeaderStore()
    {
        var store = Substitute.For<IDocumentHeaderStore>();
        store.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());
        return store;
    }

    /// <summary>Відповідь служби доступу на створення рядків.</summary>
    /// <param name="keys">Ключі, про які питали.</param>
    /// <param name="row">Рішення на рядок.</param>
    /// <param name="column">Рішення на колонку <c>Volume</c>.</param>
    private static Dictionary<string, NewRowAccess> NewRows(
        IReadOnlyCollection<string> keys, EditDecision row, EditDecision column)
        => keys.ToDictionary(
            k => k,
            _ => new NewRowAccess(row, new Dictionary<int, EditDecision> { [VolumeColumnId] = column }),
            StringComparer.Ordinal);

    private static PatchCellsRequest Request(params PatchRow[] rows)
        => new(TableInstance, Period, "UserEdit", rows);

    /// <summary>
    /// L6-10: та сама колонка двічі в рядку — <c>422</c> з переліком до будь-якого звернення до бази.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація: приберіть <c>request.EnsureNoDuplicates()</c> у <c>HandleAsync</c> — батч доходить до
    /// запису (у живій базі — <c>MERGE</c> 8672 і <c>500</c>), тест червоніє.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Audit", "L6-10")]
    public async Task Дубль_колонки_в_рядку_батчу_дає_422_до_роботи_з_базою()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m), new PatchCell("Volume", 2m)])),
            CancellationToken.None));

        Assert.Equal("ECR-REQ-0422", error.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.patchDuplicateCell", error.Details!["messageKey"]);
        Assert.Equal("7001001", error.Details["rowKey"]);
        Assert.Equal("Volume", error.Details["columnCodes"]);
        Assert.Empty(_rows.ReceivedCalls());
        await _cells.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default);
    }

    /// <summary>L6-10: той самий <c>RowKey</c> двічі в батчі — <c>422</c>, а не первинний ключ рядка.</summary>
    /// <remarks>⛔ Мутація: та сама, що вище, — червоніє.</remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Audit", "L6-10")]
    public async Task Дубль_RowKey_у_батчі_дає_422_до_роботи_з_базою()
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            Request(
                new PatchRow("NEW1", null, [new PatchCell("Volume", 1m)]),
                new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 3m)]),
                new PatchRow("NEW1", null, [new PatchCell("Volume", 2m)])),
            CancellationToken.None));

        Assert.Equal("ECR-REQ-0422", error.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.patchDuplicateRowKey", error.Details!["messageKey"]);
        Assert.Equal("NEW1", error.Details["rowKeys"]);
        Assert.Empty(_rows.ReceivedCalls());
        await _cells.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default);
    }

    /// <summary>
    /// integ-row-label-messages: дубль рядка, доданого людиною (GUID-ключ), що вже є в таблиці, — відмова називає його
    /// номером у зрізі («2»), сирий ключ лишається в <c>rowKeys</c>; рядка немає (новий) — назви нема, текст скаже
    /// «(added by a user)». ⛔ Мутація: прибрати <c>NameRowsOfRequestRefusalAsync</c> у <c>HandleAsync</c> — червоніє.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Дубль_рядка_з_GUID_ключем_відмова_називає_рядок_номером()
    {
        const string existing = "bbc95dc2bdb84fa0bce2d80e0defc582";
        const string fresh = "adc95dc2bdb84fa0bce2d80e0defc581";
        _rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, long> { ["7001001"] = 1001L, [existing] = 1002L });

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            Request(
                new PatchRow(existing, "0x0A", [new PatchCell("Volume", 1m)]),
                new PatchRow(fresh, null, [new PatchCell("Volume", 3m)]),
                new PatchRow(existing, "0x0A", [new PatchCell("Volume", 2m)]),
                new PatchRow(fresh, null, [new PatchCell("Volume", 4m)])),
            CancellationToken.None));

        Assert.Equal("err.ECR-REQ-0422.patchDuplicateRowKey", error.Details!["messageKey"]);
        Assert.Contains(existing, (string)error.Details["rowKeys"]!, StringComparison.Ordinal);
        Assert.Equal($"{existing}\t2", (string)error.Details[Ecr.Application.Localization.RowKeyText.RowNamesParameter]!);

        var text = Ecr.Application.Localization.UiStringResolver.Format(
            "The change lists row {rowKeys} more than once.",
            Ecr.Application.Localization.RowKeyText.Humanize(Ecr.Application.Localization.UiStringResolver.Parameters(error.Details), "en"));
        Assert.Equal("The change lists row 2, (added by a user) more than once.", text);
    }

    /// <summary>integ-row-label-messages: дубль колонки в наявному рядку з GUID-ключем — «row 2», не ключ.</summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Дубль_колонки_в_рядку_з_GUID_ключем_відмова_називає_рядок_номером()
    {
        const string existing = "bbc95dc2bdb84fa0bce2d80e0defc582";
        _rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, long> { ["7001001"] = 1001L, [existing] = 1002L });

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            Request(new PatchRow(existing, "0x0A", [new PatchCell("Volume", 1m), new PatchCell("Volume", 2m)])),
            CancellationToken.None));

        Assert.Equal("err.ECR-REQ-0422.patchDuplicateCell", error.Details!["messageKey"]);
        var text = Ecr.Application.Localization.UiStringResolver.Format(
            "The change sets column {columnCodes} of row {rowKey} more than once.",
            Ecr.Application.Localization.RowKeyText.Humanize(Ecr.Application.Localization.UiStringResolver.Parameters(error.Details), "en"));
        Assert.Equal("The change sets column Volume of row 2 more than once.", text);
    }

    /// <summary>
    /// integ-row-label-messages: причина ручного значення (<c>overrideReasonRequired</c>) — рядок названо номером із уже
    /// прочитаних рядків (нуль додаткових запитів). ⛔ Мутація: прибрати <c>NameRows</c> у <c>PlanFormulaOverridesAsync</c>
    /// (або <c>WithNames</c>) — текст каже «(added by a user)».
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Причина_ручного_значення_називає_рядок_номером_з_контексту()
    {
        const string key = "bbc95dc2bdb84fa0bce2d80e0defc582";
        var refusal = Assert.Throws<BusinessRuleException>(() => PatchCellsHandler.ValidReason("  ", key, "F"));

        var named = PatchCellsHandler.NameRows(
            refusal, new Dictionary<string, long> { ["7001001"] = 1001L, [key] = 1002L }, [], "en");

        var text = Ecr.Application.Localization.UiStringResolver.Format(
            "(column \"{columnCode}\", row {rowKey})",
            Ecr.Application.Localization.RowKeyText.Humanize(Ecr.Application.Localization.UiStringResolver.Parameters(named.Details), "en"));
        Assert.Equal("(column \"F\", row 2)", text);
        Assert.Equal(key, named.Details!["rowKey"]);
    }

    /// <summary>
    /// L6-10, межа перевірки: та сама колонка в РІЗНИХ рядках і ключі, що різняться регістром, — не дубль
    /// (обробник порівнює <c>Ordinal</c>).
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Audit", "L6-10")]
    public void Та_сама_колонка_в_різних_рядках_не_дубль()
    {
        var request = Request(
            new PatchRow("a", null, [new PatchCell("Volume", 1m), new PatchCell("RegistryLink", null)]),
            new PatchRow("A", null, [new PatchCell("Volume", 2m), new PatchCell("volume", 3m)]));

        request.EnsureNoDuplicates();
        new PatchCellsRequest(TableInstance, Period, "UserEdit", null!).EnsureNoDuplicates();
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Значення_записується_і_повертається_нова_версія_рядка()
    {
        // Стан до запису — 0x0A (конструктор, `GetRowsAsync`); нову версію
        // називає саме сховище, тим самим зверненням, що й записує (`WR-04` п. 4).
        _cells.ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, string> { [1001L] = "0x0B" });

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);

        // Клієнт мусить отримати НОВУ версію рядка: без неї наступний патч
        // піде зі застарілою baseVersion і отримає 409 на власних змінах.
        Assert.Equal("0x0B", response.RowVersions["7001001"]);

        await _cells.Received(1).ApplyAsync(
            Arg.Is<CellChangeSet>(c => c.Upserts.Count == 1 && c.Deletes.Count == 0), Arg.Any<CancellationToken>());

        // ⛔ `WR-04` п. 4: після коміту версії НЕ перечитуються. Мутація «лишити
        // перечитування» — цей рядок червоний.
        await _rows.DidNotReceive().GetRowVersionsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// <c>WR-04</c> п. 4: нові рядки батчу теж отримують версію з самого запису,
    /// а рядки, яких батч не торкався, — ту, що була на початку запиту.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "WR-04")]
    public async Task Новий_рядок_отримує_версію_з_запису_без_перечитування()
    {
        _rows.GetRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(RowStates(("7001001", 1001L, "0x0A"), ("7001002", 1002L, "0x0C")));
        _rows.CreateRowsAsync(
                 TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(),
                 Arg.Any<CancellationToken>())
             .Returns(new List<long> { 2001L });
        _cells.ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, string> { [1001L] = "0x0B", [2001L] = "0x0D" });

        var response = await Handler().HandleAsync(
            Request(
                new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)]),
                new PatchRow("NEW-1", BaseVersion: null, [new PatchCell("Volume", 2m)])),
            CancellationToken.None);

        Assert.Equal("0x0B", response.RowVersions["7001001"]);
        Assert.Equal("0x0D", response.RowVersions["NEW-1"]);

        // AN-162: рядок поза батчем у відповідь НЕ потрапляє (раніше віддавалися версії всієї таблиці).
        Assert.False(response.RowVersions.ContainsKey("7001002"));
        Assert.Equal(2, response.RowVersions.Count);

        await _rows.DidNotReceive().GetRowVersionsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    /// <summary>AN-162: у таблиці три рядки, правиться один - відповідь має один ключ, а не три.</summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task AN162_Відповідь_містить_версії_лише_зачеплених_рядків()
    {
        _rows.GetRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(RowStates(("7001001", 1001L, "0x0A"), ("7001002", 1002L, "0x0C"), ("7001003", 1003L, "0x0F")));
        _cells.ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, string> { [1001L] = "0x0B" });

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        var only = Assert.Single(response.RowVersions);
        Assert.Equal("7001001", only.Key);
        Assert.Equal("0x0B", only.Value);
    }

    /// <summary>AN-162: запасний шлях (сховище не назвало версію) теж відсіює рядки поза батчем.</summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task AN162_Перечитування_відсіює_рядки_поза_батчем()
    {
        _rows.GetRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(RowStates(("7001001", 1001L, "0x0A"), ("7001002", 1002L, "0x0C"), ("7001003", 1003L, "0x0F")));
        _cells.ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, string>());
        _rows.GetRowVersionsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, string>
             {
                 ["7001001"] = "0x0E", ["7001002"] = "0x0C", ["7001003"] = "0x0F",
             });

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        var only = Assert.Single(response.RowVersions);
        Assert.Equal("7001001", only.Key);
        Assert.Equal("0x0E", only.Value);
    }

    /// <summary>
    /// <c>WR-04</c> п. 4: сховище не назвало версію «торкнутого» рядка — тоді
    /// й лише тоді відповідь збирається перечитуванням, як до <c>WR-04</c>.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "WR-04")]
    public async Task Без_версії_від_сховища_відповідь_перечитує_версії()
    {
        _cells.ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, string>());
        _rows.GetRowVersionsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, string> { ["7001001"] = "0x0E" });

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        Assert.Equal("0x0E", response.RowVersions["7001001"]);
        await _rows.Received(1).GetRowVersionsAsync(
            TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// <c>WR-04</c> п. 2: екземпляр, розв'язаний контролером, не розв'язується
    /// вдруге.
    /// </summary>
    /// <remarks>
    /// ⚠ Мутація, від якої тест падає: ігнорувати <c>resolvedInstance</c> і
    /// завжди кликати <c>ResolveTableInstanceAsync</c> — <c>DidNotReceive</c>
    /// стає червоним.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "WR-04")]
    public async Task Переданий_екземпляр_таблиці_не_розвязується_вдруге()
    {
        var instance = new TableInstanceRef(TableInstance, DocumentId: 700, TableDefId: 3, TemplateVersionId: 2, PeriodKey: Period);

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None,
            resolvedInstance: instance);

        Assert.Equal(1, response.AppliedCells);
        await _rows.DidNotReceive().ResolveTableInstanceAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// <c>WR-04</c> п. 2: переданий екземпляр чужої таблиці — помилка
    /// викликача, а не тихий запис за правами іншого екземпляра.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "WR-04")]
    public async Task Переданий_екземпляр_іншої_таблиці_відхиляється_до_запису()
    {
        var other = new TableInstanceRef(TableInstance + 1, DocumentId: 700, TableDefId: 3, TemplateVersionId: 2, PeriodKey: Period);

        await Assert.ThrowsAsync<ArgumentException>(() => Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None,
            resolvedInstance: other));

        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// <c>BE-06</c>: подробиці конфлікту коштують запитів ЛИШЕ на шляху відмови.
    /// </summary>
    /// <remarks>
    /// ⛔ Це замір, а не стиль. Гарячий шлях запису має бюджет p95 300 мс на
    /// 100 комірок (tz/08 §8.2), і «дочитати автора чужої правки» на КОЖНОМУ
    /// успішному збереженні з'їло б його дарма: у 99 випадках зі ста жодного
    /// конфлікту немає. Тому `DescribeConflictsAsync` живе за `throw`, а цей
    /// тест стереже, щоб воно там і лишилося.
    ///
    /// ⚠ Мутація, від якої тест падає: перенести читання журналу з гілки
    /// конфлікту в `LoadContextAsync` (тобто «щоб значення вже було в пам'яті»)
    /// — `Received(0)` стане `Received(1)`.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "BE-06")]
    public async Task Успішний_батч_не_питає_журнал_змін_жодного_разу()
    {
        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        await _auditReader.DidNotReceive().ReadLastChangesAsync(
            Arg.Any<long>(),
            Arg.Any<IReadOnlyCollection<(long TableRowId, int ColumnDefId)>>(),
            Arg.Any<DateTime>(),
            Arg.Any<CancellationToken>());

        // ⚠ Читання значень на успішному шляху рівно ОДНЕ — і воно не про
        // конфлікт, а про аудит: старі значення потрібні, щоб журнал знав, ЩО
        // було до запису (`ReadPreviousValuesAsync`).
        await _cells.Received(1).ReadCellsAsync(
            Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Рядок_без_базової_версії_трактується_як_створення()
    {
        _rows.CreateRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns([2002L]);

        await Handler().HandleAsync(
            Request(new PatchRow("7009999", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        // null у BaseVersion — це намір СТВОРИТИ рядок (R-B2), а не
        // «мені байдуже до версії».
        await _rows.Received(1).CreateRowsAsync(
            TableInstance, Arg.Any<PeriodKey>(),
            Arg.Is<IReadOnlyList<RowKey>>(keys => keys.Count == 1 && keys[0].Value == "7009999"),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Створення_рядка_з_наявним_ключем_відхиляється_ECR_ROW_0409()
    {
        var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            Request(new PatchRow("7001001", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-ROW-0409", ex.ErrorCode);

        await _rows.DidNotReceive().CreateRowsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Fixed_таблиця_відхиляє_вигаданий_ключ_рядка_ECR_ROW_0409()
    {
        // ⛔ Q-148: PATCH /cells і POST /rows мають давати ОДНАКОВУ відповідь
        // на той самий намір — «додати рядок у Fixed». `CreateRowHandler` уже
        // відхиляв це за RowMode; тут той самий шлях був відкритий.
        WithTable(TableRowMode.Fixed);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            Request(new PatchRow("DYN-vigadanyi", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-ROW-0409", ex.ErrorCode);
        await _rows.DidNotReceive().CreateRowsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Fixed_таблиця_дозволяє_матеріалізацію_ключа_з_RowsByKey()
    {
        // ⚠ «Вужче формулювання» (рішення людини): не заборона створення в
        // Fixed цілком, а дозвіл ЛИШЕ на ключ, який справді описаний у
        // шаблоні (`snapshot.RowsByKey`) — вигаданий ключ і далі відхиляється.
        var rowDef = new RowDef(
            tableDefId: 3, RowKey.Create("R1"), 1,
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Row 1" }), RowKind.Item);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(rowDef, 1);

        WithTable(TableRowMode.Fixed, rowsByKey: new Dictionary<(int, string), RowDef> { [(3, "R1")] = rowDef });

        _rows.CreateRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns([3001L]);

        await Handler().HandleAsync(
            Request(new PatchRow("R1", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        await _rows.Received(1).CreateRowsAsync(
            TableInstance, Arg.Any<PeriodKey>(),
            Arg.Is<IReadOnlyList<RowKey>>(keys => keys.Count == 1 && keys[0].Value == "R1"),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task MaxDynamicRows_блокує_створення_що_перевищило_б_межу()
    {
        // ⛔ Q-148: та сама стеля, яку вже стереже CreateRowHandler, можна
        // було обійти пакетним записом через PATCH.
        WithTable(TableRowMode.Dynamic, maxDynamicRows: 1);

        // У таблиці вже є один рядок (7001001, з дефолтного фікстурного
        // GetRowsAsync) — другий створюваний перевищив би межу в 1.
        var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            Request(new PatchRow("DYN-2", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-ROW-0409", ex.ErrorCode);
        await _rows.DidNotReceive().CreateRowsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task C3b_стеля_перевіряється_повторно_під_винятковим_блокуванням()
    {
        // Швидкий шлях бачить 1 рядок із 2 дозволених — пропускає. Під
        // блокуванням рядків уже 2: хтось устиг додати, поки ми чекали.
        WithTable(TableRowMode.Dynamic, maxDynamicRows: 2);
        _rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(new Dictionary<string, long> { ["7001001"] = 1001L, ["DYN-X"] = 1002L });

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            Request(new PatchRow("DYN-2", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-ROW-0409", ex.ErrorCode);
        Assert.Equal("err.ECR-ROW-0409.dynamicRowLimit", ex.Details?["messageKey"]?.ToString());
        Received.InOrder(() =>
        {
            _gate.EnterSubmitAsync(700, 1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
            _gate.EnterEditAsync(700, 1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
            _rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        });
        await _rows.DidNotReceive().CreateRowsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task C3b_правка_без_нових_рядків_лишається_під_спільним_блокуванням()
    {
        WithTable(TableRowMode.Dynamic, maxDynamicRows: 5);
        _cells.ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, string> { [1001L] = "0x0B" });

        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        await _gate.Received(1).EnterEditAsync(700, 1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await _gate.DidNotReceive().EnterSubmitAsync(
            Arg.Any<long>(), Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await _rows.DidNotReceive().GetRowIdsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task C3b_нові_рядки_без_стелі_лишаються_під_спільним_блокуванням()
    {
        // Без `MaxDynamicRows` захищати нічого — серіалізувати нема чого.
        _rows.CreateRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns([3001L]);

        await Handler().HandleAsync(
            Request(new PatchRow("DYN-2", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        await _gate.DidNotReceive().EnterSubmitAsync(
            Arg.Any<long>(), Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await _rows.Received(1).CreateRowsAsync(
            TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Підміняє знімок метаданих таблицею з обраним RowMode.</summary>
    private void WithTable(
        TableRowMode rowMode, int? maxDynamicRows = null,
        IReadOnlyDictionary<(int, string), RowDef>? rowsByKey = null)
    {
        var column = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Volume"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Volume" }), 1, CellDataType.Decimal);
        SetId(column, VolumeColumnId);

        var sheet = new SheetDef(
            templateVersionId: 2, EcrCode.Create("Water"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Water" }), 1);
        var table = new TableDef(
            sheetDefId: 1, EcrCode.Create("Main"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Main" }), 1,
            TableLayoutKind.MonthsInColumns, rowMode);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(table, 3);
        table.AddColumn(column);

        if (maxDynamicRows is not null)
        {
            table.SetMaxDynamicRows(maxDynamicRows);
        }

        sheet.AddTable(table);

        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(
                TemplateVersionId: 2, PresentationRevision: 0, Sheets: [sheet],
                ColumnsById: new Dictionary<int, ColumnDef> { [VolumeColumnId] = column },
                RowsByKey: rowsByKey ?? new Dictionary<(int, string), RowDef>()));
    }

    /// <summary>
    /// Прив'язує таблицю до методології з одним правилом («вся таблиця») й
    /// однією обов'язковою вхідною колонкою <c>Category</c> — окремою від
    /// <c>Volume</c>, яку патчить сам тест (директива «обов'язкові вхідні
    /// колонки методології»).
    /// </summary>
    /// <returns>Ідентифікатор колонки <c>Category</c>.</returns>
    /// <param name="severity">Рівень вимоги.</param>
    /// <param name="categoryType">
    /// Тип обов'язкової колонки. Date/Unit тут не косметика: саме для них
    /// `PatchCellsHandler.Text()` не мав гілки (аудит §3.1), і gate бачив
    /// порожнечу в заповненій комірці.
    /// </param>
    /// <param name="documentCategoryColumnId">
    /// Id колонки <c>Category</c> у версії шаблону ДОКУМЕНТА. Правило/вхід методології ключуються Id <c>12</c> —
    /// колонкою версії-джерела (C1: документ на клон-версії має інший Id тієї самої колонки).
    /// </param>
    /// <param name="matchJson">Предикат єдиного правила; типово <c>{}</c> («вся таблиця»).</param>
    /// <param name="requiredColumnId">Колонка єдиної вимоги; типово <c>Category</c> (12).</param>
    /// <param name="engine">Рушій версії (P-1124-1: версія-скрипт без правил).</param>
    /// <param name="withRule"><c>false</c> — версія без правил відбору.</param>
    private int WithMethodology(
        RequiredInputSeverity severity, CellDataType categoryType = CellDataType.String,
        int documentCategoryColumnId = 12, string matchJson = "{}", int requiredColumnId = 12,
        MethodologyEngine engine = MethodologyEngine.Formulas, bool withRule = true)
    {
        var volume = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Volume"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Volume" }), 1, CellDataType.Decimal);
        SetId(volume, VolumeColumnId);

        var category = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Category"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Category" }), 2, categoryType);
        SetId(category, documentCategoryColumnId);

        var sheet = new SheetDef(
            templateVersionId: 2, EcrCode.Create("Water"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Water" }), 1);
        var table = new TableDef(
            sheetDefId: 1, EcrCode.Create("Main"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Main" }), 1,
            TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(table, 3);
        table.AddColumn(volume);
        table.AddColumn(category);
        sheet.AddTable(table);

        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(
                TemplateVersionId: 2, PresentationRevision: 0, Sheets: [sheet],
                ColumnsById: new Dictionary<int, ColumnDef> { [VolumeColumnId] = volume, [documentCategoryColumnId] = category },
                RowsByKey: new Dictionary<(int, string), RowDef>()));

        const int MethodologyId = 100;

        var methodology = new Methodology(EcrCode.Create("ECW_TEST"), new LocalizedText(
            new Dictionary<string, string> { ["en"] = "Test methodology" }));
        var version = new MethodologyVersion(MethodologyId, "1.0", CalculationLevel.Configuration, 1, Now, engine);
        IReadOnlyList<MethodologyRule> rules = withRule ? [version.AddRule(EcrCode.Create("all"), matchJson, 100)] : [];
        var requiredInput = version.AddRequiredInput(requiredColumnId, severity, hint: null);
        version.Publish(publishedByUserId: 2, "тестова публікація", new DateOnly(2026, 1, 1), testsPassed: true, Now);

        _methodologies.GetMethodologyIdsBoundToTableAsync(3, Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<int>>([MethodologyId]));
        // ⚡ Gate читає методології пакетом (версії, правила, вимоги, підписи) — по одному зверненню на вид даних.
        _methodologies.GetPublishedVersionsOfAsync(
                          Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(MethodologyId)), Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<MethodologyVersion>>([version]));
        _methodologies.GetRulesOfVersionsAsync(
                          Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(version.Id)), Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult(rules));
        _methodologies.GetRequiredInputsOfVersionsAsync(
                          Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(version.Id)), Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<MethodologyRequiredInput>>([requiredInput]));
        _methodologies.GetVersionLabelsAsync(
                          Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(version.Id)), Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyDictionary<int, MethodologyVersionLabel>>(
                          new Dictionary<int, MethodologyVersionLabel>
                          {
                              [version.Id] = new(version.Id, methodology.Code, version.Version),
                          }));

        _periods.FindPeriodBoundsAsync(700, Period, Arg.Any<CancellationToken>())
                .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        _lastMethodology = (version, rules, requiredInput, category);
        return documentCategoryColumnId;
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "C1")]
    public async Task Заповнений_вхід_на_клон_версії_не_блокує_запис_ключ_вимоги_з_версії_джерела()
    {
        // C1: вимога ключується Id 12 (версія-джерело), а колонка Category документа на клоні має Id 13.
        // До фіксу gate шукав значення колонки 12 і блокував збереження назавжди (ECR-CALC-0437).
        WithMethodology(RequiredInputSeverity.Block, documentCategoryColumnId: 13);
        CloneMapsCategoryTo(13);
        _access.CanEditCellsAsync(
                   Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(),
                   Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<CellAddress, EditDecision>
               {
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, 13)] = EditDecision.Allow(),
               });

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Category", "Gas")])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        Assert.DoesNotContain(response.Validation, m => m.RuleCode == "ECR-CALC-0437");
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "C1")]
    public async Task Незаповнений_вхід_на_клон_версії_блокує_і_називає_локальну_колонку()
    {
        WithMethodology(RequiredInputSeverity.Block, documentCategoryColumnId: 13);
        CloneMapsCategoryTo(13);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
                CancellationToken.None));

        Assert.Equal("ECR-CALC-0437", error.ErrorCode);
        var details = System.Text.Json.JsonSerializer.Serialize(error.Details);
        Assert.Contains("Category", details, StringComparison.Ordinal);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "C1")]
    public async Task Вхід_без_відповідника_у_версії_документа_дає_попередження_без_назв_і_не_блокує()
    {
        // Колонку вилучили/перейменували між версіями: вимогу не можна ні виконати, ні мовчки зняти.
        WithMethodology(RequiredInputSeverity.Block, documentCategoryColumnId: 13);
        CloneMapsCategoryTo(null);

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        var warning = Assert.Single(response.Validation, m => m.RuleCode == "ECR-CALC-0437");
        Assert.Equal("Warning", warning.Severity);
        Assert.Null(warning.ColumnCode);
        Assert.DoesNotContain("ECW_TEST", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Category", warning.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// D-425: методологія з фільтром активності (колонка статусу 14, «Running» = запис 77) не вимагає входів від
    /// рядка, якого прогін не рахує. Id 14 — колонка версії документа, у знімку метаданих її немає: gate читає
    /// її значення лише з бази (<c>ReadCellsAsync</c>).
    /// </summary>
    /// <remarks>
    /// Мутація: прибрати перевірку <c>StatusColumnIds</c> в <c>EvaluateRequiredInputs</c> — перший і третій тести
    /// червоніють (рядок Removed/без статусу блокує збереження через вхід, який ніхто не прочитає).
    /// </remarks>
    private void WithRowActivity(long? statusEntryId)
    {
        WithMethodology(RequiredInputSeverity.Block);

        var source = Substitute.For<IRowActivityFilterSource>();
        var resolution = new RowActivityFilterResolution(
            "77", new Dictionary<int, IReadOnlyList<int>> { [3] = [14] });
        source.ResolveForMethodologyAsync(100, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
              .Returns(resolution);

        // ⚡ Gate читає фільтри пакетом на всі методології запиту.
        source.ResolveForMethodologiesAsync(
                  Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(100)), Arg.Any<IReadOnlyCollection<int>>(),
                  Arg.Any<CancellationToken>())
              .Returns(new Dictionary<int, RowActivityFilterResolution?> { [100] = resolution });
        _rowActivity = source;

        if (statusEntryId is { } entry)
        {
            _cells.ReadCellsAsync(
                      Arg.Is<IReadOnlyCollection<CellAddress>>(a => a.Any(x => x.ColumnDefId == 14)),
                      Arg.Any<CancellationToken>())
                  .Returns(new Dictionary<CellAddress, CellValueData>
                  {
                      [new CellAddress(PeriodKey.Parse(Period), 1001L, 14)] = new() { ValueRegistryEntryId = entry },
                  });
        }
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-425")]
    public async Task Рядок_зі_статусом_Removed_не_блокує_збереження_через_обовязковий_вхід()
    {
        WithRowActivity(statusEntryId: 78);

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        Assert.DoesNotContain(response.Validation, m => m.RuleCode == "ECR-CALC-0437");
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-425")]
    public async Task Рядок_зі_статусом_Running_і_далі_блокується_незаповненим_входом()
    {
        WithRowActivity(statusEntryId: 77);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
                CancellationToken.None));

        Assert.Equal("ECR-CALC-0437", error.ErrorCode);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "D-425")]
    public async Task Рядок_без_статусу_не_рахується_і_не_блокує_збереження()
    {
        WithRowActivity(statusEntryId: null);

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        Assert.DoesNotContain(response.Validation, m => m.RuleCode == "ECR-CALC-0437");
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-3.7")]
    public async Task Конфлікт_в_одному_рядку_відхиляє_весь_батч_із_переліком_конфліктів()
    {
        _rows.GetRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(RowStates(("7001001", 1001L, "0x0A"), ("7001002", 1002L, "0xFF")));

        var ex = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => Handler().HandleAsync(
            Request(
                new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)]),   // версія збігається
                new PatchRow("7001002", "0x0A", [new PatchCell("Volume", 2m)])),  // а тут — ні
            CancellationToken.None));

        Assert.Equal("ECR-CELL-0409", ex.ErrorCode);

        // Коректний рядок теж НЕ застосований: батч є одним цілим (B04 §2.3).
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());

        // Перелік конфліктів іде клієнтові: «перезаписати мовчки» не є опцією.
        Assert.NotNull(ex.Details);
        Assert.True(ex.Details!.ContainsKey("conflicts"));
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-3.7")]
    public async Task Версія_рядка_порівнюється_з_урахуванням_регістру()
    {
        // ⛔ L6-13: версія — Base64, а в Base64 `a` і `A` — різні байти. Порівняння
        // без урахування регістру приймало б ЧУЖУ версію як свою.
        _rows.GetRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(RowStates(("7001001", 1001L, "AAAAAAAAB9E=")));

        var ex = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => Handler().HandleAsync(
            Request(new PatchRow("7001001", "aaaaaaaab9e=", [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-CELL-0409", ex.ErrorCode);
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-4.4")]
    public async Task Створення_рядка_без_рішення_на_колонку_відхиляється()
    {
        // ⛔ L6-13: служба доступу дозволила рядок, але про колонку `Volume` не
        // сказала нічого. Відсутнє рішення — відмова, як і для оновлень; доти
        // створення з такою коміркою проходило мовчки.
        _access.CanCreateRowsAsync(
                   Arg.Any<AccessProfile>(), TableInstance,
                   Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
               .Returns(call => call.ArgAt<IReadOnlyCollection<string>>(2).ToDictionary(
                   k => k,
                   _ => new NewRowAccess(EditDecision.Allow(), new Dictionary<int, EditDecision>()),
                   StringComparer.Ordinal));

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("NEW-1", BaseVersion: null, [new PatchCell("Volume", 2m)])),
            CancellationToken.None));

        Assert.Equal("NoGrant", ex.Details!["reason"]);
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Період із тіла не збігається з періодом екземпляра таблиці — <c>422</c>
    /// зі стабільним кодом, а не <c>500</c> (<c>DAT-04</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Не звірялося ніде. Розбіжність доїжджала аж до порушення зовнішнього
    /// ключа, і назовні виходив голий <c>500</c>: помилка в запиті виглядала як
    /// збій сервера, а клієнт не мав чого розрізняти (<c>02-contracts.md</c> §7).
    ///
    /// ⚠ Перевірка живе в ОБРОБНИКУ, хоч директива називає контролер: обробника
    /// кличе не лише HTTP — <c>ExcelImporter.ApplyAsync</c> ходить у нього
    /// напряму. У контролері правило захищало б один шлях із двох.
    ///
    /// ⚠ Випадок не теоретичний: період і аркуш живуть в адресі
    /// (<c>ФВ-14.29</c>), тож застаріла вкладка з попереднім періодом надсилає
    /// рівно таку пару.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Чужий_період_у_тілі_відхиляється_кодом_а_не_падінням()
    {
        // Екземпляр таблиці належить періоду 202601 (див. `_rows.Resolve…`),
        // а запит приходить за 202512 — рівно те, що надсилає застаріла вкладка.
        var request = new PatchCellsRequest(
            TableInstance, 202512, "UserEdit",
            [new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])]);

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(request, CancellationToken.None));

        // ФВ-1.11: код меж періоду — той самий `ECR-PRD-0422`, що й у Reopen/Recall.
        Assert.Equal(Ecr.Domain.Errors.ErrorCodes.PeriodOutOfProject, ex.ErrorCode);
        Assert.Equal("ECR-PRD-0422", ex.ErrorCode);

        // ⛔ Ключ каталогу обов'язковий: без нього відмова поїде українським
        // реченням мовою, якої немає серед мов продукту (`D-95`).
        Assert.NotNull(ex.Details);
        Assert.Equal("err.ECR-PRD-0422.periodMismatch", ex.Details!["messageKey"]);

        // Нічого не записано: розбіжність зупиняє запит, а не супроводжує його.
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Немає рішення про доступ — це ВІДМОВА, а не дозвіл (<c>DAT-04</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ До виправлення тут стояло
    /// <c>decisions.TryGetValue(a, out var d) &amp;&amp; !d.IsAllowed</c>: адреса,
    /// якої обчислювач не повернув, ПРОХОДИЛА як дозволена. Поруч, у гілці
    /// створення рядків, той самий метод замовчував протилежне і навіть
    /// пояснював чому — тобто дві протилежні політики жили в одному методі, і
    /// небезпечніша припадала на оновлення, тобто на гарячий шлях.
    ///
    /// ⚠ Відсутнє рішення — не теоретичний випадок: <c>CanEditSliceAsync</c>
    /// будує словник із рядків, прочитаних окремим запитом, і рядок, створений
    /// паралельним запитом між тими двома читаннями, у словник не потрапляє.
    ///
    /// ⛔ Масштаб дефекту видно з того, що НЕ в цьому тесті: після
    /// виправлення з 31 тесту цього файлу впало <b>20</b> — саме стільки їх
    /// спиралося на «рішення немає, отже можна», не знаючи про це.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-6.14")]
    public async Task Відсутнє_рішення_про_доступ_відхиляє_батч()
    {
        // Порожній словник рішень при НЕпорожньому батчі — рівно та ситуація,
        // що раніше означала «можна».
        _access.CanEditCellsAsync(
                   Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(),
                   Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<CellAddress, EditDecision>());

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", ex.ErrorCode);

        // ⛔ І нічого не записано: відмова має зупиняти батч, а не
        // супроводжувати його.
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-4.4")]
    public async Task Заборонена_комірка_відхиляє_батч_із_причиною()
    {
        var address = new CellAddress(new PeriodKey(Period), 1001L, VolumeColumnId);
        _access.CanEditCellsAsync(
                   Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(),
                   Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<CellAddress, EditDecision>
               {
                   [address] = EditDecision.Deny(EditDenyReason.PeriodClosed, "Період закрито 05.02.2026")
               });

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", ex.ErrorCode);

        // Причина доходить до клієнта: користувач має розуміти, ЧОМУ комірка
        // сіра, інакше він піде до адміністратора, а той — до розробника.
        Assert.Equal(nameof(EditDenyReason.PeriodClosed), ex.Details!["reason"]);
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Рішення на <c>Volume</c> наявного рядка — дозвіл із підтвердженням.</summary>
    private void VolumeRequiresConfirmation()
        => _access.CanEditCellsAsync(
                   Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(),
                   Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<CellAddress, EditDecision>
               {
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, VolumeColumnId)] =
                       EditDecision.AllowWithConfirmation("Поза вікном дозволу"),
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, RegistryLinkColumnId)] = EditDecision.Allow(),
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, SiteLinkColumnId)] = EditDecision.Allow(),
               });

    /// <summary>
    /// <c>ФВ-2.16</c>: комірка <c>AllowWithConfirmation</c> без прапорця
    /// підтвердження — відмова ВСЬОГО батчу, і нічого не записано.
    /// </summary>
    /// <remarks>
    /// ⛔ Доти підтвердження жило лише в діалозі клієнта: сервер рішення
    /// <c>RequiresConfirmation</c> не читав, і вставка, протягування чи прямий
    /// запит писали таку комірку мовчки. Мутація «прибрати
    /// <c>EnsureConfirmed</c>» — цей тест червоний.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-2.16")]
    public async Task Комірка_з_підтвердженням_без_прапорця_відхиляє_весь_батч()
    {
        VolumeRequiresConfirmation();

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A",
                [new PatchCell("Volume", 1m), new PatchCell("RegistryLink", 5L)])),
            CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", ex.ErrorCode);
        Assert.Equal("ConfirmationRequired", ex.Details!["reason"]);
        Assert.Equal("err.ECR-ACCS-0403.confirmationRequired", ex.Details["messageKey"]);
        Assert.Equal("1", ex.Details["confirmationCount"]);

        // ⛔ Батч відхилено ЦІЛКОМ — і звичайна комірка поруч теж не записана.
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-2.16")]
    public async Task Комірка_з_підтвердженням_і_прапорцем_записується()
    {
        VolumeRequiresConfirmation();

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])) with { Confirmed = true },
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        await _cells.Received(1).ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-2.16")]
    public async Task Звичайна_комірка_без_прапорця_записується_як_і_раніше()
    {
        VolumeRequiresConfirmation();

        // ⚠ Регрес: прапорець потрібен ЛИШЕ там, де рішення його вимагає.
        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("RegistryLink", 5L)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-2.16")]
    public async Task Створення_рядка_з_коміркою_з_підтвердженням_без_прапорця_відхиляється()
    {
        // ⚠ Створення питається окремим викликом (`CanCreateRowsAsync`) — друга
        // половина `EnsureAccessAsync`, яку перевірка мусить покривати так само.
        _access.CanCreateRowsAsync(
                   Arg.Any<AccessProfile>(), TableInstance,
                   Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
               .Returns(call => NewRows(
                   call.ArgAt<IReadOnlyCollection<string>>(2),
                   EditDecision.Allow(),
                   EditDecision.AllowWithConfirmation("Поза вікном дозволу")));

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("NEW-1", BaseVersion: null, [new PatchCell("Volume", 2m)])),
            CancellationToken.None));

        Assert.Equal("ConfirmationRequired", ex.Details!["reason"]);
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-2.16")]
    public async Task Системне_походження_не_вимагає_підтвердження()
    {
        // ⚠ Імпорт/інтеграція кличуть обробник поза HTTP — питати там нема кого.
        // Через HTTP інше, ніж `UserEdit`, походження заявити не можна
        // (`CellChangeOrigins.RequireClientOrigin`).
        VolumeRequiresConfirmation();

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])) with { Origin = "Import" },
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-4.4")]
    public async Task Заборона_відхиляє_і_створення_рядка_а_не_лише_оновлення()
    {
        // ⛔ Це перетин двох осей, кожну з яких набір перевіряв ОКРЕМО:
        // «створення» (`Рядок_без_базової_версії_трактується_як_створення`) і
        // «заборона» (`Заборонена_комірка_відхиляє_батч_із_причиною`). Перший
        // не налаштовував прав узагалі, другий ішов виключно шляхом оновлення.
        // Дефект жив рівно в їхньому перетині: адреси для перевірки збиралися
        // тільки з `updates`, тож на створенні `addresses.Count == 0` і весь
        // блок прав пропускався.
        //
        // ⚠ Виміряно живим прогоном, не виведено: `PATCH` у період `state = 3`
        // (`Closed`) із `baseVersion: null` віддавав `200` і клав значення в
        // базу — при тому, що той самий рядок з `baseVersion` віддавав `403`.
        _access.CanCreateRowsAsync(
                   Arg.Any<AccessProfile>(), TableInstance,
                   Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
               .Returns(call => NewRows(
                   call.ArgAt<IReadOnlyCollection<string>>(2),
                   EditDecision.Deny(EditDenyReason.PeriodClosed, "Період закрито 05.02.2026"),
                   EditDecision.Deny(EditDenyReason.PeriodClosed, "Період закрито 05.02.2026")));

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("7009999", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", ex.ErrorCode);
        Assert.Equal(nameof(EditDenyReason.PeriodClosed), ex.Details!["reason"]);

        // Ані рядка, ані комірок: відмова має спинити батч ПОВНІСТЮ.
        await _rows.DidNotReceive().CreateRowsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-6.8")]
    public async Task Заборона_на_КОЛОНЦІ_відхиляє_створення_попри_дозвіл_на_рядок()
    {
        // ⛔ Друга половина перевірки, і вона не зайва: грант оголошується в
        // тому числі на колонку (`ResourceKind.Column`), тож «писати в цю
        // таблицю можна» і «писати в цю колонку можна» — різні відповіді.
        // Перевіряй ми лише рішення на рядок, `isDeny`-грант на колонку не
        // спрацював би саме там, де рядок створюють.
        _access.CanCreateRowsAsync(
                   Arg.Any<AccessProfile>(), TableInstance,
                   Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
               .Returns(call => NewRows(
                   call.ArgAt<IReadOnlyCollection<string>>(2),
                   EditDecision.Allow(),
                   EditDecision.Deny(EditDenyReason.NoGrant)));

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("7009999", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", ex.ErrorCode);
        Assert.Equal(nameof(EditDenyReason.NoGrant), ex.Details!["reason"]);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-6.8")]
    public async Task Рішення_на_створюваний_рядок_не_прийшло_це_відмова_а_не_дозвіл()
    {
        // ⛔ Напрям замовчування — половина цієї вимоги. Служба зобов'язана
        // повернути рішення на КОЖЕН запитаний ключ; якщо не повернула,
        // єдина безпечна відповідь — відмовити. Протилежне замовчування
        // («немає рішення, отже можна») і є той самий дефект, лише переписаний
        // акуратніше.
        _access.CanCreateRowsAsync(
                   Arg.Any<AccessProfile>(), TableInstance,
                   Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<string, NewRowAccess>(StringComparer.Ordinal));

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("7009999", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None));

        Assert.Equal("ECR-ACCS-0403", ex.ErrorCode);
        await _rows.DidNotReceive().CreateRowsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Відсутнє_поле_в_запиті_не_змінює_комірку()
    {
        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        // У запиті одна комірка — застосована рівно одна. Колонки, яких немає
        // в Cells, у набір змін не потрапляють узагалі: «не чіпати» і «стерти»
        // лишаються різними намірами (R-B4).
        await _cells.Received(1).ApplyAsync(
            Arg.Is<CellChangeSet>(c => c.Upserts.Count == 1 && c.Deletes.Count == 0),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Finding", "H-23d")]
    public async Task Правка_комірок_піднімає_дату_зміни_ДОКУМЕНТА()
    {
        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        // ⛔ Регресія: «дотик» документа знову зникає, і `ModifiedAt` із
        // `ModifiedByUserId` назавжди лишаються моментом СТВОРЕННЯ. Ніщо не
        // падає: рядки оновлюються, аудит пишеться, а перелік документів
        // показує дату, якої зміни не мали. Колонка, що показує неправду,
        // знецінює й сусідні — правдиві.
        await _documents.Received(1).TouchAsync(700, 9, Now, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Finding", "H-23d")]
    public async Task Дотик_документа_йде_ДО_коміту_а_не_після()
    {
        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        // ⚠ Порядок тут не косметика: дата зміни має лягти ТИМ САМИМ комітом,
        // що й самі значення. Окремим збереженням після коміту вона пережила б
        // відкат — і документ отримав би дату зміни, якої не було.
        Received.InOrder(() =>
        {
            _documents.TouchAsync(700, 9, Now, Arg.Any<CancellationToken>());
            _uow.SaveChangesAsync(Arg.Any<CancellationToken>());
        });
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Перерахунок_ставиться_в_чергу_ПОЗА_транзакцією_запису()
    {
        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        // Порядок критичний: спершу commit, потім черга. Інакше воркер почне
        // читати рядки, яких ще не видно, і отримає або старі значення, або
        // блокування на піку останнього дня періоду.
        Received.InOrder(() =>
        {
            _uow.SaveChangesAsync(Arg.Any<CancellationToken>());

            // ⚠ `BE-05`: третій аргумент — `createdByUserId`. Без `Arg.Any<int?>()`
            // збіг вимагав би саме `null`, тобто перевірка мовчки перестала б
            // бачити виклик, щойно обробник почав називати автора правки.
            _jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        });
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Незаповнена_Block_вхідна_колонка_методології_відхиляє_запис_ECR_CALC_0437()
    {
        // ⛔ Директива «обов'язкові вхідні колонки методології», §1.3, PR 3:
        // мутаційний доказ — той самий патч без gate-у пройшов би без питань
        // (`Category` до цієї директиви ніхто не перевіряв).
        WithMethodology(RequiredInputSeverity.Block);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
                CancellationToken.None));

        Assert.Equal("ECR-CALC-0437", error.ErrorCode);

        // Повідомлення НАЗИВАЄ конкретну незаповнену колонку й методологію —
        // «дані неповні» саме по собі відповіді не дає.
        var details = System.Text.Json.JsonSerializer.Serialize(error.Details);
        Assert.Contains("Category", details, StringComparison.Ordinal);
        Assert.Contains("ECW_TEST", details, StringComparison.Ordinal);

        // Той самий блок, що й комірковий Error (R-B3): нічого не записано.
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// F1-01 (аудит 9): незаповнений Block-вхід методології не зупиняє запис ІНТЕГРАЦІЇ —
    /// вона ручних входів не заповнює, а блок відхиляв весь батч матеріалізації таблиці.
    /// Для людини (сусідній тест вище) блок лишається.
    /// </summary>
    /// <remarks>
    /// МУТАЦІЙНИЙ ДОКАЗ: у <c>EvaluateRequiredInputs</c> прибрати <c>&amp;&amp; humanBatch</c> —
    /// обробник кидає <c>ECR-CALC-0437</c>, тест червоний.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "F1-01")]
    public async Task Незаповнена_Block_вхідна_колонка_НЕ_блокує_запис_інтеграції()
    {
        WithMethodology(RequiredInputSeverity.Block);

        var response = await Handler().HandleAsync(
            new PatchCellsRequest(
                TableInstance, Period, "Integration", [new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])]),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        Assert.DoesNotContain(response.Validation, m => m.RuleCode == "ECR-CALC-0437" && m.Severity == "Error");
        await _cells.Received(1).ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Довідник одиниць, у якому є одиниця <c>7</c> — та, яку пишуть тести
    /// цього файлу (B-02: неіснуюча одиниця тепер відхиляється до запису).
    /// </summary>
    private static IUnitCatalog Units()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase) { ["kg"] = new(7, "kg", 1) },
            new Dictionary<string, int>(StringComparer.Ordinal)));
        return units;
    }

    [Theory]
    [InlineData(CellDataType.Date)]
    [InlineData(CellDataType.Unit)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Заповнена_Date_чи_Unit_вхідна_колонка_НЕ_блокує_запис(CellDataType type)
    {
        // ⛔ Аудит 2026-09-16, §3.1. `PatchCellsHandler.Text()` — те, чим
        // живиться `ValueOf()` у `EnforceRequiredInputsAsync` — не мав гілок для
        // `ValueDate`/`ValueUnitId` (на відміну від сусіднього `Describe()`, що
        // обробляв усі шість полів `CellValueData`). Тож методологія з
        // обов'язковою Date-колонкою БЛОКУВАЛА рядок НАЗАВЖДИ: комірка
        // заповнена, а `ValueOf()` завжди `null` → `ECR-CALC-0437` на кожній
        // спробі, і жодного способу це обійти з інтерфейсу.
        var categoryId = WithMethodology(RequiredInputSeverity.Block, type);
        Assert.Equal(12, categoryId);

        object filled = type == CellDataType.Date
            ? new DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc)
            : 7; // ValueUnitId

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Category", filled)])),
            CancellationToken.None);

        // Запис пройшов, і жодної згадки про незаповнений обов'язковий вхід.
        Assert.Equal(1, response.AppliedCells);
        Assert.DoesNotContain(response.Validation, m => m.RuleCode == "ECR-CALC-0437");
        await _cells.Received(1).ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Порожня_Date_вхідна_колонка_і_далі_блокує_запис()
    {
        // Зворотний бік §3.1: розширення `Text()` не має ослабити сам gate —
        // НЕзаповнена Date-колонка мусить блокувати так само, як String.
        WithMethodology(RequiredInputSeverity.Block, CellDataType.Date);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
                CancellationToken.None));

        Assert.Equal("ECR-CALC-0437", error.ErrorCode);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Незаповнена_Warn_вхідна_колонка_методології_не_блокує_запис_але_повідомляє()
    {
        WithMethodology(RequiredInputSeverity.Warn);

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        // Запис відбувся — Warn НЕ блокує (на відміну від Block вище).
        await _cells.Received(1).ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());

        var warning = Assert.Single(response.Validation, m => m.RuleCode == "ECR-CALC-0437");
        Assert.Equal("7001001", warning.RowKey);
        Assert.Equal("Category", warning.ColumnCode);
        Assert.Contains("Category", warning.Message, StringComparison.Ordinal);
    }

    /// <summary>Межі читання, де колонка <paramref name="columnDefId"/> під забороною (S6).</summary>
    private void HiddenColumn(int columnDefId)
        => _access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(async _ => DocumentReadScope.For(
                new AccessBuilder()
                    .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
                    .Deny(ResourceKind.Column, columnDefId)
                    .Build(),
                AccessBuilder.ProjectId,
                await _metadata.GetAsync(2, CancellationToken.None)));

    /// <summary>
    /// S6: попередження про обов'язковий вхід у колонці, якої автор не бачить,
    /// у відповідь не їде — ні код, ні адреса, ні текст із назвою колонки.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task Попередження_про_приховану_колонку_не_їде_у_відповідь()
    {
        var categoryId = WithMethodology(RequiredInputSeverity.Warn);
        HiddenColumn(categoryId);

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        await _cells.Received(1).ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
        Assert.DoesNotContain(response.Validation, m => m.RuleCode == "ECR-CALC-0437");
        Assert.DoesNotContain("Category", System.Text.Json.JsonSerializer.Serialize(response), StringComparison.Ordinal);
    }

    /// <summary>
    /// S6: блокування те саме — запис, що не заповнив обов'язковий вхід у
    /// прихованій колонці, відхиляється, але відмова колонки не називає.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "ФВ-6.6")]
    public async Task Блокування_через_приховану_колонку_лишається_але_без_її_назви()
    {
        var categoryId = WithMethodology(RequiredInputSeverity.Block);
        HiddenColumn(categoryId);

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
                CancellationToken.None));

        Assert.Equal("ECR-CALC-0437", error.ErrorCode);
        var details = System.Text.Json.JsonSerializer.Serialize(error.Details);
        Assert.DoesNotContain("Category", details, StringComparison.Ordinal);
        Assert.DoesNotContain("ECW_TEST", details, StringComparison.Ordinal);
        Assert.DoesNotContain("Category", error.Message, StringComparison.Ordinal);
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// S6, храповик звернень: повідомлення лише про записані колонки — межі
    /// читання не питаються (<c>PatchCellsQueryCountTests</c>, стеля 22).
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Повідомлення_лише_про_записані_колонки_не_питають_меж_читання()
    {
        WithRule(ValidationSeverity.Warning, scope: 0, "[Volume] < 0");

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 5m)])),
            CancellationToken.None);

        Assert.NotEmpty(response.Validation);
        await _access.DidNotReceiveWithAnyArgs().ReadScopeAsync(default!, default, default);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Рядок_без_прив_язаної_методології_ігнорує_gate_обов_язкових_входів()
    {
        // ⚠ Регресійний доказ у той самий бік, що й решта 24 тестів файлу
        // (усі — без прив'язаної методології за замовчуванням конструктора):
        // тут явно перевіряється, що ЦЕЙ конкретний факт не зачепив
        // GetPublishedVersionsAsync/GetRulesAsync/GetRequiredInputsAsync —
        // gate виходить, щойно `GetMethodologyIdsBoundToTableAsync` порожній.
        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        Assert.Empty(response.Validation);

        await _methodologies.DidNotReceive().GetPublishedVersionsOfAsync(
            Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-5.4")]
    public async Task Комірковий_Error_валідації_блокує_запис()
    {
        WithRule(ValidationSeverity.Error, scope: 0, "[Volume] >= 0");

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", -5m)])),
                CancellationToken.None));

        Assert.Equal("ECR-CELL-0422", error.ErrorCode);

        // Нічого не записано: комірковий Error — єдиний рівень, який блокує
        // запис (R-B3), і блокує він увесь батч, а не одну комірку.
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Директива registry-lookup, PR A2: до цього перевірка ловила лише ФОРМУ
    /// значення (`ValidateValue`, синхронна) — посилання на РЕАЛЬНО ІСНУЮЧИЙ
    /// запис довідника не перевіряв ніхто, і до `FK_CellValue_Entry` (Q-316)
    /// таке значення мовчки записувалось.
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Lookup_комірка_з_неіснуючим_записом_довідника_блокує_запис_ECR_CELL_4223()
    {
        // ⛔ Дефолт конструктора («усе, про що питають, існує») тут навмисно
        // замінений на порожню множину — жоден запит про існування не
        // повертає жодного id.
        _registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                   .Returns(new List<RegistryEntryStanding>());

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("RegistryLink", 999_999_999L)])),
                CancellationToken.None));

        Assert.Equal("ECR-CELL-4223", error.ErrorCode);

        // Нічого не записано — той самий блокуючий контракт, що інші
        // структурні відмови комірки (R-B3).
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
        await _uow.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// HSE401: колонка з фільтром `level=SITE` приймає лише запис рівня SITE; запис іншого рівня відмовляється тією
    /// самою відповіддю, що й чужий довідник (`ECR-CELL-4223`, `missingEntry`) - без оракула рівня.
    /// </summary>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [InlineData("AREA")]
    [InlineData(null)]
    public async Task Lookup_з_фільтром_рівня_відмовляє_запис_іншого_рівня(string? entryLevel)
    {
        _registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                   .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(0)
                       .Select(id => new RegistryEntryStanding(id, 1, true, false, null, null, entryLevel))
                       .ToList());

        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().HandleAsync(
                Request(new PatchRow("7001001", "0x0A", [new PatchCell("SiteLink", 4242L)])),
                CancellationToken.None));

        Assert.Equal("ECR-CELL-4223", error.ErrorCode);
        Assert.Equal("err.ECR-CELL-4223.missingEntry", error.Details!["messageKey"]);
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Lookup_з_фільтром_рівня_приймає_запис_свого_рівня_а_колонка_без_фільтра_будь_який()
    {
        _registries.FindEntryStandingsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                   .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(0)
                       .Select(id => new RegistryEntryStanding(id, 1, true, false, null, null, "site"))
                       .ToList());

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("SiteLink", 4242L), new PatchCell("RegistryLink", 4243L)])),
            CancellationToken.None);

        Assert.Equal(2, response.AppliedCells);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task HSE401_відповідь_несе_перегляд_обчислених_комірок_а_збій_перегляду_запис_не_валить()
    {
        var preview = Substitute.For<Ecr.Application.Recalculation.IRowLocalPreview>();
        preview.PreviewAsync(
                Arg.Any<TableInstanceRef>(), Arg.Any<IReadOnlyDictionary<string, long>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ComputedCellDto>?>([new ComputedCellDto("7001001", "SiteLink", 12.5m)]));
        _preview = preview;

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 5m)])), CancellationToken.None);

        var cell = Assert.Single(response.ComputedCells!);
        Assert.Equal(("7001001", "SiteLink", 12.5m), (cell.RowKey, cell.ColumnCode, cell.Value));

        preview.PreviewAsync(
                Arg.Any<TableInstanceRef>(), Arg.Any<IReadOnlyDictionary<string, long>>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<ComputedCellDto>?>>(_ => throw new InvalidOperationException("перегляд зламався"));

        var failed = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 6m)])), CancellationToken.None);

        Assert.Equal(1, failed.AppliedCells);
        Assert.Null(failed.ComputedCells);
    }

    /// <summary>
    /// F13-p158: перегляд обчислених комірок читає так само, як зріз — прихована колонка і колонка під забороною
    /// читання у відповідь PATCH не їдуть (інакше відповідь була б оракулом їхнього значення).
    /// </summary>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task HSE401_перегляд_не_повертає_прихованої_колонки_і_колонки_під_забороною_читання()
    {
        var preview = Substitute.For<Ecr.Application.Recalculation.IRowLocalPreview>();
        preview.PreviewAsync(
                Arg.Any<TableInstanceRef>(), Arg.Any<IReadOnlyDictionary<string, long>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ComputedCellDto>?>(
            [
                new ComputedCellDto("7001001", "Volume", 1m),
                new ComputedCellDto("7001001", "RegistryLink", 2m),
                new ComputedCellDto("7001001", "SiteLink", 3m),
            ]));
        _preview = preview;
        (await _metadata.GetAsync(2, CancellationToken.None)).ColumnsById[SiteLinkColumnId].SetHidden(true);
        HiddenColumn(RegistryLinkColumnId);

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 5m)])), CancellationToken.None);

        var cell = Assert.Single(response.ComputedCells!);
        Assert.Equal("Volume", cell.ColumnCode);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Рядковий_Error_валідації_НЕ_блокує_запис_а_повертається_у_відповіді()
    {
        WithRule(ValidationSeverity.Error, scope: 1, "[Volume] >= 1000");

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 5m)])),
            CancellationToken.None);

        // ⚠ Той самий рівень Error, інший наслідок: рядок може бути
        // незавершеним посеред заповнення, і заборона зберегти проміжний стан
        // зробила б роботу з великою таблицею неможливою.
        Assert.Equal(1, response.AppliedCells);
        await _cells.Received(1).ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());

        var message = Assert.Single(response.Validation);
        Assert.Equal("Error", message.Severity);
        Assert.Equal("7001001", message.RowKey);
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Попередження_не_блокує_запис()
    {
        WithRule(ValidationSeverity.Warning, scope: 0, "[Volume] <= 100");

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        Assert.Equal("Warning", Assert.Single(response.Validation).Severity);

        // Попередження саме ПОВЕРТАЄТЬСЯ, а не мовчки зникає: інакше рівні
        // валідації не мали б жодного сенсу, крім Error.
        await _cells.Received(1).ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
    }

    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Після_запису_залежні_комірки_ставляться_в_чергу_перерахунку()
    {
        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        // ⛔ Задача — саме `IFormulaRecalculationJob`. Раніше тут стояла
        // задача МЕТОДОЛОГІЙ, тіла якої вона не розуміє: її запит має
        // `ProjectId`/`DocumentId`, а надсилався `TableInstanceId`. Розбір
        // давав нулі, і задача не робила нічого — а цей тест був зелений, бо
        // питав лише «чи поставили в чергу» (`A7-63`).
        // ⚠ O1: злиттям за документом і автором — `doc{id}-formula-u{user}` (L2; період несе кожна комірка).
        await _jobs.Received(1).EnqueueCoalescedAsync<IFormulaRecalculationJob>(
            Arg.Is<string>(t => t.EndsWith("-formula-u9", StringComparison.Ordinal)),
            Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());

        await _jobs.DidNotReceive().EnqueueAsync<IRecalculationJob>(
            Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());

        // ⛔ І тіло несе ЗМІНЕНІ КОМІРКИ — насіння каскаду. Без них
        // перерахунок був би повним на кожну правку, і граф залежностей
        // коштував би, не даючи нічого.
        var payload = _jobs.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
            .Select(c => c.GetArguments()[1])
            .Last();

        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        Assert.Contains("\"Cells\"", json, StringComparison.Ordinal);
        Assert.Contains("\"TableInstanceId\"", json, StringComparison.Ordinal);
        Assert.Contains("\"DocumentId\"", json, StringComparison.Ordinal);

        // ⚠ Черга — ПІСЛЯ commit і поза транзакцією: воркер інакше почав би
        // читати рядки, яких ще не видно, і отримав би або старі значення,
        // або блокування на піку останнього дня періоду.
        Received.InOrder(() =>
        {
            _uow.SaveChangesAsync(Arg.Any<CancellationToken>());
            _jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        });
    }

    /// <summary>
    /// PM-PASS-A-P3 п.10а: PATCH зі значенням, що вже стоїть у комірці, не ставить перерахунку; зміна - ставить.
    /// ⛔ Мутація: у <c>EnqueueAsync</c> брати насіння з усіх <c>Upserts</c> без відсіву - перший рядок червоніє.
    /// </summary>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [InlineData(12500, 0)]
    [InlineData(12501, 1)]
    public async Task Перерахунок_не_ставиться_коли_значення_не_змінилося(int value, int expectedJobs)
    {
        _cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<CellAddress, CellValueData>
              {
                  [new CellAddress(PeriodKey.Parse(Period), 1001L, VolumeColumnId)] = new() { ValueNumeric = 12500m },
              });

        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", (decimal)value)])),
            CancellationToken.None);

        await _jobs.Received(expectedJobs).EnqueueCoalescedAsync<IFormulaRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    /// <summary>
    /// MI-02 (в): момент постановки задає планувальник — черга в базі ставить
    /// ВСЕРЕДИНІ транзакції запису, Quartz — ПІСЛЯ її завершення.
    /// </summary>
    /// <remarks>
    /// ⚠ Тут — лише «де» відносно замикання транзакції; що відкат справді
    /// відкочує задачу і що до коміту її не видно іншому з'єднанню, доводить
    /// <c>PatchCellsTransactionalEnqueueTests</c> на справжній базі. Мутації: у
    /// режимі бази поставити після коміту — рядок <c>true</c> червоний; у
    /// Quartz — всередину — рядок <c>false</c>.
    /// </remarks>
    [Theory] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "MI-02")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Перерахунок_ставиться_в_транзакції_лише_коли_черга_в_ній(bool enlists)
    {
        _jobs.EnlistsInCallerTransaction.Returns(enlists);

        var inTransaction = false;
        bool? enqueuedInTransaction = null;
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                inTransaction = true;
                await call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1));
                inTransaction = false;
            });
        _jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                 Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
             .Returns(_ =>
             {
                 enqueuedInTransaction = inTransaction;
                 return "IFormulaRecalculationJob#78";
             });

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        Assert.Equal(enlists, enqueuedInTransaction);
        Assert.Equal("IFormulaRecalculationJob#78", response.RecalculationJobId);

        // В обох режимах — після всього запису.
        Received.InOrder(() =>
        {
            _uow.SaveChangesAsync(Arg.Any<CancellationToken>());
            _jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        });
    }

    /// <summary>
    /// `BE-05`: ідентифікатор поставленої задачі доходить до клієнта, а автором
    /// задачі записано ТОГО, ХТО ПРАВИВ.
    /// </summary>
    /// <remarks>
    /// ⛔ Дві половини одного твердження, і порізно вони нічого не варті.
    /// Ідентифікатор без автора — це <c>403</c> на першому ж опитуванні
    /// (<c>GetJobStatusHandler</c> пускає до чужої задачі лише за
    /// <c>System.ViewHealth</c>, Q-156), тобто клієнт отримує ключ до дверей,
    /// яких йому не відчинять. Автор без ідентифікатора — нікому не потрібне
    /// поле в планувальнику.
    ///
    /// ⚠ Результат <c>EnqueueAsync</c> тут навмисно НЕ <c>Arg.Any</c>-значення
    /// за замовчуванням: підробка віддає конкретний рядок, і тест звіряє саме
    /// його. Інакше твердження «непорожній» задовольнив би будь-який рядок,
    /// зокрема вигаданий обробником.
    /// </remarks>
    [Fact] [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "BE-05")]
    public async Task Ідентифікатор_задачі_перерахунку_повертається_у_відповіді_і_несе_автора_правки()
    {
        const string JobId = "IFormulaRecalculationJob#77";

        _jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
                 Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
             .Returns(JobId);

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 12500m)])),
            CancellationToken.None);

        Assert.Equal(JobId, response.RecalculationJobId);

        // ⛔ Саме `9` — `_user.UserId` цього набору. `Arg.Any<int?>()` тут
        // пропустив би `null`, тобто системну задачу без автора: рівно те, що
        // повертає редактору `403` на власний перерахунок.
        await _jobs.Received(1).EnqueueCoalescedAsync<IFormulaRecalculationJob>(
            Arg.Any<string>(), Arg.Any<object>(), Arg.Any<CancellationToken>(), 9);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Код_колонки_резолвиться_в_МЕЖАХ_таблиці_а_не_всієї_версії()
    {
        // ⛔ Коди колонок унікальні в межах ТАБЛИЦІ. У реальному шаблоні
        // дев'яносто таблиць, і `Volume` є в багатьох; до `A7-27` мапа
        // будувалася по всій версії з `GroupBy(...).First()`, тобто код
        // резолвився в колонку ВИПАДКОВОЇ таблиці.
        //
        // ⚠ Дані рятував складений `FK_CellValue_Column` (`D-84`): комірку з
        // колонкою чужої таблиці база відхиляє. Цей тест перевіряє КОД, щоб
        // помилка адресації не доходила до бази взагалі; що база її ловить —
        // окремий інтеграційний тест.
        const int OtherTableColumnId = 99;

        var mine = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Volume"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Volume" }), 1, CellDataType.Decimal);
        SetId(mine, VolumeColumnId);

        // Та сама назва колонки в ІНШІЙ таблиці тієї ж версії.
        var alien = new ColumnDef(
            tableDefId: 4, EcrCode.Create("Volume"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Volume" }), 1, CellDataType.Decimal);
        SetId(alien, OtherTableColumnId);

        var sheet = new SheetDef(
            templateVersionId: 2, EcrCode.Create("Water"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Water" }), 1);
        var table = new TableDef(
            sheetDefId: 1, EcrCode.Create("Main"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Main" }), 1,
            TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(table, 3);
        table.AddColumn(mine);
        sheet.AddTable(table);

        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(
                TemplateVersionId: 2, PresentationRevision: 0, Sheets: [sheet],

                // ⚠ Чужа колонка йде ПЕРШОЮ: саме її брав `First()`.
                ColumnsById: new Dictionary<int, ColumnDef>
                {
                    [OtherTableColumnId] = alien,
                    [VolumeColumnId] = mine,
                },
                RowsByKey: new Dictionary<(int, string), RowDef>()));

        CellChangeSet? changes = null;
        await _cells.ApplyAsync(
            Arg.Do<CellChangeSet>(c => changes = c), Arg.Any<CancellationToken>());

        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 5m)])),
            CancellationToken.None);

        Assert.NotNull(changes);

        // Комірка адресується колонкою СВОЄЇ таблиці (TableDefId = 3).
        Assert.Equal(VolumeColumnId, Assert.Single(changes.Upserts).Address.ColumnDefId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R-A2")]
    public async Task Аудит_несе_RowKey_і_старе_значення()
    {
        // Комірка вже має значення: саме воно і є половиною запису аудиту.
        _cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<CellAddress, CellValueData>
              {
                  [new CellAddress(new PeriodKey(Period), 1001L, VolumeColumnId)] =
                      new CellValueData { ValueNumeric = 5m },
              });

        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 7m)])),
            CancellationToken.None);

        var record = Assert.Single(Audited());

        // ⛔ Обидва поля писалися константами: `RowKey` — порожнім рядком,
        // `OldValue` — `null`. Журнал відповідав «стало 7» і не міг сказати
        // ні де, ні що було до того (директива №09 `W8` п.4).
        Assert.Equal("7001001", record.RowKey);
        Assert.Equal("5", record.OldValue);
        Assert.Equal("7", record.NewValue);
    }

    /// <summary>
    /// `U-22`: запис того самого значення не дає рядка «зміни» в журналі — у
    /// тому числі тоді, коли старе приходить зі сховища в іншому масштабі.
    /// </summary>
    /// <remarks>
    /// ⛔ Сховище віддає число в масштабі стовпця (<c>931.9250000000000000</c>),
    /// користувач надсилає <c>931.925</c>. Доти журнал отримував рядок з
    /// <c>OldValue ≠ NewValue</c> для незмінного числа — регуляторний артефакт
    /// стверджував зміну, якої не було.
    ///
    /// ⚠ Другий бік — справжня зміна в тому самому батчі ЖУРНАЛЮЄТЬСЯ: інакше
    /// фікс просто глушив би журнал, а не робив його правдивим.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R-A2")]
    public async Task Правка_що_нічого_не_змінила_не_дає_рядка_журналу()
    {
        _cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<CellAddress, CellValueData>
              {
                  [new CellAddress(new PeriodKey(Period), 1001L, VolumeColumnId)] =
                      new CellValueData { ValueNumeric = 931.9250000000000000m },
              });

        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", "931.925")])),
            CancellationToken.None);

        Assert.Empty(Audited());

        // Та сама комірка, справжня зміна, — рядок є, і в ньому саме ті числа.
        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", "931.926")])),
            CancellationToken.None);

        var record = Assert.Single(
            _audit.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteCellChangesAsync))
                .Select(c => (IReadOnlyList<CellChangeRecord>)c.GetArguments()[0]!)
                .Last());

        Assert.Equal("931.9250000000000000", record.OldValue);
        Assert.Equal("931.926", record.NewValue);
    }

    /// <summary>
    /// RC16-2: повторне очищення вже порожньої комірки (<c>null</c> → комірки немає) не пише в журнал
    /// запис <c>UserEdit NULL → NULL</c>; очищення комірки, що мала значення, — пише.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R-A2")]
    public async Task Повторне_очищення_порожньої_комірки_не_дає_рядка_журналу()
    {
        // Комірки немає (порожній словник сховища за замовчуванням): очищати нічого.
        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", null)])),
            CancellationToken.None);

        Assert.Empty(Audited());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R-A2")]
    public async Task Очищення_комірки_зі_значенням_дає_рядок_журналу()
    {
        _cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<CellAddress, CellValueData>
              {
                  [new CellAddress(new PeriodKey(Period), 1001L, VolumeColumnId)] =
                      new CellValueData { ValueNumeric = 5m },
              });

        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", null)])),
            CancellationToken.None);

        var record = Assert.Single(Audited());
        Assert.Equal("5", record.OldValue);
        Assert.Null(record.NewValue);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R-A2")]
    public async Task Аудит_несе_RowKey_щойно_створеного_рядка()
    {
        _rows.CreateRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyList<RowKey>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns([2002L]);

        await Handler().HandleAsync(
            Request(new PatchRow("7009999", BaseVersion: null, [new PatchCell("Volume", 1m)])),
            CancellationToken.None);

        // ⚠ Рядка, який щойно створили, немає в мапі, прочитаній ДО вставки —
        // тобто найпростіший спосіб дістати ключ тут не працює. Саме тому
        // мапа збирається по ходу, а не «з того, що вже було».
        Assert.Equal("7009999", Assert.Single(Audited()).RowKey);

        // Комірки не існувало — «було» лишається порожнім чесно: незаповнена
        // комірка не матеріалізується взагалі (`ФВ-3.8`).
        Assert.Null(Assert.Single(Audited()).OldValue);
    }

    [Theory]
    [InlineData(PeriodState.Open, false)]
    [InlineData(PeriodState.Grace, true)]
    [InlineData(PeriodState.Closed, false)] // ✎ access-med AC-3: без сліду обходу закритого періоду — як на main
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "D-70")]
    public async Task IsLateEdit_обчислюється_за_станом_періоду(PeriodState state, bool expected)
    {
        _periods.FindPeriodStateAsync(700L, Period, Arg.Any<CancellationToken>())
                .Returns((PeriodState?)state);

        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 7m)])),
            CancellationToken.None);

        // ⛔ Тут стояв літерал `false`, при тому що `Period.IsLateEditWindow`
        // існував і не мав жодного читача: пізніх правок у журналі не бувало
        // ніколи (директива №09 `W8` п.6). `Reopen` теж сюди входить — він
        // переводить період саме в `Grace`.
        Assert.Equal(expected, Assert.Single(Audited()).IsLateEdit);

        await _cells.Received(1).ApplyAsync(
            Arg.Is<CellChangeSet>(c => c.IsLateEdit == expected), Arg.Any<CancellationToken>());
    }

    /// <summary>✎ access-med AC-3 (M3): закритий період «пізній» лише для обходу адміністратора (слід у журналі запиту).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task IsLateEdit_закритий_період_пізній_лише_за_слідом_обходу_адміністратора()
    {
        var journal = new AdminBypassJournal();
        var admin = new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = "adm", UserId = 9, SecurityStamp = "s",
            Permissions = new HashSet<string> { "Registry.View", "Document.View", AccessProfile.AdministerAllPermission },
            Grants = new Dictionary<string, GrantLevel>(), Denies = new HashSet<string>(), RoleIds = new HashSet<int>(),
        }.ForAdministrator(new HashSet<int> { AccessBuilder.ProjectId }, journal);
        Assert.True(admin.Bypasses(AdminBypassKind.ClosedPeriod, AccessBuilder.ProjectId, 0, new PeriodKey(Period)));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(admin);
        _periods.FindPeriodStateAsync(700L, Period, Arg.Any<CancellationToken>()).Returns((PeriodState?)PeriodState.Closed);

        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 7m)])),
            CancellationToken.None);

        Assert.True(Assert.Single(Audited()).IsLateEdit);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Аудит_комірки_несе_CorrelationId_запиту()
    {
        // ⛔ L6-14: `aud.CellChange.CorrelationId` був `null` на кожному рядку —
        // правку в журналі не було чим зв'язати з логом сервера й відповіддю.
        _user.CorrelationId.Returns("req-l6-14");

        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 7m)])),
            CancellationToken.None);

        Assert.Equal("req-l6-14", Assert.Single(Audited()).CorrelationId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Аудит_комірки_поза_запитом_пишеться_без_кореляції()
    {
        // ⚠ Поза запитом (фонова задача без автора) `ICurrentUser.CorrelationId`
        // за контрактом кидає — запис від цього не мусить падати.
        _user.CorrelationId.Returns(_ => throw new InvalidOperationException("поза запитом"));

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 7m)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        Assert.Null(Assert.Single(Audited()).CorrelationId);
    }

    /// <summary>Рішення на комірку <c>Volume</c> рядка 1001 — правка погоджувача поданого аркуша (D-442).</summary>
    private void VolumeDecision(EditDecision decision)
        => _access.CanEditCellsAsync(
                   Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(),
                   Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<CellAddress, EditDecision>
               {
                   [new CellAddress(PeriodKey.Parse(Period), 1001L, VolumeColumnId)] = decision,
               });

    /// <summary>
    /// D-442: погоджувач поточного кроку править поданий аркуш — під блокуванням аркуш <c>Submitted</c>,
    /// рішення «чия черга» перечитано й досі його, журнал — <c>ApproverEdit</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація: у <c>BuildAuditRecords</c> лишити <c>request.Origin</c> — у журналі <c>UserEdit</c>, тест
    /// червоний; у <c>EnsureSheetStillEditableAsync</c> прибрати гілку погоджувача — 403 DocumentSubmitted.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-442")]
    public async Task D442_погоджувач_поточного_кроку_пише_з_позначкою_правки_погоджувача()
    {
        VolumeDecision(EditDecision.AllowByApprover());
        _gate.EnterEditAsync(700, 1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(DocumentStatus.Submitted);
        _access.CanApproveAsync(Arg.Any<AccessProfile>(), 700, 1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Allow());
        _cells.ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<long, string> { [1001L] = "0x0B" });

        var response = await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 7m)])),
            CancellationToken.None);

        Assert.Equal(1, response.AppliedCells);
        Assert.Equal(CellChangeOrigins.ApproverEdit, Assert.Single(Audited()).Origin);

        // ✎ D-442 (борг AN-129): насіння каскаду несе аркуш правки погоджувача — лише з ним задача перерахує
        // формули поданого аркуша до затвердження. Мутація: не передати `context.ApproverEdit` у
        // `BuildRecalculationSeeds` — поля немає, тест червоний.
        var seed = Assert.Single(RecalculationSeedsJson());
        Assert.Equal(1, seed.GetProperty("ApproverSheetDefId").GetInt32());
    }

    /// <summary>D-442: звичайна правка чернетки — насіння без позначки погоджувача, форма JSON та сама.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-442")]
    public async Task D442_звичайна_правка_ставить_насіння_без_позначки_погоджувача()
    {
        await Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 7m)])),
            CancellationToken.None);

        var seed = Assert.Single(RecalculationSeedsJson());
        Assert.False(seed.TryGetProperty("ApproverSheetDefId", out _));
    }

    /// <summary>Елементи масиву <c>Cells</c> останньої постановки перерахунку, як їх серіалізує черга.</summary>
    private List<System.Text.Json.JsonElement> RecalculationSeedsJson()
    {
        var payload = _jobs.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
            .Select(c => c.GetArguments()[1])
            .Last();

        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(payload));

        return [.. json.RootElement.GetProperty("Cells").EnumerateArray().Select(e => e.Clone())];
    }

    /// <summary>
    /// D-442: між рішенням і блокуванням крок погоджено (черга перейшла далі) — повторна перевірка під
    /// блокуванням відхиляє правку тією самою відмовою <c>DocumentSubmitted</c>; ні запису, ні журналу.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація: у <c>EnsureSheetStillEditableAsync</c> не кликати <c>CanApproveAsync</c> (довіряти рішенню
    /// поза транзакцією) — правка проходить, тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-442")]
    public async Task D442_черга_перейшла_під_блокуванням_правку_погоджувача_відхилено()
    {
        VolumeDecision(EditDecision.AllowByApprover());
        _gate.EnterEditAsync(700, 1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(DocumentStatus.Submitted);
        _access.CanApproveAsync(Arg.Any<AccessProfile>(), 700, 1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
               .Returns(EditDecision.Deny(EditDenyReason.NoGrant));

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 7m)])),
            CancellationToken.None));

        Assert.Equal(nameof(EditDenyReason.DocumentSubmitted), ex.Details?["reason"]?.ToString());
        await _cells.DidNotReceive().ApplyAsync(Arg.Any<CellChangeSet>(), Arg.Any<CancellationToken>());
        await _audit.DidNotReceive().WriteCellChangesAsync(
            Arg.Any<IReadOnlyList<CellChangeRecord>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// D-442: звичайний дозвіл (не роль погоджувача) на аркуш, що під блокуванням виявився поданим, —
    /// відмова, як і доти, без читання маршруту.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-442")]
    public async Task D442_не_погоджувач_на_поданому_під_блокуванням_відхиляється_без_читання_маршруту()
    {
        VolumeDecision(EditDecision.Allow());
        _gate.EnterEditAsync(700, 1, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
             .Returns(DocumentStatus.Submitted);

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(
            Request(new PatchRow("7001001", "0x0A", [new PatchCell("Volume", 7m)])),
            CancellationToken.None));

        Assert.Equal(nameof(EditDenyReason.DocumentSubmitted), ex.Details?["reason"]?.ToString());
        await _access.DidNotReceive().CanApproveAsync(
            Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ D-447: імпорт погоджувача поточного кроку на поданому аркуші, рядок перезаписано поверх чужої правки
    /// (AN-114/D-338) — у журналі ОБИДВІ позначки: <c>Origin = ApproverEdit</c> і <c>IsOverwrite = true</c>.
    /// Рядок без згоди на перезапис — <c>ApproverEdit</c> без позначки перезапису.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутація: у <c>BuildAuditRecords</c> не передати <c>IsOverwrite</c> (або лишити умову
    /// <c>!approverEdit</c> у <c>IsOverwriteOf</c>) — перший рядок без позначки, тест червоний; повернути
    /// <c>ImportOverwrite</c> погоджувачу — червоніє <c>Origin</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-447")]
    public void D447_погоджувач_що_перезаписав_чужу_правку_має_обидві_позначки()
    {
        var records = AuditFor(approverEdit: true);

        var overwritten = records.Single(r => r.RowKey == "R1");
        Assert.Equal(CellChangeOrigins.ApproverEdit, overwritten.Origin);
        Assert.True(overwritten.IsOverwrite);

        var plain = records.Single(r => r.RowKey == "R2");
        Assert.Equal(CellChangeOrigins.ApproverEdit, plain.Origin);
        Assert.False(plain.IsOverwrite);
    }

    /// <summary>
    /// ✎ D-447: звичайний імпорт (не погоджувач) — походження перезапису лишається <c>ImportOverwrite</c>, як
    /// до D-447 (фільтри й читачі журналу не ламаються), і прапорець <c>IsOverwrite</c> теж стоїть.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Decision", "D-447")]
    public void D447_звичайний_перезапис_лишає_ImportOverwrite_і_ставить_прапорець()
    {
        var records = AuditFor(approverEdit: false);

        var overwritten = records.Single(r => r.RowKey == "R1");
        Assert.Equal(CellChangeOrigins.ImportOverwrite, overwritten.Origin);
        Assert.True(overwritten.IsOverwrite);

        var plain = records.Single(r => r.RowKey == "R2");
        Assert.Equal(CellChangeOrigins.Import, plain.Origin);
        Assert.False(plain.IsOverwrite);
    }

    /// <summary>
    /// Журнал імпорту двох рядків (<c>R1</c> перезаписано за згодою, <c>R2</c> — ні): оновлення в <c>R1</c> і
    /// очищення в <c>R2</c>, щоб обидві гілки <c>BuildAuditRecords</c> (upsert і delete) були під перевіркою.
    /// </summary>
    private static List<CellChangeRecord> AuditFor(bool approverEdit)
    {
        var period = PeriodKey.Parse(Period);
        var r1 = new CellAddress(period, 1001L, VolumeColumnId);
        var r2 = new CellAddress(period, 1002L, VolumeColumnId);

        var records = PatchCellsHandler.BuildAuditRecords(
            new PatchCellsRequest(TableInstance, Period, CellChangeOrigins.Import, []),
            [new CellRecord(r1, 3, new CellValueData { ValueNumeric = 7m })],
            [r2],
            userId: 1,
            now: new DateTime(2026, 10, 24, 10, 0, 0, DateTimeKind.Utc),
            documentId: 700,
            rowKeyById: new Dictionary<long, string> { [1001L] = "R1", [1002L] = "R2" },
            previous: new Dictionary<CellAddress, CellValueData>
            {
                [r1] = new() { ValueNumeric = 5m },
                [r2] = new() { ValueNumeric = 9m },
            },
            isLateEdit: false,
            correlationId: null,
            overwrittenRowKeys: new HashSet<string>(StringComparer.Ordinal) { "R1" },
            approverEdit: approverEdit);

        Assert.Equal(2, records.Count);
        return records;
    }

    /// <summary>Записи, які обробник віддав у журнал аудиту.</summary>
    private IReadOnlyList<CellChangeRecord> Audited()
    {
        var call = _audit.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteCellChangesAsync));

        return (IReadOnlyList<CellChangeRecord>)call.GetArguments()[0]!;
    }

    /// <summary>Додає таблицю з одним правилом валідації у знімок метаданих.</summary>
    private void WithRule(ValidationSeverity severity, byte scope, string expression)
    {
        var column = new ColumnDef(
            tableDefId: 3, EcrCode.Create("Volume"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Volume" }), 1, CellDataType.Decimal);
        SetId(column, VolumeColumnId);

        var sheet = new SheetDef(
            templateVersionId: 2, EcrCode.Create("Water"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Water" }), 1);

        var table = new TableDef(
            sheetDefId: 1, EcrCode.Create("Main"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Main" }), 1,
            TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(table, 3);

        table.AddColumn(column);
        table.AddValidationRule(new ValidationRule(
            tableDefId: 3, EcrCode.Create("RULE"), severity, scope, expression,
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Порушено RULE" })));
        sheet.AddTable(table);

        _metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(
                TemplateVersionId: 2, PresentationRevision: 0, Sheets: [sheet],
                ColumnsById: new Dictionary<int, ColumnDef> { [VolumeColumnId] = column },
                RowsByKey: new Dictionary<(int, string), RowDef>()));
    }
}
