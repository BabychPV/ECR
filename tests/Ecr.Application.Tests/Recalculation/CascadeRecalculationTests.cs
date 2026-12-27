using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Recalculation;

/// <summary>
/// Каскадний перерахунок формул шаблону — від правки комірки до нового числа.
/// </summary>
/// <remarks>
/// ⛔ `A7-63` у своїй найтихішій формі: <c>RecalculateAsync</c> був
/// заглушкою (<c>return Task.CompletedTask</c>), граф залежностей не
/// зберігався, а перекласти його на план перерахунку не було чим. Правка
/// комірки не міняла жодного похідного числа, і жодна помилка про це не
/// повідомляла — саме так виглядає неправильна звітність, яку помічають через
/// місяць на звірці.
/// </remarks>
public sealed class CascadeRecalculationTests
{
    private const long TableInstance = 500;
    private const long DocumentId = 700;
    private const int Version = 1;
    private static readonly PeriodKey Period = new(202601);

    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();

    // ⚠ Порожній довідник за замовчуванням: тести цього класу — про КАСКАД
    // (яка формула перерахувалась чому), а не про конверсію одиниць.
    private readonly IUnitCatalog _units = Substitute.For<IUnitCatalog>();

    /// <summary>Шапка документа — тести цього файлу її не читають.</summary>
    private readonly IDocumentHeaderStore _headers = CreateHeaderStore();

