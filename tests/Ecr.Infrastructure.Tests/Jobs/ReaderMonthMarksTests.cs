// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-common-column-freshness: an edit of a common column of a year marks the calculated months whose methodologies read it, in the
/// transaction of the edit, and no others.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-common-column-freshness")]
public sealed partial class ReaderMonthMarksTests(SqlServerFixture sql, ITestOutputHelper output) : IAsyncLifetime
{
    private readonly List<int> _yearVersions = [];

    private const int Jan = 209601;
    private const int Feb = 209602;
    private const int Mar = 209603;

    private static readonly DateTime RunAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime EditAt = RunAt.AddDays(1);
    private static readonly int[] None = [];
    private static readonly int[] LaterMonths = [Feb, Mar];

    /// <summary>What the script says it reads.</summary>
    public enum Reads
    {
        /// <summary>The edited column of its own table.</summary>
        Column,

        /// <summary>Another column.</summary>
        OtherColumn,

        /// <summary>The table of the edited column, from another table.</summary>
        Table,

        /// <summary>The month column, for another month.</summary>
        MonthColumn,

        /// <summary>The month column by its own code: the record of the read does not say that it is one of another month.</summary>
        MonthColumnByCode,

        /// <summary>Nothing is recorded: it may read anything.</summary>
        NotRecorded,
    }

