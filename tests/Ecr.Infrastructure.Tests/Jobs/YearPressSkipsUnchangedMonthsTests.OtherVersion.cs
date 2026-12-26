// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.OtherVersion.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F184: the later months stand on the next version of the template (a move "from month").</summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>
    /// Every month reads a column of January, and that column changed. It has another id in the version of the later months; left out, they keep the number
    /// made from the old January.
    /// </summary>
    /// <param name="moved">February to June stand on the next version.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Finding", "F184")]
    public async Task A_change_of_january_is_followed_by_the_months_on_another_version(bool moved)
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var changed = await ComputedColumnAsync(document);
        var (table, column) = await ReadsAsync(document, changed, kind: 5, offset: 1);
        if (moved)
        {
            await using var db = Sql.CreateContext();
            var version = await new TemplateVersionStore(db).CloneAsync(
                document.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, Baseline, CancellationToken.None);
            var to = await SameAsync(db, version, document.TableDefId);
            foreach (var month in Months.Skip(1))
            {
                Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                    $"UPDATE doc.TableInstance SET TableDefId = {to} WHERE DocumentId = {document.DocumentId} AND PeriodKey = {month} AND TableDefId = {document.TableDefId}"));
            }

            var (reader, target) = (await SameAsync(db, version, table), await SameColumnAsync(db, version, table, column));
            var formula = await db.FormulaDefs.Where(f => f.TableDefId == reader && f.ColumnDefId == target).Select(f => f.Id).SingleAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula, 5, to, null, await SameColumnAsync(db, version, document.TableDefId, changed), null, 1, 0));
            await db.SaveChangesAsync();
        }

        // Every month once with the versions of now, then January changes.
        Assert.Equal(Months, await CascadeAsync(builder, document, Press, Months));
        await RecalculatedAsync(document, 202601, changed, Press.AddMinutes(10));

        Assert.Equal(Months, await CascadeAsync(builder, document, Press.AddMinutes(20), 202601));
    }

    private static async Task<int> SameAsync(EcrDbContext db, int version, int table)
    {
        var code = await db.TableDefs.Where(t => t.Id == table).Select(t => t.Code).SingleAsync();
        return await db.TableDefs
            .Where(t => t.Code == code && db.SheetDefs.Any(x => x.Id == t.SheetDefId && x.TemplateVersionId == version))
            .Select(t => t.Id)
            .SingleAsync();
    }

    private static async Task<int> SameColumnAsync(EcrDbContext db, int version, int table, int column)
    {
        var there = await SameAsync(db, version, table);
        var code = await db.ColumnDefs.Where(c => c.Id == column).Select(c => c.Code).SingleAsync();
        return await db.ColumnDefs.Where(c => c.TableDefId == there && c.Code == code).Select(c => c.Id).SingleAsync();
    }
}
