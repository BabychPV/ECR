// tests/Ecr.Api.Tests/ArchivedYearOwnerMonthApiTests.CutOffReturn.Reports.cs
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class ArchivedYearOwnerMonthApiTests
{
    /// <summary>While a year is being given back, or after that was cut off, the archive is still whole and the live part is not: the reports give the
    /// numbers of the archive, as the page does. The rule: the month is the archive's when the last completed run of its project moved it there.</summary>
    [Theory]
    [InlineData(OfTable, Tables)]
    [InlineData(OfTable, Rows)]
    [InlineData(AllCells, Tables)]
    [InlineData(AllCells, Rows)]
    [InlineData(ByPermit, Tables)]
    [InlineData(ByPermit, Rows)]
    [InlineData(OfTable, Running)]
    [InlineData(AllCells, Running)]
    [InlineData(ByPermit, Running)]
    [InlineData(OfTable, Again)]
    [InlineData(AllCells, Again)]
    [InlineData(ByPermit, Again)]
    public async Task A_report_answers_from_the_archive_until_the_year_is_given_back(string view, string returned)
    {
        var name = string.Empty;
        await WithApprovedJanuaryAsync(
            async (_, doc) =>
            {
                await UnderPermitAsync(doc).ConfigureAwait(true);
                name = await PublishViewAsync(doc).ConfigureAwait(true);
            },
            async january =>
            {
                await ArchivedBeforeAsync(january, returned).ConfigureAwait(true);
                await january.ArchiveAsync().ConfigureAwait(true);
                Assert.Equal([(Approved, 2)], await InReportAsync(january.Doc, view, name).ConfigureAwait(true));

                await GiveBackPartlyAsync(january.Doc, returned).ConfigureAwait(true);
                Assert.Equal([(Approved, 2)], await InReportAsync(january.Doc, view, name).ConfigureAwait(true));
            }).ConfigureAwait(true);
    }
}
