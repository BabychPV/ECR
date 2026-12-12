// tests/Ecr.Calculations.Tests/Scripting/ReferenceStreamScriptTests.cs
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ calc-pi-2b: <c>STREAMVALUE</c> у скрипті методології через справжній <see cref="ScriptCalculationModule"/> — модуль читає
/// рядки лише потоків-літералів скрипта до кінця періоду (останній день включно), скрипт отримує значення «станом на».
/// </summary>
/// <remarks>
/// Мутаційний доказ: у <c>ScriptCalculationModule.PrepareAsync</c> не передати <c>ReferenceStreams</c> у контекст прив'язки —
/// червоніє <see cref="Модуль_готує_лише_потоки_скрипта_і_скрипт_читає_значення_станом_на"/> (null замість числа).
/// </remarks>
public sealed class ReferenceStreamScriptTests
{
    private const string Script = """
        rows from T1;
        output X : t = STREAMVALUE("S1", "Density", period.End, "Unit", row.U) * row.V;
        """;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public async Task Модуль_готує_лише_потоки_скрипта_і_скрипт_читає_значення_станом_на()
    {
        var rows = new FakeReferenceRows(
            Row("S1", "a", new DateTime(2099, 1, 10, 8, 0, 0, DateTimeKind.Utc), """{"Unit":"U1","Density":0.8}"""),
            Row("S1", "b", new DateTime(2099, 1, 12, 8, 0, 0, DateTimeKind.Utc), """{"Unit":"U2","Density":5}"""),
            // Останній день періоду після півночі: прочитано (до 1 лютого), але пізніше за period.End (північ 31.01).
            Row("S1", "c", new DateTime(2099, 1, 31, 10, 0, 0, DateTimeKind.Utc), """{"Unit":"U1","Density":0.9}"""),
            Row("S1", "d", new DateTime(2099, 2, 5, 0, 0, 0, DateTimeKind.Utc), """{"Unit":"U1","Density":7}"""),
            Row("S2", "e", new DateTime(2099, 1, 5, 0, 0, 0, DateTimeKind.Utc), """{"Unit":"U1","Density":9}"""));
        var stand = new ScriptStand(Script) { ReferenceRows = rows };
        stand.AddTable("T1")
            .Column("U", Domain.Enums.CellDataType.String)
            .Column("V")
            .Row("R1", ("U", "U1"), ("V", 2m));

        var (output, _) = await stand.RunAsync("R1");

        Assert.Equal(1.6m, ScriptStand.Value(output, "X"));
        var read = Assert.Single(rows.Reads);
        Assert.Equal(["S1"], read.Codes);
        Assert.Equal(new DateTime(2099, 2, 1), read.Until);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public async Task Скрипт_без_STREAMVALUE_не_читає_потоків_а_без_сховища_значення_порожнє()
    {
        var rows = new FakeReferenceRows();
        var plain = new ScriptStand("rows from T1;\noutput X : t = row.V;\n") { ReferenceRows = rows };
        plain.AddTable("T1").Column("V").Row("R1", ("V", 2m));
        await plain.RunAsync("R1");
        Assert.Empty(rows.Reads);

        var noStore = new ScriptStand(Script);
        noStore.AddTable("T1")
            .Column("U", Domain.Enums.CellDataType.String)
            .Column("V")
            .Row("R1", ("U", "U1"), ("V", 2m));
        var (output, _) = await noStore.RunAsync("R1");
        Assert.Null(ScriptStand.Value(output, "X"));
    }

    private static CalcSubjectReferenceRow Row(string code, string key, DateTime time, string json)
        => new(code, key, time, null, json);

    /// <summary>Сховище рядків потоків у пам'яті: фільтр «код × час &lt; межа», як у запиті EF.</summary>
    private sealed class FakeReferenceRows(params CalcSubjectReferenceRow[] rows) : ICalcSubjectReferenceRows
    {
        public List<(string[] Codes, DateTime Until)> Reads { get; } = [];

        public Task<IReadOnlyList<CalcSubjectReferenceRow>> ReadAsync(
            IReadOnlyCollection<string> streamCodes, DateTime until, CancellationToken ct)
        {
            Reads.Add(([.. streamCodes], until));
            IReadOnlyList<CalcSubjectReferenceRow> result =
            [
                .. rows.Where(r => streamCodes.Contains(r.StreamCode, StringComparer.OrdinalIgnoreCase)
                                   && (r.RowDate ?? r.SourceTime) < until),
            ];
            return Task.FromResult(result);
        }
    }
}
