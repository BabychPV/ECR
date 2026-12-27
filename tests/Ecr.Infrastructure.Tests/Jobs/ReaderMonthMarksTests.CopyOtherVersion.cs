using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>B14: after a move from a month the sheets of a document name the new version only; its earlier months stand on the old one, their copies too.</summary>
public sealed partial class ReaderMonthMarksTests
{
    /// <summary>
    /// A column of January, filled by a methodology. With a copy of the sheet the number counts in every month, also for the months left on the old version:
    /// a pass that is left out there leaves the old number in the copy.
    /// </summary>
    /// <param name="moved">The project has moved from February on.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Finding", "B14")]
    public async Task A_copy_on_the_version_that_was_left_still_counts_in_every_month(bool moved)
    {
        var s = await ArrangeAsync(reads: Reads.MonthColumnByCode);
        await FillColumnOfJanuaryAsync(s);
        Assert.Equal((byte)1, await OnlyMonthAsync(s));
        await AddCopyAsync(s);
        Assert.Null(await OnlyMonthAsync(s));

        if (moved)
        {
            await MoveFromFebruaryAsync(s);
        }

        Assert.Null(await OnlyMonthAsync(s));
        await using (var db = s.Builder.CreateContext())
        {
            // The same question of an edit: the number a script puts into the column of January counts in the later months.
            var marks = Marks(db, s, metadata: await MetadataAsync(s));
            using var edit = marks.FollowFormulas([Jan]);
            await marks.OnMonthInputsAsync([(s.Doc.DocumentId, Jan, s.MonthColumn)], CancellationToken.None);
        }

        Assert.Equal(LaterMonths, await MarkedAsync(s));
    }

    /// <summary>February and March of the sheet and its copy stand on a copy of the version, January on the old one; the sheets of the document name the new one.</summary>
    private static async Task MoveFromFebruaryAsync(Scenario s)
    {
        var (table, _) = await MoveAsync(s, Feb);
        await using var db = s.Builder.CreateContext();
        var sheet = await db.TableDefs.Where(t => t.Id == table).Select(t => t.SheetDefId).SingleAsync();
        Assert.Equal(2, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.TableInstance SET TableDefId = {table} WHERE PeriodKey = {Mar} AND DocumentId = {s.Doc.DocumentId} AND TableDefId = {s.Doc.TableDefId}"));
        Assert.Equal(2, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.DocumentSheet SET SheetDefId = {sheet} WHERE DocumentId = {s.Doc.DocumentId} AND SheetDefId = {s.Doc.SheetDefId}"));
    }

    private static async Task<byte?> OnlyMonthAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var methodology = await db.MethodologyVersions.Where(v => v.Id == s.MethodologyVersionId).Select(v => v.MethodologyId).SingleAsync();
        return Assert.Single(await MonthColumnReads.OnlyMonthsQuery(db, s.Doc.DocumentId, [s.Doc.TableDefId], [methodology]).ToListAsync()).Month;
    }
}
