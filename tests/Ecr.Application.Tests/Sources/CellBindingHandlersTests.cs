// tests/Ecr.Application.Tests/Sources/CellBindingHandlersTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// ✎ D-603 крок 3: обробники API прив'язок комірки місячної колонки до PI — кожна відмова, головний сценарій
/// (M1..M12 рядка одним запитом), «сирий» мапінг і повторне використання наявного, пробний запуск, зміна й зняття.
/// </summary>
/// <remarks>
/// Мутаційні докази (кожен — точковою правкою, червоніє названий тест):
/// <list type="bullet">
/// <item>у <c>CellBindingSupport.RequireBindableColumn</c> прибрати перевірку <c>IsComputed</c> —
/// <see cref="Колонка_формула_409_нічого_не_пише"/>;</item>
/// <item>у <c>CreateCellBindingsHandler</c> прибрати <c>LegacyMappedColumnsAsync</c> —
/// <see cref="Комірка_з_наявним_мапінгом_поля_409"/>;</item>
/// <item>там само завжди заводити новий мапінг — <see cref="Наявний_мапінг_пари_використовується_а_не_заводиться_другий"/>;</item>
/// <item>у <c>UpdateCellBindingHandler</c> не порівнювати <c>RowVersion</c> — <see cref="Зміна_застарілий_rowVersion_409"/>.</item>
/// </list>
/// </remarks>
public sealed class CellBindingHandlersTests
{
    private const int TableId = 40;
    private const int EntityId = 7;
    private const int UserId = 9;
    private const string Row = "FLARE_01";
    private const string Field = "Flare_01.Volume";

    private static readonly DateTime Now = new(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);

    private static readonly string[] PassingMonths = ["M1", "M3", "M5", "M7", "M10", "M11", "M12"];

    private readonly ICellSourceBindingStore _store = Substitute.For<ICellSourceBindingStore>();
    private readonly IFieldMapConversionStore _humanCells = Substitute.For<IFieldMapConversionStore>();
    private readonly ICollectionStore _sources = Substitute.For<ICollectionStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IMonthColumnRouter _router = Substitute.For<IMonthColumnRouter>();
    private readonly Dictionary<int, ColumnDef> _columns = [];
    private readonly List<CellSourceBinding> _added = [];
    private readonly List<StructureChangeRecord> _journal = [];
    private TableDef _table = Table(TableLayoutKind.PerPeriodInstance);
    private int _transactions;

