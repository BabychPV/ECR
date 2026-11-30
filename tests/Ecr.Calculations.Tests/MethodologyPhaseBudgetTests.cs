// tests/Ecr.Calculations.Tests/MethodologyPhaseBudgetTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests;

/// <summary>
/// calc-speedup-2 AC-5/AC-6: пакетне читання зрізів фази методологій (<see cref="MethodologyResolver.PrefetchSlicesAsync"/>)
/// і бюджет кешу виклику (<see cref="MethodologyPhaseReadCache"/>): утримане не перевищує бюджету, жоден зріз не
/// читається з бази двічі, сирий зріз і зріз із дефолтами не рахуються двічі, порожній екземпляр пакета — у кеші.
/// </summary>
public sealed class MethodologyPhaseBudgetTests
{
    private static readonly PeriodKey Period = new(202610);

    /// <summary>
    /// 130 екземплярів по 10 комірок, бюджет 500: порції 4 + 16 + 30 рівно заповнюють бюджет, решта 80 — поодинці. Пік
    /// (утримане + щойно прочитана порція до перевірки бюджету) не перевищує бюджету, кожен зріз читається рівно раз.
    /// </summary>
    /// <remarks>⛔ Мутація: не обмежувати порцію рештою бюджету — третя порція читає 64 екземпляри, пік 840.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Понад_бюджет_пік_у_бюджеті_і_жоден_зріз_не_читається_двічі()
    {
        var ids = Enumerable.Range(1, 130).Select(i => (long)i).ToList();
        var store = new CountingStore(id => [.. Enumerable.Range(1, 10).Select(c => Cell(id, c))]);
        var reads = new MethodologyPhaseReadCache(maxRetainedCells: 500);

        await Resolver(store.Cells).PrefetchSlicesAsync(ids, Period, reads, CancellationToken.None);
        await ReadAllAsync(ids, store, reads);

        Assert.Equal([4, 16, 30], store.BatchSizes);
        Assert.Equal(80, store.SingleCalls);
        Assert.Equal(500, reads.PeakHeldCells);
        Assert.All(ids, id => Assert.Equal(1, store.ReadsOf(id)));
    }

    /// <summary>
    /// Зрізи різного розміру: оцінка за першими порціями мала (1 комірка), далі — по 10. Порція, що не вмістилась, не
    /// утримується, але й не читається вдруге; наступних порцій немає.
    /// </summary>
    /// <remarks>⛔ Мутація: зріз понад бюджет не віддавати читачеві — він читається вдруге.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Раптово_більші_зрізи_не_утримуються_понад_бюджет_і_не_читаються_двічі()
    {
        var ids = Enumerable.Range(1, 130).Select(i => (long)i).ToList();
        var store = new CountingStore(id => [.. Enumerable.Range(1, id <= 4 ? 1 : 10).Select(c => Cell(id, c))]);
        var reads = new MethodologyPhaseReadCache(maxRetainedCells: 100);

        await Resolver(store.Cells).PrefetchSlicesAsync(ids, Period, reads, CancellationToken.None);
        Assert.Equal([4, 16], store.BatchSizes);
        Assert.Equal(94, reads.RetainedCells);
        Assert.Equal(70, reads.PendingCells);

        await ReadAllAsync(ids, store, reads);
        Assert.All(ids, id => Assert.Equal(1, store.ReadsOf(id)));
        Assert.Equal(0, reads.PendingCells);
        Assert.True(reads.RetainedCells <= reads.MaxRetainedCells);
    }

    private static async Task ReadAllAsync(List<long> ids, CountingStore store, MethodologyPhaseReadCache reads)
    {
        foreach (var id in ids)
        {
            var slice = await reads.SliceAsync(id, Period, () => store.Cells.ReadSliceAsync(id, Period, CancellationToken.None));
            Assert.All(slice, c => Assert.Equal(id, c.Address.TableRowId));
        }
    }

