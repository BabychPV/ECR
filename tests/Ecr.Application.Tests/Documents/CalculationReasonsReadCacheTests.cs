// tests/Ecr.Application.Tests/Documents/CalculationReasonsReadCacheTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ⚡ b27 (issues-year-batch): читання, спільні для місяців однієї відповіді «проблеми за рік», виконуються один раз, а
/// відповідь кешу дорівнює прямому читанню сховища (доказ тотожності результату).
/// </summary>
/// <remarks>
/// ⚠ МУТАЦІЙНИЙ ДОКАЗ (локально, не в коміті): кеш завжди йде в сховище (<c>TryGetValue</c> → <c>false</c>, <c>missing</c> =
/// усі адреси) — червоніють усі лічильні тести цього класу; жива база: doc 96 5355 → 960 звернень, тіло відповіді те саме
/// (<c>fc /b</c>, 191511 байт).
/// </remarks>
public sealed class CalculationReasonsReadCacheTests
{
    private static readonly PeriodKey Jan = new(202601);
    private static readonly PeriodKey Feb = new(202602);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "b27-issues-year-batch")]
    public async Task Рядки_екземпляра_в_періоді_читаються_одним_запитом_на_пару()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetRowIdsAsync(5, Jan, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, long> { ["A"] = 1 });
        rows.GetRowIdsAsync(5, Feb, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, long> { ["A"] = 2 });
        var cache = new CalculationReasonsReadCache();

        for (var month = 0; month < 12; month++)
        {
            Assert.Equal(1, (await cache.RowIdsAsync(rows, 5, Jan, CancellationToken.None))["A"]);
            Assert.Equal(2, (await cache.RowIdsAsync(rows, 5, Feb, CancellationToken.None))["A"]);
        }

        await rows.Received(1).GetRowIdsAsync(5, Jan, Arg.Any<CancellationToken>());
        await rows.Received(1).GetRowIdsAsync(5, Feb, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ⚡ b29 issues-year-perf: відповідь «за рік» читає рядки ВСІХ екземплярів документа в періоді одним пакетом (було: запит на
    /// пару «екземпляр × період»; doc 96 — 271 → 12). Мутація: <c>PrefetchPeriodRows</c> не вмикати — поштучні запити, червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "b29-issues-year-perf")]
    public async Task Рядки_періоду_для_відповіді_за_рік_читаються_пакетом_і_ті_самі_що_поштучно()
    {
        var rows = Substitute.For<IRowStore>();
        IReadOnlyList<TableInstanceRef> instances =
            [new TableInstanceRef(5, 96, 1, 9, 202601), new TableInstanceRef(6, 96, 2, 9, 202601), new TableInstanceRef(7, 96, 3, 9, 202601)];
        rows.GetTableInstancesAsync(96, Jan, Arg.Any<CancellationToken>()).Returns(instances);
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Jan, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [5] = new Dictionary<string, long> { ["A"] = 1 },
                [6] = new Dictionary<string, long> { ["A"] = 2 },
            });
        var cache = new CalculationReasonsReadCache { PrefetchPeriodRows = true };

        Assert.Equal(1, (await cache.RowIdsAsync(rows, 96, 5, Jan, CancellationToken.None))["A"]);
        Assert.Equal(2, (await cache.RowIdsAsync(rows, 96, 6, Jan, CancellationToken.None))["A"]);
        Assert.Empty(await cache.RowIdsAsync(rows, 96, 7, Jan, CancellationToken.None));   // екземпляр без рядків — порожньо, як поштучно

        await rows.Received(1).GetTableInstancesAsync(96, Jan, Arg.Any<CancellationToken>());
        await rows.Received(1).GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Jan, Arg.Any<CancellationToken>());
        await rows.DidNotReceiveWithAnyArgs().GetRowIdsAsync(default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "b29-issues-year-perf")]
    public async Task Без_прапора_пакета_рядки_читаються_поштучно_як_доти_а_невідомий_пакету_екземпляр_окремо()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetRowIdsAsync(5, Jan, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, long> { ["A"] = 1 });
        rows.GetTableInstancesAsync(96, Jan, Arg.Any<CancellationToken>()).Returns(Array.Empty<TableInstanceRef>());
        rows.GetRowIdsAsync(8, Jan, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, long> { ["B"] = 4 });

        var single = new CalculationReasonsReadCache();
        Assert.Equal(1, (await single.RowIdsAsync(rows, 96, 5, Jan, CancellationToken.None))["A"]);
        await rows.DidNotReceiveWithAnyArgs().GetTableInstancesAsync(default, default, default);

        var year = new CalculationReasonsReadCache { PrefetchPeriodRows = true };
        Assert.Equal(4, (await year.RowIdsAsync(rows, 96, 8, Jan, CancellationToken.None))["B"]);
        await rows.Received(1).GetRowIdsAsync(8, Jan, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "b27-issues-year-batch")]
    public async Task Екземпляри_таблиці_за_рік_читаються_один_раз_на_таблицю()
    {
        var rows = Substitute.For<IRowStore>();
        IReadOnlyList<TableInstanceRef> found = [new TableInstanceRef(7, 96, 3, 9, 202601)];
        rows.GetTableInstancesOfTableInYearAsync(96, 3, 2026, Arg.Any<CancellationToken>()).Returns(found);
        var cache = new CalculationReasonsReadCache();

        for (var month = 0; month < 12; month++)
        {
            Assert.Same(found, await cache.InstancesOfTableInYearAsync(rows, 96, 3, 2026, CancellationToken.None));
        }

        await rows.Received(1).GetTableInstancesOfTableInYearAsync(96, 3, 2026, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "b27-issues-year-batch")]
    public async Task Комірки_читаються_лише_раз_відсутня_комірка_не_читається_знову_і_значення_ті_самі()
    {
        var present = new CellAddress(Jan, 10, 1);
        var absent = new CellAddress(Jan, 10, 2);
        var other = new CellAddress(Feb, 11, 1);
        var value = new CellValueData { ValueString = "x" };
        var store = Substitute.For<ICellStore>();
        store.ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
             .Returns(call => (IReadOnlyDictionary<CellAddress, CellValueData>)call.Arg<IReadOnlyCollection<CellAddress>>()
                 .Where(a => a == present).ToDictionary(a => a, _ => value));
        var cache = new CalculationReasonsReadCache();

        var first = await cache.ReadCellsAsync(store, [present, absent], CancellationToken.None);
        var second = await cache.ReadCellsAsync(store, [present, absent, other], CancellationToken.None);
        var third = await cache.ReadCellsAsync(store, [absent, present], CancellationToken.None);

        // Те саме, що віддало б сховище: «немає комірки» лишається «немає», а не порожнім значенням.
        Assert.Equal(value, Assert.Single(first).Value);
        Assert.False(first.ContainsKey(absent));
        Assert.Equal(value, second[present]);
        Assert.False(second.ContainsKey(other));
        Assert.Equal(value, Assert.Single(third).Value);

        // Друге читання питає лише нову адресу; третє — нічого.
        await store.Received(2).ReadCellsAsync(Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>());
        await store.Received(1).ReadCellsAsync(
            Arg.Is<IReadOnlyCollection<CellAddress>>(a => a.Count == 1 && a.Contains(other)), Arg.Any<CancellationToken>());
    }
}
