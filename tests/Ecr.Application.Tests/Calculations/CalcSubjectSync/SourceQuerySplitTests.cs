using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-sync-own-query (план «вікно проєкту» §4 п. 3): аналізатор ділимості власного запиту потоку. Ділимий — лише запит,
/// де в КОЖНІЙ гілці <c>UNION</c> є рівно одна пара меж на колонці діапазону; сумнів — «не ділиться».
/// </summary>
/// <remarks>
/// Мутації (докази): без перевірки слів (<c>TOP</c>, агрегати) — червоніють відповідні рядки матриці «не ділиться»; без
/// підрахунку вживань меж — рядок «межа вжита двічі»; порівняння колонки без урахування колонки діапазону — «інша колонка».
/// </remarks>
public sealed class SourceQuerySplitTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-1")]
    [InlineData("SELECT ID AS EFID, Modified, StartTime, V FROM [Master].[Category].[Daily_V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("SELECT ID AS EFID, StartTime, V AS Total, 1 AS IsAuto FROM [M].[C].[Auto_V] WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND INSTR(Fluid, N'sour', 1, 1) = 0 AND (INSTR(Fluid, N'fuel', 1, 1) = 1 OR Stream <> N'Nitrogen' OR Stream IS NULL)"
                + " UNION ALL SELECT ID AS EFID, StartTime, V AS Total, 0 AS IsAuto FROM [M].[C].[Manual_V] WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND INSTR(Fluid, N'sour', 1, 1) = 0")]
    [InlineData("SELECT ID, StartTime FROM A WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd UNION SELECT ID, StartTime FROM B WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("select id, StartTime\n from v -- умова: @PeriodStart @PeriodEnd\n where /* межі */ starttime>=@periodstart\n\tand [StartTime]<@PERIODEND ;")]
    [InlineData("SELECT ID, StartTime FROM V WHERE @PeriodEnd > StartTime AND X = 1 AND @PeriodStart <= StartTime")]
    [InlineData("SELECT t.ID, t.StartTime FROM V AS t WHERE t.StartTime >= @PeriodStart AND t.StartTime < @PeriodEnd")]
    [InlineData("SELECT ID, Began AS StartTime FROM V WHERE Began >= @PeriodStart AND Began < @PeriodEnd")]
    [InlineData("SELECT ID, StartTime FROM V WHERE (StartTime >= @PeriodStart AND StartTime < @PeriodEnd) AND Modified >= @Modified")]
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd ORDER BY StartTime")]
    [InlineData("SELECT * FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    [InlineData("SELECT ID, [Top], StartTime, N'TOP 5 GROUP BY' AS Note FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd")]
    public void Запит_з_однією_парою_меж_на_колонці_діапазону_в_кожній_гілці_ділиться(string query)
    {
        var verdict = SourceQuerySplit.Analyze(query, "StartTime");

        Assert.True(verdict.IsSplittable, verdict.Reason);
        Assert.Null(verdict.Reason);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-1")]
    // TOP, DISTINCT, агрегати, групування, віконні функції
    [InlineData("SELECT TOP 100 ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "TOP")]
    [InlineData("SELECT DISTINCT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "DISTINCT")]
    [InlineData("SELECT ID, StartTime, SUM(V) AS V FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd GROUP BY ID, StartTime", "SUM")]
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd GROUP BY ID, StartTime", "GROUP")]
    [InlineData("SELECT max(ID) AS ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "MAX")]
    [InlineData("SELECT ID, StartTime, ROW_NUMBER() OVER (ORDER BY ID) AS N FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "ROW_NUMBER")]
    [InlineData("SELECT ID, StartTime, LAG(V) OVER (ORDER BY StartTime) AS P FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "LAG")]
    // межі вжито не раз або не там
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND EndTime > @PeriodStart", "more than once")]
    [InlineData("SELECT ID, StartTime, @PeriodEnd AS Until FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "more than once")]
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "no single")]
    // інша колонка, інший оператор, вираз
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND EndTime < @PeriodEnd", "no single")]
    [InlineData("SELECT ID, StartTime FROM V WHERE EndTime >= @PeriodStart AND EndTime < @PeriodEnd", "no single")]
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime > @PeriodStart AND StartTime < @PeriodEnd", "no single")]
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime <= @PeriodEnd", "no single")]
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime BETWEEN @PeriodStart AND @PeriodEnd", "BETWEEN")]
    [InlineData("SELECT ID, StartTime FROM V WHERE CAST(StartTime AS DATE) >= @PeriodStart AND StartTime < @PeriodEnd", "no single")]
    [InlineData("SELECT ID, StartTime FROM V WHERE DATEADD(hour, 5, StartTime) >= @PeriodStart AND DATEADD(hour, 5, StartTime) < @PeriodEnd", "no single")]
    // OR, NOT, CASE навколо меж
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd OR Manual = 1", "no single")]
    [InlineData("SELECT ID, StartTime FROM V WHERE (StartTime >= @PeriodStart OR Manual = 1) AND StartTime < @PeriodEnd", "no single")]
    [InlineData("SELECT ID, StartTime FROM V WHERE NOT (StartTime >= @PeriodStart AND StartTime < @PeriodEnd)", "no single")]
    [InlineData("SELECT ID, StartTime FROM V WHERE CASE WHEN A = 1 AND StartTime >= @PeriodStart AND B = 2 THEN 1 ELSE 0 END = 1 AND StartTime < @PeriodEnd", "CASE")]
    // UNION: гілка без меж чи з іншою колонкою
    [InlineData("SELECT ID, StartTime FROM A WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd UNION ALL SELECT ID, StartTime FROM B WHERE Manual = 1", "branch 2")]
    [InlineData("SELECT ID, StartTime FROM A WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd UNION ALL SELECT ID, StartTime FROM B WHERE EndTime >= @PeriodStart AND EndTime < @PeriodEnd", "branch 2")]
    [InlineData("SELECT ID, StartTime FROM A WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd UNION ALL SELECT ID, StartTime FROM B", "branch 2")]
    [InlineData("SELECT ID, StartTime FROM A WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd EXCEPT SELECT ID, StartTime FROM B WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "EXCEPT")]
    // підзапит, JOIN, кілька таблиць
    [InlineData("SELECT ID, StartTime FROM (SELECT ID, StartTime FROM V) AS X WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "subquery")]
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND ID IN (SELECT ID FROM W)", "subquery")]
    [InlineData("SELECT a.ID, a.StartTime FROM A a JOIN B b ON b.ID = a.ID WHERE a.StartTime >= @PeriodStart AND a.StartTime < @PeriodEnd", "JOIN")]
    [InlineData("SELECT a.ID, a.StartTime FROM A a, B b WHERE a.StartTime >= @PeriodStart AND a.StartTime < @PeriodEnd", "single table")]
    // колонка діапазону результату — не та, за якою межі
    [InlineData("SELECT ID, EndTime AS StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "no single")]
    [InlineData("SELECT ID, DATEADD(hour, 5, StartTime) AS StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "expression")]
    [InlineData("SELECT ID, StartTime = EndTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "expression")]
    [InlineData("SELECT ID, EndTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "not in the select list")]
    [InlineData("SELECT *, EndTime AS StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "twice")]
    // межі лише в коментарі чи літералі; не SELECT; порожньо
    [InlineData("SELECT ID, StartTime FROM V WHERE Manual = 1 -- StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "no single")]
    [InlineData("SELECT ID, StartTime FROM V WHERE Note = N'StartTime >= @PeriodStart AND StartTime < @PeriodEnd'", "no single")]
    [InlineData("SELECT ID, StartTime FROM V /* WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd */", "WHERE")]
    [InlineData("UPDATE V SET X = 1 WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd", "not a single SELECT")]
    [InlineData("SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd; SELECT 1", "not a single SELECT")]
    [InlineData("   ", "no query")]
    public void Сумнівний_запит_не_ділиться_і_причину_названо(string query, string reasonPart)
    {
        var verdict = SourceQuerySplit.Analyze(query, "StartTime");

        Assert.False(verdict.IsSplittable);
        Assert.Contains(reasonPart, verdict.Reason, StringComparison.Ordinal);
    }

    /// <summary>Колонка діапазону — з конфігурації потоку: та сама умова на іншій колонці діапазону не рахується.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Межі_рахуються_лише_на_колонці_діапазону_потоку()
    {
        const string query = "SELECT Name AS EventFrame, Time, Total FROM [M].[C].[Limit_V] WHERE Time >= @PeriodStart AND Time < @PeriodEnd";

        Assert.True(SourceQuerySplit.Analyze(query, "Time").IsSplittable);
        Assert.True(SourceQuerySplit.Analyze(query, "time").IsSplittable);
        Assert.False(SourceQuerySplit.Analyze(query, "StartTime").IsSplittable);
        Assert.False(SourceQuerySplit.Analyze(query, null).IsSplittable);
    }
}
