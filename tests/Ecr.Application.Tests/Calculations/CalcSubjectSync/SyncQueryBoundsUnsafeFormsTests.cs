using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-sync-own-query: форми, які <see cref="SyncQueryBounds"/> раніше приймав як безпечні, хоча помісячне читання дає
/// інший результат, ніж читання цілого інтервалу: агрегат без <c>GROUP BY</c> (рядок на місяць замість одного), межа всередині
/// <c>CASE</c> умови (його <c>AND</c> не розділяє умови запиту), псевдонім T-SQL <c>StartTime = вираз</c>.
/// </summary>
/// <remarks>Мутація: без кожної з трьох перевірок аналізатора відповідні рядки червоні.</remarks>
public sealed class SyncQueryBoundsUnsafeFormsTests
{
    private const string Bounds = " WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd";

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-1")]
    [InlineData("SELECT COUNT(*) AS N FROM V" + Bounds)]
    [InlineData("SELECT MAX(ID) AS EFID, N'x' AS K FROM V" + Bounds)]
    [InlineData("SELECT max ( ID ) AS ID, StartTime FROM V" + Bounds)]
    [InlineData("SELECT STRING_AGG(ID, N',') AS Ids FROM V" + Bounds)]
    [InlineData("SELECT ID, StartTime FROM V" + Bounds + " UNION ALL SELECT SUM(V), StartTime FROM W" + Bounds)]
    [InlineData("SELECT ID, StartTime FROM V WHERE CASE WHEN A = 1 AND StartTime >= @PeriodStart AND B = 2 THEN 0 ELSE 1 END = 1 AND StartTime < @PeriodEnd")]
    [InlineData("SELECT ID, StartTime FROM V" + Bounds + " AND CASE WHEN X = 1 THEN 1 ELSE 0 END = 1")]
    [InlineData("SELECT ID, StartTime = EndTime FROM V" + Bounds)]
    [InlineData("SELECT ID, [StartTime] = DATEADD(hour, 2, StartTime) FROM V" + Bounds)]
    public void Небезпечна_форма_не_ділиться(string query)
        => Assert.False(SyncQueryBounds.IsMonthSplittable(query, "StartTime"));

    /// <summary>Те саме без небезпечної частини — ділиться: перевірки не зачіпають звичайні запити.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-1")]
    [InlineData("SELECT ID, StartTime, CASE WHEN V > 0 THEN 1 ELSE 0 END AS Flag FROM V" + Bounds)]
    [InlineData("SELECT ID, StartTime, Count AS N, Max FROM V" + Bounds)]
    [InlineData("SELECT ID, Began = StartTime, StartTime FROM V" + Bounds)]
    [InlineData("SELECT ID, StartTime = StartTime FROM V" + Bounds)]
    [InlineData("SELECT a.ID, a.StartTime FROM A a JOIN B b ON a.ID = b.ID WHERE a.StartTime >= @PeriodStart AND a.StartTime < @PeriodEnd")]
    public void Безпечна_форма_ділиться(string query)
        => Assert.True(SyncQueryBounds.IsMonthSplittable(query, "StartTime"));
}
