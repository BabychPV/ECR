// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearNumberGrace.cs
using System.Net;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>January is edited in its days of grace: the number of the year is a late change too, unless a month of the year is still open.</summary>
public sealed partial class MonthMirrorRowsApiTests
{
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-70")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task The_number_of_the_year_is_a_late_change_only_when_no_month_is_open(bool juneOpen, bool monthFormula)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                var answer = await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, ("M1", "6"))).ConfigureAwait(true);
                await ExpectNumberAsync(s, app, client, page, "YF", s.RowKey, 12m, answer).ConfigureAwait(true);
                await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(true);

                Assert.Equal([true], (await LateMarksAsync(s, "M1").ConfigureAwait(true)).Distinct());
                Assert.Equal([!juneOpen], (await YearNumberLateMarksAsync(s).ConfigureAwait(true)).Distinct());
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula, source: "M1").ConfigureAwait(true);
                await OldNumberOfTheYearAsync(s).ConfigureAwait(true);
                await using var db = s.Builder.CreateContext();
                foreach (var period in await db.Periods.Where(p => p.ProjectId == s.Doc.ProjectId).ToListAsync().ConfigureAwait(true))
                {
                    if (!juneOpen || period.PeriodKeyValue != 202606)
                    {
                        period.AdvanceTo(PeriodState.Grace, Now);
                    }
                }

                await db.SaveChangesAsync().ConfigureAwait(true);
            });

    private static async Task<List<bool>> YearNumberLateMarksAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database.SqlQuery<bool>($"""
            SELECT a.IsLateEdit AS [Value] FROM aud.CellChange AS a
              JOIN cfg.ColumnDef AS c ON c.Id = a.ColumnDefId
             WHERE a.DocumentId = {s.Doc.DocumentId} AND c.TableDefId = {s.Doc.TableDefId} AND c.Code = N'YF'
            """).ToListAsync().ConfigureAwait(false);
    }
}
