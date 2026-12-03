// tests/Ecr.Infrastructure.Tests/Persistence/CellStoreOfPeriodsTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ⚡ b31 issues-sql: <c>ReadCellsOfPeriodsAsync</c> — комірки кількох періодів ОДНИМ запитом; кожна комірка під своїм
/// періодом, рядком і колонкою (панель проблем «за рік», причини відхилення).
/// </summary>
/// <remarks>
/// Мутації: (1) запит на період замість одного — червоніє лічильник команд; (2) ключ періоду результату +1 — червоніє збіг адрес.
/// </remarks>
[Collection("SqlServer")]
public sealed class CellStoreOfPeriodsTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Комірки_двох_періодів_одна_команда_і_кожна_під_своїм_періодом_рядком_колонкою()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a = await builder.BuildAsync(periodKey: 202801, ct: CancellationToken.None);
        var b = await builder.BuildAsync(periodKey: 202802, ct: CancellationToken.None);
        var addressA = new CellAddress(a.PeriodKey, a.RowIds[0], a.ColumnDefIds[1]);
        var addressB = new CellAddress(b.PeriodKey, b.RowIds[1], b.ColumnDefIds[1]);

        var writer = new NormalizedCellStore(builder.CreateContext());
        await writer.ApplyAsync(new CellChangeSet(
            a.TableInstanceId, [new CellRecord(addressA, a.TableDefId, new CellValueData { ValueNumeric = 11m })], [],
            [a.RowIds[0]], ChangedByUserId: 1, IsLateEdit: false), CancellationToken.None);
        await writer.ApplyAsync(new CellChangeSet(
            b.TableInstanceId, [new CellRecord(addressB, b.TableDefId, new CellValueData { ValueNumeric = 22m })], [],
            [b.RowIds[1]], ChangedByUserId: 1, IsLateEdit: false), CancellationToken.None);

        var reader = new NormalizedCellStore(builder.CreateContext());
        using var counter = new SqlClientCommandCounter(new CommandTally());
        counter.Tally.Reset();
        var read = await reader.ReadCellsOfPeriodsAsync([addressA, addressB], CancellationToken.None);

        counter.AssertObserved();
        Assert.Equal(1, counter.Tally.Snapshot().Total);
        Assert.Equal(2, read.Count);
        Assert.Equal(11m, read[addressA].ValueNumeric);
        Assert.Equal(22m, read[addressB].ValueNumeric);
    }
}
