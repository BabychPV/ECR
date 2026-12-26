// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.ApprovedReadsMoved.cs
using System.Net;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>
    /// January and November are approved, and their methodology reads a value of the year and that of October. The value of the year is in a column the
    /// template got after both approvals. A person types into one of the two, then the document moves to the next version of the template: the journal
    /// names the column by its id in the older version, the approvals and the columns they don't have are on the newer one. The late column is still no
    /// part of November, so nothing calls it out of date; October's column, which both versions and the approved month have, does.
    /// </summary>
    /// <remarks>
    /// Mutations. <c>ApprovedReadsMark</c>: the late columns are looked for by the id of the journal and not by that of the version of the approved month -
    /// the case of the late column is red. <c>SameColumns.In</c> answers the id of the journal - the other case is red.
    /// </remarks>
    /// <param name="typed">The column the person types into.</param>
    /// <param name="outOfDate">Whether November is then called out of date.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData("PLAIN", false)]
    [InlineData("M10", true)]
    public async Task After_a_move_only_a_column_the_approved_month_has_calls_it_out_of_date(string typed, bool outOfDate)
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                [1, 11],
                async (s, app, client, page) =>
                {
                    await MarkLateAsync(s, "PLAIN", 1, 11).ConfigureAwait(true);
                    await TypeAsync(app, client, page, (typed, "5")).ConfigureAwait(true);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(true);
                    Assert.Equal(outOfDate, await IsNovemberOutOfDateAsync(app, s).ConfigureAwait(true));

                    var (status, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(true);
                    Assert.True(status == HttpStatusCode.OK, $"{(int)status}: {answer} {app.ErrorsText}");
                    await NovemberStandsOnAsync(s, target).ConfigureAwait(true);

                    Assert.Equal(outOfDate, await IsNovemberOutOfDateAsync(app, s).ConfigureAwait(true));
                },
                beforeStart: async s =>
                {
                    await AddReaderAsync(s, "PLAIN", "M10", link: null).ConfigureAwait(false);
                    (target, user) = await NextVersionAsync(s, "PLAIN", "500", "500", 500m).ConfigureAwait(false);
                }).ConfigureAwait(true);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }

    /// <summary>What the page of the document is told, by the services of the application itself: they know the versions of the template.</summary>
    private static async Task<bool> IsNovemberOutOfDateAsync(EcrApiFactory app, Scenario s)
    {
        using var scope = app.Services.CreateScope();
        var marked = await scope.ServiceProvider.GetRequiredService<IDocumentCalcStatusStore>()
            .ApprovedReadsChangedAsync(s.Doc.DocumentId, CancellationToken.None).ConfigureAwait(false);
        return marked.Any(m => m.PeriodKey == 202611);
    }

    /// <summary>The approval of November and its late column are on the version; the column has another id there than the journal knows.</summary>
    private static async Task NovemberStandsOnAsync(Scenario s, int versionId)
    {
        await using var db = s.Builder.CreateContext();
        var late = await (
                from a in db.ApprovalStates
                join l in db.ApprovedLateColumns on a.Id equals l.ApprovalStateId
                join c in db.ColumnDefs on l.ColumnDefId equals c.Id
                join x in db.SheetDefs on a.SheetDefId equals x.Id
                where a.DocumentId == s.Doc.DocumentId && a.PeriodKey == 202611
                select new { x.TemplateVersionId, c.Id, c.Code })
            .SingleAsync().ConfigureAwait(false);
        Assert.Equal((versionId, s.ColumnCodes["PLAIN"]), (late.TemplateVersionId, late.Code));
        Assert.NotEqual(s.ColumnIds["PLAIN"], late.Id);
    }
}
