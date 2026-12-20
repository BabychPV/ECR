// tests/Ecr.Infrastructure.Tests/Jobs/ProjectRunDeletedDocumentTests.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// integ-data-integrity-invariants G2 (human 20.12: calculated numbers are either correct or absent): a PROJECT run that keeps
/// writing results for a document deleted meanwhile must not leave them as current numbers of a document that no longer exists.
/// </summary>
/// <remarks>
/// Mutation proof (run locally, not committed): drop the G2 delete in <c>CalculationResultStore.SwitchCurrentRunAsync</c> -
/// the count below is 2 instead of 0.
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectRunDeletedDocumentTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = DateTime.UtcNow;

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Deleting_a_document_while_a_project_run_calculates_it_leaves_no_orphan_numbers()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(documentId: null, world.Period, Now.AddHours(-2));
        await world.ResultAsync(run, world.RowKeys[0]);

        await using (var db = sql.CreateContext())
        {
            await new DocumentDeletionStore(db).DeleteAsync(world.Doc.DocumentId, CancellationToken.None);
        }

        // The run keeps writing the batch it already calculated for the deleted document, then switches.
        await world.ResultAsync(run, world.RowKeys[1]);
        await world.ResultAsync(run, world.RowKeys[2]);
        Assert.Null(await world.CompleteAsync(run, Now.AddHours(-1)));

        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(run));
        Assert.Equal(0, await world.CountAsync($"SELECT COUNT(*) FROM calc.CalculationResult WHERE PeriodKey = {world.Period} AND DocumentId = {world.Doc.DocumentId};"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.11")]
    public async Task Project_run_keeps_the_numbers_of_documents_that_still_exist()
    {
        var world = await DataIntegrityWorld.ArrangeAsync(sql);
        var run = await world.RunAsync(documentId: null, world.Period, Now.AddHours(-2));
        await world.FullResultsAsync(run);
        Assert.Null(await world.CompleteAsync(run, Now.AddHours(-1)));

        Assert.Equal(CalculationRun.CurrentStatus, await world.StatusAsync(run));
        Assert.Equal(world.RowKeys.Count, await world.CountAsync($"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {run};"));
    }
}
