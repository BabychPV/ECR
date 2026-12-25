// tests/Ecr.Infrastructure.Tests/Persistence/BindingMonthStoreCostTests.Published.cs
using System.Data.Common;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F46: what the marks cost when they are written with the change: the publication of a version for one document and for 1,000 with twelve
/// calculated months each, the change of the header of one of them, and the last failure of its year.
/// </summary>
public sealed partial class BindingMonthStoreCostTests
{
    private const int MonthsOfYear = 12;

    [Fact]
    [Trait("Requirement", "sweep-A-1")]
    [Trait("Requirement", "sweep-A-3")]
    [Trait("Requirement", "sweep-A-4")]
    public async Task Marks_of_a_publication_and_of_a_header_change_have_a_known_price()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        for (var month = 1; month <= MonthsOfYear; month++)
        {
            await builder.AddPeriodAsync(chain, new PeriodKey((chain.PeriodKey.Value / 100 * 100) + month));
        }

        int methodologyId;
        await using (var db = builder.CreateContext())
        {
            methodologyId = (await ReaderMonthMarksTests.AddMethodologyAsync(db)).MethodologyId;
            db.CalculationBindings.Add(new CalculationBinding(chain.TableDefId, chain.ColumnDefIds[^1], methodologyId, "OUT", "{}"));
            await db.SaveChangesAsync();
        }

        try
        {
            await OtherYearsPortionAsync(chain, 1);
            await NameTemplatesAsync();
            await PricesAsync(chain, methodologyId, documents: 1); // The first time the plans are made, and that reads pages too.
            var one = await PricesAsync(chain, methodologyId, documents: 1);
            for (var portion = 0; portion < 9; portion++)
            {
                await OtherYearsPortionAsync(chain, 100);
            }

            await OtherYearsPortionAsync(chain, 99);
            await NameTemplatesAsync();
            var thousand = await PricesAsync(chain, methodologyId, documents: 1_000);

            foreach (var (name, price) in one)
            {
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{name}: 1 document {price.Commands} commands, {price.Pages} pages; 1,000 documents {thousand[name].Commands} commands, {thousand[name].Pages} pages"));
            }

            // Only the marks grow with the months, by portions: one statement for 12 months, twelve for 12,000.
            Assert.All(one.Where(p => p.Key != Marks), p => Assert.Equal(p.Value.Commands, thousand[p.Key].Commands));
            Assert.Equal((MonthsOfYear * 1_000 / OutOfDateMarks.PortionSize) - 1, thousand[Marks].Commands - one[Marks].Commands);

            // A document is changed or opened: the others cost it nothing.
            Assert.All(new[] { Header, Failure }, name => Assert.InRange(thousand[name].Pages, 1, one[name].Pages + (MonthsOfYear * DeeperIndexes)));
        }
        finally
        {
            await RemoveYearsAsync(chain);
        }
    }

    private const string Marks = "publication: marks";
    private const string Header = "header change: sheets and marks";
    private const string Failure = "calc-status: last failure of the year";

    private async Task<Dictionary<string, (int Commands, long Pages)>> PricesAsync(TestDocument chain, int methodologyId, int documents)
    {
        var counter = new CommandCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>()
                .UseSqlServer(sql.ConnectionString, o => o.CommandTimeout(SetUpSeconds)).AddInterceptors(counter).Options);
        await db.Database.OpenConnectionAsync();
        var prices = new Dictionary<string, (int, long)>();
        var clock = new TestClock(new DateTime(2026, 2, 1, 8, 0, 0, DateTimeKind.Utc));
        var store = new BindingMonthStore(db, clock);
        var bindings = new CalculationBindingStore(db);

        var tables = await PriceAsync("publication: tables", () => bindings.ListReachedTablesAsync(methodologyId, CancellationToken.None));
        Assert.Equal([chain.TableDefId], tables);
        var months = await PriceAsync("publication: calculated months", () => store.ListCalculatedAsync(tables, CancellationToken.None));
        Assert.Equal(documents * MonthsOfYear, months.Count);
        await PriceAsync(Marks, async () =>
        {
            await store.MarkPublishedAsync(tables, months, CancellationToken.None);
            return true;
        });
        await PriceAsync(
            "publication: a run meanwhile", () => store.RunOverlapsAsync(tables, clock.UtcNow, alsoRunning: false, CancellationToken.None));
        await PriceAsync(
            "for comparison, today's list for the queue",
            () => bindings.ListBoundDocumentPeriodsAsync(methodologyId, new DateOnly(2000, 1, 1), null, CancellationToken.None));

        var document = months.Max(m => m.DocumentId);
        var year = chain.PeriodKey.Value / 100;
        var marks = new ReaderMonthMarks(db, clock, Substitute.For<ITemplateLayoutRegistry>(), new ScriptRuntimeStore(db), null);
        await PriceAsync(Header, async () =>
        {
            await marks.OnHeaderChangedAsync(
                document, chain.ProjectId, [.. Enumerable.Range((year * 100) + 1, MonthsOfYear)], CancellationToken.None);
            return true;
        });
        await PriceAsync(
            Failure,
            () => new DocumentCalcStatusStore(db).LastFailureOfYearAsync(document, chain.ProjectId, year, DateTime.UnixEpoch, CancellationToken.None));
        return prices;

        async Task<T> PriceAsync<T>(string name, Func<Task<T>> act)
        {
            var pages = await SessionPagesAsync(db);
            counter.Count = 0;
            var result = await act();
            var commands = counter.Count;
            prices[name] = (commands, await SessionPagesAsync(db) - pages);
            return result;
        }
    }

    private static Task<long> SessionPagesAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