    /// <inheritdoc />
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>A year version left in the shared database would switch the year rules on for the tests that follow.</summary>
    public async Task DisposeAsync()
    {
        await using var db = sql.CreateContext();
        await db.TemplateVersions.Where(v => _yearVersions.Contains(v.Id))
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, TemplateLayout.PerMonthCopies));
    }

    [Theory]
    [InlineData(TableLayoutKind.MonthsInColumns, Reads.Column, true)]
    [InlineData(TableLayoutKind.MonthsInColumns, Reads.OtherColumn, false)]
    [InlineData(TableLayoutKind.MonthsInColumns, Reads.Table, true)]
    [InlineData(TableLayoutKind.MonthsInColumns, Reads.NotRecorded, true)]
    [InlineData(TableLayoutKind.MonthsInRows, Reads.Column, true)]
    [InlineData(TableLayoutKind.MonthsInRows, Reads.OtherColumn, false)]
    public async Task An_edit_of_a_common_column_marks_the_months_that_read_it(TableLayoutKind kind, Reads reads, bool marked)
    {
        var s = await ArrangeAsync(kind, reads);
        await EditAsync(s, s.Common);

        Assert.Equal(marked ? LaterMonths : None, await MarkedAsync(s));
        Assert.Equal(marked, await StaleAsync(s, Mar));
    }

    /// <summary>The month of the edit has it in its own journal; a month never calculated has no numbers.</summary>
    [Fact]
    public async Task A_month_without_a_run_gets_no_mark()
    {
        var s = await ArrangeAsync(calculated: [Jan, Mar]);
        await EditAsync(s, s.Common);

        Assert.Equal([Mar], await MarkedAsync(s));
    }

    /// <summary>The number of an approved month stays, and the mark says that its input is another one now.</summary>
    [Fact]
    public async Task An_approved_month_gets_the_mark()
    {
        var s = await ArrangeAsync();
        await using (var db = s.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
                 VALUES ({s.Doc.DocumentId}, {s.Doc.SheetDefId}, {Mar}, {(byte)DocumentStatus.Approved}, SYSUTCDATETIME())
                 """);
        }

        await EditAsync(s, s.Common);
        Assert.Equal(LaterMonths, await MarkedAsync(s));
    }

    /// <summary>Two people edit common columns of one document: the second does not wait for the first, who has not committed yet.</summary>
    [Fact]
    public async Task Two_edits_at_once_do_not_wait_for_each_other()
    {
        var s = await ArrangeAsync(reads: Reads.NotRecorded);
        for (var round = 0; round < 20; round++)
        {
            await using var one = s.Builder.CreateContext();
            await using var two = s.Builder.CreateContext();
            await using var first = await one.Database.BeginTransactionAsync();
            await using var second = await two.Database.BeginTransactionAsync();
            await two.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 2000;");
            var at = EditAt.AddMinutes(round);
            await WriteAsync(one, s, s.Common, CellChangeOrigins.UserEdit, at, marks: true);
            await WriteAsync(two, s, s.Doc.ColumnDefIds[0], CellChangeOrigins.UserEdit, at, marks: true);
            await WriteAsync(one, s, s.Doc.ColumnDefIds[0], CellChangeOrigins.UserEdit, at, marks: true);
            await second.CommitAsync();
            await first.CommitAsync();
        }

        Assert.Equal(LaterMonths, (await MarkedAsync(s)).Distinct());
    }

    [Fact]
    public async Task A_month_column_and_a_calculated_value_mark_nothing()
    {
        var s = await ArrangeAsync();
        await EditAsync(s, s.MonthColumn);
        await EditAsync(s, s.Common, CellChangeOrigins.Recalculation);

        Assert.Equal(None, await MarkedAsync(s));
    }

    /// <summary>A page per month: the column belongs to its month only.</summary>
    [Fact]
    public async Task A_version_with_a_page_per_month_marks_nothing()
    {
        var s = await ArrangeAsync(layout: TemplateLayout.PerMonthCopies);
        await EditAsync(s, s.Common);

        Assert.Equal(None, await MarkedAsync(s));
    }

    [Fact]
    public async Task A_rolled_back_edit_leaves_no_mark()
    {
        var s = await ArrangeAsync();
        await EditAsync(s, s.Common, commit: false);

        Assert.Equal(None, await MarkedAsync(s));
    }

    /// <summary>
    /// The second edit finds the mark of the first, also while a calculation of the document waits: it has read nothing yet. While it runs, a month of it may
    /// have its start already, not its row yet, and the cells of the year from before the edit: the edit marks again. A run that starts later takes the
    /// mark of its month away, and the next edit marks every month again. Mutation: the running job not asked for - red.
    /// </summary>
    [Fact]
    public async Task One_mark_is_enough_until_a_calculation_has_run()
    {
        var s = await ArrangeAsync();
        await EditAsync(s, s.Common);
        await EditAsync(s, s.Common);
        Assert.Equal(LaterMonths, await MarkedAsync(s));

        await QueueAsync(s, "Queued");
        await EditAsync(s, s.Common);
        Assert.Equal(LaterMonths, await MarkedAsync(s));

        await QueueAsync(s, "Running");
        await EditAsync(s, s.Common);
        Assert.Equal([Feb, Feb, Mar, Mar], await MarkedAsync(s));

        await QueueAsync(s, "Succeeded");
        await EditAsync(s, s.Common);
        Assert.Equal([Feb, Feb, Mar, Mar], await MarkedAsync(s));

        await CalculateAsync(s, Mar, EditAt.AddDays(1));
        Assert.False(await StaleAsync(s, Mar));
        await EditAsync(s, s.Common, at: EditAt.AddDays(2));
        Assert.Equal([Feb, Feb, Feb, Mar, Mar, Mar], await MarkedAsync(s)); // February too, once: the last start of the whole year counts.
        Assert.True(await StaleAsync(s, Mar));
    }

    /// <summary>
    /// Jobs that never calculate this document wait without naming a document: the recalculation of another project (known by its target, by
    /// its payload, or by the id in the queue in memory) or document, one that names nothing, and a job of another kind. The mark is written
    /// once however many of them there are, and so it is while a recalculation of the document itself waits. One of the own project that names no document may
    /// be a single piece, which writes its rows late: the mark is written again. The numbers of a run are written without the lock of the journal, so
    /// for them the recalculation of the document counts too. Mutations: project jobs not asked - "target", "payload" and "memory" of the own project are red;
    /// the jobs of the document asked for an edit too - its own are; a document 0 taken for one - "zero" is.
    /// </summary>
    /// <param name="known">How the job tells what it calculates.</param>
    /// <param name="other">Not 0 - another project or document.</param>
    /// <param name="again">An edit marks again.</param>
    /// <param name="ofRun">The numbers of a run mark again.</param>
    [Theory]
    [InlineData("target", 1, false, false)]
    [InlineData("payload", 1, false, false)]
    [InlineData("memory", 1, false, false)]
    [InlineData("kind", 0, false, false)]
    [InlineData("target", 0, true, true)]
    [InlineData("payload", 0, true, true)]
    [InlineData("memory", 0, true, true)]
    [InlineData("document", 1, false, false)]
    [InlineData("document", 0, false, true)]
    [InlineData("payload of document", 0, false, true)]
    [InlineData("unnamed", 0, false, false)]
    [InlineData("zero", 0, true, true)]
    public async Task Only_a_waiting_calculation_that_may_not_be_seen_makes_a_change_mark_again(string known, int other, bool again, bool ofRun)
    {
        var s = await ArrangeAsync();
        await using var db = s.Builder.CreateContext();

        // Ten times the number of the own project or document begins with it: another one all the same.
        var project = await db.Documents.Where(d => d.Id == s.Doc.DocumentId).Select(d => d.ProjectId).SingleAsync();
        var named = other == 0 ? project : project * 10;
        var id = Guid.NewGuid().ToString("N");
        var target = $"{ProjectMonthsJobs.ProjectPrefix}{named}-year";
        var code = known == "kind" ? "Ecr.Test.OtherKindJob" : JobListKinds.RecalculationJobCode;
        var ofDocument = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>($"doc{(other == 0 ? s.Doc.DocumentId : s.Doc.DocumentId * 10)}-p{Feb}");
        var jobId = known switch { "memory" => $"{target}~{id}", "document" => $"{ofDocument}~{id}", _ => $"rm-{id}" };
        var targetKey = known == "target" ? $"{target}-{id}" : null;
        var payload = known switch
        {
            "payload" => $$"""{"projectId":{{named}}}""",
            "zero" => $$"""{"projectId":{{named}},"documentId":0}""",
            "payload of document" => $$"""{"projectId":{{named}},"documentId":{{s.Doc.DocumentId}}}""",
            _ => null,
        };
        long? document = known == "zero" ? 0 : null;
        await EditAsync(s, s.Common);
        Assert.Equal(LaterMonths, await MarkedAsync(s));

        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO itg.JobProgress (JobId, JobCode, State, [Percent], DocumentId, TargetKey, Payload, StartedAt, UpdatedAt)
            VALUES ({jobId}, {code}, N'Queued', 0, {document}, {targetKey}, {payload}, SYSUTCDATETIME(), SYSUTCDATETIME())
            """);
        try
        {
            await EditAsync(s, s.Common);
            var after = await MarkedAsync(s);
            Assert.Equal(again ? [Feb, Feb, Mar, Mar] : LaterMonths, after);

            await using var ofTheRun = s.Builder.CreateContext();
            await Marks(ofTheRun, s, metadata: await MetadataAsync(s)).OnRunChangedAsync(
                s.Doc.DocumentId, Jan, [s.Common], jobId: null, year: null, CancellationToken.None);
            Assert.Equal(ofRun ? LaterMonths.Length : 0, (await MarkedAsync(s)).Count - after.Count);
        }
        finally
        {
            await db.JobProgresses.Where(j => j.JobId == jobId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// The formulas of an edit wrote a common column, or a column of a later month that the methodologies of that month read: marked in the
    /// transaction of the write. What is written while neither an edit nor a run is followed marks nothing.
    /// </summary>
    [Theory]
    [InlineData(true, Jan, new[] { Feb, Mar })]
    [InlineData(true, Mar, new[] { Mar })]
    [InlineData(false, Mar, new int[0])]
    public async Task What_the_formulas_of_an_edit_wrote_marks_the_months(bool ofAnEdit, int written, int[] expected)
    {
        // A page per month for the later month: there the column is of that month.
        var s = await ArrangeAsync(layout: written == Jan ? TemplateLayout.YearWithMonthColumns : TemplateLayout.PerMonthCopies);
        foreach (var commit in new[] { false, true })
        {
            await using var db = s.Builder.CreateContext();
            var marks = Marks(db, s, metadata: await MetadataAsync(s));
            using var edit = ofAnEdit ? marks.FollowFormulas([Jan]) : null;
            await using var transaction = await db.Database.BeginTransactionAsync();
            await new AuditWriter(db, readerMonths: marks).WriteCellChangesAsync(
                [Change(s, s.Common, CellChangeOrigins.Recalculation, EditAt, period: written)], CancellationToken.None);
            if (commit)
            {
                await transaction.CommitAsync();
            }
            else
            {
                await transaction.RollbackAsync();
                Assert.Equal(None, await MarkedAsync(s));
            }
        }

        Assert.Equal(expected, await MarkedAsync(s));
    }

    /// <summary>
    /// A script reads the month column of January for another month. The job of the edit marks; when the mark cannot be written the job
    /// fails and its next attempt marks, instead of leaving February and March with numbers that look valid.
    /// </summary>
    [Fact]
    public async Task A_mark_that_fails_is_written_by_the_next_attempt_of_the_job()
    {
        var s = await ArrangeAsync(reads: Reads.MonthColumn);
        var fault = new MarkFails(times: 1);
        var request = new FormulaRecalculationRequest(s.Doc.TableInstanceId, Jan, [new DirtyCell(s.Doc.RowIds[0], s.MonthColumn)]);

        await Assert.ThrowsAsync<InvalidOperationException>(AttemptAsync);
        Assert.Equal(None, await MarkedAsync(s));
        await AttemptAsync();
        Assert.Equal(LaterMonths, await MarkedAsync(s));
        Assert.True(await StaleAsync(s, Mar));

        async Task AttemptAsync()
        {
            await using var db = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(fault).Options);
            await new FormulaRecalculationJob(
                    FormulaRecalculationDocumentLockTests.Formulas(db, s.Doc, beforeWrite: null), db,
                    readerMonths: Marks(db, s, metadata: await MetadataAsync(s)))
                .ExecuteAsync(request, Substitute.For<IJobProgress>(), CancellationToken.None);
        }
    }

    /// <summary>
    /// AC-P: the commands of an edit do not depend on the number of calculated months or of cells, and each month is written once. One more
    /// for a month column that is not known yet (it asks whether a common column is there).
    /// </summary>
    [Fact]
    public async Task The_price_of_an_edit_does_not_grow_with_the_months_or_the_cells()
    {
        var two = await ArrangeAsync(calculated: [Jan, Feb]);
        var year = await ArrangeAsync(calculated: [.. Enumerable.Range(Jan, 12)]);
        var plain = await CostAsync(year, year.MonthColumn, marks: false);
        var month = await CostAsync(year, year.MonthColumn, marks: true);
        var ofTwo = await CostAsync(two, two.Common, marks: true);
        var first = await CostAsync(year, year.Common, marks: true);
        Assert.Equal(Enumerable.Range(Feb, 11), await MarkedAsync(year));
        await FillCatalogueAsync(two);
        await CostAsync(year, year.Common, marks: true); // The first one after it pays for the plans.
        await CostAsync(two, two.Common, marks: true);
        var again = await CostAsync(year, year.Common, marks: true);
        Assert.Equal(11, (await MarkedAsync(year)).Count);
        var againOfTwo = await CostAsync(two, two.Common, marks: true);
        var many = await ArrangeAsync(calculated: [.. Enumerable.Range(Jan, 12)]);
        var plainMany = await CostAsync(many, many.MonthColumn, marks: false, cells: 1000);
        var thousand = await CostAsync(many, many.Common, marks: true, cells: 1000);
        Assert.Equal(Enumerable.Range(Feb, 11), await MarkedAsync(many));
        var numbers =
            $"Commands, pages of an edit. 12 months: without marks {plain}, month column {month}, common column {first}, the same again {again}; "
            + $"1,000 cells without marks {plainMany}, common column {thousand}. 2 months: common column {ofTwo}, the same again {againOfTwo}.";
        output.WriteLine(numbers);

        Assert.Equal(1, month.Commands - plain.Commands);
        Assert.Equal(ofTwo.Commands, first.Commands);
        Assert.Equal(first.Commands - plain.Commands, thousand.Commands - plainMany.Commands);
        Assert.InRange(first.Commands - plain.Commands, 4, 10);

        // Every sheet has its mark: the one statement that finds this out is the last one. Without a mark two more follow, however many months: whether
        // the months have the written rows, and the marks.
        Assert.Equal(first.Commands - 2, again.Commands);

        var stepsOfYear = await StepsOfNextEditAsync(year, again.Commands);
        var stepsOfTwo = await StepsOfNextEditAsync(two, againOfTwo.Commands);
        // By the month, not by the total: what is read once, whatever the months, would hide the rest or be taken for it.
        const int MoreMonths = 10;
        var lookups = (stepsOfYear.Sum(p => p.Lookups) - stepsOfTwo.Sum(p => p.Lookups)) / (double)MoreMonths;
        var pages = (stepsOfYear.Sum(p => p.Pages) - stepsOfTwo.Sum(p => p.Pages)) / (double)MoreMonths;
        var told = $"The same again, by the plans: a further month costs {lookups} lookups, {pages} pages.";
        output.WriteLine(told);
        Assert.Contains(stepsOfYear, p => p.Table == "RowChange");

        // One lookup for each of a few tables. The former statement looked up every table of the month and its versions.
        Assert.True(lookups <= 20 && pages <= 50, told + "\n12 months:\n" + string.Join('\n', stepsOfYear) + "\n2 months:\n" + string.Join('\n', stepsOfTwo));

        // The waiting jobs are looked for once, not per month and sheet: by their table alone, the total has room for a small one read twelve times.
        await QueueAsync(many, "Succeeded"); // An empty table has no pages, however often it is read.
        var jobsOfYear = await PagesOfJobsAsync(year);
        var jobsOfTwo = await PagesOfJobsAsync(two);
        output.WriteLine($"Pages of itg.JobProgress: 12 months {jobsOfYear}, 2 months {jobsOfTwo}.");
        Assert.True(jobsOfTwo > 0, "The table of the jobs was not read.");
        Assert.Equal(jobsOfTwo, jobsOfYear);
    }

    /// <summary>
    /// A plan compiled with the few table definitions of a new test database reads the journal once per definition and month (about 40 pages for each
    /// month); with 20 or more definitions, as in a filled catalogue, it seeks the document and the month (2 pages). So the plans are compiled again.
    /// </summary>
    private static async Task FillCatalogueAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var sheetId = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.SheetDefId).SingleAsync();
        db.TableDefs.AddRange(Enumerable.Range(1, 50).Select(i => new TableDef(
            sheetId, EcrCode.Create($"FILLER{i}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "t" }), 100 + i, TableLayoutKind.Static, TableRowMode.Fixed)));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
    }

    /// <summary>
    /// What one more edit of the common column reads, by the plans of its commands; it is rolled back. Not the pages of the session: they hold what the
    /// server reads to compile, and it compiles again when it had to drop a plan.
    /// </summary>
    private async Task<List<PlanStep>> StepsOfNextEditAsync(Scenario s, int commands)
    {
        var recorder = new PlanRecorder();
        await using var db = sql.CreateContext(recorder);
        await using var transaction = await db.Database.BeginTransactionAsync();
        recorder.IsOn = true;
        await WriteAsync(db, s, s.Common, CellChangeOrigins.UserEdit, EditAt, marks: true);
        recorder.IsOn = false;
        Assert.Equal(commands, recorder.Commands.Count); // Each of them reads: none is missing here.
        return await PlanStep.ReplayAsync((SqlConnection)db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), recorder);
    }

    /// <summary>
    /// Pages of <c>itg.JobProgress</c> in the statement that finds the sheets to mark: taken from an edit as the product sends it and run again
    /// with <c>STATISTICS IO</c> and a plan of its own.
    /// </summary>
    private async Task<long> PagesOfJobsAsync(Scenario s)
    {
        var counter = new Counter();
        await using (var db = new EcrDbContext(
                         new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options))
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await WriteAsync(db, s, s.Common, CellChangeOrigins.UserEdit, EditAt, marks: true);
            await transaction.RollbackAsync();
        }

        var (text, parameters) = Assert.Single(counter.OfJobs);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{text}\nOPTION (RECOMPILE);";
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(); // The messages come only without a reader.

        return Regex
            .Matches(string.Join('\n', messages), @"Table 'JobProgress'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, TimeSpan.FromSeconds(5))
            .Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>A person types into a month again and again: only the first edit asks what kind of column it is.</summary>
    [Fact]
    public async Task A_month_column_costs_an_edit_nothing_once_it_is_known()
    {
        var s = await ArrangeAsync();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var plain = await CostAsync(s, s.MonthColumn, marks: false);
        var first = await CostAsync(s, s.MonthColumn, marks: true, memory: memory);
        var next = await CostAsync(s, s.MonthColumn, marks: true, memory: memory);

        Assert.Equal(plain.Commands + 1, first.Commands);
        Assert.Equal(plain.Commands, next.Commands);

        // A common column is not remembered as one that nobody else reads.
        Assert.Empty(await MarkedAsync(s));
        await CostAsync(s, s.Common, marks: true, memory: memory);
        Assert.Equal([Feb, Mar], await MarkedAsync(s));
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private sealed record Scenario(TestDocumentBuilder Builder, TestDocument Doc, int MethodologyVersionId, int Common, int MonthColumn, bool Year);

    private async Task<Scenario> ArrangeAsync(
        TableLayoutKind kind = TableLayoutKind.MonthsInColumns, Reads reads = Reads.Column,
        TemplateLayout layout = TemplateLayout.YearWithMonthColumns, int[]? calculated = null)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(Jan, layoutKind: kind);
        foreach (var later in (calculated ?? []).Concat(LaterMonths).Distinct().Where(p => p != Jan))
        {
            await builder.AddPeriodInstanceAsync(doc, new PeriodKey(later));
        }

        await using var db = builder.CreateContext();
        var month = new ColumnDef(
            doc.TableDefId, EcrCode.Create("QTY_M01"), new LocalizedText(new Dictionary<string, string> { ["en"] = "q" }), 40, CellDataType.Decimal);
        month.SetMonth(true, 1);
        db.ColumnDefs.Add(month);
        await db.SaveChangesAsync();
        _yearVersions.Add(doc.TemplateVersionId);
        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId).ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, layout));

        var version = await AddMethodologyAsync(db);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[2], version.MethodologyId, "OUT", "{}"));
        await db.SaveChangesAsync();

        var common = doc.ColumnDefIds[1];
        var code = await db.ColumnDefs.Where(c => c.Id == common).Select(c => c.Code).SingleAsync();
        if (reads != Reads.NotRecorded)
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
            db.MethodologyReadFields.Add(new MethodologyReadField(
                version.Id, reads switch { Reads.Column => code, Reads.MonthColumn => "QTY", Reads.MonthColumnByCode => month.Code, _ => "SomethingElse" }, reads == Reads.MonthColumn));
        }

        if (reads == Reads.Table)
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(
                version.Id, await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync()));
        }

        await db.SaveChangesAsync();
        var s = new Scenario(builder, doc, version.Id, common, month.Id, layout == TemplateLayout.YearWithMonthColumns);
        foreach (var period in calculated ?? [Jan, Feb, Mar])
        {
            await CalculateAsync(s, period, RunAt);
        }

        return s;
    }

    /// <summary>A methodology with a published script.</summary>
    internal static async Task<MethodologyVersion> AddMethodologyAsync(EcrDbContext db)
    {
        var methodology = new Methodology(
            EcrCode.Create($"RM_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, RunAt, MethodologyEngine.Script);
        version.Publish(2, "reader months", new DateOnly(2026, 1, 1), testsPassed: true, RunAt);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        return version;
    }

    private static async Task CalculateAsync(Scenario s, int period, DateTime at)
    {
        await using var db = s.Builder.CreateContext();
        foreach (var old in await db.CalculationRuns
                     .Where(r => r.DocumentId == s.Doc.DocumentId && r.PeriodKey == period && r.Status == CalculationRun.CurrentStatus).ToListAsync())
        {
            old.Supersede();
        }

        await db.SaveChangesAsync();
        var run = new CalculationRun(s.Doc.ProjectId, period, triggeredByUserId: null, at, s.Doc.DocumentId);
        run.Complete("Succeeded", at.AddMinutes(1), profileJson: null, errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        await AddResultAsync(db, s, run);
    }

    private static async Task AddResultAsync(EcrDbContext db, Scenario s, CalculationRun run)
    {
        var unit = await db.Units.Select(u => u.Id).FirstAsync();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
             VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {s.MethodologyVersionId}, {run.PeriodKey}, {s.Doc.DocumentId}, N'row', N'OUT', 1, {unit})
             """);
    }

    private static ITemplateLayoutRegistry Layouts(Scenario s)
    {
        var layouts = Substitute.For<ITemplateLayoutRegistry>();
        layouts.HasAny.Returns(true); // Other versions of the installation may be yearly: the version of the document decides.
        layouts.IsYearVersion(s.Doc.TemplateVersionId).Returns(s.Year);
        return layouts;
    }

    private static ReaderMonthMarks Marks(EcrDbContext db, Scenario s, DateTime? at = null, IMemoryCache? memory = null, IMetadataCache? metadata = null)
        => new(db, new TestClock(at ?? EditAt), Layouts(s), new ScriptRuntimeStore(db), memory, metadata: metadata);

    private static async Task<IMetadataCache> MetadataAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == s.Doc.TableDefId).ToDictionaryAsync(c => c.Id);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(s.Doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            s.Doc.TemplateVersionId, 0, [], columns, new Dictionary<(int, string), RowDef>()) { YearLayout = s.Year });
        return metadata;
    }

    private static async Task WriteAsync(
        EcrDbContext db, Scenario s, int columnId, string origin, DateTime at, bool marks, int cells = 1, IMemoryCache? memory = null)
        => await new AuditWriter(db, readerMonths: marks ? Marks(db, s, at, memory) : null).WriteCellChangesAsync(
            [.. Enumerable.Range(0, cells).Select(i => Change(s, columnId, origin, at, i))], CancellationToken.None);

    private static CellChangeRecord Change(Scenario s, int columnId, string origin, DateTime at, int row = 0, int period = Jan)
        => new(at, new CellAddress(new PeriodKey(period), s.Doc.RowIds[0] + row, columnId), s.Doc.DocumentId, "row", "1", "2", 1, origin, false, null);

    private static async Task EditAsync(
        Scenario s, int columnId, string origin = CellChangeOrigins.UserEdit, bool commit = true, DateTime? at = null)
    {
        await using var db = s.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await WriteAsync(db, s, columnId, origin, at ?? EditAt, marks: true);
        if (commit)
        {
            await transaction.CommitAsync();
        }
    }

    private async Task<(int Commands, long Pages)> CostAsync(
        Scenario s, int columnId, bool marks, int cells = 1, IMemoryCache? memory = null)
    {
        var counter = new Counter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var pages = await PagesAsync(db);
        counter.Count = 0;
        await WriteAsync(db, s, columnId, CellChangeOrigins.UserEdit, EditAt, marks, cells, memory);
        var commands = counter.Count;
        pages = await PagesAsync(db) - pages;
        await transaction.CommitAsync();
        return (commands, pages);
    }

    private static Task<long> PagesAsync(EcrDbContext db)
        => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

    private static async Task<List<int>> MarkedAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database.SqlQuery<int>(
                $"SELECT PeriodKey AS Value FROM aud.RowChange WHERE DocumentId = {s.Doc.DocumentId} AND Origin = {CellChangeOrigins.ReadByOtherMonth}")
            .OrderBy(p => p).ToListAsync();
    }

    /// <summary>What the submission and "Check" ask, by the tables of the sheet.</summary>
    private static async Task<bool> StaleAsync(Scenario s, int period)
    {
        await using var db = s.Builder.CreateContext();
        return (await new MethodologyStore(db).GetCalculationFreshnessAsync(
            s.Doc.DocumentId, period, [s.Doc.TableDefId], CancellationToken.None)).IsStale;
    }

    private static async Task QueueAsync(Scenario s, string state)
    {
        await using var db = s.Builder.CreateContext();
        var id = $"rm-{s.Doc.DocumentId}";
        await db.JobProgresses.Where(j => j.JobId == id).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO itg.JobProgress (JobId, JobCode, State, [Percent], Lane, DocumentId, StartedAt, UpdatedAt, AvailableAt)
            VALUES ({id}, {JobListKinds.RecalculationJobCode}, {state}, 0, {JobLanes.Recalc}, {s.Doc.DocumentId}, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME())
            """);
    }

    /// <summary>The first marks cannot be written.</summary>
    private sealed class MarkFails(int times) : DbCommandInterceptor
    {
        private int _failed;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_failed < times && command.CommandText.Contains("INSERT aud.RowChange", StringComparison.Ordinal))
            {
                _failed++;
                throw new InvalidOperationException("The mark cannot be written.");
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class Counter : DbCommandInterceptor
    {
        public int Count { get; set; }

        /// <summary>The statements that read the jobs.</summary>
        public List<(string Text, object[] Parameters)> OfJobs { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            if (command.CommandText.Contains("itg.JobProgress", StringComparison.Ordinal))
            {
                OfJobs.Add((command.CommandText, [.. command.Parameters.Cast<ICloneable>().Select(p => p.Clone())]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
