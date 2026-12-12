using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-sync-own-query-months: власний запит потоку ділиться помісячно лише тоді, коли кожна подія потрапляє рівно в
/// один шматок — межі лише «колонка діапазону &gt;= @PeriodStart AND &lt; @PeriodEnd» у кожній гілці UNION.
/// </summary>
/// <remarks>
/// Мутації (докази; кожна червонить свій рядок «ні»): не перевіряти колонку межі — EndTime; приймати «&lt;=» — LessOrEqual;
/// не вимагати меж у кожній гілці — UnionBranchWithoutBounds; не зважати на OR — OrAtTopLevel; рахувати параметр у
/// коментарі/літералі — CommentedBound/LiteralBound (зелені «так» стали б «ні» без пропуску коментарів).
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class SyncQueryBoundsTests
{
    /// <summary>Форма живих тіньових потоків 16–20 (live b66): UNION ALL чотирьох вʼюх, псевдоніми, фільтри без параметрів.</summary>
    private const string LiveShape =
        "SELECT Location, StartTime, Modified, ID AS EFID, EndTime, AdjustedV AS Total, 1 AS IsAuto FROM [Master].[Category].[Evt_Auto_V]"
        + " WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND INSTR(FluidDepressurized, N'sour', 1, 1) > 0"
        + " UNION ALL SELECT Location, StartTime, Modified, ID AS EFID, EndTime, AdjustedV AS Total, 1 AS IsAuto FROM [Master].[Category].[Evt_Auto_Day_V]"
        + " WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND INSTR(FluidDepressurized, N'sour', 1, 1) > 0"
        + " UNION ALL SELECT Location, StartTime, Modified, ID AS EFID, EndTime, AdjustedV AS Total, 0 AS IsAuto FROM [Master].[Category].[Evt_Manual_V]"
        + " WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd"
        + " AND (INSTR(FluidDepressurized, N'fuel', 1, 1) = 1 OR Stream <> N'Nitrogen' OR Stream IS NULL)"
        + " UNION ALL SELECT Location, StartTime, Modified, ID AS EFID, EndTime, AdjustedV AS Total, 0 AS IsAuto FROM [Master].[Category].[Evt_Manual_Day_V]"
        + " WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Modified >= @Modified;";

    public static TheoryData<string, string> Safe => new()
    {
        { "LiveShape", LiveShape },
        { "Simple", "SELECT * FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "AliasAndBrackets", "SELECT e.[ID], e.StartTime FROM [Master].[Category].[V] e WHERE e.[StartTime] >= @PeriodStart AND [e].StartTime < @PeriodEnd ORDER BY e.StartTime" },
        { "CaseAndSpacing", "select ID,\n  starttime\nfrom V\nwhere STARTTIME>=@periodstart\n  and StartTime<@PERIODEND" },
        { "CommentedBound", "SELECT * FROM V -- WHERE EndTime < @PeriodEnd OR 1 = 1\nWHERE StartTime >= @PeriodStart /* AND EndTime <= @PeriodEnd */ AND StartTime < @PeriodEnd" },
        { "LiteralBound", "SELECT *, 'EndTime < @PeriodEnd OR x' AS Note FROM V WHERE Note2 <> ' UNION SELECT 1' AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "OrInsideParens", "SELECT * FROM V WHERE (A = 1 OR B = 2) AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "Join", "SELECT a.ID, a.StartTime FROM A a JOIN B b ON b.ID = a.ID WHERE a.StartTime >= @PeriodStart AND a.StartTime < @PeriodEnd" },
        { "UnionDistinct", "SELECT ID, StartTime FROM A WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd UNION SELECT ID, StartTime FROM B WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
    };

    public static TheoryData<string, string> Unsafe => new()
    {
        { "EndTime", "SELECT * FROM V WHERE StartTime >= @PeriodStart AND EndTime < @PeriodEnd" },
        { "LessOrEqual", "SELECT * FROM V WHERE StartTime >= @PeriodStart AND StartTime <= @PeriodEnd" },
        { "GreaterThan", "SELECT * FROM V WHERE StartTime > @PeriodStart AND StartTime < @PeriodEnd" },
        { "Between", "SELECT * FROM V WHERE StartTime BETWEEN @PeriodStart AND @PeriodEnd" },
        { "Reversed", "SELECT * FROM V WHERE @PeriodStart <= StartTime AND StartTime < @PeriodEnd" },
        { "MissingEnd", "SELECT * FROM V WHERE StartTime >= @PeriodStart" },
        { "NoWhere", "SELECT * FROM V" },
        { "UnionBranchWithoutBounds", "SELECT ID, StartTime FROM A WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd UNION ALL SELECT ID, StartTime FROM B WHERE Kind = 1" },
        { "UnionBranchEndTime", "SELECT ID, StartTime FROM A WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd UNION ALL SELECT ID, StartTime FROM B WHERE StartTime >= @PeriodStart AND EndTime < @PeriodEnd" },
        { "OrAtTopLevel", "SELECT * FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd OR Kind = 1" },
        { "Not", "SELECT * FROM V WHERE NOT StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "InParens", "SELECT * FROM V WHERE (StartTime >= @PeriodStart AND StartTime < @PeriodEnd)" },
        { "Expression", "SELECT * FROM V WHERE DATEADD(hour, 5, StartTime) >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "BoundInOn", "SELECT a.* FROM A a JOIN B b ON b.T >= @PeriodStart WHERE a.StartTime >= @PeriodStart AND a.StartTime < @PeriodEnd" },
        { "BoundInSelectList", "SELECT @PeriodEnd AS P, * FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "Subquery", "SELECT * FROM (SELECT * FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd) x" },
        { "SubqueryInWhere", "SELECT * FROM V WHERE ID IN (SELECT ID FROM W) AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "GroupBy", "SELECT ID, StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd GROUP BY ID, StartTime" },
        { "Top", "SELECT TOP 10 * FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "Window", "SELECT ID, StartTime, ROW_NUMBER() OVER (ORDER BY StartTime) AS N FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "Except", "SELECT ID, StartTime FROM A WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd EXCEPT SELECT ID, StartTime FROM B WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "OtherColumnAsRange", "SELECT ID, EndTime AS StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "ImplicitAliasAsRange", "SELECT ID, EndTime StartTime FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd" },
        { "UnknownParameter", "SELECT * FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Site = @Site" },
        { "BoundOnlyInComment", "SELECT * FROM V WHERE StartTime >= @PeriodStart -- AND StartTime < @PeriodEnd" },
        { "BoundOnlyInLiteral", "SELECT * FROM V WHERE StartTime >= @PeriodStart AND Note = 'StartTime < @PeriodEnd'" },
        { "NotSelect", "SELECT * FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd; DELETE FROM V" },
    };

    [Theory]
    [MemberData(nameof(Safe))]
    public void Безпечна_форма_ділиться(string name, string query)
        => Assert.True(SyncQueryBounds.IsMonthSplittable(query, "StartTime"), name);

    [Theory]
    [MemberData(nameof(Unsafe))]
    public void Небезпечна_форма_не_ділиться(string name, string query)
        => Assert.False(SyncQueryBounds.IsMonthSplittable(query, "StartTime"), name);

    /// <summary>Межа — на колонці діапазону САМЕ цього потоку: для потоку з діапазоном за EndTime запит за StartTime — «ні».</summary>
    [Fact]
    public void Колонка_діапазону_потоку_а_не_будь_яка()
    {
        const string byEnd = "SELECT * FROM V WHERE EndTime >= @PeriodStart AND EndTime < @PeriodEnd";
        Assert.True(SyncQueryBounds.IsMonthSplittable(byEnd, "EndTime"));
        Assert.True(SyncQueryBounds.IsMonthSplittable(byEnd, "[EndTime]"));
        Assert.False(SyncQueryBounds.IsMonthSplittable(byEnd, "StartTime"));
        Assert.False(SyncQueryBounds.IsMonthSplittable(LiveShape, "EndTime"));
        Assert.False(SyncQueryBounds.IsMonthSplittable(null, "StartTime"));
        Assert.False(SyncQueryBounds.IsMonthSplittable(LiveShape, null));
    }
}
