// tests/Ecr.Infrastructure.Tests/Persistence/CalculationBindingStoreOutputScalesTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// calc-speedup-2 AC-2: масштаби виходів методології не обрізаються мовчки. Стеля — за РІЗНИМИ парами «вихід × масштаб»
/// (рядків прив'язок у методології 17 на Land 5 796, пар 18), понад неї — відмова, поодинці й пакетом.
/// </summary>
/// <remarks>
/// Мутації: прибрати <c>Distinct()</c> (рядки знову рахуються замість пар) — червоний перший тест; прибрати «+ 1» у
/// <c>Take</c> поодинокого виклику (обрізання) або відмову в пакеті — червоний другий.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalculationBindingStoreOutputScalesTests(SqlServerFixture sql)
{
    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Рядків_більше_за_стелю_а_пар_ні_масштаби_повні()
    {
        // 4 прив'язки, 2 пари: Y×2 (три колонки) і Z×4; стеля 2.
        var id = await ArrangeAsync(("Y", 2), ("Y", 2), ("Y", 2), ("Z", 4));
        await using var db = _builder.CreateContext();
        var store = new CalculationBindingStore(db) { OutputScalePairsCap = 2 };

        var single = await store.ListOutputScalesAsync(id, CancellationToken.None);
        var batch = await store.ListOutputScalesForMethodologiesAsync([id], CancellationToken.None);

        foreach (var scales in new[] { single, batch[id] })
        {
            Assert.Equal(2, scales.Count);
            Assert.Equal((byte)2, scales["Y"]);
            Assert.Equal((byte)4, scales["Z"]);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "calc-speedup-2")]
    public async Task Пар_більше_за_стелю_відмова_з_методологією_а_не_обрізання()
    {
        var over = await ArrangeAsync(("Y", 2), ("Z", 4), ("W", 1));
        var within = await ArrangeAsync(("Y", 2));
        await using var db = _builder.CreateContext();
        var store = new CalculationBindingStore(db) { OutputScalePairsCap = 2 };

        var single = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.ListOutputScalesAsync(over, CancellationToken.None));
        var batch = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.ListOutputScalesForMethodologiesAsync([within, over], CancellationToken.None));

        Assert.Contains($"Методологія {over}:", single.Message, StringComparison.Ordinal);
        Assert.Contains($"Методологія {over}:", batch.Message, StringComparison.Ordinal);
        Assert.Single(await store.ListOutputScalesAsync(within, CancellationToken.None));
    }

    /// <summary>Методологія з прив'язкою (вихід, масштаб колонки) на окрему колонку кожна.</summary>
    private async Task<int> ArrangeAsync(params (string Output, byte Scale)[] bindings)
    {
        var doc = await _builder.BuildAsync(columnCount: bindings.Length + 1, rowCount: 1);
        await using var db = _builder.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create($"OS_{Guid.NewGuid():N}"[..12]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Output scales" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        for (var i = 0; i < bindings.Length; i++)
        {
            var column = await db.ColumnDefs.SingleAsync(c => c.Id == doc.ColumnDefIds[i + 1]);   // [0] — текстова
            Assert.Equal(CellDataType.Decimal, column.DataType);
            column.SetNumericFormat(18, bindings[i].Scale);
            db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, column.Id, methodology.Id, bindings[i].Output, "{}"));
        }

        await db.SaveChangesAsync();
        return methodology.Id;
    }
}
