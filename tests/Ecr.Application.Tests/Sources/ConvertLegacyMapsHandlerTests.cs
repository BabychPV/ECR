// tests/Ecr.Application.Tests/Sources/ConvertLegacyMapsHandlerTests.cs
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
/// ✎ D-603 крок 10: «Перевести на прив'язку» — рішення про кожен мапінг поля на одну комірку (пробний запуск і запис),
/// еквівалентна прив'язка (якір, згортка, форма ряду, календарний місяць), зняття адресата мапінгу, позначки людських
/// значень, журнал, повтор, права.
/// </summary>
/// <remarks>
/// Мутаційні докази (кожен — точковою правкою, червоніє названий тест):
/// <list type="bullet">
/// <item>у <c>Refusal</c> прибрати перевірку <c>Aggregation is null</c> — <see cref="Пробний_запуск_дає_підсумок_кожного_мапінгу_і_нічого_не_пише"/>;</item>
/// <item>не викликати <c>SetMaterialization(null, null)</c> — <see cref="Застосування_знімає_адресат_і_заводить_еквівалентну_прив_язку"/>;</item>
/// <item>не викликати <c>KeepHumanCellsAsManualAsync</c> — там само;</item>
/// <item>прибрати <c>PermissionCheck.RequireAsync</c> — <see cref="Без_Integration_Manage_403_і_нічого_не_читає"/>;</item>
/// <item>не ловити відмову гранта на рядок — <see cref="Без_гранта_на_проєкти_таблиці_відмова_рядка_решта_переводиться"/>.</item>
/// </list>
/// </remarks>
public sealed class ConvertLegacyMapsHandlerTests
{
    private const int TableId = 40;
    private const int OtherTableId = 41;
    private const int EntityId = 7;
    private const int UserId = 9;

    private static readonly DateTime Now = new(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);

    private static readonly int[] HiddenProject = [77];

    private static readonly int[] OnlySecond = [2];

    private static readonly string?[] ExpectedRefusals =
    [
        "err.ECR-INT-0409.legacyMapVersionSplit", null, null, "err.ECR-INT-0409.legacyMapTargetDeleted",
    ];

    private readonly IFieldMapConversionStore _store = Substitute.For<IFieldMapConversionStore>();
    private readonly ICellSourceBindingStore _bindings = Substitute.For<ICellSourceBindingStore>();
    private readonly ICollectionStore _sources = Substitute.For<ICollectionStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IMonthColumnRouter _router = Substitute.For<IMonthColumnRouter>();
    private readonly ICellSourceCatalog _catalog = Substitute.For<ICellSourceCatalog>();
    private readonly List<FieldMapConversionCandidate> _candidates = [];
    private readonly Dictionary<int, EntityFieldMap> _tracked = [];
    private readonly List<CellSourceBinding> _added = [];
    private readonly List<StructureChangeRecord> _journal = [];
    private readonly TableDef _table = Table(TableId, TableRowMode.Fixed);
    private readonly TableDef _other = Table(OtherTableId, TableRowMode.Dynamic);
    private int _transactions;