    /// <summary>
    /// ✎ AC-5: екземпляр, якого пакет не повернув (жодної непорожньої комірки), — порожній зріз у кеші; прив'язка не
    /// йде за ним у базу поодинці.
    /// </summary>
    /// <remarks>⛔ Мутація: класти лише повернуте пакетом (як в AC-4) — два поодинокі читання.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Порожній_екземпляр_пакета_не_читається_поодинці()
    {
        var store = new CountingStore(id => id == 1 ? [Cell(id, 1)] : []);
        var reads = new MethodologyPhaseReadCache(maxRetainedCells: 100);

        await Resolver(store.Cells).PrefetchSlicesAsync([1, 2, 3], Period, reads, CancellationToken.None);

        foreach (var id in new long[] { 2, 3 })
        {
            Assert.Empty(await reads.SliceAsync(id, Period, () => store.Cells.ReadSliceAsync(id, Period, CancellationToken.None)));
        }

        Assert.Equal(0, store.SingleCalls);
    }

    /// <summary>
    /// ✎ AC-6: зріз із дефолтами (<c>TableAsync</c>) поверх сирого зрізу, уже утриманого кешем, рахується лише своїми
    /// додатковими комірками: 10 сирих + 2 дефолти = 12 утриманих, а не 22.
    /// </summary>
    /// <remarks>⛔ Мутація: рахувати <c>TableRead.Slice.Count</c> цілком (як до AC-6) — 22.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Зріз_з_дефолтами_не_рахує_сирий_зріз_удруге()
    {
        var reads = new MethodologyPhaseReadCache(maxRetainedCells: 1000);
        IReadOnlyList<CellRecord> raw = [.. Enumerable.Range(1, 10).Select(i => Cell(7, i))];
        Assert.True(reads.TrySeedSlice(7, Period, raw));
        Assert.Equal(10, reads.RetainedCells);

        var instance = new TableInstanceRef(7, 1, 1, 1, Period.Value);
        await reads.TableAsync(7, () => Task.FromResult(new TableRead(
            instance, Period, new Dictionary<string, long>(), [.. raw, Cell(7, 11), Cell(7, 12)])));

        Assert.Equal(12, reads.RetainedCells);
    }

    private static MethodologyResolver Resolver(ICellStore cells)
        => new(Substitute.For<IMethodologyStore>(), cells, Substitute.For<IRowStore>());

    private static CellRecord Cell(long rowId, int column)
        => new(new CellAddress(Period, rowId, column), 1, new CellValueData { ValueNumeric = column });

    /// <summary>Сховище, що рахує, скільки разів кожен екземпляр читався з «бази» (пакетом і поодинці).</summary>
    private sealed class CountingStore
    {
        private readonly Dictionary<long, int> _reads = [];

        public CountingStore(Func<long, IReadOnlyList<CellRecord>> sliceOf)
        {
            Cells = Substitute.For<ICellStore>();
            Cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Period, Arg.Any<CancellationToken>()).Returns(call =>
            {
                BatchSizes.Add(call.ArgAt<IReadOnlyList<long>>(0).Count);
                var result = new Dictionary<long, IReadOnlyList<CellRecord>>();
                foreach (var id in call.ArgAt<IReadOnlyList<long>>(0))
                {
                    Count(id);
                    var slice = sliceOf(id);
                    if (slice.Count > 0)
                    {
                        result[id] = slice;   // контракт: екземпляр без комірок у результат не потрапляє
                    }
                }

                return Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>>(result);
            });
            Cells.ReadSliceAsync(Arg.Any<long>(), Period, Arg.Any<CancellationToken>()).Returns(call =>
            {
                SingleCalls++;
                Count(call.ArgAt<long>(0));
                return Task.FromResult(sliceOf(call.ArgAt<long>(0)));
            });
        }

        public ICellStore Cells { get; }

        public List<int> BatchSizes { get; } = [];

        public int SingleCalls { get; private set; }

        public int ReadsOf(long id) => _reads.GetValueOrDefault(id);

        private void Count(long id) => _reads[id] = _reads.GetValueOrDefault(id) + 1;
    }
}
