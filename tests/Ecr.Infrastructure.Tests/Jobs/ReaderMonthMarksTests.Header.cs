// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.Header.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F46: the header of a document changed. Its calculated months are out of date until a calculation that starts later.</summary>
public sealed partial class ReaderMonthMarksTests
{
    private static readonly int[] Calculated = [Jan, Feb, Mar];

    /// <summary>A calculation that began before the change and ended after it read the old header: the mark stays. A later one takes it away.</summary>
    [Fact]
    [Trait("Requirement", "sweep-A-1")]
    public async Task Only_a_calculation_that_starts_after_the_header_change_takes_the_mark_away()
    {
        var s = await ArrangeAsync();
        await ChangeHeaderAsync(s, Calculated, EditAt);
        Assert.Equal(Calculated, await HeaderMarksAsync(s));

        // CalculateAsync ends a run one minute after its start.
        await CalculateAsync(s, Feb, EditAt.AddSeconds(-30));
        await CalculateAsync(s, Mar, EditAt.AddSeconds(30));

        Assert.True(await StaleAsync(s, Jan));
        Assert.True(await StaleAsync(s, Feb));
        Assert.False(await StaleAsync(s, Mar));
    }

    /// <summary>
    /// Two changes at once do not wait for each other, and a calculation that began between them does not take the mark of the second away.
    /// </summary>
    [Fact]
    [Trait("Requirement", "sweep-A-1")]
    public async Task Two_header_changes_at_once_leave_the_month_out_of_date_until_a_calculation_after_both()
    {
        var s = await ArrangeAsync();
        await using (var one = s.Builder.CreateContext())
        await using (var two = s.Builder.CreateContext())
        {
            await using var first = await one.Database.BeginTransactionAsync();
            await using var second = await two.Database.BeginTransactionAsync();
            await two.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 2000;");
            await Marks(one, s, EditAt).OnHeaderChangedAsync(s.Doc.DocumentId, s.Doc.ProjectId, Calculated, CancellationToken.None);
            await Marks(two, s, EditAt.AddMinutes(10)).OnHeaderChangedAsync(s.Doc.DocumentId, s.Doc.ProjectId, Calculated, CancellationToken.None);
            await second.CommitAsync();
            await first.CommitAsync();
        }

        await CalculateAsync(s, Feb, EditAt.AddMinutes(5));
        Assert.True(await StaleAsync(s, Feb));
        await CalculateAsync(s, Feb, EditAt.AddMinutes(11));
        Assert.False(await StaleAsync(s, Feb));
    }

    /// <summary>A change that is not saved marks nothing; a month never calculated has no number, an approved sheet keeps its own.</summary>
    [Fact]
    [Trait("Requirement", "sweep-A-1")]
    public async Task A_header_change_marks_neither_an_approved_sheet_nor_a_month_without_a_number()
    {
        var s = await ArrangeAsync(calculated: [Jan, Mar]);
        await ApproveAsync(s, Mar);
        await using (var db = s.Builder.CreateContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Marks(db, s).OnHeaderChangedAsync(s.Doc.DocumentId, s.Doc.ProjectId, Calculated, CancellationToken.None);
            await transaction.RollbackAsync();
        }

        Assert.Equal(None, await HeaderMarksAsync(s));
        await ChangeHeaderAsync(s, Calculated, EditAt);
        Assert.Equal([Jan], await HeaderMarksAsync(s));
    }

    /// <summary>A year layout may keep its tables in the first month only: the other calculated months are marked too. A page per month does not.</summary>
    [Theory]
    [Trait("Requirement", "sweep-A-1")]
    [InlineData(TemplateLayout.YearWithMonthColumns, true)]
    [InlineData(TemplateLayout.PerMonthCopies, false)]
    public async Task A_month_without_tables_of_its_own_is_marked_in_a_year_layout(TemplateLayout layout, bool marked)
    {
        const int may = Jan + 4;
        var s = await ArrangeAsync(layout: layout);
        await CalculateAsync(s, may, RunAt);
        await ChangeHeaderAsync(s, [may], EditAt);

        Assert.Equal(marked ? [may] : None, await HeaderMarksAsync(s));
    }

