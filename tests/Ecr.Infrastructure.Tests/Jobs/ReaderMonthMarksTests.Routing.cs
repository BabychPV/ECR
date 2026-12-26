// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.Routing.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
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

    /// <summary>
    /// The months the job of an edit asks a recalculation for. Off: the month of the edit and no command. On: every month of the document, for the same
    /// commands whether it has 3 or 12.
    /// </summary>
    [Fact]
    [Trait("Finding", "F180")]
    public async Task The_routing_asks_for_the_months_that_read_a_common_column_and_costs_nothing_while_it_is_off()
    {
        var few = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies, calculated: [Jan, Feb]);
        var year = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies, calculated: [.. Enumerable.Range(Jan, 12)]);

        foreach (var s in new[] { few, year })
        {
            var (months, cost) = await AskedAsync(s, routing: false);
            Assert.Equal([Jan], months);
            Assert.Equal(new ConnectionCost(0, 0), cost with { Pages = 0 });
        }

        var (ofFew, fewCost) = await AskedAsync(few, routing: true);
        var (ofYear, yearCost) = await AskedAsync(year, routing: true);
        output.WriteLine($"Months of an edit, routing on: {ofFew.Count} months {fewCost}, {ofYear.Count} months {yearCost}; off: no command.");
        Assert.Equal([Jan, .. LaterMonths.Append(Feb).Distinct().Order()], ofFew);
        Assert.Equal(Enumerable.Range(Jan, 12), ofYear);
        Assert.Equal(fewCost.Commands, yearCost.Commands);
    }

    /// <summary>
    /// The job of the formulas is lost after an edit of a common column, kept in January. The formula of every month reads it from there, so each of
    /// them has the old number; without the setting only January does.
    /// </summary>
    [Theory]
    [Trait("Finding", "F180")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lost_job_marks_the_formulas_of_the_months_that_read_a_routed_column(bool routing)
    {
        var s = await FormulasOnlyAsync(kind: 0, offset: null);
        await using (var db = s.Builder.CreateContext())
        {
            using var memory = new MemoryCache(new MemoryCacheOptions());
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [MonthColumnRouter.EnabledKey] = routing ? "true" : "false" })
                .Build();
            var marks = new ReaderMonthMarks(
                db, new TestClock(DateTime.UtcNow), Substitute.For<ITemplateLayoutRegistry>(), new ScriptRuntimeStore(db),
                metadata: new MetadataCache(memory, db), router: new MonthColumnRouter(db, configuration));
            await new FailedFormulaJobMarks(db, marks).OnNotDoneAsync(
                "lost",
                JsonSerializer.Serialize(new FormulaRecalculationRequest(0, Jan, [new DirtyCell(1, s.Common, PeriodKey: Jan)], s.Doc.DocumentId)),
                CancellationToken.None);
        }

        Assert.Equal(routing ? [Jan, Feb, Mar] : [Jan], await OutOfDateAsync(s));
    }

    private async Task<(List<int> Months, ConnectionCost Cost)> AskedAsync(Scenario s, bool routing)
    {
        await using var db = s.Builder.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var metadata = new MetadataCache(memory, db);
        await metadata.GetAsync(s.Doc.TemplateVersionId, CancellationToken.None);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [MonthColumnRouter.EnabledKey] = routing ? "true" : "false" })
            .Build();
        var edit = new EditAutoRecalculation(
            db, Substitute.For<ICalculationTrigger>(), metadata: metadata, layouts: Substitute.For<ITemplateLayoutRegistry>(),
            router: new MonthColumnRouter(db, configuration));
        List<int> months = [];
        var cost = await ConnectionCost.OfAsync(db, async () => months = await edit.WithReaderMonthsAsync(
            s.Doc.DocumentId, [Jan], new HashSet<int> { s.Doc.TemplateVersionId },
            new Dictionary<int, IReadOnlySet<int>> { [Jan] = new HashSet<int> { s.Common } }, CancellationToken.None));
        return (months, cost);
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
