using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture: таблиці проби змін власного запиту — форми робочих потоків (UNION ALL чотирьох вʼюх подій;
/// кілька гілок однієї вʼюхи) дають пробу, а зʼєднання, вираз замість колонки ID чи часу зміни й потік без колонки зміни — ні.
/// </summary>
public sealed class SyncQueryBoundsProbeTests
{
    private const string Events =
        "SELECT Area, StartTime, Modified, ID AS EFID, AdjustedV AS Total FROM [Master].[Category].[Auto_V] WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND INSTR(Fluid, N'sour', 1, 1) = 0"
        + " UNION ALL SELECT Area, StartTime, Modified, ID AS EFID, AdjustedV AS Total FROM [Master].[Category].[Manual_V] WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Stream <> N'Nitrogen'";

    private const string SameView =
        "SELECT ID AS EFID, Modified, StartTime, N'A' AS Prop, A AS Total FROM [Master].[Category].[Daily_V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND A IS NOT NULL"
        + " UNION ALL SELECT ID AS EFID, Modified, StartTime, N'B' AS Prop, B AS Total FROM [Master].[Category].[Daily_V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND B IS NOT NULL";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-1")]
    public void Чотири_вʼюхи_подій_дають_пробу_кожної()
    {
        var sources = SyncQueryBounds.ChangeProbeSources(Events, "StartTime", "EFID", "Modified");

        Assert.NotNull(sources);
        Assert.Equal(
            [new ProbeSource("[Master].[Category].[Auto_V]", "ID", "Modified"), new ProbeSource("[Master].[Category].[Manual_V]", "ID", "Modified")],
            sources);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-1")]
    public void Гілки_однієї_вʼюхи_дають_одну_пробу()
    {
        var sources = SyncQueryBounds.ChangeProbeSources(SameView, "StartTime", "EFID", "Modified");

        Assert.Equal([new ProbeSource("[Master].[Category].[Daily_V]", "ID", "Modified")], sources);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-1")]
    [InlineData("SELECT CONVERT(nvarchar(36), e.ID) AS EFID, e.Modified, e.StartTime FROM V AS e WHERE e.StartTime >= @PeriodStart AND e.StartTime < @PeriodEnd")]
    [InlineData("SELECT a.ID AS EFID, a.Modified, a.StartTime FROM A a JOIN B b ON a.ID = b.ID WHERE a.StartTime >= @PeriodStart AND a.StartTime < @PeriodEnd")]
    [InlineData("SELECT ID AS EFID, GETDATE() AS Modified, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("SELECT ID AS EFID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("SELECT ID AS EFID, Modified, StartTime FROM V WHERE StartTime >= @PeriodStart AND EndTime < @PeriodEnd")]
    public void Інші_форми_без_проби(string query)
        => Assert.Null(SyncQueryBounds.ChangeProbeSources(query, "StartTime", "EFID", "Modified"));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-1")]
    public void Без_колонки_зміни_потоку_проби_немає()
        => Assert.Null(SyncQueryBounds.ChangeProbeSources(SameView, "StartTime", "EFID", null));
}
