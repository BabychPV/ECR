// tests/Ecr.Calculations.Tests/Scripting/SourceDocumentScriptTests.cs
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ hse400-direct-ref P1 (AC-1, AC-6, AC-10): <c>DOCVALUE("HSE400", таблиця, рядок)</c> у скрипті методології через
/// справжній <see cref="ScriptCalculationModule"/> — документ HSE400 ПРОЄКТУ документа прив'язки, рік/місяць — період
/// прогону (січень 2099 стенда), без року й місяця в тексті.
/// </summary>
/// <remarks>
/// Мутаційний доказ: у <c>ScriptCalculationModule.PrepareAsync</c> не передати <c>SourceDocuments</c> у контекст прив'язки —
/// червоніє <see cref="Скрипт_читає_HSE400_свого_проєкту_за_рік_і_місяць_періоду"/>.
/// </remarks>
public sealed class SourceDocumentScriptTests
{
    private const string Script = """
        rows from T1;
        output X : t = DOCVALUE("HSE400", row.S, "Density20") * row.V;
        """;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "hse400-direct-ref-AC-1")]
    public async Task Скрипт_читає_HSE400_свого_проєкту_за_рік_і_місяць_періоду()
    {
        var sources = new FakeSourceDocumentValues()
            .Document(ScriptStand.DocumentId, projectId: 5)
            .Value(5, "HSE400", 2099, 1, "FG_Internal", "Density20", 0.8m)
            .Value(5, "HSE400", 2099, 2, "FG_Internal", "Density20", 7m)
            .Value(6, "HSE400", 2099, 1, "FG_Internal", "Density20", 9m);
        var stand = Stand(sources);

        var (output, _) = await stand.RunAsync("R1");

        Assert.Equal(1.6m, ScriptStand.Value(output, "X"));
        Assert.Equal([(5, "HSE400", 2099)], sources.Reads);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "hse400-direct-ref-AC-4")]
    public async Task Скрипт_у_проєкті_без_HSE400_не_дає_числа()
    {
        // HSE400 є лише в проєкті 6, документ стенда — у проєкті 5.
        var sources = new FakeSourceDocumentValues()
            .Document(ScriptStand.DocumentId, projectId: 5)
            .Value(6, "HSE400", 2099, 1, "FG_Internal", "Density20", 9m);

        var (output, _) = await Stand(sources).RunAsync("R1");

        Assert.Null(ScriptStand.Value(output, "X"));
    }

    private static ScriptStand Stand(FakeSourceDocumentValues sources)
    {
        var stand = new ScriptStand(Script) { SourceDocuments = sources };
        stand.AddTable("T1")
            .Column("S", Domain.Enums.CellDataType.String)
            .Column("V")
            .Row("R1", ("S", "FG_Internal"), ("V", 2m));
        return stand;
    }
}
