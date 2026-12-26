using Ecr.Application.Documents;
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
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-missed-month-looks-current: the marks a run writes in its switch.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// AC-P: the transaction that makes a run current holds the locks of the month, so what it adds must not grow with the methodologies that
    /// read the changed column: the same commands for 10 and for 200, and the next month of the same job asks less.
    /// </summary>
    [Fact]
    public async Task The_price_of_the_marks_of_a_run_does_not_grow_with_the_readers()
    {
        var ten = await RunCostAsync(readers: 10);
        var many = await RunCostAsync(readers: 200);
        var numbers = $"Commands, pages in the switch. 10 readers: {ten.First}, next month {ten.Next}; 200 readers: {many.First}, next month {many.Next}.";
        output.WriteLine(numbers);

        Assert.True(ten.First.Commands == many.First.Commands && ten.Next.Commands == many.Next.Commands, numbers);
        Assert.True(many.Next.Commands < many.First.Commands, numbers);
        Assert.True(many.First.Commands <= 10, numbers);
        // 190 more methodologies: a few pages each, not a scan each.
        Assert.True(many.First.Pages - ten.First.Pages <= 190 * 20, numbers);
    }

    /// <summary>
    /// The run of January changed its month column, and a script reads it by the code of the column: the other months have its old number. A
    /// number that is shown in a column of January is of no other month, unless another methodology takes it in every month or a column of another
    /// month has the code of an output. With a table per month February
    /// reads the column of January in its own table, which the run of January does not write: nothing is old.
    /// </summary>
    [Theory]
    [InlineData(false, "nobody", TemplateLayout.YearWithMonthColumns, true)]
    [InlineData(true, "nobody", TemplateLayout.YearWithMonthColumns, false)]
    [InlineData(true, "methodology", TemplateLayout.YearWithMonthColumns, true)]
    [InlineData(true, "column", TemplateLayout.YearWithMonthColumns, true)]
    [InlineData(false, "nobody", TemplateLayout.PerMonthCopies, false)]
    [InlineData(true, "nobody", TemplateLayout.PerMonthCopies, false)]
    public async Task A_run_marks_the_months_that_read_its_month_column_by_the_code(
        bool fillsJanuary, string others, TemplateLayout layout, bool marked)
    {
        var s = await ArrangeAsync(reads: Reads.OtherColumn, layout: layout);
        await using (var db = s.Builder.CreateContext())
        {
            var code = await db.ColumnDefs.Where(c => c.Id == s.MonthColumn).Select(c => c.Code).SingleAsync();
            Assert.Equal(1, await db.MethodologyReadFields
                .Where(f => f.MethodologyVersionId == s.MethodologyVersionId && f.FieldCode == "SomethingElse")
                .ExecuteUpdateAsync(x => x.SetProperty(f => f.FieldCode, code)));
            if (fillsJanuary)
            {
                var filled = new ColumnDef(
                    s.Doc.TableDefId, EcrCode.Create("RES_M01"), new LocalizedText(new Dictionary<string, string> { ["en"] = "r" }), 41, CellDataType.Calculated);
                filled.SetMonth(true, 1);
                db.ColumnDefs.Add(filled);
                await db.SaveChangesAsync();
                await db.CalculationBindings.Where(b => b.TableDefId == s.Doc.TableDefId)
                    .ExecuteUpdateAsync(x => x.SetProperty(b => b.ColumnDefId, filled.Id));
                var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
                db.MethodologyOutputs.Add(new MethodologyOutput(s.MethodologyVersionId, EcrCode.Create("OUT"), unit));
                if (others == "methodology")
                {
                    var first = await db.MethodologyVersions.Where(v => v.Id == s.MethodologyVersionId).Select(v => v.MethodologyId).SingleAsync();
                    var second = await AddMethodologyAsync(db);
                    db.AddRange(
                        new MethodologyReadField(second.Id, MethodologyReadField.RecordedMarker, otherMonths: false),
                        new MethodologyDependency(second.MethodologyId, first),
                        new CalculationBinding(s.Doc.TableDefId, s.Doc.ColumnDefIds[2], second.MethodologyId, "OF_YEAR", "{}"));
                }

                if (others == "column")
                {
                    var shown = new ColumnDef(
                        s.Doc.TableDefId, EcrCode.Create("RES_M02"), new LocalizedText(new Dictionary<string, string> { ["en"] = "r" }), 42,
                        CellDataType.Calculated);
                    shown.SetMonth(true, 2);
                    db.AddRange(shown, new MethodologyOutput(s.MethodologyVersionId, EcrCode.Create("RES_M02"), unit, 1));
                }

                await db.SaveChangesAsync();
            }
        }

        await using (var db = s.Builder.CreateContext())
        {
            await Marks(db, s, metadata: await MetadataAsync(s)).OnRunChangedAsync(
                s.Doc.DocumentId, Jan, [s.MonthColumn], jobId: null, year: null, CancellationToken.None);
        }

        var months = await MarkedAsync(s);
        Assert.True(
            months.SequenceEqual(marked ? LaterMonths : None),
            $"January has a new number in its column, a script reads it by the code, its number is taken in other months by {others}, {layout}; out of date: {(months.Count == 0 ? "none" : string.Join(", ", months))}");
    }

    /// <summary>
    /// The numbers of February are older than an edit of January. Who approves them is told what was changed and by whom, also when the script
    /// names the column of January by its code.
    /// </summary>
    [Theory]
    [InlineData(Reads.MonthColumn)]
    [InlineData(Reads.MonthColumnByCode)]
    public async Task The_edit_of_a_month_column_is_named_to_the_month_that_reads_it(Reads reads)
    {
        var s = await ArrangeAsync(reads: reads);
        await EditAsync(s, s.MonthColumn);
        await using var db = s.Builder.CreateContext();
        await OutOfDateMarks.MarkAsync(
            db, new TestClock(EditAt.AddMinutes(1)), s.Doc.ProjectId, [new OutOfDateMarks.SheetMonth(s.Doc.DocumentId, Feb, s.Doc.SheetDefId)],
            CellChangeOrigins.ReadByOtherMonth, CancellationToken.None);
        await db.SaveChangesAsync();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var snapshot = await new MetadataCache(memory, db).GetAsync(s.Doc.TemplateVersionId, CancellationToken.None);
        var methodologyId = await db.MethodologyVersions.Where(v => v.Id == s.MethodologyVersionId).Select(v => v.MethodologyId).SingleAsync();

        var changed = await new ChangedInputStore(db)
            .LastBySheetAsync(s.Doc.DocumentId, Feb, RunAt, tableDefIds: null, [methodologyId], snapshot, CancellationToken.None);

        Assert.True(
            changed.Count == 1 && changed[0].PeriodKey == Jan && changed[0].ByUserId == 1,
            $"January was edited by person 1 and February reads it ({reads}); told: "
            + string.Join(", ", changed.Select(c => $"month {c.PeriodKey?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}, person {c.ByUserId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}")));
    }

    /// <summary>
    /// A year in memory: all its runs start at one moment. The month whose turn comes later is marked before that moment, so its run takes the
    /// mark away; the month whose turn never comes stays out of date, and so does the one that was calculated before.
    /// </summary>
    [Fact]
    public async Task In_a_year_in_memory_only_the_run_of_a_month_takes_its_mark_away()
    {
        var s = await ArrangeAsync();
        await CalculateAsync(s, Jan, EditAt);
        await using (var db = s.Builder.CreateContext())
        {
            await Marks(db, s, at: EditAt.AddMinutes(1), metadata: await MetadataAsync(s)).OnRunChangedAsync(
                s.Doc.DocumentId, Feb, [s.Common], jobId: null, new ReaderMonthMarks.YearInMemory(EditAt, new HashSet<int> { Jan, Feb }),
                CancellationToken.None);
        }

        Assert.True(await StaleAsync(s, Jan), "calculated before the change");
        Assert.True(await StaleAsync(s, Mar), "its turn has not come");
        await CalculateAsync(s, Mar, EditAt);
        Assert.False(await StaleAsync(s, Mar), "calculated after the change");
        Assert.True(await StaleAsync(s, Jan));
    }

    private async Task<((int Commands, long Pages) First, (int Commands, long Pages) Next)> RunCostAsync(int readers)
    {
        var s = await ArrangeAsync();
        await AddReadersAsync(s, readers - 1);
        var metadata = await MetadataAsync(s);
        var counter = new Counter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var marks = Marks(db, s, metadata: metadata);
        var first = await CostOfAsync(Jan);
        var next = await CostOfAsync(Feb);
        await transaction.CommitAsync();
        // The run of February changed the column too, so January, which reads it, is marked as well.
        Assert.Equal([Jan, Feb, Mar], (await MarkedAsync(s)).Distinct());
        return (first, next);

        async Task<(int Commands, long Pages)> CostOfAsync(int period)
        {
            var pages = await PagesAsync(db);
            counter.Count = 0;
            await marks.OnRunChangedAsync(s.Doc.DocumentId, period, [s.Common], jobId: null, year: null, CancellationToken.None);
            var commands = counter.Count;
            return (commands, await PagesAsync(db) - pages);
        }
    }

    /// <summary>More methodologies of the table that read the common column, each with a column of its own.</summary>
    private static async Task AddReadersAsync(Scenario s, int count)
    {
        await using var db = s.Builder.CreateContext();
        var code = await db.ColumnDefs.Where(c => c.Id == s.Common).Select(c => c.Code).SingleAsync();
        var columns = Enumerable.Range(0, count)
            .Select(i => new ColumnDef(
                s.Doc.TableDefId, EcrCode.Create($"RD{i}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "r" }), 100 + i,
                CellDataType.Decimal))
            .ToList();
        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        foreach (var column in columns)
        {
            var version = await AddMethodologyAsync(db);
            db.CalculationBindings.Add(new CalculationBinding(s.Doc.TableDefId, column.Id, version.MethodologyId, "OUT", "{}"));
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, code, otherMonths: false));
        }

        await db.SaveChangesAsync();
    }
}