    public ConvertLegacyMapsHandlerTests()
    {
        _user.UserId.Returns(UserId);
        _clock.UtcNow.Returns(Now);
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Integration.Manage").Build());

        _store.FindCandidatesAsync(Arg.Any<FieldMapConversionScope>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<FieldMapConversionCandidate>>([.. _candidates]));
        _store.VersionSplitTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlySet<int>>(new HashSet<int>()));
        _store.CountHumanCellsAsync(Arg.Any<IReadOnlyCollection<ConvertedCellTarget>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyDictionary<(int ColumnDefId, string RowKey), int>>(
                call.Arg<IReadOnlyCollection<ConvertedCellTarget>>().ToDictionary(c => (c.ColumnDefId, c.RowKey), _ => 2)));
        _store.KeepHumanCellsAsManualAsync(
                Arg.Any<IReadOnlyCollection<ConvertedCellTarget>>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyDictionary<int, int>>(
                call.Arg<IReadOnlyCollection<ConvertedCellTarget>>().ToDictionary(c => c.BindingId, _ => 2)));
        _store.TemplateVersionExistsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);

        _bindings.FindTableAsync(TableId, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<TableDef?>(_table));
        _bindings.AddRangeAsync(Arg.Any<IReadOnlyList<CellSourceBinding>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var list = call.Arg<IReadOnlyList<CellSourceBinding>>();
                for (var i = 0; i < list.Count; i++)
                {
                    SetId(list[i], 5000 + _added.Count + i);
                }

                _added.AddRange(list);
                return Task.CompletedTask;
            });

        _sources.FindSourceEntityAnyStateAsync(EntityId, Arg.Any<CancellationToken>())
            .Returns(new SourceEntity(3, "FlareTag", RegistrySourceKind.External));
        _sources.FindProjectIdsUsingColumnAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<int>());
        _sources.FindFieldMapAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(_tracked.GetValueOrDefault(call.Arg<int>())));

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
    public async Task Пробний_запуск_дає_підсумок_кожного_мапінгу_і_нічого_не_пише()
    {
        Candidate(1, Column(101, "M1", CellDataType.Decimal, 1), "FLARE_01", AggregationKind.Sum);
        Candidate(2, Column(102, "M2", CellDataType.Formula, 2), "FLARE_01", AggregationKind.Sum);
        Candidate(3, Column(103, "TOTAL", CellDataType.Decimal, null), "FLARE_01", AggregationKind.Sum);
        Candidate(4, Column(104, "M4", CellDataType.Decimal, 4), "FLARE_01", AggregationKind.Sum, transform: "Scale1000");
        Candidate(5, Column(105, "M5", CellDataType.Decimal, 5), "FLARE_01", AggregationKind.Last, shared: 2);
        Candidate(6, Column(106, "M6", CellDataType.Decimal, 6), "FLARE_01", AggregationKind.Avg, taken: true);
        Candidate(7, Column(107, "M7", CellDataType.Decimal, 7), "NO_SUCH_ROW", AggregationKind.Avg, rowExists: false);

        var result = await Handler().HandleAsync(Entity(dryRun: true), CancellationToken.None);

        Assert.True(result.DryRun);
        Assert.Equal(
            new (int, bool, string?)[]
            {
                (1, true, null),
                (2, false, "err.ECR-INT-0409.bindingTargetIsFormula"),
                (3, false, "err.ECR-INT-0422.bindingNotMonthColumn"),
                (4, false, "err.ECR-INT-0422.legacyAggregationUnsupported"),
                (5, false, "err.ECR-INT-0409.legacyMapCellShared"),
                (6, false, "err.ECR-INT-0409.bindingCellTaken"),
                (7, false, "err.ECR-INT-0422.bindingRowNotFound"),
            },
            result.Rows.Select(r => (r.FieldMapId, r.Ok, r.MessageKey)));

        var ok = result.Rows[0];
        Assert.Equal((AggregationKind?)AggregationKind.Sum, ok.Aggregation);
        Assert.Equal(1, ok.MonthNumber);
        Assert.Equal(2, ok.ManualCells);
        Assert.Null(ok.BindingId);
        Assert.Equal("Scale1000", result.Rows[3].Params!["transform"]);
        Assert.Equal("2", result.Rows[4].Params!["maps"]);
        Assert.Equal((1, 0, 2), (result.Convertible, result.Converted, result.ManualCellsKept));

        // Пробний запуск: ні транзакції, ні журналу, ні прив'язок, ні позначок.
        Assert.Equal(0, _transactions);
        Assert.Empty(_journal);
        Assert.Empty(_added);
        await _store.DidNotReceiveWithAnyArgs().KeepHumanCellsAsManualAsync(default!, default!, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    [Trait("Requirement", "ФВ-12.10")]
    public async Task Застосування_знімає_адресат_і_заводить_еквівалентну_прив_язку()
    {
        var map = Candidate(1, Column(101, "M1", CellDataType.Decimal, 1), "FLARE_01", AggregationKind.TimeWeightedAvg, isStep: true);
        Candidate(2, Column(102, "M2", CellDataType.Formula, 2), "FLARE_01", AggregationKind.Sum);

        var result = await Handler().HandleAsync(Entity(dryRun: false), CancellationToken.None);

        // Мапінг лишився (якір збору), але більше нічого не адресує — legacy-синк туди не пише.
        Assert.Null(map.TargetRowKey);
        Assert.Null(map.Aggregation);
        Assert.True(map.IsActive);
        await _uow.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());

        var binding = Assert.Single(_added);
        Assert.Equal(
            (map.Id, TableId, 101, "FLARE_01", AggregationKind.TimeWeightedAvg, true, CellWindowKind.CalendarMonth, true, true),
            (binding.EntityFieldMapId, binding.TableDefId, binding.ColumnDefId, binding.RowKey, binding.Aggregation,
             binding.IsStep, binding.Window.Kind, binding.AllowManualOverride, binding.IsActive));

        // Людські значення — ручні, з системною причиною, саме цієї прив'язки; значення комірок ніхто не пише.
        await _store.Received(1).KeepHumanCellsAsManualAsync(
            Arg.Is<IReadOnlyCollection<ConvertedCellTarget>>(c => c.Single() == new ConvertedCellTarget(binding.Id, TableId, 101, "FLARE_01")),
            ConvertLegacyMapsHandler.ManualReason, UserId, Now, Arg.Any<CancellationToken>());

        Assert.Equal(1, _transactions);
        Assert.Equal(
            new[] { ConvertLegacyMapsHandler.FieldMapAuditOperation, CreateCellBindingsHandler.AuditOperation },
            _journal.Select(j => j.Operation));
        Assert.Contains("\"targetRowKey\":\"FLARE_01\"", _journal[0].OldJson, StringComparison.Ordinal);
        Assert.Contains("\"targetRowKey\":null", _journal[0].NewJson, StringComparison.Ordinal);
        await _catalog.Received(1).InvalidateTableAsync(TableId, Arg.Any<CancellationToken>());

        Assert.False(result.DryRun);
        Assert.Equal((1, 1, 2), (result.Convertible, result.Converted, result.ManualCellsKept));
        Assert.Equal(binding.Id, result.Rows[0].BindingId);
        Assert.Equal("FLARE_01", result.Rows[0].RowKey);
        Assert.False(result.Rows[1].Ok);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Повтор_після_переводу_нічого_не_пише()
    {
        // Переведений мапінг «сирий» — сховище його більше не повертає.
        var result = await Handler().HandleAsync(Entity(dryRun: false), CancellationToken.None);

        Assert.Empty(result.Rows);
        Assert.Equal((0, 0, 0), (result.Convertible, result.Converted, result.ManualCellsKept));
        Assert.Equal(0, _transactions);
        Assert.Empty(_journal);
        await _store.DidNotReceiveWithAnyArgs().CountHumanCellsAsync(default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Без_Integration_Manage_403_і_нічого_не_читає()
    {
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission("Integration.View").Build());
        Candidate(1, Column(101, "M1", CellDataType.Decimal, 1), "FLARE_01", AggregationKind.Sum);

        await Assert.ThrowsAsync<AccessDeniedException>(() => Handler().HandleAsync(Entity(dryRun: true), CancellationToken.None));

        await _store.DidNotReceiveWithAnyArgs().FindCandidatesAsync(default!, default);
        Assert.Equal(0, _transactions);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Без_гранта_на_проєкти_таблиці_відмова_рядка_решта_переводиться()
    {
        Candidate(1, Column(101, "M1", CellDataType.Decimal, 1), "FLARE_01", AggregationKind.Sum);
        Candidate(2, Column(201, "M2", CellDataType.Decimal, 2, OtherTableId), "R2", AggregationKind.Sum, table: _other);

        // Таблицю 41 використовує проєкт 77, якого користувач не бачить (S18): відмова без номера проєкту.
        _sources.FindProjectIdsUsingColumnAsync(201, Arg.Any<CancellationToken>()).Returns(HiddenProject);

        var result = await Handler().HandleAsync(Entity(dryRun: false), CancellationToken.None);

        Assert.True(result.Rows[0].Ok);
        var denied = result.Rows[1];
        Assert.False(denied.Ok);
        Assert.Equal(("ECR-AUTH-0403", "err.ECR-AUTH-0403.columnUsedInHiddenProjects"), (denied.ErrorCode, denied.MessageKey));
        Assert.DoesNotContain(denied.Params ?? new Dictionary<string, string>(), p => p.Value.Contains("77", StringComparison.Ordinal));
        Assert.Equal(0, denied.ManualCells);

        Assert.Single(_added);
        Assert.Equal(101, _added[0].ColumnDefId);
        await _store.Received(1).VersionSplitTablesAsync(
            Arg.Is<IReadOnlyCollection<int>>(t => t.SequenceEqual(new[] { TableId })), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task A_table_with_months_of_an_older_version_and_a_deleted_column_are_refused_a_year_table_is_not()
    {
        var routed = Table(OtherTableId, TableRowMode.Dynamic);
        _router.Enabled.Returns(true);
        _router.AppliesToTable(Arg.Is<TableDef>(t => t.Id == OtherTableId)).Returns(true);
        _store.VersionSplitTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlySet<int>>(new HashSet<int> { TableId }));

        Candidate(1, Column(101, "M1", CellDataType.Decimal, 1), "FLARE_01", AggregationKind.Sum);
        Candidate(2, Column(201, "M2", CellDataType.Decimal, 2, OtherTableId), "R2", AggregationKind.Sum, table: routed);
        Candidate(4, Column(202, "TOTAL", CellDataType.Decimal, null, OtherTableId), "R2", AggregationKind.Sum, table: routed);
        var gone = Column(102, "M2", CellDataType.Decimal, 2);
        gone.SoftDelete(UserId, Now);
        Candidate(3, gone, "FLARE_01", AggregationKind.Sum);

        var result = await Handler().HandleAsync(Entity(dryRun: true), CancellationToken.None);

        Assert.Equal(
            ExpectedRefusals,
            result.Rows.Select(r => r.MessageKey));
        Assert.Equal(2, result.Convertible);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Мапінг_змінили_між_планом_і_записом_409_і_нічого_не_записано()
    {
        var map = Candidate(1, Column(101, "M1", CellDataType.Decimal, 1), "FLARE_01", AggregationKind.Sum);
        var changed = EntityFieldMap.ToColumn(EntityId, map.SourceField, 101);
        changed.SetMaterialization("OTHER_ROW", AggregationKind.Sum);
        SetId(changed, map.Id);
        _tracked[map.Id] = changed;

        var refusal = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Handler().HandleAsync(Entity(dryRun: false), CancellationToken.None));

        Assert.Equal("err.ECR-INT-0409.legacyMapChanged", refusal.Details?["messageKey"]);
        Assert.Empty(_added);
        Assert.Empty(_journal);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    [InlineData(null, null, null)]
    [InlineData(EntityId, TableId, null)]
    [InlineData(EntityId, null, 3)]
    public async Task Межі_рівно_одні_інакше_422(int? entityId, int? tableId, int? versionId)
    {
        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().HandleAsync(
            new ConvertLegacyMapsCommand(entityId, tableId, versionId, null, DryRun: true), CancellationToken.None));

        Assert.Equal("err.ECR-REQ-0422.legacyConversionScope", refusal.Details?["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Decision", "D-603")]
    public async Task Вибрані_мапінги_звужують_межі()
    {
        Candidate(1, Column(101, "M1", CellDataType.Decimal, 1), "FLARE_01", AggregationKind.Sum);
        Candidate(2, Column(102, "M2", CellDataType.Decimal, 2), "FLARE_01", AggregationKind.Sum);

        var result = await Handler().HandleAsync(
            new ConvertLegacyMapsCommand(null, TableId, null, [2], DryRun: false), CancellationToken.None);

        Assert.Equal(OnlySecond, result.Rows.Select(r => r.FieldMapId));
        Assert.Equal(102, Assert.Single(_added).ColumnDefId);
        Assert.Equal("FLARE_01", _tracked[1].TargetRowKey);
    }

    // ── допоміжне ────────────────────────────────────────────────────────────

    private ConvertLegacyMapsHandler Handler()
        => new(_store, _bindings, _sources, _access, _user, _uow, _audit, _clock, _router, _catalog);

    private static ConvertLegacyMapsCommand Entity(bool dryRun) => new(EntityId, null, null, null, dryRun);

    /// <summary>Мапінг-кандидат; той самий екземпляр повертає «відстежуване» читання (як EF у межах контексту).</summary>
    private EntityFieldMap Candidate(
        int id,
        ColumnDef column,
        string rowKey,
        AggregationKind aggregation,
        string? transform = null,
        int shared = 1,
        bool taken = false,
        bool rowExists = true,
        bool isStep = false,
        TableDef? table = null)
    {
        var map = EntityFieldMap.ToColumn(EntityId, $"Flare.{id}", column.Id);
        map.SetMaterialization(rowKey, aggregation);
        map.SetStep(isStep);
        if (transform is not null)
        {
            map.SetTransform(transform);
        }

        SetId(map, id);
        _tracked[id] = map;
        _candidates.Add(new FieldMapConversionCandidate(map, column, table ?? _table, false, 3, shared, taken, rowExists));
        return map;
    }

    private static TableDef Table(int id, TableRowMode rowMode)
    {
        var table = new TableDef(5, EcrCode.Create($"EMISSIONS{id}"), Name("Emissions"), 1, TableLayoutKind.PerPeriodInstance, rowMode);
        SetId(table, id);
        return table;
    }

    private static ColumnDef Column(int id, string code, CellDataType type, byte? month, int tableId = TableId)
    {
        var column = new ColumnDef(tableId, EcrCode.Create(code), Name(code), id, type);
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
