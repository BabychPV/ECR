// tests/Ecr.Application.Tests/Permits/SplitBatchLocksTests.cs
using Ecr.Application.Permits.History;
using Ecr.Application.Security;
using Xunit;

namespace Ecr.Application.Tests.Permits;

/// <summary>
/// ✎ b28 (огляд R3 0cdf21a9c, MED): план замків пакета поділу — ті самі ключі, що взяли б повторні перевірки й PATCH,
/// без повторів, в ОДНОМУ каноничному порядку (аркуш ↑, копія ↑, період ↑) на весь пакет.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЯ (локально, збірка OK): упорядкувати план за спаданням періоду → усі чотири червоні.
/// </remarks>
public sealed class SplitBatchLocksTests
{
    private static readonly int[] Year = [.. Enumerable.Range(1, 12).Select(m => 209900 + m)];

    private static (int Sheet, long? Copy, int Period)[] Keys(IEnumerable<SplitBatchLocks.Item> items)
        => [.. SplitBatchLocks.Plan(items).Select(s => (s.SheetDefId, s.CopyId, s.Period))];

    [Fact]
    public void Вересень_без_суми_і_січень_із_сумою_одним_проходом_за_зростанням()
    {
        var keys = Keys(
        [
            new(10, null, 209901, EditDecision.Allow() with { ColumnPeriod = 209909 }, Patched: false),
            new(10, null, 209901, EditDecision.Allow() with { ColumnPeriod = 209901 }, Patched: true),
        ]);

        Assert.Equal([(10, (long?)null, 209901), (10, null, 209909)], keys);
    }

    [Fact]
    public void Річний_із_сумою_бере_рік_і_період_екземпляра_без_повторів()
    {
        var keys = Keys(
        [
            new(10, null, 209901, EditDecision.Allow() with { AnnualPeriods = Year }, Patched: true),
            new(10, null, 209901, EditDecision.Allow() with { ColumnPeriod = 209909 }, Patched: false),
        ]);

        Assert.Equal(Year.Select(p => (10, (long?)null, p)), keys);
    }

    [Fact]
    public void Аркуш_читач_із_меншим_Id_і_його_копія_раніше_за_аркуш_правки_для_всього_пакета()
    {
        var dependent = EditDecision.Allow() with
        {
            AnnualPeriods = Year,
            DependentInput = true,
            DependentReaderSheets = [new DependentReaderSheet(3, "READ", [7])],
        };

        var keys = Keys(
        [
            new(5, null, 209901, dependent, Patched: false),
            new(3, null, 209909, EditDecision.Allow(), Patched: false),
        ]);

        var expected = Year.Select(p => (3, (long?)null, p))
            .Concat(Year.Select(p => (3, (long?)7, p)))
            .Concat(Year.Select(p => (5, (long?)null, p)));
        Assert.Equal(expected, keys);
    }

    [Fact]
    public void Копія_аркуша_після_оригіналу_і_кожна_зі_своїми_періодами()
    {
        var keys = Keys(
        [
            new(10, 4, 209903, EditDecision.Allow(), Patched: true),
            new(10, null, 209905, EditDecision.Allow(), Patched: false),
            new(10, 4, 209901, EditDecision.Allow(), Patched: false),
        ]);

        Assert.Equal([(10, (long?)null, 209905), (10, 4, 209901), (10, 4, 209903)], keys);
    }
}
