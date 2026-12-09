// tests/Ecr.Application.Tests/Documents/TableSliceHeadTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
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
        await f.Access.Received(1).CanEditCellsAsync(
            Arg.Any<AccessProfile>(), TableInstance, Arg.Any<PeriodKey>(),
            Arg.Is<IReadOnlyCollection<CellAddress>>(a => a.Count == 3 && a.All(c => head.Rows.Any(r => f.RowIds[r.RowKey] == c.TableRowId))),
            Arg.Any<CancellationToken>());
        await f.Cells.Received(1).ReadSliceOfRowsAsync(
            TableInstance,
            Arg.Any<PeriodKey>(),
            Arg.Is<IReadOnlySet<long>>(ids => ids.Count == 3 && head.Rows.All(r => ids.Contains(f.RowIds[r.RowKey]))),
            Arg.Any<CancellationToken>());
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

    private static Fixture Build(int rowCount)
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
        rows.GetRowVersionsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, string>());
        rows.GetOrphanFlagsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, bool>());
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
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(async _ => ReadScopes.Everything(await metadata.GetAsync(2, CancellationToken.None)));
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.Ordinal)));
        methodologies.GetMethodologyIdsBoundToTableAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<int>());
        styles.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<int, StyleDef>());

        return new Fixture(
            new GetTableSliceHandler(rows, cells, metadata, units, access, methodologies, periods, styles), cells, access, rowIds);
    }

    private sealed record Fixture(
        GetTableSliceHandler Handler, ICellStore Cells, IAccessDecisionService Access, Dictionary<string, long> RowIds);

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
