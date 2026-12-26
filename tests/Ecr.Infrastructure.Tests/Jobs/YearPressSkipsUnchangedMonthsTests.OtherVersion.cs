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
    /// <summary>Which version of the template has the formula that reads January.</summary>
    public enum FormulaIn
    {
        /// <summary>All months stand on one version, and it has the formula.</summary>
        OneVersion,

        /// <summary>February to June stand on the next version; both have it.</summary>
        BothVersions,

        /// <summary>February to June stand on the next version; only that one has it.</summary>
        LaterVersion,

        /// <summary>February to June stand on the next version; the formulas of both read a column that did not change.</summary>
        BothVersionsOfAnother,
    }

    /// <summary>
    /// The later months read a column of January, and that column changed. It has another id in the version of the later months; left out, they keep the
    /// number made from the old January. The last case shows that months are left out here at all.
    /// </summary>
    /// <param name="formula">Which version has the formula.</param>
    /// <param name="expected">The months calculated.</param>
    [Theory]
    [InlineData(FormulaIn.OneVersion, new[] { 202601, 202602, 202603, 202604, 202605, 202606 })]
    [InlineData(FormulaIn.BothVersions, new[] { 202601, 202602, 202603, 202604, 202605, 202606 })]
    [InlineData(FormulaIn.LaterVersion, new[] { 202601, 202602, 202603, 202604, 202605, 202606 })]
    [InlineData(FormulaIn.BothVersionsOfAnother, new[] { 202601 })]
    [Trait("Finding", "F184")]
    public async Task A_change_of_january_is_followed_by_the_months_on_another_version(FormulaIn formula, int[] expected)
    {
        _laterMonths = RecalculationJob.UnreadChanges.Skip;
        var (builder, document) = await ArrangeAsync();
        var changed = await ComputedColumnAsync(document);
        var read = formula == FormulaIn.BothVersionsOfAnother ? await ComputedColumnAsync(document) : changed;
        var (table, column) = await ReadsAsync(document, read, kind: 5, offset: 1);
        if (formula != FormulaIn.OneVersion)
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
            var copy = await db.FormulaDefs.Where(f => f.TableDefId == reader && f.ColumnDefId == target).Select(f => f.Id).SingleAsync();
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                copy, 5, to, null, await SameColumnAsync(db, version, document.TableDefId, read), null, 1, 0));
            await db.SaveChangesAsync();
            if (formula == FormulaIn.LaterVersion)
            {
                Assert.Equal(1, await db.FormulaDependencies.Where(d => d.ColumnDefId == read).ExecuteDeleteAsync());
                await db.FormulaDefs.Where(f => f.TableDefId == table && f.ColumnDefId == column).ExecuteDeleteAsync();
            }
        }

        // Every month once with the versions of now, then January changes.
        Assert.Equal(Months, await CascadeAsync(builder, document, Press, Months));
        await RecalculatedAsync(document, 202601, changed, Press.AddMinutes(10));

        Assert.Equal(expected, await CascadeAsync(builder, document, Press.AddMinutes(20), 202601));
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