    /// <summary>A published version marks the open months. The approved one keeps its number and gets no mark.</summary>
    [Fact]
    [Trait("Requirement", "sweep-A-3")]
    public async Task A_published_version_leaves_an_approved_month_as_it_is()
    {
        var s = await ArrangeAsync();
        await ApproveAsync(s, Feb);
        var before = await ResultsAsync(s, Feb);
        await using (var db = s.Builder.CreateContext())
        {
            var store = new BindingMonthStore(db, new TestClock(EditAt));
            var months = (await store.ListCalculatedAsync([s.Doc.TableDefId], CancellationToken.None))
                .Where(m => m.DocumentId == s.Doc.DocumentId).ToList();
            Assert.Equal(Calculated, months.Select(m => m.PeriodKey));
            await store.MarkPublishedAsync([s.Doc.TableDefId], months, CancellationToken.None);
        }

        Assert.Equal([Jan, Mar], await MarksAsync(s, CellChangeOrigins.MethodologyPublished));
        Assert.True(await StaleAsync(s, Jan));
        Assert.False(await StaleAsync(s, Feb));
        Assert.Equal(before, await ResultsAsync(s, Feb));
    }

    /// <summary>
    /// The last failure of a year: it belongs to its month. Only a calculation of that month after it takes it away; for a job that names no
    /// month, one of any month does.
    /// </summary>
    [Theory]
    [Trait("Requirement", "sweep-A-4")]
    [InlineData("""{"documentId":0,"periodKey":209601}""", Feb, true)]
    [InlineData("""{"documentId":0,"periodKey":209601}""", Jan, false)]
    [InlineData("""{"DocumentId":0,"PeriodKey":209601}""", Feb, true)]
    [InlineData("""{"periodKey":209602,"chainPlan":[209601,209602]}""", Feb, true)]
    [InlineData("""{"periodKey":209602,"chainPlan":[209601,209602]}""", Jan, false)]
    [InlineData("""{"documentId":0}""", Feb, false)]
    [InlineData("not json", Feb, false)]
    [InlineData(null, Feb, false)]
    public async Task A_failure_of_a_month_is_named_until_that_month_is_calculated(string? payload, int calculatedLater, bool named)
    {
        var s = await ArrangeAsync();
        var id = await FailAsync(s, payload, EditAt);

        Assert.Equal(id, await LastFailureAsync(s, Jan / 100));
        await CalculateAsync(s, calculatedLater, EditAt.AddMinutes(1));
        Assert.Equal(named ? id : null, await LastFailureAsync(s, Jan / 100));
    }

    /// <summary>
    /// A project of two years: the failure of a month is named in its own year only. In the next one it could not be told when that month was
    /// calculated, and it would hide the failure of a month that is shown there.
    /// </summary>
    [Fact]
    [Trait("Requirement", "sweep-A-4")]
    public async Task A_failure_of_a_month_is_not_named_in_another_year()
    {
        var s = await ArrangeAsync();
        var id = await FailAsync(s, """{"periodKey":209601}""", EditAt);

        Assert.Equal(id, await LastFailureAsync(s, Jan / 100));
        Assert.Null(await LastFailureAsync(s, (Jan / 100) + 1));
    }

    /// <summary>A calculation that ended in the same millisecond as the failure is not one after it. CalculateAsync ends one minute after its start.</summary>
    [Fact]
    [Trait("Requirement", "sweep-A-4")]
    public async Task A_calculation_that_ended_at_the_moment_of_the_failure_does_not_take_it_away()
    {
        var s = await ArrangeAsync();
        var id = await FailAsync(s, """{"periodKey":209601}""", EditAt);
        await CalculateAsync(s, Jan, EditAt.AddMinutes(-1));

        Assert.Equal(id, await LastFailureAsync(s, Jan / 100));
    }

