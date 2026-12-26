// tests/Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.OtherVersion.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F175: the months of a document stand on another version of the template than the entries of the journal.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// A month was calculated, then an input was edited, then the document moved to the next version, where no formula and no row is different, so the
    /// move asks for no recalculation. The submission of the sheet still has to say that its numbers are old.
    /// </summary>
    [Fact]
    [Trait("Finding", "F175")]
    public async Task An_edit_before_the_move_still_makes_the_sheet_out_of_date()
    {
        var s = await ArrangeAsync();
        Assert.False(await StaleAsync(s, Jan));

        // A column of January: an edit of a common one makes the later months out of date as well, by their marks.
        await EditAsync(s, s.MonthColumn);
        Assert.True(await StaleAsync(s, Jan));

        var (table, _) = await MoveAsync(s, Jan, Feb, Mar);

        Assert.True(await StaleAsync(s with { Doc = s.Doc with { TableDefId = table } }, Jan));

        // The same in the two other questions: for several months, and table by table.
        await using var db = s.Builder.CreateContext();
        var store = new MethodologyStore(db);
        var months = await store.GetCalculationFreshnessManyAsync(s.Doc.DocumentId, [Jan, Feb], [table], CancellationToken.None);
        Assert.Equal((true, false), (months[Jan].IsStale, months[Feb].IsStale));
        var last = await store.GetLastInputByTableAsync(s.Doc.DocumentId, Jan, RunAt, [table], CancellationToken.None);
        Assert.Equal((table, EditAt), (Assert.Single(last).Key, last.Values.Single()));
    }

    /// <summary>
    /// The price: one command for each question, as long as the journal has no entry of another version; one more, for however many months, when it has.
    /// </summary>
    /// <param name="moved">The months have moved after the edit.</param>
    /// <param name="commands">Commands for one month, for two months and for the tables.</param>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    [Trait("Finding", "F175")]
    public async Task Only_entries_of_another_version_cost_one_more_command(bool moved, int commands)
    {
        var s = await ArrangeAsync();
        var table = s.Doc.TableDefId;
        if (moved)
        {
            await EditAsync(s, s.Common);
            (table, _) = await MoveAsync(s, Jan, Feb, Mar);
        }

        var counter = new Counter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(counter).Options);
        var store = new MethodologyStore(db);
        await store.GetCalculationFreshnessAsync(s.Doc.DocumentId, Jan, [table], CancellationToken.None);
        var one = counter.Count;
        await store.GetCalculationFreshnessManyAsync(s.Doc.DocumentId, [Jan, Feb], [table], CancellationToken.None);
        var many = counter.Count - one;
        await store.GetLastInputByTableAsync(s.Doc.DocumentId, Jan, RunAt, [table], CancellationToken.None);

        Assert.Equal((commands, commands, commands), (one, many, counter.Count - one - many));
    }

    /// <summary>The months stand on a copy of their version, as after a move: the same codes, other ids.</summary>
    /// <returns>The table there, and its columns by the ids they had.</returns>
    private static async Task<(int Table, Dictionary<int, int> Columns)> MoveAsync(Scenario s, params int[] months)
    {
        await using var db = s.Builder.CreateContext();
        var version = await new TemplateVersionStore(db).CloneAsync(
            s.Doc.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, RunAt, CancellationToken.None);
        var code = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId).Select(t => t.Code).SingleAsync();
        var table = await db.TableDefs
            .Where(t => t.Code == code && db.SheetDefs.Any(x => x.Id == t.SheetDefId && x.TemplateVersionId == version))
            .Select(t => t.Id)
            .SingleAsync();
        var there = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == table).ToDictionaryAsync(c => c.Code, c => c.Id);
        var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == s.Doc.TableDefId).ToDictionaryAsync(c => c.Id, c => there[c.Code]);
        foreach (var month in months)
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.TableInstance SET TableDefId = {table}, ModifiedAt = SYSUTCDATETIME() WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {month} AND TableDefId = {s.Doc.TableDefId}"));
        }

        return (table, columns);
    }
}
