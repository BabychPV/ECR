// tests/Ecr.Expressions.Tests/Functions/ReferenceStreamFunctionTests.cs
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Functions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Expressions.Tests.Functions;

/// <summary>
/// ✎ calc-pi-2b: <c>STREAMVALUE(потік, колонка, asOf [, ключ, значення …])</c> — найпізніший рядок довідкового потоку з
/// часом ≤ asOf за ключами; немає рядка — <c>#N/A</c>; немає підготовлених потоків — <c>null</c>.
/// </summary>
/// <remarks>
/// Мутаційний доказ (лише цей клас): прибрати межу «час ≤ asOf» у <c>ReferenceStreamRows.Latest</c> (брати від кінця
/// масиву) — червоніють <see cref="Береться_найпізніший_рядок_не_пізніший_за_asOf"/> і
/// <see cref="Немає_рядка_за_ключами_чи_часом_дає_NA"/>.
/// </remarks>
public sealed class ReferenceStreamFunctionTests
{
    private static readonly DateTime Jan10 = new(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Jan20 = new(2026, 1, 20, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Feb01 = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public void Каталог_методологій_знає_STREAMVALUE_з_парами_ключів_і_в_Legacy()
    {
        var signature = DialectCatalog.Find(ReferenceStreamForms.Name);

        Assert.NotNull(signature);
        Assert.Equal((3, 19), (signature.MinArgs, signature.MaxArgs));
        Assert.True(DialectCatalog.IsAllowedIn(ReferenceStreamForms.Name, NumericMode.Legacy));
        Assert.True(Expr.Parse("STREAMVALUE('S1', 'Density', @AsOf, 'Unit', 'U1')", ExpressionDialect.Methodology).IsSuccess);
        Assert.True(ReferenceStreamForms.IsValidArgumentCount(5));
        Assert.False(ReferenceStreamForms.IsValidArgumentCount(4));
        Assert.False(ReferenceStreamForms.IsValidArgumentCount(21));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public void Береться_найпізніший_рядок_не_пізніший_за_asOf()
    {
        var context = Context(Streams());

        Assert.Equal(0.81m, Invoke(context, "s1", "Density", Jan10, "Unit", "U1").AsNumber());
        Assert.Equal(0.82m, Invoke(context, "S1", "density", Jan20.AddHours(1), "Unit", "U1").AsNumber());
        Assert.Equal(0.83m, Invoke(context, "S1", "Density", Feb01, "Unit", "U1").AsNumber());

        // Через обчислювач діалекту методологій: asOf — аргумент-дата.
        context.Inner.Arguments["AsOf"] = ExpressionValue.Date(Jan20);
        var value = Expr.Eval("STREAMVALUE('S1', 'Density', @AsOf, 'Unit', 'U1') * 2", context, ExpressionDialect.Methodology);
        Assert.Equal(1.64m, value.AsNumber());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public void Ключ_числом_порівнюється_як_число_текстом_як_текст_без_регістру()
    {
        var context = Context(Streams());

        // У рядку Line — "7.0" (текст), у виразі — число 7: обидва числові → збіг.
        Assert.Equal(1.5m, Invoke(context, "S1", "Factor", Feb01, "Line", 7m).AsNumber());
        Assert.Equal(1.5m, Invoke(context, "S1", "Factor", Feb01, "Line", "07").AsNumber());

        // Текст — обрізаний, без регістру; колонка не числова — текст.
        Assert.Equal("Gas", Invoke(context, "S1", "Kind", Feb01, "Unit", "  u2 ").Value);

        // Два ключі разом: рядок мусить збігтися за обома.
        Assert.Equal(1.5m, Invoke(context, "S1", "Factor", Feb01, "Unit", "U2", "Line", 7m).AsNumber());
        Assert.Equal(ExpressionErrors.NotAvailable,
            Invoke(context, "S1", "Factor", Feb01, "Unit", "U1", "Line", 7m).ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public void Немає_рядка_за_ключами_чи_часом_дає_NA()
    {
        var context = Context(Streams());

        Assert.Equal(ExpressionErrors.NotAvailable, Invoke(context, "S1", "Density", Jan10, "Unit", "U9").ErrorCode);
        Assert.Equal(ExpressionErrors.NotAvailable,
            Invoke(context, "S1", "Density", Jan10.AddDays(-1), "Unit", "U1").ErrorCode);

        // Підготовлений потік без рядків (невідомий код) — теж #N/A; не підготовлений (не літерал) — #REF.
        Assert.Equal(ExpressionErrors.NotAvailable, Invoke(context, "EMPTY", "Density", Feb01).ErrorCode);
        Assert.Equal(ExpressionErrors.BadReference, Invoke(context, "OTHER", "Density", Feb01).ErrorCode);

        // Рядок є, колонки немає — null.
        Assert.True(Invoke(context, "S1", "Missing", Feb01, "Unit", "U1").IsNull);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public void Аргументи_помилка_null_і_відсутність_потоків()
    {
        var context = Context(Streams());
        var date = ExpressionValue.Date(Feb01);
        var text = ExpressionValue.Text;

        // Непарний хвіст ключів, замало аргументів, asOf не дата — #VALUE.
        Assert.Equal(ExpressionErrors.BadValue,
            ReferenceStreamForms.Invoke([text("S1"), text("Density"), date, text("Unit")], context).ErrorCode);
        Assert.Equal(ExpressionErrors.BadValue, ReferenceStreamForms.Invoke([text("S1"), text("Density")], context).ErrorCode);
        Assert.Equal(ExpressionErrors.BadValue,
            ReferenceStreamForms.Invoke([text("S1"), text("Density"), ExpressionValue.Number(1)], context).ErrorCode);

        // Помилка аргументу — вона сама; null потоку чи asOf — null.
        Assert.Equal(ExpressionErrors.DivideByZero,
            ReferenceStreamForms.Invoke([text("S1"), ExpressionValue.Error(ExpressionErrors.DivideByZero), date], context).ErrorCode);
        Assert.True(ReferenceStreamForms.Invoke([ExpressionValue.Null, text("Density"), date], context).IsNull);
        Assert.True(ReferenceStreamForms.Invoke([text("S1"), text("Density"), ExpressionValue.Null], context).IsNull);

        // Потоків не готували (перегляд, тест без сховища) — null.
        Assert.True(Invoke(Context(null), "S1", "Density", Feb01, "Unit", "U1").IsNull);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "calc-pi-2b-STREAMVALUE")]
    public void Коди_потоків_збираються_з_літералів_першого_аргументу()
    {
        var parsed = Expr.Parse(
            "STREAMVALUE('S1', 'A', @D) + STREAMVALUE('s1', 'B', @D) * if(@X > 0, STREAMVALUE('S2', 'C', @D), 0)",
            ExpressionDialect.Methodology);

        Assert.True(parsed.IsSuccess);
        var codes = ReferenceStreamForms.StreamCodes(parsed.Expression!.Root).ToList();
        Assert.Equal(2, codes.Count);
        Assert.Contains("S1", codes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("S2", codes, StringComparer.OrdinalIgnoreCase);
        Assert.True(ReferenceStreamForms.MayUse("1 + streamvalue('S1', 'A', @D)"));
        Assert.False(ReferenceStreamForms.MayUse("DOCVALUE('HSE400', 'T', 'R')"));
    }

    private static ExpressionValue Invoke(IEvaluationContext context, string stream, string column, DateTime asOf, params object[] keys)
    {
        List<ExpressionValue> args = [ExpressionValue.Text(stream), ExpressionValue.Text(column), ExpressionValue.Date(asOf)];
        foreach (var key in keys)
        {
            args.Add(key switch
            {
                decimal m => ExpressionValue.Number(m),
                string s => ExpressionValue.Text(s),
                _ => throw new ArgumentOutOfRangeException(nameof(keys)),
            });
        }

        return ReferenceStreamForms.Invoke(args, context);
    }

    private static FakeStreams Streams()
    {
        static ReferenceStreamRow Row(string key, DateTime time, DateTime? rowDate, params (string, object?)[] values)
            => new(key, time, rowDate, values.Select(v => new KeyValuePair<string, object?>(v.Item1, v.Item2)));

        return new FakeStreams(new Dictionary<string, ReferenceStreamRows>(StringComparer.OrdinalIgnoreCase)
        {
            ["S1"] = new([
                Row("a", Jan10, null, ("Unit", "U1"), ("Density", 0.81m)),
                Row("b", Jan20.AddDays(5), Jan20, ("Unit", "U1"), ("Density", 0.82m)),
                Row("c", Jan20.AddDays(8), null, ("Unit", "U1"), ("Density", 0.83m)),
                Row("d", Jan10, null, ("Unit", "U2"), ("Line", "7.0"), ("Factor", 1.5m), ("Kind", "Gas")),
            ]),
            ["EMPTY"] = new([]),
        });
    }

    private static StreamContext Context(IReferenceStreamLookup? streams) => new(new TestEvaluationContext(), streams);

    /// <summary>Підготовлені потоки за кодом: той самий <see cref="ReferenceStreamRows"/>, що в модулі.</summary>
    private sealed class FakeStreams(Dictionary<string, ReferenceStreamRows> streams) : IReferenceStreamLookup
    {
        public ReferenceStreamRead Read(string streamCode, DateTime asOf, IReadOnlyList<ReferenceStreamKey> keys)
            => !streams.TryGetValue(streamCode, out var rows)
                ? new ReferenceStreamRead(null, ReferenceStreamMiss.NotLoaded)
                : rows.Latest(asOf, keys) is { } row
                    ? new ReferenceStreamRead(row, null)
                    : new ReferenceStreamRead(null, ReferenceStreamMiss.NoRow);
    }

    /// <summary>Тестовий контекст із потоками (решта — <see cref="TestEvaluationContext"/>).</summary>
    private sealed class StreamContext(TestEvaluationContext inner, IReferenceStreamLookup? streams) : IEvaluationContext
    {
        public TestEvaluationContext Inner { get; } = inner;

        public IReferenceStreamLookup? ReferenceStreams { get; } = streams;

        public PeriodContext Period => Inner.Period;

        public IReadOnlyList<ExpressionValue> Read(CellReferenceNode reference) => Inner.Read(reference);

        public ExpressionValue GetCell(int tableDefId, string rowKey, int columnDefId, int periodOffset)
            => Inner.GetCell(tableDefId, rowKey, columnDefId, periodOffset);

        public IReadOnlyList<ExpressionValue> GetCellsByPredicate(int tableDefId, string filterJson, int columnDefId)
            => Inner.GetCellsByPredicate(tableDefId, filterJson, columnDefId);

        public ExpressionValue GetArgument(string name) => Inner.GetArgument(name);

        public ExpressionValue GetConstant(string name) => Inner.GetConstant(name);

        public ExpressionValue GetFormulaResult(string name) => Inner.GetFormulaResult(name);

        public ExpressionValue GetHeader(string name) => Inner.GetHeader(name);

        public ExpressionValue Convert(ExpressionValue value, string fromUnitCode, string toUnitCode)
            => Inner.Convert(value, fromUnitCode, toUnitCode);
    }
}
