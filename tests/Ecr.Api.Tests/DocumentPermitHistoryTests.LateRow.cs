// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.LateRow.cs
using System.Net;
using System.Text.Json;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>R4: a row added after the approval of the month is neither in the permit history of the month nor in its permit findings.</summary>
/// <remarks>
/// MUTATIONS: do not call <c>LateRows.LeaveOutAsync</c> in <c>GetPermitHistoryHandler</c> - the row is in the history; in
/// <c>PermitCoverageIssues</c> - the finding stays. Each of them has two places: a row with a permit of its own, a row of the header's.
/// </remarks>
public sealed partial class DocumentPermitHistoryTests
{
    [Theory]
    [InlineData(true)] // the permit is in a column of the row
    [InlineData(false)] // the row relies on the permit of the header
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task A_row_added_after_the_approval_is_in_neither_the_permit_history_nor_the_findings_of_the_month(bool ofRow)
    {
        var s = await ArrangeAsync(rowBase: ofRow ? "year" : null).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = "true" } };
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        using (var added = ofRow
            ? await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)
            : await AddHeaderAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true))
        {
            Assert.True(added.StatusCode == HttpStatusCode.OK, $"{await added.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        // The approval does not say which rows it knew: the row belongs to the month.
        await ApproveAsync(s, 202601).ConfigureAwait(true);
        Assert.Equal([s.RowKey], await RowsOfHistoryAsync(client, s).ConfigureAwait(true));
        Assert.Contains(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Rule == "PERMIT-SPLIT");

        long? mark = s.RowId - 1;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            Assert.Equal(1, await db.ApprovalStates.Where(a => a.DocumentId == s.DocumentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.ApprovedRowMark, mark)).ConfigureAwait(true));
        }

        Assert.Empty(await RowsOfHistoryAsync(client, s).ConfigureAwait(true));
        Assert.DoesNotContain(await FindingsAsync(client, s).ConfigureAwait(true), f => f.Rule == "PERMIT-SPLIT");
    }

    private static async Task<List<string?>> RowsOfHistoryAsync(HttpClient client, Scenario s)
    {
        using var rows = JsonDocument.Parse(await RowsOfAsync(client, s, 202601).ConfigureAwait(false));
        return [.. rows.RootElement.EnumerateArray().Select(r => r.GetProperty("rowKey").GetString())];
    }
}
