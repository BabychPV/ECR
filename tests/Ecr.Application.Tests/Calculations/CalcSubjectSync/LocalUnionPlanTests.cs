using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture: локальне виконання гілок власного запиту — семантика RTQP (рядки без регістру, INSTR з 1, NULL
/// тризначний, ціле — Int32) на формах робочих потоків; конструкція поза підмножиною — план <c>null</c> (гілки читає джерело).
/// </summary>
public sealed class LocalUnionPlanTests
{
    private const string Table = "[Master].[Category].[Auto_V]";

    /// <summary>Форма потоку FLERT_INT_FG_PI: INSTR, OR, IS NULL, CASE, літерали.</summary>
    private const string Intermittent =
        "SELECT ID AS EFID, StartTime, Modified, FluidDepressurized, Stream, AdjustedV AS Total, Location AS Category, CASE WHEN INSTR(Location, N' - HP', 1, 1) > 0 THEN 1 ELSE 2 END AS FlareUnitMode, 1 AS IsAuto, CAST(GasCompositionID AS Int32) AS StreamId FROM "
        + Table + " WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND INSTR(FluidDepressurized, N'sour', 1, 1) = 0 AND (INSTR(FluidDepressurized, N'fuel', 1, 1) = 1 OR Stream <> N'Nitrogen' OR Stream IS NULL)";

    private static readonly DateTime T = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    private static ExternalTable Source(params object?[][] rows)
        => new(["ID", "StartTime", "EndTime", "Modified", "FluidDepressurized", "Stream", "AdjustedV", "Location", "GasCompositionID"], [.. rows], false);

    private static object?[] Ev(string id, string? fluid, string? stream, object? end, string location = "Onshore - HP Flare", object? gas = null)
        => [id, T, end, T, fluid, stream, 1.5, location, gas ?? 317.0];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public void Форма_потоку_подій_дає_ті_самі_рядки_що_RTQP()
    {
        var plan = SyncQueryBounds.CompileLocal(Intermittent, "StartTime");
        Assert.NotNull(plan);
        Assert.Equal([Table], plan.Tables);
        Assert.Equal(
            ["AdjustedV", "EndTime", "FluidDepressurized", "GasCompositionID", "ID", "Location", "Modified", "StartTime", "Stream"],
            plan.ColumnsOf(Table));

        var result = plan.Evaluate(
            new Dictionary<string, ExternalTable>
            {
                [Table] = Source(
                    Ev("1", "Fuel gas", "Nitrogen", T),                 // fuel на початку — так
                    Ev("2", "Nitrogen purge", "NITROGEN", T),           // азот (рядки без регістру) — ні
                    Ev("3", "Sour gas", "Gas", T),                      // SOUR без регістру — ні
                    Ev("4", "Sweet gas", null, T, "D Island - LP Flare", "19"), // Stream NULL — так; LP → 2; ID складу текстом
                    Ev("5", "Sweet gas", "Gas", null),                  // EndTime NULL — ні
                    Ev("6", null, "Gas", T)),                           // INSTR(NULL) = 0 → NULL — ні
            },
            1000);

        Assert.NotNull(result);
        Assert.Equal(["EFID", "StartTime", "Modified", "FluidDepressurized", "Stream", "Total", "Category", "FlareUnitMode", "IsAuto", "StreamId"], result.Columns);
        Assert.Equal(["1", "4"], result.Rows.Select(r => (string)r[0]!));
        Assert.Equal([1, 2], result.Rows.Select(r => (int)r[7]!));
        Assert.All(result.Rows, r => Assert.IsType<int>(r[8]));
        Assert.Equal([317, 19], result.Rows.Select(r => (int)r[9]!));
        Assert.Equal(1.5, result.Rows[0][5]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public void Гілки_однієї_вʼюхи_одна_таблиця_по_черзі()
    {
        const string query =
            "SELECT ID AS EFID, Modified, StartTime, N'A' AS Prop, A AS Total FROM [V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND A IS NOT NULL"
            + " UNION ALL SELECT ID AS EFID, Modified, StartTime, N'B' AS Prop, B AS Total FROM [V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND B IS NOT NULL";
        var plan = SyncQueryBounds.CompileLocal(query, "StartTime");
        Assert.NotNull(plan);
        Assert.Equal(["[V]"], plan.Tables);
        Assert.Equal(2, plan.BranchCount);

        var result = plan.Evaluate(
            new Dictionary<string, ExternalTable> { ["[V]"] = new(["ID", "StartTime", "Modified", "A", "B"], [["d1", T, T, 1.0, null], ["d2", T, T, 2.0, 3.0]], false) },
            1000);

        Assert.NotNull(result);
        Assert.Equal(["d1|A|1", "d2|A|2", "d2|B|3"], result.Rows.Select(r => $"{r[0]}|{r[3]}|{r[4]}"));
    }

    /// <summary>NULL тризначний усередині OR/AND/NOT: рядок проходить лише за умови TRUE.</summary>
    /// <remarks>Мутація: <c>NULL AND TRUE → TRUE</c> — рядок «n» проходить, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public void NULL_у_вкладених_умовах_тризначний()
    {
        var plan = SyncQueryBounds.CompileLocal(
            "SELECT ID AS EFID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND ((A = 1 AND B = 1) OR C = 1) AND NOT (B = 2 OR C = 2)",
            "StartTime");
        Assert.NotNull(plan);

        var result = plan.Evaluate(
            new Dictionary<string, ExternalTable>
            {
                ["V"] = new(
                    ["ID", "StartTime", "A", "B", "C"],
                    [["y", T, 1, 1, 0], ["n", T, null, 1, 0], ["c", T, null, null, 1], ["x", T, 2, null, 1], ["z", T, 1, 2, 0]],
                    false),
            },
            10);

        Assert.NotNull(result);
        Assert.Equal(["y"], result.Rows.Select(r => (string)r[0]!));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    [InlineData("SELECT ID AS EFID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Name LIKE N'a%'")]
    [InlineData("SELECT UPPER(ID) AS EFID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("SELECT ID AS EFID, StartTime, A + B AS S FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("SELECT * FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("SELECT ID AS EFID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd UNION SELECT ID, StartTime FROM W WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("SELECT ID AS EFID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Modified >= @Modified")]
    [InlineData("SELECT ID AS EFID, StartTime, CAST(X AS DateTime) AS D FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    public void Поза_підмножиною_плану_немає(string query) => Assert.Null(SyncQueryBounds.CompileLocal(query, "StartTime"));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public void Немає_колонки_в_читанні_план_повертає_null()
    {
        var plan = SyncQueryBounds.CompileLocal("SELECT ID AS EFID, StartTime, Q FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "StartTime");
        Assert.NotNull(plan);
        Assert.Null(plan.Evaluate(new Dictionary<string, ExternalTable> { ["V"] = new(["ID", "StartTime"], [["1", T]], false) }, 10));
    }
}
