// tests/Ecr.Infrastructure.Tests/Jobs/MonthColumnQueriesTranslateTests.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// EF says only at run time that it can't translate a query, and these run only where a script names a month column by its code or a column has no source:
/// a press for the year failed there. No database is asked.
/// </summary>
public sealed class MonthColumnQueriesTranslateTests
{
    /// <summary>Every query that is built apart from the place that runs it has its SQL.</summary>
    [Fact]
    public void The_queries_about_month_columns_and_columns_without_a_source_have_sql()
    {
        using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer("Server=none").Options);

        Assert.All(
            new[]
            {
                MonthColumnReads.OnlyMonthsQuery(db, 1, [1], [1]).ToQueryString(),
                MonthColumnReads.CopiedSheets(db, 1).ToQueryString(),
                ColumnsWithoutSource.Of(db, CellDataType.Calculated).ToQueryString(),
                ColumnsWithoutSource.FilledByFormulas(db, [1]).ToQueryString(),
                RecalculationJob.DocumentInstancesQuery(db, 1).ToQueryString(),
            },
            text => Assert.Contains("SELECT", text, StringComparison.Ordinal));
    }
}