    public CellBindingHandlersTests()
    {
        _user.UserId.Returns(UserId);
        _clock.UtcNow.Returns(Now);
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Integration.Manage").Build());

        for (var m = 1; m <= 12; m++)
        {
            _columns[100 + m] = Column(100 + m, $"M{m}", CellDataType.Decimal, (byte)m);
        }

        _store.FindColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyDictionary<int, ColumnDef>>(
                call.Arg<IReadOnlyCollection<int>>().Where(_columns.ContainsKey).ToDictionary(id => id, id => _columns[id])));
        _store.FindTableAsync(TableId, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<TableDef?>(_table));
        _store.LegacyMappedColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<int>());
        _store.TakenColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<int>());
        _store.ProjectTimeZoneOfTableAsync(TableId, Arg.Any<CancellationToken>()).Returns("Asia/Atyrau");
        _store.ProjectZonesAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<(string Zone, ProjectStatus Status)>());
        _store.TemplateRowExistsAsync(TableId, Row, Arg.Any<CancellationToken>()).Returns(true);
        _store.AddRangeAsync(Arg.Any<IReadOnlyList<CellSourceBinding>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var list = call.Arg<IReadOnlyList<CellSourceBinding>>();
                for (var i = 0; i < list.Count; i++)
                {
                    SetId(list[i], 1000 + i);
                }

                _added.AddRange(list);
                return Task.CompletedTask;
            });

        _humanCells.CountHumanCellsAsync(Arg.Any<IReadOnlyCollection<ConvertedCellTarget>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyDictionary<(int ColumnDefId, string RowKey), int>>(
                call.Arg<IReadOnlyCollection<ConvertedCellTarget>>().ToDictionary(c => (c.ColumnDefId, c.RowKey), _ => 2)));
        _humanCells.KeepHumanCellsAsManualAsync(
                Arg.Any<IReadOnlyCollection<ConvertedCellTarget>>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyDictionary<int, int>>(
                call.Arg<IReadOnlyCollection<ConvertedCellTarget>>().ToDictionary(c => c.BindingId, _ => 3)));

        _sources.FindProjectIdsUsingColumnAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<int>());
        _sources.FindSourceEntityAsync(EntityId, Arg.Any<CancellationToken>())
            .Returns(new SourceEntity(3, "FlareTag", RegistrySourceKind.External));
        _sources.FindColumnUnitIdAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(501);
        _sources.AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var map = call.Arg<EntityFieldMap>();
                SetId(map, 900);
                return Task.FromResult(map);
            });

        _audit.WriteStructureChangeAsync(Arg.Any<StructureChangeRecord>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _journal.Add(call.Arg<StructureChangeRecord>());
                return Task.CompletedTask;
            });

        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                _transactions++;
                await call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>());
            });
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Один_тег_M1_M12_рядка_одним_запитом_сирий_мапінг_заводиться_разом_із_прив_язками()
    {
        var result = await Create().HandleAsync(Command(AllMonths()), CancellationToken.None);

        // Сирий мапінг: адресат — перша колонка, рядка немає (не матеріалізується), одиниці — колонки.
        await _sources.Received(1).AddFieldMapAsync(
            Arg.Is<EntityFieldMap>(m => m.SourceEntityId == EntityId && m.SourceField == Field
                                        && m.TargetColumnDefId == 101 && m.TargetRowKey == null
                                        && m.SourceUnitId == 501 && m.TargetUnitId == 501),
            Arg.Any<CancellationToken>());
        Assert.Equal(1, _transactions);

        Assert.Equal(12, _added.Count);
        Assert.All(_added, b => Assert.Equal((900, TableId, Row, AggregationKind.TimeWeightedAvg, true, true), (
            b.EntityFieldMapId, b.TableDefId, b.RowKey, b.Aggregation, b.AllowManualOverride, b.IsActive)));
        Assert.Equal(Enumerable.Range(101, 12), _added.Select(b => b.ColumnDefId));
        Assert.All(_added, b => Assert.Equal(CellWindowKind.Custom, b.WindowKind));

        Assert.False(result.DryRun);
        Assert.Equal(new CellBindingFieldMapDto(900, EntityId, Field, Created: true, IsActive: true), result.FieldMap);
        Assert.Equal(Enumerable.Range(1, 12), result.Bindings.Select(b => b.MonthNumber!.Value));
        Assert.Equal(Enumerable.Range(1000, 12), result.Bindings.Select(b => b.Id));

        // Журнал: мапінг + 12 прив'язок, усе в одній транзакції.
        Assert.Equal(13, _journal.Count);
        Assert.Equal("ext.EntityFieldMap", _journal[0].EntityType);
        Assert.All(_journal.Skip(1), r => Assert.Equal(("ext.CellSourceBinding", "CreateCellSourceBinding"), (r.EntityType, r.Operation)));

        // Прев'ю — поточний рік у поясі проєкту, вікно «26-те попереднього — 25-те»: березень від 26 лютого.
        Assert.Equal(("Asia/Atyrau", 2026, 12), (result.WindowPreview.TimeZoneId, result.WindowPreview.Year, result.WindowPreview.Months.Count));
        Assert.Equal(("2026-02-26T00:00", "2026-03-26T00:00"), (result.WindowPreview.Months[2].LocalFrom, result.WindowPreview.Months[2].LocalTo));
        Assert.Equal(new DateTime(2026, 2, 25, 19, 0, 0, DateTimeKind.Utc), result.WindowPreview.Months[2].FromUtc);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Наявний_мапінг_пари_використовується_а_не_заводиться_другий()
    {
        var existing = EntityFieldMap.ToColumn(EntityId, Field, 555);
        SetId(existing, 55);
        _store.FindFieldMapAsync(EntityId, Field, Arg.Any<CancellationToken>()).Returns(existing);

        var result = await Create().HandleAsync(Command([101, 102]), CancellationToken.None);

        await _sources.DidNotReceive().AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
        Assert.All(_added, b => Assert.Equal(55, b.EntityFieldMapId));
        Assert.Equal(new CellBindingFieldMapDto(55, EntityId, Field, Created: false, IsActive: true), result.FieldMap);
        Assert.Equal(2, _journal.Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Пробний_запуск_показує_результат_і_межі_нічого_не_пишучи()
    {
        var result = await Create().HandleAsync(Command(AllMonths()) with { DryRun = true }, CancellationToken.None);

        Assert.True(result.DryRun);
        Assert.Equal(12, result.Bindings.Count);
        Assert.All(result.Bindings, b => Assert.Equal((0, 0, ""), (b.Id, b.EntityFieldMapId, b.RowVersion)));
        Assert.Equal(new CellBindingFieldMapDto(null, EntityId, Field, Created: true, IsActive: true), result.FieldMap);
        Assert.Equal(12, result.WindowPreview.Months.Count);
        Assert.Equal(0, _transactions);
        Assert.Empty(_added);
        Assert.Empty(_journal);
        await _sources.DidNotReceive().AddFieldMapAsync(Arg.Any<EntityFieldMap>(), Arg.Any<CancellationToken>());
        Assert.All(result.Columns, c => Assert.True(c.Ok));
        Assert.Equal(AllMonths(), result.Columns.Select(c => c.ColumnDefId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Пробний_запуск_збирає_всі_відмови_по_колонках_одним_запитом_а_запис_відмовляє_на_першій()
    {
        _columns[102] = Column(102, "M2", CellDataType.Formula, 2);
        _columns[104] = Column(104, "M4", CellDataType.String, 4);
        _store.LegacyMappedColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>()).Returns([106]);
        _store.TakenColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>()).Returns([108, 109]);

        var result = await Create().HandleAsync(Command(AllMonths()) with { DryRun = true }, CancellationToken.None);

        Assert.True(result.DryRun);
        Assert.Equal(AllMonths(), result.Columns.Select(c => c.ColumnDefId));
        var refused = result.Columns.Where(c => !c.Ok).ToDictionary(c => c.ColumnCode, c => (c.ErrorCode, c.MessageKey));
        Assert.Equal(
            new Dictionary<string, (string?, string?)>
            {
                ["M2"] = ("ECR-INT-0409", "err.ECR-INT-0409.bindingTargetIsFormula"),
                ["M4"] = ("ECR-INT-0422", "err.ECR-INT-0422.bindingTargetNotNumeric"),
                ["M6"] = ("ECR-INT-0409", "err.ECR-INT-0409.bindingTargetHasLegacyMap"),
                ["M8"] = ("ECR-INT-0409", "err.ECR-INT-0409.bindingCellTaken"),
                ["M9"] = ("ECR-INT-0409", "err.ECR-INT-0409.bindingCellTaken"),
            },
            refused);
        var taken = result.Columns.Single(c => c.ColumnCode == "M8");
        Assert.Equal(("M8", Row), (taken.Params!["column"], taken.Params["rowKey"]));
        Assert.All(result.Columns.Where(c => c.Ok), c => Assert.Null(c.Params));

        // Прив'язки — лише колонки, що пройшли, у порядку запиту.
        Assert.Equal(PassingMonths, result.Bindings.Select(b => b.ColumnCode));

        // Обидві перевірки бази — по одному запиту на всі колонки.
        await _store.Received(1).LegacyMappedColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>());
        await _store.Received(1).TakenColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>());
        Assert.Equal(0, _transactions);

        // Запис — усе або нічого: перша відмова (формула M2) — виняток.
        await ExpectRefusalAsync<BusinessRuleException>(Command(AllMonths()), "ECR-INT-0409", "err.ECR-INT-0409.bindingTargetIsFormula");
    }

    /// <summary>
    /// A binding or a mapping of the cell was saved after the checks: before the last question (<paramref name="underLock"/> is false) or before the
    /// transaction. It is refused in the same words as one saved long ago.
    /// </summary>
    /// <remarks>Mutation: leave out <c>SameAsBefore</c> before the transaction - the first two are red; under the lock - the next two.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    [InlineData(CellFillerKind.Binding, false, "err.ECR-INT-0409.bindingCellTaken")]
    [InlineData(CellFillerKind.Mapping, false, "err.ECR-INT-0409.bindingTargetHasLegacyMap")]
    [InlineData(CellFillerKind.Binding, true, "err.ECR-INT-0409.bindingCellTaken")]
    [InlineData(CellFillerKind.Mapping, true, "err.ECR-INT-0409.bindingTargetHasLegacyMap")]
    [InlineData(CellFillerKind.RowWindow, true, "err.ECR-INT-0409.cellFilledByRowWindow")]
    public async Task A_filler_saved_after_the_checks_is_refused_as_one_saved_before_them(CellFillerKind kind, bool underLock, string messageKey)
    {
        var held = false;
        var fillers = Substitute.For<ICellFillers>();
        fillers.HoldAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            held = true;
            return Task.CompletedTask;
        });
        fillers.FindAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<IReadOnlyList<CellFiller>>(underLock && !held ? [] : [new CellFiller(103, "M3", Row, kind)]));

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Create(fillers).HandleAsync(Command(AllMonths()), CancellationToken.None));

        Assert.Equal(underLock, held);
        Assert.Equal((messageKey, "M3", Row), (refusal.Details!["messageKey"], refusal.Details["column"], refusal.Details["rowKey"]));
        Assert.Empty(_added);
    }

    /// <summary>The trial names a formula of the row and the time windows by column; a column refused before keeps its first reason.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "one-writer-of-a-cell")]
    public async Task A_trial_names_what_fills_the_cells_already()
    {
        _store.TakenColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>()).Returns([108]);
        var fillers = Substitute.For<ICellFillers>();
        fillers.FindAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>()).Returns(
        [
            new CellFiller(102, "M2", null, CellFillerKind.Formula),
            new CellFiller(108, "M8", Row, CellFillerKind.Binding),
            new CellFiller(103, "M3", null, CellFillerKind.RowWindow),
        ]);

        var result = await Create(fillers).HandleAsync(Command(AllMonths()) with { DryRun = true }, CancellationToken.None);

        Assert.Equal(
            new Dictionary<string, string?>
            {
                ["M2"] = "err.ECR-INT-0409.cellFilledByFormula",
                ["M3"] = "err.ECR-INT-0409.cellFilledByRowWindow",
                ["M8"] = "err.ECR-INT-0409.bindingCellTaken",
            },
            result.Columns.Where(c => !c.Ok).ToDictionary(c => c.ColumnCode, c => c.MessageKey));
        var second = result.Columns.Single(c => c.ColumnCode == "M2").Params!;
        Assert.Equal(("M2", Row), (second["column"], second["rowKey"]));
        await fillers.Received(1).FindAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Колонка_формула_409_нічого_не_пише()
    {
        _columns[102] = Column(102, "M2", CellDataType.Formula, 2);

        await ExpectRefusalAsync<BusinessRuleException>(Command([101, 102]), "ECR-INT-0409", "err.ECR-INT-0409.bindingTargetIsFormula");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Комірка_з_наявним_мапінгом_поля_409()
    {
        _store.LegacyMappedColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>()).Returns([103]);

        var refusal = await ExpectRefusalAsync<BusinessRuleException>(
            Command(AllMonths()), "ECR-INT-0409", "err.ECR-INT-0409.bindingTargetHasLegacyMap");
        Assert.Equal("M3", refusal.Details!["column"] as string);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Рядка_немає_в_шаблоні_фіксованої_таблиці_422()
    {
        _table = Table(TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);

        var refusal = await ExpectRefusalAsync<BusinessRuleException>(
            Command(AllMonths()) with { RowKey = "FLARE_99" }, "ECR-INT-0422", "err.ECR-INT-0422.bindingRowNotFound");
        Assert.Equal("FLARE_99", refusal.Details!["rowKey"] as string);
        await _store.Received(1).TemplateRowExistsAsync(TableId, "FLARE_99", Arg.Any<CancellationToken>());

        var created = await Create().HandleAsync(Command(AllMonths()), CancellationToken.None);
        Assert.Equal(12, created.Bindings.Count);
    }

    /// <summary>A row that is not in the template was added in one document; the binding would bring it to all of them. The check says so too.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    [InlineData(TableRowMode.Dynamic, true)]
    [InlineData(TableRowMode.Dynamic, false)]
    [InlineData(TableRowMode.Mixed, true)]
    [InlineData(TableRowMode.Mixed, false)]
    public async Task Row_of_one_document_is_refused(TableRowMode mode, bool dryRun)
    {
        _table = Table(TableLayoutKind.PerPeriodInstance, mode);

        await ExpectRefusalAsync<BusinessRuleException>(
            Command([101]) with { RowKey = "FLARE_99", DryRun = dryRun }, "ECR-INT-0422", "err.ECR-INT-0422.bindingDocumentRow");
    }

    /// <summary>pi-binding-year: a month column belongs to its month in a year layout too, so its cells are bound as in any other table.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    [InlineData(TableLayoutKind.MonthsInColumns, true)]
    [InlineData(TableLayoutKind.PerPeriodInstance, true)]
    [InlineData(TableLayoutKind.PerPeriodInstance, false)]
    public async Task Month_columns_are_bound_in_every_layout(TableLayoutKind layout, bool routed)
    {
        _table = Table(layout);
        _router.Enabled.Returns(true);
        _router.AppliesToTable(Arg.Is<TableDef>(t => t.Id == TableId)).Returns(routed);
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Integration.Manage").Build());

        var support = await new CellBindingSupportHandler(_store, _access, _user).GetAsync(TableId, CancellationToken.None);

        Assert.Equal((true, (string?)null, "EMISSIONS"), (support.Bindable, support.ReasonKey, support.Table));
        var result = await Create().HandleAsync(Command(AllMonths()), CancellationToken.None);
        Assert.Equal(12, result.Bindings.Count);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Binding_support_without_permission_is_403_and_a_missing_table_is_404()
    {
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Build());
        var handler = new CellBindingSupportHandler(_store, _access, _user);
        await Assert.ThrowsAsync<AccessDeniedException>(() => handler.GetAsync(TableId, CancellationToken.None));

        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Integration.View").Build());
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => handler.GetAsync(999, CancellationToken.None));
        Assert.Equal("err.ECR-INT-0405.table", missing.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Не_місячна_колонка_422()
    {
        _columns[200] = Column(200, "TOTAL", CellDataType.Decimal, month: null);

        await ExpectRefusalAsync<BusinessRuleException>(Command([101, 200]), "ECR-INT-0422", "err.ECR-INT-0422.bindingNotMonthColumn");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Нечислова_колонка_422()
    {
        _columns[201] = Column(201, "NOTE", CellDataType.String, 1);

        await ExpectRefusalAsync<BusinessRuleException>(Command([201]), "ECR-INT-0422", "err.ECR-INT-0422.bindingTargetNotNumeric");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Комірку_вже_займає_прив_язка_409()
    {
        _store.TakenColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>()).Returns([105]);

        var refusal = await ExpectRefusalAsync<BusinessRuleException>(Command(AllMonths()), "ECR-INT-0409", "err.ECR-INT-0409.bindingCellTaken");
        Assert.Equal("M5", refusal.Details!["column"] as string);
        Assert.Equal(Row, refusal.Details["rowKey"] as string);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Порожнє_вікно_422_ключ_вікна()
    {
        var empty = new CellWindowDto(CellWindowKind.Custom, 0, 26, 0, 0, 26, 0);

        await ExpectRefusalAsync<DomainException>(Command([101]) with { Window = empty }, "ECR-INT-0422", "err.ECR-INT-0422.cellWindow.lengthOutOfRange");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Колонки_різних_таблиць_і_неповний_запит_422()
    {
        var foreign = new ColumnDef(99, EcrCode.Create("X1"), Name("X1"), 1, CellDataType.Decimal);
        foreign.SetMonth(true, 1);
        SetId(foreign, 300);
        _columns[300] = foreign;

        await ExpectRefusalAsync<BusinessRuleException>(Command([101, 300]), "ECR-INT-0422", "err.ECR-INT-0422.bindingColumnsNotOneTable");
        await ExpectRefusalAsync<BusinessRuleException>(Command([101, 101]), "ECR-REQ-0422", "err.ECR-REQ-0422.cellBindingRequestInvalid");
        await ExpectRefusalAsync<BusinessRuleException>(Command([]), "ECR-REQ-0422", "err.ECR-REQ-0422.cellBindingRequestInvalid");
        await ExpectRefusalAsync<BusinessRuleException>(Command([101]) with { RowKey = " " }, "ECR-REQ-0422", "err.ECR-REQ-0422.cellBindingRequestInvalid");
        await ExpectRefusalAsync<BusinessRuleException>(Command([101]) with { Aggregation = (AggregationKind)42 }, "ECR-REQ-0422", "err.ECR-REQ-0422.cellBindingRequestInvalid");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Без_Integration_Manage_403()
    {
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Integration.View").Build());

        await Assert.ThrowsAsync<AccessDeniedException>(() => Create().HandleAsync(Command(AllMonths()), CancellationToken.None));
        Assert.Empty(_added);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Зміна_вікна_згортки_й_дозволу_пише_журнал()
    {
        var binding = Existing();
        var updated = await Update().HandleAsync(
            binding.Id,
            new UpdateCellBindingCommand(AggregationKind.Sum, false, null, false, Convert.ToHexString(binding.RowVersion)),
            CancellationToken.None);

        Assert.Equal((AggregationKind.Sum, false, CellWindowKind.CalendarMonth, false), (
            binding.Aggregation, binding.IsStep, binding.WindowKind, binding.AllowManualOverride));
        Assert.Equal(CellWindowKind.CalendarMonth, updated.Window.Kind);
        await _store.Received(1).SaveAsync(Arg.Any<CancellationToken>());
        Assert.Equal(("ext.CellSourceBinding", "UpdateCellSourceBinding"), (_journal.Single().EntityType, _journal.Single().Operation));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Зміна_застарілий_rowVersion_409()
    {
        var binding = Existing();

        var refusal = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => Update().HandleAsync(
            binding.Id, new UpdateCellBindingCommand(AggregationKind.Sum, false, null, true, "DEADBEEF"), CancellationToken.None));

        Assert.Equal("err.ECR-INT-0409.cellBindingConcurrency", refusal.Details!["messageKey"]);
        Assert.Equal(AggregationKind.TimeWeightedAvg, binding.Aggregation);
        await _store.DidNotReceive().SaveAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Зняття_деактивує_а_знята_прив_язка_далі_404()
    {
        var binding = Existing();
        var handler = new DeactivateCellBindingHandler(_store, _sources, _access, _user, _uow, _audit, _clock);

        await handler.HandleAsync(binding.Id, CancellationToken.None);

        Assert.False(binding.IsActive);
        Assert.Equal("DeactivateCellSourceBinding", _journal.Single().Operation);

        var again = await Assert.ThrowsAsync<NotFoundException>(() => handler.HandleAsync(binding.Id, CancellationToken.None));
        Assert.Equal("err.ECR-INT-0404.cellBinding", again.Details!["messageKey"]);
        await Assert.ThrowsAsync<NotFoundException>(() => Update().HandleAsync(
            binding.Id, new UpdateCellBindingCommand(AggregationKind.Sum, false, null, true, null), CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Межі_вікна_на_рік_правилом_синку_і_відмови_прев_ю()
    {
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Integration.View").Build());
        var list = new ListCellBindingsHandler(_store, _access, _user);

        var calendar = await list.PreviewAsync(new CellWindowPreviewRequest(2024, null, TableId), CancellationToken.None);
        Assert.Equal("Asia/Atyrau", calendar.TimeZoneId);
        Assert.Equal(("2024-02-01T00:00", "2024-03-01T00:00"), (calendar.Months[1].LocalFrom, calendar.Months[1].LocalTo));
        Assert.Equal(
            (new DateTime(2024, 1, 31, 19, 0, 0, DateTimeKind.Utc), new DateTime(2024, 2, 29, 19, 0, 0, DateTimeKind.Utc)),
            (calendar.Months[1].FromUtc, calendar.Months[1].ToUtc));

        // Без таблиці й без поясу майданчика — пояс за замовчуванням; січень вікна «26-те попереднього» починається в попередньому році.
        var custom = await list.PreviewAsync(new CellWindowPreviewRequest(2026, Window(), null), CancellationToken.None);
        Assert.Equal(SourceDryRunHandler.DefaultTimeZoneId, custom.TimeZoneId);
        Assert.Equal(("2025-12-26T00:00", "2026-01-26T00:00"), (custom.Months[0].LocalFrom, custom.Months[0].LocalTo));

        // Без таблиці — пояс майданчика (спільний для не чернеткових проєктів; чернетка його не визначає), як у датах ролей.
        _store.ProjectZonesAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { ("Asia/Almaty", ProjectStatus.Active), ("Asia/Aqtau", ProjectStatus.Draft) });
        var site = await list.PreviewAsync(new CellWindowPreviewRequest(2026, null, null), CancellationToken.None);
        Assert.Equal("Asia/Almaty", site.TimeZoneId);

        var year = await Assert.ThrowsAsync<BusinessRuleException>(
            () => list.PreviewAsync(new CellWindowPreviewRequest(1999, null, null), CancellationToken.None));
        Assert.Equal("err.ECR-REQ-0422.cellWindowPreviewYear", year.Details!["messageKey"]);

        var badKind = await Assert.ThrowsAsync<DomainException>(() => list.PreviewAsync(
            new CellWindowPreviewRequest(2026, new CellWindowDto((CellWindowKind)7, 0, 1, 0, 1, 1, 0), null), CancellationToken.None));
        Assert.Equal("err.ECR-INT-0422.cellWindow.partOutOfRange", badKind.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Перелік_одним_запитом_а_відсутня_таблиця_404()
    {
        var list = new ListCellBindingsHandler(_store, _access, _user);
        // Рядок — до Returns: Existing() сам налаштовує підстановку, а вкладене налаштування NSubstitute не приймає.
        var row = Row1(Existing());
        _store.ListActiveAsync(TableId, Arg.Any<CancellationToken>()).Returns([row]);

        var rows = await list.ListAsync(TableId, CancellationToken.None);

        Assert.Equal(("M1", Field), (rows.Single().ColumnCode, rows.Single().SourceField));
        await _store.DidNotReceive().FindTableAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());

        _store.ListActiveAsync(77, Arg.Any<CancellationToken>()).Returns(Array.Empty<CellBindingRow>());
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => list.ListAsync(77, CancellationToken.None));
        Assert.Equal("err.ECR-INT-0405.table", missing.Details!["messageKey"]);
    }

    /// <summary>
    /// The numbers people entered before: a trial run counts them for the columns that pass and marks nothing; the write marks them for the bindings
    /// it has just made.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "remove-mapping-and-bind")]
    public async Task Numbers_of_people_are_counted_by_a_trial_run_and_marked_by_the_write()
    {
        _store.TakenColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>()).Returns([102]);
        var trial = await Create().HandleAsync(Command([101, 102, 103]) with { DryRun = true }, CancellationToken.None);

        Assert.Equal(4, trial.ManualCells);
        await _humanCells.DidNotReceiveWithAnyArgs().KeepHumanCellsAsManualAsync(default!, default!, default, default, default);

        _humanCells.ClearReceivedCalls();
        _store.TakenColumnsAsync(Arg.Any<IReadOnlyCollection<int>>(), Row, Arg.Any<CancellationToken>()).Returns([]);
        var written = await Create().HandleAsync(Command([101, 103]), CancellationToken.None);

        Assert.Equal(6, written.ManualCells);
        await _humanCells.Received(1).KeepHumanCellsAsManualAsync(
            Arg.Is<IReadOnlyCollection<ConvertedCellTarget>>(c => c.SequenceEqual(
                new[] { new ConvertedCellTarget(1000, TableId, 101, Row), new ConvertedCellTarget(1001, TableId, 103, Row) })),
            CreateCellBindingsHandler.ManualReason, UserId, Now, Arg.Any<CancellationToken>());
    }

    // ── допоміжне ────────────────────────────────────────────────────────────

    private CreateCellBindingsHandler Create(ICellFillers? fillers = null)
        => new(_store, _humanCells, _sources, _access, _user, _uow, _audit, _clock, fillers: fillers);

    private UpdateCellBindingHandler Update()
        => new(_store, _sources, _access, _user, _uow, _audit, _clock);

    private async Task<TException> ExpectRefusalAsync<TException>(CreateCellBindingsCommand command, string code, string messageKey)
        where TException : Exception
    {
        var refusal = await Assert.ThrowsAsync<TException>(() => Create().HandleAsync(command, CancellationToken.None));
        var (errorCode, details) = refusal switch
        {
            EcrException e => (e.ErrorCode, e.Details),
            DomainException d => (d.ErrorCode, d.Details),
            _ => throw new InvalidOperationException(refusal.GetType().Name),
        };

        Assert.Equal((code, messageKey), (errorCode, details?["messageKey"] as string));
        Assert.Empty(_added);
        Assert.Empty(_journal);
        Assert.Equal(0, _transactions);
        return refusal;
    }

    private static int[] AllMonths() => [.. Enumerable.Range(101, 12)];

    private static CellWindowDto Window() => new(CellWindowKind.Custom, -1, 26, 0, 0, 26, 0);

    private static CreateCellBindingsCommand Command(int[] columns)
        => new(Row, columns, EntityId, Field, AggregationKind.TimeWeightedAvg, IsStep: true, Window(), AllowManualOverride: null, DryRun: false);

    private CellSourceBinding Existing()
    {
        var binding = CellSourceBinding.Create(
            55, TableId, 101, Row, AggregationKind.TimeWeightedAvg, isStep: true, CellWindowSpec.Custom(-1, 26, 0, 0, 26, 0),
            allowManualOverride: true, UserId, Now);
        SetId(binding, 1000);
        typeof(CellSourceBinding).GetProperty(nameof(CellSourceBinding.RowVersion))!
            .SetValue(binding, new byte[] { 0, 0, 0, 0, 0, 0, 0x0A, 0xBC });

        _store.FindAsync(1000, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<CellSourceBinding?>(binding));
        _store.FindRowAsync(1000, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<CellBindingRow?>(Row1(binding)));
        return binding;
    }

    private static CellBindingRow Row1(CellSourceBinding binding) => new(binding, "M1", 1, EntityId, Field, true);

    private static TableDef Table(TableLayoutKind layout, TableRowMode rowMode = TableRowMode.Dynamic)
    {
        var table = new TableDef(5, EcrCode.Create("EMISSIONS"), Name("Emissions"), 1, layout, rowMode);
        SetId(table, TableId);
        return table;
    }

    private static ColumnDef Column(int id, string code, CellDataType type, byte? month)
    {
        var column = new ColumnDef(TableId, EcrCode.Create(code), Name(code), id, type);
        if (month is { } m)
        {
            column.SetMonth(true, m);
        }

        SetId(column, id);
        return column;
    }

    private static void SetId<T>(T entity, int id)
        where T : Entity<int>
        => typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
