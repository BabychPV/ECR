// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.TwoLayouts.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F179: the document stands on two versions of the template, and they keep their months in different ways.</summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>
    /// January has a table of its own; the later months stand on the next version. When that one has one table for the year, a script that names the column of
    /// February by its code reads the same February in each of them, so an edit of it wakes the months. With a table per month there too it wakes nobody.
    /// </summary>
    /// <param name="later">How the version of February to June keeps its months.</param>
    /// <param name="expected">The months calculated; May is on the screen.</param>
    /// <remarks>
    /// The second case shows that the move to another version wakes nobody by itself. Mutation: only the version of January is asked how it keeps its months -
    /// the first case red.
    /// </remarks>
    [Theory]
    [InlineData(TemplateLayout.YearWithMonthColumns, new[] { 202601, 202602, 202603, 202604, 202605, 202606 })]
    [InlineData(TemplateLayout.PerMonthCopies, new[] { 202602, 202605 })]
    [Trait("Requirement", "F179")]
    public async Task A_month_named_by_its_code_wakes_the_months_when_one_of_two_versions_keeps_the_year_in_one_table(TemplateLayout later, int[] expected)
    {
        _monthRouter = Substitute.For<IMonthColumnRouter>();
        _monthRouter.Enabled.Returns(true);
        _monthRouter.AllVersions.Returns(false);
        var (builder, document) = await ArrangeAsync();
        var february = MonthColumn(document, 2);
        await using (var db = builder.CreateContext())
        {
            await db.TemplateVersions.Where(v => v.Id == document.TemplateVersionId)
                .ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, TemplateLayout.PerMonthCopies));
            await db.TableDefs.Where(t => t.Id == document.TableDefId)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns));
            var code = await db.ColumnDefs.Where(c => c.Id == february).Select(c => c.Code).SingleAsync();
            var methodology = new Methodology(
                EcrCode.Create($"P01V_{Guid.NewGuid().ToString("N")[..8]}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "v" }));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, document.ColumnDefIds[2], methodology.Id, "O1", "{}"));
            var script = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Baseline, MethodologyEngine.Script);
            script.SetScript($"rows from T1; var a = row.{code}; output O1 : t = a;", [1]);
            db.MethodologyVersions.Add(script);
            await db.SaveChangesAsync();
        }

        await using (var db = Sql.CreateContext())
        {
            var version = await new TemplateVersionStore(db).CloneAsync(
                document.TemplateVersionId, FormattableString.Invariant($"7.{Guid.NewGuid().GetHashCode() & 0xFFFFFF}.0.1"), 1, Baseline, CancellationToken.None);
            await db.TemplateVersions.Where(v => v.Id == version).ExecuteUpdateAsync(x => x.SetProperty(v => v.Layout, later));
            var to = await SameAsync(db, version, document.TableDefId);
            foreach (var month in Months.Skip(1))
            {
                Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                    $"UPDATE doc.TableInstance SET TableDefId = {to} WHERE DocumentId = {document.DocumentId} AND PeriodKey = {month} AND TableDefId = {document.TableDefId}"));
            }

            february = await SameColumnAsync(db, version, document.TableDefId, february);
        }

        await CellChangeAsync(document, 202602, february, CellChangeOrigins.UserEdit, Baseline.AddMinutes(1));
        var run = await PressAsync(builder, document, screen: 202605, Press);

        Assert.Equal(expected, run.Steps);
    }
}
