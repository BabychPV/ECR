using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F425: a sheet that is a draft again takes the newest values by itself, also in a closed month that is open for its document only.</summary>
public sealed partial class SourceRefreshTests
{
    /// <summary>Nobody presses the button: the return asks. Submit waits for the values, and the other document of the month stays as it was.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Card", "F425")]
    public async Task A_returned_sheet_takes_the_newest_values_by_itself(bool monthsInColumns, bool monthOpenForAll)
    {
        var w = await WorldAsync(monthsInColumns);
        var other = await AnotherDocumentAsync(w);
        await using var db = Context();
        if (monthOpenForAll)
        {
            // A submitted sheet of an open month takes values too; an approved one never does.
            await db.ApprovalStates.Where(x => x.DocumentId == other.Doc.DocumentId)
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.Status, DocumentStatus.Approved));
        }
        else
        {
            await OpenForDocumentOnlyAsync(db, w);
        }

        var source = new Source { Value = 7m };
        source.Hold();
        using var app = Host(source);
        using var approver = await SignInAsync(app, w.Approver);

        await RejectAsync(approver, w);
        await UntilAsync(async () => (await StateAsync(approver, w)) is { } s && s.GetProperty("state").GetString() == "Reading");
        using (var refused = await SubmitAsync(approver, w))
        {
            Assert.Contains("err.ECR-SUB-4221.sourceRefreshPending", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        source.Release();
        await EndedAsync(db, w);

        Assert.Null(await StateAsync(approver, w));
        Assert.Equal(7m, await NumberAsync(db, w));
        Assert.Equal(5m, await NumberAsync(db, other));
    }

    /// <summary>The month is closed for all but one document: its button works, that of the other document explains.</summary>
    [Fact]
    [Trait("Card", "F425")]
    public async Task The_button_works_in_a_month_open_for_the_document_only()
    {
        var w = await WorldAsync(monthsInColumns: false);
        var other = await AnotherDocumentAsync(w);
        await using var db = Context();
        await OpenForDocumentOnlyAsync(db, w);
        using var app = Host(new Source { Value = 7m });
        using var approver = await SignInAsync(app, w.Approver);

        await PostAsync(approver, w, HttpStatusCode.Accepted);
        var refused = await PostAsync(approver, other, HttpStatusCode.Conflict);
        await EndedAsync(db, w);

        Assert.Contains("sourceRefreshPeriodNotOpen", refused.GetRawText(), StringComparison.Ordinal);
        Assert.Equal((7m, 5m), (await NumberAsync(db, w), await NumberAsync(db, other)));
    }

    private static async Task OpenForDocumentOnlyAsync(EcrDbContext db, World w)
    {
        await db.Periods.Where(p => p.ProjectId == w.Doc.ProjectId).ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PeriodState.Closed));
        var user = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
            w.Doc.DocumentId, PeriodKeyValue, DateTime.UtcNow.AddDays(1), "A number has to be corrected", user, DateTime.UtcNow.AddMinutes(-1)));
        await db.SaveChangesAsync();
    }

    private static async Task RejectAsync(HttpClient client, World w)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri(FormattableString.Invariant($"/api/v1/documents/{w.Doc.DocumentId}/approve"), UriKind.Relative),
            new { sheetDefId = w.Doc.SheetDefId, periodKey = PeriodKeyValue, approved = false, reason = "A number has to be corrected" });
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient client, World w)
        => client.PostAsJsonAsync(
            new Uri(FormattableString.Invariant($"/api/v1/documents/{w.Doc.DocumentId}/submit"), UriKind.Relative),
            new { sheetDefId = w.Doc.SheetDefId, periodKey = PeriodKeyValue });
}
