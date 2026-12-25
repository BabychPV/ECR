using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// An attempt that was put off (the sheet was taken, a lock, a deadlock) leaves its row as failed beside the current run. The reader sees the
/// month as before: its state and its run are those of the current one.
/// </summary>
/// <remarks>Mutation proof: take the status out of the condition of <c>CalculatedAtAsync</c> - the moment of the failed row, red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class PutOffRunIsNotShownTests(SqlServerFixture sql)
{
    private const int Period = 209901;

    private static readonly DateTime Start = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Attempt_that_was_put_off_is_not_the_state_of_the_month()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        var current = new CalculationRun(document.ProjectId, Period, null, Start, document.DocumentId);
        current.Complete("Succeeded", Start, null, null);
        current.MakeCurrent();
        db.CalculationRuns.Add(current);
        await db.SaveChangesAsync();
        var putOff = new CalculationRun(document.ProjectId, Period, null, Start.AddHours(1), document.DocumentId);
        putOff.Complete("Failed", Start.AddHours(1), null, "put off");
        db.CalculationRuns.Add(putOff);
        await db.SaveChangesAsync();
        Assert.True(putOff.Id > current.Id);

        var at = await new DocumentCalcStatusStore(db).CalculatedAtAsync(document.DocumentId, document.ProjectId, [Period], CancellationToken.None);
        var shown = await new CalculationResultStore(db, new TestClock(Start.AddHours(2)))
            .ReadCurrentRunProfileAsync(document.DocumentId, Period, CancellationToken.None);

        Assert.Equal(Start, at);
        Assert.Equal((current.Id, Start), (shown?.RunId, shown?.FinishedAt));
    }
}
