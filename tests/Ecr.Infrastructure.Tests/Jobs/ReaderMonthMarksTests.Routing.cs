// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.Routing.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F180: <c>Collection:MonthColumnRouting</c> keeps a common column in the first month of a version with a page per month too.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>Off: no mark and no command more. On: every calculated month that reads the column, for the same commands whether there are 1 or 11.</summary>
    [Fact]
    [Trait("Finding", "F180")]
    public async Task The_routing_marks_the_months_that_read_a_common_column_and_costs_nothing_while_it_is_off()
    {
        var two = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies, calculated: [Jan, Feb]);
        var year = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies, calculated: [.. Enumerable.Range(Jan, 12)]);

        var plain = await RoutedCostAsync(year, routing: null);
        var off = await RoutedCostAsync(year, routing: false);
        Assert.Equal(plain, off);
        Assert.Equal(None, await MarkedAsync(year));

        var ofTwo = await RoutedCostAsync(two, routing: true);
        var ofYear = await RoutedCostAsync(year, routing: true);
        output.WriteLine($"Commands of an edit: without marks {plain}, routing off {off}, on with 1 reading month {ofTwo}, with 11 {ofYear}.");
        Assert.Equal([Feb], await MarkedAsync(two));
        Assert.Equal(Enumerable.Range(Feb, 11), await MarkedAsync(year));
        Assert.Equal(ofTwo, ofYear);
    }

    /// <param name="s">Document.</param>
    /// <param name="routing">The setting; <c>null</c> - nothing is marked at all.</param>
    /// <returns>Commands of the edit of a common column.</returns>
    private async Task<int> RoutedCostAsync(Scenario s, bool? routing)
    {
        var counter = new Counter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        ReaderMonthMarks? marks = null;
        if (routing is { } on)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [MonthColumnRouter.EnabledKey] = on ? "true" : "false" })
                .Build();
            marks = new ReaderMonthMarks(
                db, new TestClock(EditAt), Substitute.For<ITemplateLayoutRegistry>(), new ScriptRuntimeStore(db),
                router: new MonthColumnRouter(db, configuration));
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        counter.Count = 0;
        await new AuditWriter(db, readerMonths: marks).WriteCellChangesAsync(
            [Change(s, s.Common, CellChangeOrigins.UserEdit, EditAt)], CancellationToken.None);
        var commands = counter.Count;
        await transaction.CommitAsync();
        return commands;
    }
}
