// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.Routing.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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
    /// them has the old number; without the setting only January does. Through the month before, every month but January reads it; without the setting
    /// only February does.
    /// </summary>
    [Theory]
    [Trait("Finding", "F180")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_lost_job_marks_the_formulas_of_the_months_that_read_a_routed_column(bool routing, bool throughMonthBefore)
    {
        var s = throughMonthBefore ? await FormulasOnlyAsync(kind: 3, offset: -1) : await FormulasOnlyAsync(kind: 0, offset: null);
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

        int[] expected = throughMonthBefore ? (routing ? [Feb, Mar] : [Feb]) : routing ? [Jan, Feb, Mar] : [Jan];
        Assert.Equal(expected, await OutOfDateAsync(s));
    }

    /// <summary>
    /// The job is lost after an edit of a common column, kept in January. The script of another sheet reads what the formula of its own month would have
    /// written, directly or through one more formula: February and March have the old number too.
    /// </summary>
    [Theory]
    [Trait("Finding", "F180")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_lost_job_marks_the_scripts_that_read_a_formula_of_a_routed_column(bool routing, bool throughAnother)
    {
        // The methodology of the sheet with the formulas reads none of them.
        var s = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies, reads: Reads.OtherColumn);
        var (first, last) = (s.Doc.ColumnDefIds[2], s.Doc.ColumnDefIds[0]);
        await AddFormulaAsync(s, s.Common, first, kind: 0, offset: null);
        await AddFormulaAsync(s, first, last, kind: 0, offset: null);
        await using (var db = s.Builder.CreateContext())
        {
            await db.ColumnDefs.Where(c => c.Id == first || c.Id == last)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.DataType, CellDataType.Formula));
        }

        var sheet = await AddReaderSheetAsync(s, throughAnother ? last : first);
        await using (var db = s.Builder.CreateContext())
        {
            using var memory = new MemoryCache(new MemoryCacheOptions());
            await RoutedMarks(db, Substitute.For<ITemplateLayoutRegistry>(), memory, routing, new MetadataCache(memory, db))
                .OnEditFailedAsync(s.Doc.DocumentId, [(Jan, s.Common)], [], CancellationToken.None);
        }

        await using var read = s.Builder.CreateContext();
        var marked = await read.Database.SqlQuery<int>(
                $"""
                SELECT m.PeriodKey AS Value
                  FROM aud.RowChange AS m JOIN cfg.TableDef AS t ON t.Id = m.TableDefId
                 WHERE m.DocumentId = {s.Doc.DocumentId} AND m.Origin = {CellChangeOrigins.ReadByOtherMonth} AND t.SheetDefId = {sheet}
                """)
            .OrderBy(p => p).ToListAsync();
        Assert.Equal(routing ? [Feb, Mar] : None, marked);
    }

    /// <summary>The setting is switched on while the application runs: a column that was not common before is common now.</summary>
    [Fact]
    [Trait("Finding", "F180")]
    public async Task A_column_remembered_as_not_common_is_asked_again_when_the_routing_is_switched_on()
    {
        var s = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        foreach (var routing in new[] { false, true })
        {
            Assert.Equal(None, await MarkedAsync(s));
            await using var db = s.Builder.CreateContext();
            await RoutedMarks(db, Layouts(s), memory, routing)
                .OnInputsWrittenAsync([(s.Doc.DocumentId, Jan, s.Common)], CancellationToken.None);
        }

        Assert.Equal([Feb, Mar], await MarkedAsync(s));
    }

    private static ReaderMonthMarks RoutedMarks(
        EcrDbContext db, ITemplateLayoutRegistry layouts, IMemoryCache memory, bool routing, IMetadataCache? metadata = null)
        => new(
            db, new TestClock(EditAt), layouts, new ScriptRuntimeStore(db), memory, metadata: metadata,
            router: new MonthColumnRouter(
                db,
                new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { [MonthColumnRouter.EnabledKey] = routing ? "true" : "false" })
                    .Build()));

    /// <summary>One more sheet with a table for each month, and a script that reads the column of the first sheet.</summary>
    /// <returns>The sheet.</returns>
    private static async Task<int> AddReaderSheetAsync(Scenario s, int columnId)
    {
        var added = await s.Builder.AddTableAsync(s.Doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0);
        await using var db = s.Builder.CreateContext();
        var sheet = new SheetDef(
            s.Doc.TemplateVersionId, EcrCode.Create($"RS{added.TableDefId}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "s" }), 50);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        await db.TableDefs.Where(t => t.Id == added.TableDefId).ExecuteUpdateAsync(x => x.SetProperty(t => t.SheetDefId, sheet.Id));
        foreach (var later in LaterMonths)
        {
            await s.Builder.AddPeriodInstanceAsync(added, new PeriodKey(later));
        }

        var version = await AddMethodologyAsync(db);
        var code = await db.ColumnDefs.Where(c => c.Id == columnId).Select(c => c.Code).SingleAsync();
        db.CalculationBindings.Add(new CalculationBinding(added.TableDefId, added.ColumnDefIds[1], version.MethodologyId, "OUT", "{}"));
        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, code, otherMonths: false));
        await db.SaveChangesAsync();
        return sheet.Id;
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