    /// <summary>
    /// Whether a month was calculated after its failure is read from its runs alone: a month without a line in the calendar of the project must not
    /// tell a failure that a later run made good.
    /// </summary>
    [Theory]
    [Trait("Requirement", "sweep-A-4")]
    [InlineData("""{"periodKey":209602}""")]
    [InlineData("{}")]
    public async Task A_later_calculation_takes_the_failure_away_without_the_line_of_the_month_in_the_calendar(string payload)
    {
        var s = await ArrangeAsync();
        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"DELETE FROM doc.Period WHERE ProjectId = {s.Doc.ProjectId} AND PeriodKey = {Feb}"));
        }

        var id = await FailAsync(s, payload, EditAt);
        Assert.Equal(id, await LastFailureAsync(s, Jan / 100));
        await CalculateAsync(s, Feb, EditAt.AddMinutes(1));
        Assert.Null(await LastFailureAsync(s, Jan / 100));
    }

    /// <summary>The commands of a header change do not grow with the months.</summary>
    [Fact]
    [Trait("Requirement", "sweep-A-1")]
    public async Task The_price_of_a_header_change_does_not_grow_with_the_months()
    {
        var one = await ArrangeAsync(calculated: [Jan]);
        var year = await ArrangeAsync(calculated: [.. Enumerable.Range(Jan, 12)]);
        var ofOne = await HeaderCostAsync(one, [Jan]);
        var ofYear = await HeaderCostAsync(year, [.. Enumerable.Range(Jan, 12)]);
        output.WriteLine($"Commands of the marks of a header change: one month {ofOne}, twelve months {ofYear}.");

        Assert.Equal(12, (await HeaderMarksAsync(year)).Count);
        Assert.Equal(ofOne, ofYear);
        Assert.InRange(ofYear, 2, 3);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private static async Task<string> FailAsync(Scenario s, string? payload, DateTime at)
    {
        var id = $"rm-{s.Doc.DocumentId}";
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO itg.JobProgress (JobId, JobCode, State, [Percent], DocumentId, Payload, StartedAt, UpdatedAt)
            VALUES ({id}, {JobListKinds.RecalculationJobCode}, N'Failed', 0, {s.Doc.DocumentId}, {payload}, {at}, {at})
            """);
        return id;
    }

    private static async Task<string?> LastFailureAsync(Scenario s, int year)
    {
        await using var db = s.Builder.CreateContext();
        var failures = await new DocumentCalcStatusStore(db)
            .LastFailuresOfYearAsync(s.Doc.DocumentId, s.Doc.ProjectId, year, RunAt, CancellationToken.None);
        return failures.Count > 0 ? failures[0].JobId : null;
    }

    private async Task<int> HeaderCostAsync(Scenario s, int[] months)
    {
        var counter = new Counter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        await Marks(db, s).OnHeaderChangedAsync(s.Doc.DocumentId, s.Doc.ProjectId, months, CancellationToken.None);
        return counter.Count;
    }

    private static async Task ChangeHeaderAsync(Scenario s, int[] months, DateTime at)
    {
        await using var db = s.Builder.CreateContext();
        await Marks(db, s, at).OnHeaderChangedAsync(s.Doc.DocumentId, s.Doc.ProjectId, months, CancellationToken.None);
    }

    private static async Task<List<string>> ResultsAsync(Scenario s, int period)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database.SqlQuery<string>(
            $"""
            SELECT CONCAT(CalculationRunId, N':', OutputCode, N'=', Value) AS Value FROM calc.CalculationResult
             WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {period}
            """).ToListAsync();
    }

    private static Task<List<int>> HeaderMarksAsync(Scenario s) => MarksAsync(s, CellChangeOrigins.HeaderChanged);

    private static async Task<List<int>> MarksAsync(Scenario s, string origin)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database.SqlQuery<int>(
                $"SELECT PeriodKey AS Value FROM aud.RowChange WHERE DocumentId = {s.Doc.DocumentId} AND Origin = {origin}")
            .OrderBy(p => p).ToListAsync();
    }
}