    private static IDocumentHeaderStore CreateHeaderStore()
    {
        var store = Substitute.For<IDocumentHeaderStore>();
        store.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());
        return store;
    }

    private TableDef _table = null!;
    private int _janId;
    private int _febId;
    private int _totalId;
    private int _formulaId;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Правка_комірки_перераховує_похідну()
    {
        // ⛔ Головне твердження: до виправлення тут не записувалося НІЧОГО.
        Arrange(jan: 10m, feb: 5m);

        var written = await Service().RecalculateAsync(TableInstance, Dirty(_janId), CancellationToken.None);

        Assert.Equal(1, written);

        var upsert = Assert.Single(Applied());
        Assert.Equal(_totalId, upsert.Address.ColumnDefId);
        Assert.Equal(15m, upsert.Value.ValueNumeric);

        // ⚠ Значення позначене обчисленим: інакше воно виглядало б як
        // введене людиною, і наступна правка «поверх» не мала б жодної
        // ознаки конфлікту (`R-A2`).
        Assert.True(upsert.Value.IsCalculated);
    }

    /// <summary>
    /// Аудит L2-03 (передано в AN-38): цикл цілей перерахунку перевіряє токен.
    /// </summary>
    /// <remarks>
    /// ⛔ Що було. Процесорна фаза (`foreach (var formulaId in targets) … Evaluate`)
    /// токена не перевіряла взагалі: межа `MaxDuration` і запит скасування лише
    /// «просили» зупинитися, а задача рахувала далі й писала результат.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Скасування_перед_циклом_цілей_зупиняє_перерахунок_без_запису()
    {
        Arrange(jan: 10m, feb: 5m);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Service(cts).RecalculateAsync(TableInstance, Dirty(_janId), cts.Token));

        Assert.DoesNotContain(_cells.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(ICellStore.ApplyBatchAsync));
    }

    /// <summary>
    /// ПРИЙМАЛЬНА RC14 P2-D: стирання вхідної комірки лишало стару похідну (EMIS 75 після очистки FUEL).
    /// Формула з Null-результатом не записувалась, тож попереднє обчислене значення жило далі.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Стирання_входу_очищає_раніше_обчислену_похідну()
    {
        Arrange(jan: 0m, feb: 5m, janCleared: true, calculatedTotal: 15m);

        var written = await Service().RecalculateAsync(TableInstance, Dirty(_janId), CancellationToken.None);

        Assert.Equal(1, written);
        var upsert = Assert.Single(Applied());
        Assert.Equal(_totalId, upsert.Address.ColumnDefId);
        Assert.True(upsert.Value.IsEmpty);
        Assert.True(upsert.Value.IsCalculated);
        Assert.True(upsert.Value.IsWellFormed());
    }

    /// <summary>Уже очищена обчислена комірка повторно не пишеться (ідемпотентність, DAT-02).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Стирання_входу_не_пише_вже_очищену_похідну_повторно()
    {
        Arrange(jan: 0m, feb: 5m, janCleared: true);
        // у базі вже очищена обчислена комірка
        var slice = (List<CellRecord>)(await _cells.ReadSliceAsync(TableInstance, CancellationToken.None));
        slice.Add(new CellRecord(
            new CellAddress(Period, 1001, _totalId), _table.Id,
            new CellValueData { IsEmpty = true, IsCalculated = true }));

        var written = await Service().RecalculateAsync(TableInstance, Dirty(_janId), CancellationToken.None);

        Assert.Equal(0, written);
    }

    /// <summary>
    /// Аудит 2026-10-09c, C1-02: число формули з діленням пишеться в масштабі сховища.
    /// </summary>
    /// <remarks>
    /// ⛔ Що було. <c>[Jan] / 3</c> давало 28 знаків, і саме вони йшли в
    /// <c>upsert</c> і в контекст залежних формул, хоча база тримає 16
    /// (<c>decimal(34,16)</c>, округлення від нуля).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "DAT-02")]
    public async Task Формула_з_діленням_пишеться_в_масштабі_сховища()
    {
        Arrange(jan: 2m, feb: 0m, expression: "[Jan] / 3");

        await Service().RecalculateAsync(TableInstance, Dirty(_janId), CancellationToken.None);

        var upsert = Assert.Single(Applied());
        Assert.Equal(_totalId, upsert.Address.ColumnDefId);
        Assert.Equal(16, upsert.Value.ValueNumeric!.Value.Scale);
        Assert.Equal(0.6666666666666667m, upsert.Value.ValueNumeric);
    }

    /// <summary>
    /// Аудит 2026-10-09c, C1-02: незмінене число формули з діленням не пишеться вдруге.
    /// </summary>
    /// <remarks>
    /// ⛔ Що було. Збережене <c>0.6666666666666667</c> (16 знаків) проти
    /// порахованого <c>0.6666…667</c> (28 знаків) — «інше» на кожному прогоні:
    /// MERGE, рядок аудиту <c>старе = нове</c>, піднятий <c>RowVersion</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "DAT-02")]
    public async Task Формула_з_діленням_незмінна_не_пишеться_вдруге()
    {
        Arrange(jan: 2m, feb: 0m, expression: "[Jan] / 3", calculatedTotal: 0.6666666666666667m);

        var written = await Service().RecalculateAsync(TableInstance, Dirty(_janId), CancellationToken.None);

        Assert.Equal(0, written);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "D-70")]
    public async Task Перерахунок_формули_пише_аудит_з_Origin_Recalculation()
    {
        // ⛔ Q-2xx (аудит фази 3, звітність). До фіксу `RecalculationService`
        // не мав `IAuditWriter` серед залежностей УЗАГАЛІ: похідне число
        // писалося в `doc.CellValue` через `cellStore.ApplyAsync` і жодного
        // разу не потрапляло в `aud.CellChange`. Доведено мутацією: прибрати
        // виклик `audit.WriteCellChangesAsync` у `RecalculationService` — цей
        // тест падає, решта каскадних тестів (які дивляться лише на
        // `cellStore.ApplyAsync`) лишаються зеленими.
        Arrange(jan: 10m, feb: 5m);

        await Service().RecalculateAsync(TableInstance, Dirty(_janId), CancellationToken.None);

        var call = _audit.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteCellChangesAsync));
        var changes = (IReadOnlyList<CellChangeRecord>)call.GetArguments()[0]!;

        var change = Assert.Single(changes);
        Assert.Equal(_totalId, change.Address.ColumnDefId);
        Assert.Equal("15", change.NewValue);

        // ⚠ Origin документований у контракті (`UserEdit | Import |
        // Recalculation | Migration`), але до цього фіксу жоден код його не
        // використовував — рядок нижче тепер перший читач цього значення.
        Assert.Equal("Recalculation", change.Origin);

        // ⚠ Автор — система (SystemUserId = 0), не той, хто правив вхідну
        // комірку: підставити людину означало б записати в аудит, що вона
        // власноруч ввела число, якого не вводила.
        Assert.Equal(0, change.ChangedByUserId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Формула_на_НЕобчислюваній_колонці_мовчки_затирає_введене_оператором()
    {
        // ⛔ ЦІНА дефекту, який лагодить `ECR-TMPL-4227`, — у чистому вигляді.
        // Колонка `Total` має тип `Decimal`, тобто НЕ обчислювана: `EditRules`
        // дістає `ColumnIsComputed = false` і пускає оператора всередину. Він
        // уводить 999, бачить 999 на екрані — а найближчий перерахунок кладе
        // туди 15 (`[Jan] + [Feb]`) і йде далі. Ні помилки, ні попередження:
        // число оператора зникає, і єдиний слід — рядок аудиту з автором
        // «система».
        //
        // ⚠ Цей тест ЗЕЛЕНИЙ і до фіксу, і після: фікс стоїть на межі
        // КОНФІГУРАЦІЇ (`SaveFormulaDefHandler`), а не в рушії. Рушій і далі
        // пише в колонку, яку йому назвали формулою, — і саме тому таку
        // конфігурацію більше не можна завести. Твердження тут не «код
        // виправлено», а «ось що втрачається, якщо його завести».
        Arrange(jan: 10m, feb: 5m, operatorTotal: 999m);

        // Ланка перша: тип колонки → дозвіл оператора. Без неї це був би
        // тест про перерахунок, а не про втрату.
        var totalColumn = _table.Columns.Single(c => c.Id == _totalId);
        Assert.False(totalColumn.IsComputed);

        var profile = new AccessBuilder()
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Manage)
            .Build();

        Assert.Equal(
            EditDenyReason.None,
            EditRules.CanEdit(profile, AccessBuilder.Cell(computed: totalColumn.IsComputed)).Reason);

        // Ланка друга: перерахунок пише в ту саму колонку.
        var written = await Service().RecalculateAsync(TableInstance, Dirty(_janId), CancellationToken.None);

        Assert.Equal(1, written);

        var upsert = Assert.Single(Applied());
        Assert.Equal(_totalId, upsert.Address.ColumnDefId);
        Assert.Equal(15m, upsert.Value.ValueNumeric);

        // ⛔ ГОЛОВНЕ: у журналі стоїть саме ЗАМІНА введеного числа, а не
        // заповнення порожньої комірки. `999 → 15` рукою системи — це і є
        // тиха втрата даних оператора.
        var call = _audit.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteCellChangesAsync));
        var change = Assert.Single((IReadOnlyList<CellChangeRecord>)call.GetArguments()[0]!);

        Assert.Equal("999", change.OldValue);
        Assert.Equal("15", change.NewValue);
        Assert.Equal(0, change.ChangedByUserId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Правка_комірки_поза_графом_не_перераховує_нічого()
    {
        // ⚠ Інкрементність — це не оптимізація, а вимога: повний перерахунок
        // на кожну правку не вкладається в бюджет (`ФВ-9.4`). Тому правка
        // колонки, від якої не залежить жодна формула, має коштувати нуль.
        Arrange(jan: 10m, feb: 5m);

        var written = await Service()
            .RecalculateAsync(TableInstance, Dirty(_totalId), CancellationToken.None);

        Assert.Equal(0, written);
        await _cells.DidNotReceiveWithAnyArgs().ApplyAsync(null!, default);
        await _cells.DidNotReceiveWithAnyArgs().ApplyBatchAsync(null!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Порожній_набір_змін_не_читає_навіть_структури()
    {
        // ⛔ Порожнє насіння — це «нема чого рахувати», а не «перерахувати
        // все». Зворотне прочитання перетворило б кожен виклик на прогін по
        // всьому документу.
        Arrange(jan: 10m, feb: 5m);

        var written = await Service()
            .RecalculateAsync(TableInstance, new DirtySet(), CancellationToken.None);

        Assert.Equal(0, written);
        await _metadata.DidNotReceiveWithAnyArgs().GetAsync(default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Формула_додана_після_введення_даних_не_потрапляє_в_жоден_dirty_set()
    {
        // ⛔ Найтихіший випадок з усіх: формулу додали в шаблон ПІСЛЯ того, як
        // дані вже введені. Її залежностей у графі ще немає, і жодна правка
        // комірки її не зачепить — тобто інкрементний шлях не перерахує її
        // НІКОЛИ, хоч би скільки разів правили дані.
        Arrange(jan: 10m, feb: 5m, withDependencies: false);

        var written = await Service()
            .RecalculateAsync(TableInstance, Dirty(_janId), CancellationToken.None);

        Assert.Equal(0, written);
        await _cells.DidNotReceiveWithAnyArgs().ApplyAsync(null!, default);
        await _cells.DidNotReceiveWithAnyArgs().ApplyBatchAsync(null!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Повний_перерахунок_рахує_формулу_якої_немає_в_жодному_dirty_set()
    {
        // ⛔ Той самий шаблон, що й у тесті вище: формула, до якої
        // інкрементний шлях не дотягується жодним насінням. Повний
        // перерахунок мусить порахувати її саме тому, що бере формули з
        // ПЛАНУ, а не з насіння.
        Arrange(jan: 10m, feb: 5m, withDependencies: false);

        var written = await Service()
            .RecalculateAllAsync(DocumentId, Period, CancellationToken.None);

        Assert.Equal(1, written);

        var upsert = Assert.Single(Applied());
        Assert.Equal(_totalId, upsert.Address.ColumnDefId);
        Assert.Equal(15m, upsert.Value.ValueNumeric);
        Assert.True(upsert.Value.IsCalculated);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "Q-331")]
    public async Task Повний_перерахунок_із_SheetDefId_пише_лише_формули_свого_аркуша()
    {
        // ⛔ Директива паритету зі старою системою, прогалина 2 (Q-327 →
        // Q-331): кнопка «Recalculate» аркуша мала перераховувати ЛИШЕ цей
        // аркуш, а перераховувала ввесь документ. Два аркуші, кожен зі своєю
        // таблицею й формулою підсумку — `RecalculateAllAsync` із заданим
        // `sheetDefId` має записати РІВНО одну формулу (свого аркуша) і не
        // торкнутися сусідньої, хоч обидві присутні в тому самому документі
        // й періоді.
        var builder = new TemplateBuilder { TemplateVersionId = Version };

        var sheet1 = builder.Sheet("Sheet1");
        var table1 = builder.Table(sheet1, "Main1");
        var jan1 = builder.Column(table1, "Jan", isMonthColumn: true);
        var feb1 = builder.Column(table1, "Feb", isMonthColumn: true);
        var total1 = builder.Column(table1, "Total");
        builder.Row(table1, "R1", 1);
        builder.Formula(table1, "[Jan] + [Feb]", column: total1);

        var sheet2 = builder.Sheet("Sheet2");
        var table2 = builder.Table(sheet2, "Main2");
        var jan2 = builder.Column(table2, "Jan", isMonthColumn: true);
        var feb2 = builder.Column(table2, "Feb", isMonthColumn: true);
        var total2 = builder.Column(table2, "Total");
        builder.Row(table2, "R1", 1);
        builder.Formula(table2, "[Jan] + [Feb]", column: total2);

        var snapshot = builder.Build();
        _metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);

        const long instance1 = 700;
        const long instance2 = 701;
        const long row1Id = 9001;
        const long row2Id = 9002;

        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([
                new TableInstanceRef(instance1, DocumentId, table1.Id, Version, Period.Value),
                new TableInstanceRef(instance2, DocumentId, table2.Id, Version, Period.Value),
            ]);

        _rows.GetRowIdsBatchAsync(
                Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [instance1] = new Dictionary<string, long> { ["R1"] = row1Id },
                [instance2] = new Dictionary<string, long> { ["R1"] = row2Id },
            });

        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [instance1] =
                [
                    new CellRecord(new CellAddress(Period, row1Id, jan1.Id), table1.Id, new CellValueData { ValueNumeric = 10m }),
                    new CellRecord(new CellAddress(Period, row1Id, feb1.Id), table1.Id, new CellValueData { ValueNumeric = 5m }),
                ],
                [instance2] =
                [
                    new CellRecord(new CellAddress(Period, row2Id, jan2.Id), table2.Id, new CellValueData { ValueNumeric = 100m }),
                    new CellRecord(new CellAddress(Period, row2Id, feb2.Id), table2.Id, new CellValueData { ValueNumeric = 50m }),
                ],
            });

        // ⚠ Обидва формула-ребра — інакше «формула, додана після введення
        // даних» (інший тест цього класу) заперечила б і повний прогін тут
        // теж узяв би формули з насіння, а не з плану; це навмисно НЕ той
        // сценарій.
        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns([]);

        var written = await Service()
            .RecalculateAllAsync(DocumentId, Period, CancellationToken.None, sheetDefId: sheet1.Id);

        // ⛔ ГОЛОВНЕ ТВЕРДЖЕННЯ: рівно ОДНА комірка записана — формула
        // аркуша `sheet1`. Формула `sheet2` (`formula2`) НЕ порахована, хоч
        // її входи (`jan2`/`feb2`) присутні й прочитані так само, як і
        // раніше (компроміс Q-331: звужується запис, не читання).
        Assert.Equal(1, written);

        var upsert = Assert.Single(Applied());
        Assert.Equal(table1.Id, upsert.TableDefId);
        Assert.Equal(total1.Id, upsert.Address.ColumnDefId);
        Assert.Equal(15m, upsert.Value.ValueNumeric);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Повний_перерахунок_документа_без_екземплярів_нічого_не_читає()
    {
        // ⚠ Документа за цей період немає — рахувати нема де. Це не помилка:
        // прогін запускають і на документ, у якому за період ще нічого не
        // заведено.
        Arrange(jan: 10m, feb: 5m);
        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([]);

        var written = await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None);

        Assert.Equal(0, written);
        await _metadata.DidNotReceiveWithAnyArgs().GetAsync(default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task Кілька_таблиць_документа_читаються_одним_пакетним_запитом()
    {
        // ⛔ Q-166 (аудит фази 2, продуктивність): цей прогін виконується на
        // КОЖНЕ редагування комірки (через `FormulaRecalculationJob`), а не
        // лише на повний перерахунок — запит на кожну таблицю окремо тут
        // коштує найдорожче серед усіх знахідок цього виміру. Друга таблиця
        // навмисно НЕ з `_table.Id`: інакше вона перезаписала б перший запис
        // у `rowIdsByTable` (індекс за `TableDefId`, не за екземпляром) і
        // зробила б це тим самим тестом, що й для однієї таблиці.
        Arrange(jan: 10m, feb: 5m);

        const long secondInstance = 501;
        const int secondTableDefId = 999;
        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([
                new TableInstanceRef(TableInstance, DocumentId, _table.Id, Version, Period.Value),
                new TableInstanceRef(secondInstance, DocumentId, secondTableDefId, Version, Period.Value),
            ]);

        await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None);

        // Два незалежні проходи існували вже ДО фіксу (побудова плану в
        // RunAsync і завантаження значень у LoadValuesAsync) — Q-166 не про
        // їх злиття, а про те, що кожен із них ходив у базу окремо НА КОЖНУ
        // таблицю. O2 злив і їх: завантаження поточного періоду бере рядки,
        // уже прочитані для плану, — один пакетний виклик на прогін.
        await _rows.Received(1).GetRowIdsBatchAsync(
            Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await _cells.Received(1).ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());

        await _rows.DidNotReceive().GetRowIdsAsync(
            Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await _cells.DidNotReceive().ReadSliceAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Предикатна_формула_рахує_суму_рядків_що_задовольняють_умову()
    {
        // ⛔ Директива №11, T12 (`#26`). До цієї правки формула з предикатом
        // динамічного діапазону виключалася з каскаду ЯВНО, а не через
        // якийсь дефект: обчислити її не було чим — єдина тодішня
        // реалізація (`SliceEvaluationContext.GetCellsByPredicate`) повертала
        // `#REF` безумовно. Правка комірки в динамічній таблиці НЕ давала
        // жодного нового числа в підсумку — той самий клас мовчазної
        // відмови, що й `A7-63`, лише вужчий.
        var s = ArrangePredicateScenario();

        var dirty = new DirtySet();
        dirty.Add(new CellAddress(Period, s.Row1Id, s.AmountId));

        var written = await Service()
            .RecalculateAsync(s.ItemsInstance, dirty, CancellationToken.None);

        Assert.Equal(1, written);

        var upsert = Assert.Single(Applied());
        Assert.Equal(s.TotalId, upsert.Address.ColumnDefId);

        // 100 (r1, W-01) + 25 (r3, W-01) — r2 (W-02, 500) не задовольняє умову.
        Assert.Equal(125m, upsert.Value.ValueNumeric);
        Assert.True(upsert.Value.IsCalculated);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public async Task Предикат_без_жодного_відповідного_рядка_дає_нуль_а_не_REF()
    {
        // ⚠ Порожня множина — не помилка (02b §6.1): документ, де жоден
        // рядок динамічної таблиці не задовольняє умову, — нормальний
        // документ. `SUM` над порожньою групою дає 0, а не `#REF` і не
        // пропуск запису.
        var s = ArrangePredicateScenario(row1WasteType: "W-02", row3WasteType: "W-02");

        var dirty = new DirtySet();
        dirty.Add(new CellAddress(Period, s.Row1Id, s.AmountId));

        var written = await Service()
            .RecalculateAsync(s.ItemsInstance, dirty, CancellationToken.None);

        Assert.Equal(1, written);
        Assert.Equal(0m, Assert.Single(Applied()).Value.ValueNumeric);
    }

    /// <summary>F13: r3 was added after the approval of the month. Its sum leaves the row out until the month is returned to work.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "F13")]
    [InlineData(true, 100)]
    [InlineData(false, 125)]
    public async Task A_sum_of_an_approved_month_leaves_out_the_rows_added_later(bool approved, int expected)
    {
        ArrangePredicateScenario();
        IReadOnlySet<long> late = approved ? new HashSet<long> { 2003 } : new HashSet<long>();
        _rows.GetLateRowIdsAsync(
                Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<PeriodKey>(), Arg.Any<Ecr.Application.Security.LateRowsOf>(), Arg.Any<CancellationToken>())
            .Returns(late);

        await Service(approvedMonth: approved).RecalculateAllAsync(DocumentId, Period, CancellationToken.None, writeApproved: true);

        Assert.Equal((decimal?)expected, Assert.Single(Applied()).Value.ValueNumeric);
    }

    /// <summary>F13: a copy of a sheet reads the original of another sheet, so its sum leaves the late row out like the original does.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "F13")]
    public async Task The_sum_on_a_copy_of_a_sheet_leaves_out_the_late_rows_like_the_one_on_the_original()
    {
        const long copyInstance = 512;
        const long copyRow = 3002;
        var s = ArrangePredicateScenario(ownSheet: true);
        var tables = await _rows.GetTableInstancesAsync(DocumentId, Period, CancellationToken.None);
        var rows = await _rows.GetRowIdsBatchAsync([], Period, CancellationToken.None);
        var cells = await _cells.ReadSlicesAsync([], Period, CancellationToken.None);
        IReadOnlyList<TableInstanceRef> withCopy =
            [.. tables, tables.Single(t => t.TableInstanceId == s.SummaryInstance) with { TableInstanceId = copyInstance, SheetCopyId = 77 }];
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowsWithCopy =
            new Dictionary<long, IReadOnlyDictionary<string, long>>(rows) { [copyInstance] = new Dictionary<string, long> { ["totals"] = copyRow } };
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cellsWithCopy =
            new Dictionary<long, IReadOnlyList<CellRecord>>(cells) { [copyInstance] = [] };
        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(withCopy);
        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(rowsWithCopy);
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(cellsWithCopy);
        IReadOnlySet<long> late = new HashSet<long> { 2003 };
        _rows.GetLateRowIdsAsync(
                Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<PeriodKey>(), Arg.Any<Ecr.Application.Security.LateRowsOf>(), Arg.Any<CancellationToken>())
            .Returns(late);

        await Service(approvedMonth: true).RecalculateAllAsync(DocumentId, Period, CancellationToken.None, writeApproved: true);

        var sums = _cells.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICellStore.ApplyBatchAsync))
            .SelectMany(c => (IReadOnlyCollection<CellChangeSet>)c.GetArguments()[0]!)
            .SelectMany(set => set.Upserts)
            .ToDictionary(c => c.Address.TableRowId, c => c.Value.ValueNumeric);
        Assert.Equal((2, (decimal?)100m, (decimal?)100m), (sums.Count, sums.GetValueOrDefault(3001), sums.GetValueOrDefault(copyRow)));
    }

    /// <summary>Ідентифікатори, зібрані <see cref="ArrangePredicateScenario"/>.</summary>
    private sealed record PredicateScenario(
        long ItemsInstance, int ItemsTableId, int WasteTypeId, int AmountId, long Row1Id,
        long SummaryInstance, int TotalId);

    /// <summary>
    /// Динамічна таблиця <c>Items</c> (три рядки: два <c>W-01</c>, один
    /// <c>W-02</c>) і фіксована <c>Summary</c> з формулою-підсумком
    /// <c>SUM([Items].[WHERE [WasteType] = 'W-01'].[Amount])</c> — той самий
    /// вираз, яким директива й тест рушія (`DynamicPredicateTests`)
    /// ілюструють предикат. Обидві таблиці — на одному аркуші: посилання
    /// між ними синхронне, не крос-аркушне (`IsCrossSheet` тут ні до чого).
    /// </summary>
    private PredicateScenario ArrangePredicateScenario(
        string row1WasteType = "W-01", string row3WasteType = "W-01", bool ownSheet = false)
    {
        const long itemsInstance = 510;
        const long summaryInstance = 511;
        const long row1Id = 2001;
        const long row2Id = 2002;
        const long row3Id = 2003;
        const long summaryRowId = 3001;

        var builder = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = builder.Sheet("Waste");

        var items = builder.Table(sheet, "Items", TableRowMode.Dynamic);
        var wasteType = builder.Column(items, "WasteType", CellDataType.Lookup);
        var amount = builder.Column(items, "Amount");

        var summary = builder.Table(ownSheet ? builder.Sheet("Totals") : sheet, "Summary");
        builder.Row(summary, "totals", 1);
        var total = builder.Column(summary, "TotalW01");

        var formula = new FormulaDef(
            summary.Id, FormulaScope.Column,
            (ownSheet ? "SUM([Waste]." : "SUM(") + "[Items].[WHERE [WasteType] = 'W-01'].[Amount])", ExpressionDialect.Template);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(formula, 200);
        typeof(FormulaDef).GetProperty(nameof(FormulaDef.ColumnDefId))!.SetValue(formula, total.Id);
        summary.AddFormula(formula);

        var snapshot = builder.Build();
        _metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);

        _rows.ResolveTableInstanceAsync(itemsInstance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(itemsInstance, DocumentId, items.Id, Version, Period.Value));

        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([
                new TableInstanceRef(itemsInstance, DocumentId, items.Id, Version, Period.Value),
                new TableInstanceRef(summaryInstance, DocumentId, summary.Id, Version, Period.Value),
            ]);

        _rows.GetRowIdsBatchAsync(
                Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [itemsInstance] = new Dictionary<string, long>
                {
                    ["r1"] = row1Id, ["r2"] = row2Id, ["r3"] = row3Id,
                },
                [summaryInstance] = new Dictionary<string, long> { ["totals"] = summaryRowId },
            });

        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [itemsInstance] =
                [
                    new CellRecord(
                        new CellAddress(Period, row1Id, wasteType.Id), items.Id,
                        new CellValueData { ValueString = row1WasteType }),
                    new CellRecord(
                        new CellAddress(Period, row1Id, amount.Id), items.Id,
                        new CellValueData { ValueNumeric = 100m }),
                    new CellRecord(
                        new CellAddress(Period, row2Id, wasteType.Id), items.Id,
                        new CellValueData { ValueString = "W-02" }),
                    new CellRecord(
                        new CellAddress(Period, row2Id, amount.Id), items.Id,
                        new CellValueData { ValueNumeric = 500m }),
                    new CellRecord(
                        new CellAddress(Period, row3Id, wasteType.Id), items.Id,
                        new CellValueData { ValueString = row3WasteType }),
                    new CellRecord(
                        new CellAddress(Period, row3Id, amount.Id), items.Id,
                        new CellValueData { ValueNumeric = 25m }),
                ],
                [summaryInstance] = [],
            });

        // ⚠ RowKey = null: залежність без конкретного рядка — саме так граф
        // кодує предикат динамічного діапазону (`RecalculationPlanBuilder.
        // AddCellEdge` трактує це як «залежить від УСІХ рядків таблиці»).
        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(
        [
            FormulaDependency.ForFormula(
                formula.Id, dependsOnKind: 0, items.Id, rowKey: null, amount.Id,
                filterJson: "{\"where\":\"[WasteType] = 'W-01'\"}", periodOffset: null, sortOrder: 0),
        ]);

        return new PredicateScenario(
            itemsInstance, items.Id, wasteType.Id, amount.Id, row1Id, summaryInstance, total.Id);
    }

    /// <summary>Змінена комірка першого рядка в заданій колонці.</summary>
    private static DirtySet Dirty(int columnDefId)
    {
        var dirty = new DirtySet();
        dirty.Add(new CellAddress(Period, 1001, columnDefId));

        return dirty;
    }

    private RecalculationService Service(CancellationTokenSource? cancelOnPeriod = null, bool approvedMonth = false)
    {
        _units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        // ⚠ Реальні межі періоду, а не заглушка, що повертає null: календарний
        // контекст (PeriodOf) резолвиться через IPeriodStore, а не арифметикою
        // з PeriodKey (Q-221) — без цього стабу RunAsync падає з
        // DomainException "періоду не існує" ще ДО того, як дійде до каскаду,
        // який ці тести й перевіряють.
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(DocumentId, Period.Value, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Межі періоду читаються останніми перед циклом цілей — звідси
                // зручно «натиснути стоп» рівно між підготовкою й обчисленням.
                cancelOnPeriod?.Cancel();
                return new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
            });

        if (approvedMonth)
        {
            periods.FindEvaluationStateAsync(DocumentId, Period.Value, Arg.Any<CancellationToken>())
                .Returns(new PeriodEvaluationState(PeriodState.Open, AwaitingOpen: false, HasApprovedSheet: true));
        }

        // ⛔ `DAT-02` п. 4 (`S-04`): запис і аудит перерахунку тепер ідуть
        // через `IUnitOfWork.ExecuteInTransactionAsync`. Без цього налаштування
        // NSubstitute повертає typed-default (`Task.CompletedTask`) і НІКОЛИ не
        // викликає передане замикання — тобто жодна перевірка нижче
        // (`ApplyAsync`, аудит) не виконалась би НАСПРАВДІ, а тести мовчки
        // перестали б щось доводити. Той самий прийом, що в `PatchCellsTests`.
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        return new(
            _cells, _rows, periods, _metadata, _versions, new RealFormulaEngine(), _units,
            Substitute.For<IRegistryStore>(),
            _headers,
            _audit,
            new TestClock(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            _uow, Substitute.For<Ecr.Application.Ports.ISheetEditGate>());
    }

    /// <summary>Комірки, які служба віддала на запис.</summary>
    private IReadOnlyList<CellRecord> Applied()
    {
        // O2: документо-період пишеться ОДНИМ пакетом (`ApplyBatchAsync`), і
        // саме один виклик тут і вимагається.
        var call = _cells.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(ICellStore.ApplyBatchAsync));

        return [.. ((IReadOnlyCollection<CellChangeSet>)call.GetArguments()[0]!).SelectMany(set => set.Upserts)];
    }

    /// <summary>
    /// Таблиця з двома місяцями і підсумком; підсумок — формула колонки.
    /// </summary>
    /// <param name="jan">Значення січня.</param>
    /// <param name="feb">Значення лютого.</param>
    /// <param name="withDependencies">
    /// <c>false</c> — граф залежностей формули порожній: саме так виглядає
    /// формула, додана в шаблон після того, як дані вже введені.
    /// </param>
    /// <param name="operatorTotal">
    /// Значення, яке оператор УЖЕ ввів у колонку підсумку руками
    /// (<c>IsCalculated = false</c>); <c>null</c> — комірка порожня. Колонка
    /// має тип <c>Decimal</c>, тож ручний ввід у неї дозволений — саме на
    /// цьому й тримається сценарій тихої втрати.
    /// </param>
    /// <param name="janCleared"><c>true</c> — січень стерто (явна порожнеча).</param>
    /// <param name="calculatedTotal">Раніше обчислений формулою підсумок, що лежить у базі.</param>
    /// <param name="expression">Вираз формули підсумку (за замовчуванням <c>[Jan] + [Feb]</c>).</param>
    private void Arrange(
        decimal jan, decimal feb, bool withDependencies = true, decimal? operatorTotal = null,
        bool janCleared = false, decimal? calculatedTotal = null, string expression = "[Jan] + [Feb]")
    {
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = builder.Sheet("Water");
        _table = builder.Table(sheet, "Main");

        var janColumn = builder.Column(_table, "Jan", isMonthColumn: true);
        var febColumn = builder.Column(_table, "Feb", isMonthColumn: true);
        var totalColumn = builder.Column(_table, "Total");

        builder.Row(_table, "7001001", 1);

        _janId = janColumn.Id;
        _febId = febColumn.Id;
        _totalId = totalColumn.Id;

        var formula = new FormulaDef(_table.Id, FormulaScope.Column, expression, ExpressionDialect.Template);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(formula, 100);
        typeof(FormulaDef).GetProperty(nameof(FormulaDef.ColumnDefId))!.SetValue(formula, _totalId);
        _table.AddFormula(formula);
        _formulaId = formula.Id;

        var snapshot = builder.Build();
        _metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(snapshot);

        _rows.ResolveTableInstanceAsync(TableInstance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(TableInstance, DocumentId, _table.Id, Version, Period.Value));

        _rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, long> { ["7001001"] = 1001 });

        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns([new TableInstanceRef(TableInstance, DocumentId, _table.Id, Version, Period.Value)]);

        // ⛔ Q-166: службу перемкнуто на пакетні методи (`GetRowIdsBatchAsync`,
        // `ReadSlicesAsync`) — фікстура задає ті самі дані, що й одиничні
        // виклики вище, лише в пакетній формі. Одиничні мокуються теж:
        // `ResolveTableInstanceAsync`-шлях (не всі тести проходять через
        // `LoadPeriodAsync`) досі може їх торкатися.
        _rows.GetRowIdsBatchAsync(
                Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [TableInstance] = new Dictionary<string, long> { ["7001001"] = 1001 },
            });

        // ⚠ Зріз складається один раз і віддається обома формами читання:
        // введене оператором значення підсумку має бути видиме і там, і там,
        // інакше «затирання» не відрізнялося б від запису в порожню комірку.
        var slice = new List<CellRecord>
        {
            new(
                new CellAddress(Period, 1001, _janId), _table.Id,
                janCleared ? CellValueData.Empty : new CellValueData { ValueNumeric = jan }),
            new(new CellAddress(Period, 1001, _febId), _table.Id, new CellValueData { ValueNumeric = feb }),
        };

        if (calculatedTotal is { } previousTotal)
        {
            // Обчислене формулою раніше значення підсумку (IsCalculated), яке лишилось у базі.
            slice.Add(new CellRecord(
                new CellAddress(Period, 1001, _totalId), _table.Id,
                new CellValueData { ValueNumeric = previousTotal, IsCalculated = true }));
        }

        if (operatorTotal is { } entered)
        {
            // ⛔ `IsCalculated` НЕ виставлено: це число ввела людина. Саме за
            // цією ознакою його й можна було б відрізнити — якби хтось дивився.
            var manual = new CellValueData { ValueNumeric = entered };
            var address = new CellAddress(Period, 1001, _totalId);
            slice.Add(new CellRecord(address, _table.Id, manual));

            _cells.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<CellAddress, CellValueData> { [address] = manual });
        }

        _cells.ReadSliceAsync(TableInstance, Arg.Any<CancellationToken>()).Returns(slice);

        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>>
            {
                [TableInstance] = slice,
            });

        // ⚠ Граф — саме той, який зберігає публікація: формула підсумку
        // залежить від двох місячних колонок того самого рядка.
        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(
            withDependencies
                ?
                [
                    FormulaDependency.ForFormula(_formulaId, 0, _table.Id, "7001001", _janId, null, null, 0),
                    FormulaDependency.ForFormula(_formulaId, 0, _table.Id, "7001001", _febId, null, null, 1),
                ]
                : []);
    }
}
