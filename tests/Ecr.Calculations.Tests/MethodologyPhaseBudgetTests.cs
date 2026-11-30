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
    /// MED-2: 4 порожні таблиці, далі 16 по повному рядку (600 комірок); бюджет — 4 таких рядки з копіями. Пік (утримане +
    /// порція з усіма копіями ДО перевірки бюджету) не перевищує бюджету; кожен зріз читається рівно раз.
    /// </summary>
    /// <remarks>⛔ Мутації: не рахувати копії (<c>BatchCopies</c> = 1) або не обмежувати порцію — пік понад бюджет.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Порожні_таблиці_а_за_ними_великі_пік_у_бюджеті_і_кожен_зріз_раз()
    {
        const int row = 600;
        var ids = Enumerable.Range(1, 20).Select(i => (long)i).ToList();
        var store = new CountingStore(id => id <= 4 ? [] : [.. Enumerable.Range(1, row).Select(c => Cell(id, c))]);
        var reads = new MethodologyPhaseReadCache(maxRetainedCells: row * 3 * 4);

        await Resolver(store, ids.ToDictionary(id => id, id => id <= 4 ? 0 : 1)).PrefetchSlicesAsync(ids, Period, reads, CancellationToken.None);
        Assert.Equal(8, store.BatchSizes[0]);
        Assert.InRange(reads.PeakHeldCells, row * 3, reads.MaxRetainedCells);
        Assert.Equal(0, reads.PendingCells);

        await ReadAllAsync(ids, store, reads);
        Assert.All(ids, id => Assert.Equal(1, store.ReadsOf(id)));
        Assert.True(reads.RetainedCells <= reads.MaxRetainedCells);
    }

    /// <summary>Таблиця, що сама більша за бюджет, у пакет не йде, а решта за нею — йде.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Завелика_таблиця_читається_прив_язкою_а_решта_пакетом()
    {
        var store = new CountingStore(id => [Cell(id, 1)]);
        var reads = new MethodologyPhaseReadCache(maxRetainedCells: 4000);

        await Resolver(store, new() { [1] = 100, [2] = 1, [3] = 1 }).PrefetchSlicesAsync([1, 2, 3], Period, reads, CancellationToken.None);

        Assert.Equal([2], store.BatchSizes);
        Assert.Equal(0, store.ReadsOf(1));
        Assert.Equal(1, store.ReadsOf(2));
        Assert.Equal(1, store.ReadsOf(3));
    }

    /// <summary>Зріз понад бюджет не утримується, але віддається першому читачеві без другого читання.</summary>
    /// <remarks>⛔ Мутація: не віддавати — поодиноке читання.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Зріз_понад_бюджет_віддається_першому_читачеві()
    {
        var store = new CountingStore(id => [Cell(id, 1), Cell(id, 2)]);
        var reads = new MethodologyPhaseReadCache(maxRetainedCells: 3);
        Assert.True(reads.TrySeedSlice(1, Period, [Cell(1, 1), Cell(1, 2)]));
        Assert.True(reads.TrySeedSlice(2, Period, [Cell(2, 1), Cell(2, 2)]));
        Assert.Equal(2, reads.RetainedCells);
        Assert.Equal(2, reads.PendingCells);

        await ReadAllAsync([1, 2], store, reads);
        Assert.Equal(0, store.SingleCalls);
        Assert.Equal(0, reads.PendingCells);
    }

    /// <summary>MED-1: рядок, доданий між читанням рядків і зрізів, у фазі не з'являється.</summary>
    /// <remarks>⛔ Мутація: читати ключі рядків ПІСЛЯ зрізів — «R2» є серед рядків без комірок.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Рядок_доданий_між_читаннями_не_з_являється_без_комірок()
    {
        var added = false;
        var cells = Substitute.For<ICellStore>();
        cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Period, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            added = true;
            return Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>>(
                new Dictionary<long, IReadOnlyList<CellRecord>> { [1] = [Cell(1, 1)] });
        });
        var rows = Substitute.For<IRowStore>();
        IReadOnlyDictionary<string, long> Now() => added
            ? new Dictionary<string, long> { ["R1"] = 1, ["R2"] = 2 }
            : new Dictionary<string, long> { ["R1"] = 1 };
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Period, Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>(
                new Dictionary<long, IReadOnlyDictionary<string, long>> { [1] = Now() }));
        var reads = new MethodologyPhaseReadCache(maxRetainedCells: 100_000);

        await new MethodologyResolver(Substitute.For<IMethodologyStore>(), cells, rows)
            .PrefetchSlicesAsync([1, 2], Period, reads, CancellationToken.None);

        Assert.True(added);
        Assert.Equal(["R1"], (await reads.RowIdsAsync(1, Period, () => Task.FromResult(Now()))).Keys);
        Assert.Empty(await reads.RowIdsAsync(2, Period, () => Task.FromResult(Now())));
    }

    /// <summary>LOW-2: той самий порядок комірок і рядків, чи зріз прийшов пакетом, чи поодинці, у будь-якому порядку бази.</summary>
    /// <remarks>⛔ Мутація: не впорядковувати зріз пакета або поодинокого читання.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Порядок_пакетного_і_поодинокого_читання_однаковий()
    {
        IReadOnlyList<CellRecord> shuffled = [Cell(2, 1), Cell(1, 2), Cell(2, 0), Cell(1, 1)];
        var batch = new MethodologyPhaseReadCache(100);
        batch.TrySeedSlice(7, Period, shuffled);
        batch.SeedRowIds(7, Period, new Dictionary<string, long> { ["B"] = 2, ["A"] = 1 });
        var single = new MethodologyPhaseReadCache(100);

        foreach (var reads in new[] { batch, single })
        {
            var slice = await reads.SliceAsync(7, Period, () => Task.FromResult<IReadOnlyList<CellRecord>>([.. shuffled.Reverse()]));
            Assert.Equal([(1L, 1), (1L, 2), (2L, 0), (2L, 1)], slice.Select(c => (c.Address.TableRowId, c.Address.ColumnDefId)));
            var rowIds = await reads.RowIdsAsync(
                7, Period, () => Task.FromResult<IReadOnlyDictionary<string, long>>(new Dictionary<string, long> { ["B"] = 2, ["A"] = 1 }));
            Assert.Equal(["A", "B"], rowIds.Keys);
        }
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
        var reads = new MethodologyPhaseReadCache(maxRetainedCells: 10_000);

        await Resolver(store, new() { [1] = 1 }).PrefetchSlicesAsync([1, 2, 3], Period, reads, CancellationToken.None);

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

    /// <summary>Резолвер над сховищем; <paramref name="rowCounts"/> — рядків у кожному екземплярі.</summary>
    private static MethodologyResolver Resolver(CountingStore store, Dictionary<long, int> rowCounts)
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Period, Arg.Any<CancellationToken>()).Returns(
            rowCounts.Where(r => r.Value > 0).ToDictionary(
                r => r.Key,
                r => (IReadOnlyDictionary<string, long>)Enumerable.Range(1, r.Value).ToDictionary(i => $"R{i}", i => (r.Key * 1000) + i)));
        return new MethodologyResolver(Substitute.For<IMethodologyStore>(), store.Cells, rows);
    }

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
