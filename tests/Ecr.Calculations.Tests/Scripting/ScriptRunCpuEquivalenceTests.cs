// tests/Ecr.Calculations.Tests/Scripting/ScriptRunCpuEquivalenceTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 8): дешевший прогін рядка дає ТОЙ САМИЙ вихід. Без JSON сліду (<c>OmitTraceDetail</c>,
/// прогін оркестратора без TraceSteps) і без величин живого перегляду (<c>ExecuteAsync</c>) значення, кроки (код, значення,
/// помилка, маска), прочитані аргументи й помилка кроку — ідентичні повному прогону; кеш скриптів витісняє найдавніше вжиті.
/// </summary>
public sealed class ScriptRunCpuEquivalenceTests
{
    private const string Script = """
        rows from T where row.C1 == "gas";
        var a = row.C2 * 2;
        var b = a + row.C3;
        var bad = row.C2 / 0;
        output Y1: kg = a + b;
        output Y2: kg = bad;
        """;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-8")]
    public async Task Без_JSON_сліду_і_без_величин_перегляду_вихід_той_самий()
    {
        var stand = new ScriptStand(Script, NumericMode.Strict);
        stand.AddTable("T").Column("C1", CellDataType.String).Column("C2").Column("C3")
            .Row("R1", ("C1", "gas"), ("C2", 10m), ("C3", 5m));
        var input = await stand.InputAsync("R1");
        var context = await stand.Module.PrepareAsync(
            stand.Methodology, ScriptStand.DocumentId, new PeriodKey(ScriptStand.PeriodValue), CancellationToken.None);

        var (full, values) = await stand.Module.ExecuteDetailedAsync(context, input, CancellationToken.None);
        var cheap = await stand.Module.ExecuteAsync(context, input with { OmitTraceDetail = true }, CancellationToken.None);
        var plain = await stand.Module.ExecuteAsync(context, input, CancellationToken.None);

        Assert.NotEmpty(values);
        Assert.NotEmpty(full.Trace);
        Assert.All(full.Trace, s => Assert.NotNull(s.Detail));
        Assert.All(cheap.Trace, s => Assert.Null(s.Detail));
        Assert.Equal(full.Trace.Select(s => s.Detail), plain.Trace.Select(s => s.Detail));

        foreach (var other in new[] { cheap, plain })
        {
            Assert.Equal(Shape(full.Values), Shape(other.Values));
            Assert.Equal(
                full.Trace.Select(s => (s.StepOrder, s.StepCode, s.Expression, s.Value, s.TraceJson, s.Masked, s.SubstanceEntryId)),
                other.Trace.Select(s => (s.StepOrder, s.StepCode, s.Expression, s.Value, s.TraceJson, s.Masked, s.SubstanceEntryId)));
            Assert.Equal(full.Inputs?.Select(a => a.ArgumentCode), other.Inputs?.Select(a => a.ArgumentCode));
            Assert.Equal(full.StepError, other.StepError);
            Assert.Equal(full.MissingArguments, other.MissingArguments);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "CALC-ENGINE-PERF-8")]
    public void Кеш_скриптів_4096_і_витісняє_найдавніше_вжиті()
    {
        Assert.Equal(4096, ScriptProgramCache.Capacity);
        var cache = new ScriptProgramCache();
        var compiled = 0;
        CompiledScript Compile()
        {
            compiled++;
            return null!;
        }

        for (var i = 0; i < ScriptProgramCache.Capacity; i++)
        {
            cache.GetOrAdd("k" + i, Compile);
        }

        cache.GetOrAdd("k0", Compile);
        Assert.Equal(ScriptProgramCache.Capacity, compiled);

        cache.GetOrAdd("new", Compile);

        Assert.True(cache.Contains("k0"));
        Assert.False(cache.Contains("k1"));
        Assert.True(cache.Contains("k" + (ScriptProgramCache.Capacity - 1)));
        Assert.True(cache.Contains("new"));
        Assert.Equal(ScriptProgramCache.Capacity - (ScriptProgramCache.Capacity / 4) + 1, cache.Count);
    }

    private static IEnumerable<string> Shape(IEnumerable<CalculationOutputValue> values)
        => values.Select(v => string.Join('|', v.OutputCode, v.Value, v.UnitId, v.SubstanceEntryId, v.Kind));
}
