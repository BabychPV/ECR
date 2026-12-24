using System.Net;
using System.Net.Http.Json;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-row-filter-change-marks-months: a calculation subject takes the numbers of its rows from a script only, and a script holds its own
/// conditions. A change of the row filter of its methodology therefore changes no number of the subject and makes none out of date.
/// </summary>
public sealed partial class CalcSubjectRunSqlTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-row-filter-change-marks-months")]
    [Trait("AC", "AC-U")]
    public async Task A_change_of_the_row_filter_does_not_reach_the_months_of_a_subject()
    {
        const int period = 209811;
        var f = await ArrangeAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, period);
        int methodologyId;
        await using (var db = f.Builder.CreateContext())
        {
            methodologyId = await db.MethodologyVersions.Where(v => v.Id == f.VersionId).Select(v => v.MethodologyId).SingleAsync();
        }

        using var app = new EcrApiFactory(sql);
        using var client = await new MethodologyRowActivityFilterApiTests(sql)
            .SignedInAsync(app, MethodologyRowActivityFilterApiTests.PublisherPermissions);
        using var put = await client.PutAsJsonAsync(
            MethodologyRowActivityFilterApiTests.Url(methodologyId), new { filter = "NO_SUCH_STATUS:Running" });
        Assert.True(put.StatusCode == HttpStatusCode.OK, $"{put.StatusCode}: {app.ErrorsText}");

        await CalcSubjectMonthProbe.AssertReasonAsync(sql.ConnectionString, f.Builder.CreateContext, f.SubjectId, period, null, Now);
        await RunAsync(f, period);
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, period));
    }
}
