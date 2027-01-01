using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F425: a closed month that is open for one document takes the numbers of the source, and only that document does.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <param name="exception">What the closed month has for the document.</param>
    [Theory]
    [InlineData(ForDocument.Open)]
    [InlineData(ForDocument.Ended)]
    [InlineData(ForDocument.TakenBack)]
    [InlineData(ForDocument.OfAnotherDocument)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F425")]
    public async Task A_sheet_returned_in_a_month_open_for_its_document_gets_the_refused_window(ForDocument exception)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await using var other = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ApproveJanuaryAsync(stand);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        Assert.Equal(ErrorCodes.AccessDenied, Assert.Single(await ValuesAsync(stand)).ErrorCode);

        await SetJanuaryAsync(stand, PeriodState.Closed);
        await OpenForAsync(exception == ForDocument.OfAnotherDocument ? other.DocumentId : stand.DocumentId, exception);
        await using (var db = sql.CreateContext())
        {
            await db.ApprovalStates.Where(a => a.DocumentId == stand.DocumentId).ExecuteDeleteAsync();
        }

        Assert.Equal(exception == ForDocument.Open ? [stand.InstanceId] : [], await ReturnedAsync(stand));
        var source = new FakeWindowSource(Result(5m));
        await RunAsync(stand, source);

        Assert.Equal(exception == ForDocument.Open ? 5m : null, await NumberAsync(stand));
        Assert.Equal(exception == ForDocument.Open ? 1 : 0, source.Requests.Count);
    }

    public enum ForDocument
    {
        Open,
        Ended,
        TakenBack,
        OfAnotherDocument,
    }

    private async Task OpenForAsync(long documentId, ForDocument exception)
    {
        await using var db = sql.CreateContext();
        var user = await db.Users.Select(u => u.Id).FirstAsync();
        var now = DateTime.SpecifyKind(Now, DateTimeKind.Utc);
        var opened = DocumentPeriodReopen.Open(documentId, 202601, now.AddYears(100), "A number has to be corrected", user, now.AddDays(-2));
        db.DocumentPeriodReopens.Add(opened);
        await db.SaveChangesAsync();
        if (exception == ForDocument.Ended)
        {
            await db.DocumentPeriodReopens.Where(x => x.Id == opened.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.OpenUntil, now.AddDays(-1)));
        }

        if (exception == ForDocument.TakenBack)
        {
            await db.DocumentPeriodReopens.Where(x => x.Id == opened.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ClosedAt, now.AddDays(-1)).SetProperty(x => x.CloseReason, DocumentPeriodReopen.ClosedManually));
        }
    }
}
