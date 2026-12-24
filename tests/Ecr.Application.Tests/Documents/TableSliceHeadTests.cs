// tests/Ecr.Application.Tests/Documents/TableSliceHeadTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ perf-doc93: перший екран зрізу (<see cref="GetTableSliceHandler.HandleHeadAsync"/>) — ПЕРШІ рядки того самого зрізу,
/// що й <see cref="GetTableSliceHandler.HandleAsync"/> (порядок сітки, ті самі комірки), скільки рядків усього — і комірки
/// читаються лише цих рядків (HSE401: 292 тис. комірок зрізу цілком). Мутації: брати рядки не в порядку сітки → червоне
/// «перші рядки»; читати весь зріз чи рішення прав на весь зріз → червоне «лише ці рядки».
/// </summary>
public sealed class TableSliceHeadTests
{
    private const long TableInstance = 500;
    private const int Period = 202601;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Перший_екран_це_перші_рядки_зрізу_цілком_і_кількість_усіх()
    {
        var f = Build(10);

        var full = await f.Handler.HandleAsync(700, TableInstance, Profile(), "en", CancellationToken.None);
        var (head, total) = await f.Handler.HandleHeadAsync(700, TableInstance, Profile(), "en", 3, CancellationToken.None);

        Assert.Equal(10, total);
        Assert.Equal(full.Rows.Take(3).Select(r => r.RowKey), head.Rows.Select(r => r.RowKey));
        Assert.Equal(
            full.Rows.Take(3).Select(r => string.Join(',', r.Cells.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}"))),
            head.Rows.Select(r => string.Join(',', r.Cells.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}"))));
        Assert.Equal(full.Columns.Select(c => c.Code), head.Columns.Select(c => c.Code));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Перший_екран_читає_комірки_й_права_лише_своїх_рядків()
    {
        var f = Build(10);

        var (head, _) = await f.Handler.HandleHeadAsync(700, TableInstance, Profile(), "en", 3, CancellationToken.None);

        await f.Cells.DidNotReceive().ReadSliceAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await f.Access.DidNotReceive().CanEditSliceAsync(Arg.Any<AccessProfile>(), TableInstance, Arg.Any<CancellationToken>());
        // ✎ perf-open (all1217): права — той самий прохід зрізу з мемо, лише для своїх рядків (не поштучний `Decide`).
        await f.Access.DidNotReceive().CanEditCellsAsync(
            Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<CellAddress>>(),
            Arg.Any<CancellationToken>());
        // ✎ perf-open (all1217): і «можна фарбувати» — лише свої рядки, не весь зріз; запис і фарбування — ОДНИМ викликом
        // (один контекст зрізу на сторінку).
        await f.Access.DidNotReceive().CanStyleSliceAsync(Arg.Any<AccessProfile>(), TableInstance, Arg.Any<CancellationToken>());
        await f.Access.Received(1).PageDecisionsAsync(
            Arg.Any<AccessProfile>(), Arg.Is<TableInstanceRef>(i => i.TableInstanceId == TableInstance), Arg.Any<DocumentReadScope>(),
            Arg.Is<IReadOnlyDictionary<long, string>>(keys => keys.Count == 3 && head.Rows.All(r => keys[f.RowIds[r.RowKey]] == r.RowKey)),
            Arg.Any<CancellationToken>());

        // doc-server-paging PR 1: the order is the index-only id read, the version and orphan flag are read for the page
        // rows only (ITableRowStateReader), never the state of every row of the instance.
        await f.Rows.Received(1).GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await f.Rows.DidNotReceive().GetRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await f.States.Received(1).ReadAsync(
            TableInstance, Arg.Any<PeriodKey>(), Arg.Is<IReadOnlyCollection<long>>(ids => ids.Count == 3), Arg.Any<CancellationToken>());
        await f.Rows.DidNotReceive().GetRowVersionsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await f.Rows.DidNotReceive().GetOrphanFlagsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
        await f.Cells.Received(1).ReadSliceOfRowsAsync(
            TableInstance,
            Arg.Any<PeriodKey>(),
            Arg.Is<IReadOnlySet<long>>(ids => ids.Count == 3 && head.Rows.All(r => ids.Contains(f.RowIds[r.RowKey]))),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ perf-open (all1217): сторінки (<see cref="GetTableSliceHandler.HandlePageAsync"/>), склеєні за курсором, — рівно
    /// зріз цілком: ті самі рядки в тому самому порядку, ті самі комірки, без дублів і пропусків; кожна читає комірки й права
    /// лише своїх рядків; остання сторінка — без курсора. Мутація: не відкидати рядки до курсора → сторінки повторюють
    /// першу → червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Сторінки_зрізу_склеєні_за_курсором_це_зріз_цілком()
    {
        var f = Build(10);

        var full = await f.Handler.HandleAsync(700, TableInstance, Profile(), "en", CancellationToken.None);
        var pages = new List<(TableSliceDto Slice, int Total)>();
        string? cursor = null;
        do
        {
            var (slice, total, next) = await f.Handler.HandlePageAsync(700, TableInstance, Profile(), "en", cursor, 4, CancellationToken.None);
            pages.Add((slice, total));
            cursor = next;
            Assert.True(pages.Count <= 3, "курсор не закінчився на останній сторінці");
        }
        while (cursor is not null);

        Assert.All(pages, p => Assert.Equal(10, p.Total));
        Assert.Equal([4, 4, 2], pages.Select(p => p.Slice.Rows.Count));
        static string Cells(RowDto r) => string.Join(',', r.Cells.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}"));
        Assert.Equal(full.Rows.Select(r => r.RowKey), pages.SelectMany(p => p.Slice.Rows).Select(r => r.RowKey));
        Assert.Equal(full.Rows.Select(Cells), pages.SelectMany(p => p.Slice.Rows).Select(Cells));
        // Версії й осиротілість рядків сторінки (з одного запиту рядків) — ті самі, що в зрізі цілком.
        Assert.Equal(full.Rows.Select(r => r.RowVersion), pages.SelectMany(p => p.Slice.Rows).Select(r => r.RowVersion));
        Assert.Equal(full.Rows.Select(r => r.IsOrphaned), pages.SelectMany(p => p.Slice.Rows).Select(r => r.IsOrphaned));
        Assert.Contains(full.Rows, r => r.IsOrphaned);

        // Кожна сторінка — права лише своїх рядків.
        foreach (var (slice, _) in pages)
        {
            await f.Access.Received(1).PageDecisionsAsync(
                Arg.Any<AccessProfile>(), Arg.Is<TableInstanceRef>(i => i.TableInstanceId == TableInstance), Arg.Any<DocumentReadScope>(),
                Arg.Is<IReadOnlyDictionary<long, string>>(keys => keys.Count == slice.Rows.Count && slice.Rows.All(r => keys.ContainsKey(f.RowIds[r.RowKey]))),
                Arg.Any<CancellationToken>());
        }

        // Зіпсований курсор — з початку (як інші курсори API), а не помилка.
        var (restart, restartTotal, _) = await f.Handler.HandlePageAsync(
            700, TableInstance, Profile(), "en", "не-курсор", 4, CancellationToken.None);
        Assert.Equal(full.Rows.Take(4).Select(r => r.RowKey), restart.Rows.Select(r => r.RowKey));
        Assert.Equal(10, restartTotal);
    }

    /// <summary>
    /// ✎ perf-open (all1217): курсор — ключ порядку останнього виданого рядка, а не зсув: рядок, видалений між запитами,
    /// не зсуває межу — наступна сторінка починається рівно після виданого, без пропуску. Мутація: курсор як зсув
    /// (кількість виданих) → після видалення сторінка 2 пропускає рядок → червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Видалений_між_сторінками_рядок_не_зсуває_межу_наступної()
    {
        var f = Build(10);
        var full = await f.Handler.HandleAsync(700, TableInstance, Profile(), "en", CancellationToken.None);
        var order = full.Rows.Select(r => r.RowKey).ToList();

        var (first, _, cursor) = await f.Handler.HandlePageAsync(700, TableInstance, Profile(), "en", null, 4, CancellationToken.None);
        Assert.Equal(order.Take(4), first.Rows.Select(r => r.RowKey));
        Assert.NotNull(cursor);

        // Між запитами видалено останній виданий рядок сторінки 1.
        var deleted = order[3];
        f.Rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(f.RowIds.Where(kv => kv.Key != deleted).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal));

        var (second, total, _) = await f.Handler.HandlePageAsync(700, TableInstance, Profile(), "en", cursor, 4, CancellationToken.None);
        Assert.Equal(9, total);
        Assert.Equal(order.Skip(4).Take(4), second.Rows.Select(r => r.RowKey));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Межі_кількості_рядків_першого_екрана()
    {
        var f = Build(2);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => f.Handler.HandleHeadAsync(700, TableInstance, Profile(), "en", 0, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => f.Handler.HandleHeadAsync(700, TableInstance, Profile(), "en", GetTableSliceHandler.MaxHeadRows + 1, CancellationToken.None));

        var (head, total) = await f.Handler.HandleHeadAsync(700, TableInstance, Profile(), "en", 5, CancellationToken.None);
        Assert.Equal(2, total);
        Assert.Equal(2, head.Rows.Count);
    }

    /// <summary>
    /// ✎ perf-doc93 (огляд #1079): перший екран і зріз цілком паралельно відкривають не-якірний період місячної таблиці —
    /// обидва читають склад ДО копії рядків якоря, копію робить лише один (другий упирається в замок, `ECR-DOC-4091`). Мутація:
    /// не перечитувати склад після 4091 → той, хто програв, віддає 2 рядки замість 5. Дубль ключа й «уже додав інший» —
    /// у <c>RowStore</c> (повертає рядки, яких викликач не бачив), перевіряє Api-тест гонки паралельних GET.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Паралельні_перший_екран_і_зріз_цілком_обидва_бачать_добрані_рядки_якоря()
    {
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);
        router.GetDocumentAsync(700, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(700, 1, 2));
        router.AnchorOfAsync(1, Period / 100, Arg.Any<CancellationToken>()).Returns(new PeriodKey(Period + 1));
        var f = Build(5, router);

        // До копії в екземплярі лише 2 рядки; копія (5) з'являється, коли ПЕРШИЙ виклик добору її закомітить — після того,
        // як обидва запити вже прочитали склад (бар'єр на 2 виклики добору).
        var before = f.RowIds.Take(2).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var copied = 0;
        f.Rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(_ => Volatile.Read(ref copied) == 1 ? f.RowIds : before);
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        f.Rows.MirrorAnchorRowsIntoInstanceAsync(
                Arg.Any<TableInstanceRef>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    bothRead.SetResult();
                    await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));

                    // Програв гонку на замку: рядки щойно закомітив інший запит.
                    throw new Ecr.Application.Errors.EcrException("ECR-DOC-4091", "busy");
                }

                await bothRead.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Volatile.Write(ref copied, 1);
                committed.SetResult();

                return 3;
            });

        var headTask = f.Handler.HandleHeadAsync(700, TableInstance, Profile(), "en", GetTableSliceHandler.MaxHeadRows, CancellationToken.None);
        var fullTask = f.Handler.HandleAsync(700, TableInstance, Profile(), "en", CancellationToken.None);
        var (head, total) = await headTask;
        var full = await fullTask;

        Assert.Equal(2, calls);
        Assert.Equal(5, total);
        Assert.Equal(5, head.Rows.Count);
        Assert.Equal(5, full.Rows.Count);
    }

    /// <summary>
    /// ✎ perf-doc93 (CI #1079): теплий не-якірний період (добір нічого нового не дав) — склад читається ОДИН раз; зайве
    /// читання підняло б бюджет команд Scheduled понад Open + 3 (<c>MonthScheduledPeriodRowsApiTests</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public async Task Теплий_не_якірний_період_читає_склад_один_раз()
    {
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.AppliesToTable(Arg.Any<TableDef>()).Returns(true);
        router.GetDocumentAsync(700, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new MonthRoutingDocument(700, 1, 2));
        router.AnchorOfAsync(1, Period / 100, Arg.Any<CancellationToken>()).Returns(new PeriodKey(Period + 1));
        var f = Build(5, router);
        f.Rows.MirrorAnchorRowsIntoInstanceAsync(
                Arg.Any<TableInstanceRef>(), Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(0);

        var slice = await f.Handler.HandleAsync(700, TableInstance, Profile(), "en", CancellationToken.None);

        Assert.Equal(5, slice.Rows.Count);
        await f.Rows.Received(1).GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());
    }

    private static Fixture Build(int rowCount, IMonthColumnRouter? monthRouter = null)
    {
        var rows = Substitute.For<IRowStore>();
        var cells = Substitute.For<ICellStore>();
        var metadata = Substitute.For<IMetadataCache>();
        var units = Substitute.For<IUnitCatalog>();
        var access = Substitute.For<IAccessDecisionService>();
        var methodologies = Substitute.For<IMethodologyStore>();
        var periods = Substitute.For<IPeriodStore>();
        var styles = Substitute.For<IStyleCatalog>();

        var sheet = new SheetDef(2, EcrCode.Create("Water"), Text("Water"), 1);
        SetId(sheet, 1);
        var table = new TableDef(1, EcrCode.Create("Main"), Text("Main"), 1, TableLayoutKind.Static, TableRowMode.Dynamic);
        SetId(table, 3);
        var column = new ColumnDef(3, EcrCode.Create("V"), Text("V"), 1, CellDataType.Decimal);
        SetId(column, 100);
        table.AddColumn(column);
        sheet.AddTable(table);
        var snapshot = new TemplateVersionSnapshot(
            2, 0, [sheet], new Dictionary<int, ColumnDef> { [100] = column }, new Dictionary<(int, string), RowDef>());

        // Id рядків — у зворотному порядку ключів: порядок сітки (без опису рядка — за Id) ≠ порядок словника.
        var rowIds = Enumerable.Range(1, rowCount).ToDictionary(i => $"r{i}", i => 20_000L - i);
        var key = new PeriodKey(Period);
        var records = rowIds.Values
            .Select(id => new CellRecord(new CellAddress(key, id, 100), 3, new CellValueData { ValueNumeric = id }))
            .ToList();

        rows.ResolveTableInstanceAsync(TableInstance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(TableInstance, 700, 3, 2, Period));
        metadata.GetAsync(2, Arg.Any<CancellationToken>()).Returns(snapshot);
        rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(rowIds);
        // Версії й осиротілість — однакові у двох формах читання (окремі запити зрізу цілком / один запит сторінки).
        static string VersionOf(long id) => $"v{id}";
        static bool OrphanOf(long id) => id % 3 == 0;
        rows.GetRowVersionsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(rowIds.ToDictionary(kv => kv.Key, kv => VersionOf(kv.Value)));
        rows.GetOrphanFlagsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(rowIds.Values.ToDictionary(id => id, OrphanOf));
        rows.GetRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(rowIds.Select(kv => new RowState(kv.Key, kv.Value, VersionOf(kv.Value), OrphanOf(kv.Value))).ToList());
        cells.ReadSliceAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(records);
        cells.ReadSliceOfRowsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlySet<long>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var wanted = call.ArgAt<IReadOnlySet<long>>(2);
                return (IReadOnlyList<CellRecord>)[.. records.Where(r => wanted.Contains(r.Address.TableRowId))];
            });
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        access.CanEditSliceAsync(Arg.Any<AccessProfile>(), TableInstance, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<CellAddress, EditDecision>());
        access.CanEditCellsAsync(
                Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<CellAddress>>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<CellAddress, EditDecision>());
        access.PageDecisionsAsync(
                Arg.Any<AccessProfile>(), Arg.Any<TableInstanceRef>(), Arg.Any<DocumentReadScope>(), Arg.Any<IReadOnlyDictionary<long, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new SliceRowsDecisions(new Dictionary<CellAddress, EditDecision>(), new Dictionary<CellAddress, EditDecision>()));
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(async _ => ReadScopes.Everything(await metadata.GetAsync(2, CancellationToken.None)));
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.Ordinal)));
        methodologies.GetMethodologyIdsBoundToTableAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<int>());
        styles.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<int, StyleDef>());

        var states = Substitute.For<ITableRowStateReader>();
        states.ReadAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var wanted = call.ArgAt<IReadOnlyCollection<long>>(2).ToHashSet();
                return (IReadOnlyList<RowState>)[.. rowIds.Where(kv => wanted.Contains(kv.Value))
                    .Select(kv => new RowState(kv.Key, kv.Value, VersionOf(kv.Value), OrphanOf(kv.Value)))];
            });

        return new Fixture(
            new GetTableSliceHandler(rows, cells, metadata, units, access, methodologies, periods, styles, monthRouter: monthRouter, rowStates: states),
            cells, access, rows, rowIds, states);
    }

    private sealed record Fixture(
        GetTableSliceHandler Handler, ICellStore Cells, IAccessDecisionService Access, IRowStore Rows, Dictionary<string, long> RowIds,
        ITableRowStateReader States);

    private static LocalizedText Text(string s) => new(new Dictionary<string, string> { ["en"] = s });

    private static void SetId<T>(T entity, int id) where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static AccessProfile Profile() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p",
        UserId = 9,
        SecurityStamp = "s",
        Permissions = new HashSet<string>(StringComparer.Ordinal) { "Document.View", "Template.View" },
        Grants = new Dictionary<string, GrantLevel>(StringComparer.Ordinal),
        Denies = new HashSet<string>(StringComparer.Ordinal),
        RoleIds = new HashSet<int>(),
    };
}
