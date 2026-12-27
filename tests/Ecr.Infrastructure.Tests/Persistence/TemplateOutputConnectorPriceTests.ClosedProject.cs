using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class TemplateOutputConnectorPriceTests
{
    /// <summary>
    /// A template version connects a new result column. The months of a project whose window is over are calculated by nobody, so they must not say that
    /// they are out of date: nobody there could take it away. When the window is extended, the month says it and is queued.
    /// </summary>
    /// <remarks>Mutation: without the filter the closed project is red; with the filter alone its opening is red.</remarks>
    /// <param name="over">The window of the project is over when the version is published.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G08")]
    public async Task Months_of_a_finished_project_say_that_they_are_out_of_date_only_when_it_opens_again(bool over)
    {
        var stand = await ArrangeAsync(columns: 1, documents: 1, methodologies: 1);
        await CalculateAsync(stand);
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE doc.Project SET Status = {(byte)ProjectStatus.Active}, WindowOffsetDays = 0 WHERE Id = {stand.Document.ProjectId};
                UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {stand.Document.ProjectId};
                """);
        }

        await PublishAsync(stand, over ? Now.AddYears(5) : Now);

        Assert.Equal(over ? 0 : 1, await MarksAsync(stand));

        if (over)
        {
            Assert.Equal(1, await ExtendAsync(stand, Now.AddYears(5).AddHours(1)));
            Assert.Equal(1, await MarksAsync(stand));
        }
    }

    /// <summary>What the publication does in its transaction, with the real rule of the months that may be calculated.</summary>
    private async Task PublishAsync(Stand stand, DateTime at)
    {
        await using var db = sql.CreateContext();
        var clock = new TestClock(at);
        await using var services = new ServiceCollection()
            .AddSingleton<ITemplateConnectionStore>(new TemplateConnectionStore(db))
            .AddSingleton<ICalculationBindingStore>(new CalculationBindingStore(db))
            .AddSingleton<IMethodologyStore>(new MethodologyStore(db))
            .AddSingleton(MonthColumnCodes.Default)
            .AddSingleton<IClock>(clock)
            .AddSingleton(Substitute.For<IRecalcOutbox>())
            .AddSingleton<IBindingMonthStore>(new BindingMonthStore(db, clock))
            .AddSingleton<ICalculationTrigger>(Trigger(db, clock))
            .BuildServiceProvider();
        var connector = ActivatorUtilities.CreateInstance<TemplateOutputConnector>(services);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var plan = await connector.PlanAsync(stand.Document.TemplateVersionId, CancellationToken.None);
        Assert.Single(plan.Connected);
        connector.Add(plan);
        await new AuditWriter(db).WritePublicationEventAsync(
            new PublicationEventRecord(clock.UtcNow, "TemplateVersion", stand.Document.TemplateVersionId, plan.ToJournal(), "test", 1), CancellationToken.None);
        await db.SaveChangesAsync();
        await connector.QueueAsync(plan, CancellationToken.None);
        await transaction.CommitAsync();
    }

    /// <summary>The window of the project is extended by ten years. Returns how many months that stored for the queue.</summary>
    private async Task<int> ExtendAsync(Stand stand, DateTime at)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET WindowOffsetDays = {10 * 365} WHERE Id = {stand.Document.ProjectId}");
        var clock = new TestClock(at);
        var outbox = Substitute.For<IRecalcOutbox>();
        RecalcIntent? stored = null;
        _ = outbox.AddAsync(Arg.Do<RecalcIntent>(intent => stored = intent), Arg.Any<CancellationToken>()).Returns(new RecalcIntentRef(1));
        var service = new UnlockedMonthRecalculation(db, Trigger(db, clock), Substitute.For<IBackgroundJobScheduler>(), outbox, clock);
        await using var transaction = await db.Database.BeginTransactionAsync();
        _ = await service.MarkAsync(new UnlockedMonths(stand.Document.ProjectId), CancellationToken.None);
        await transaction.CommitAsync();
        return stored is null
            ? 0
            : RecalcIntents.Read<RecalcIntents.DocumentPeriodsPayload>(stored.PayloadJson).Documents.Sum(d => d.PeriodKeys.Count);
    }

    private static CalculationTrigger Trigger(EcrDbContext db, IClock clock)
        => new(
            Substitute.For<IBackgroundJobScheduler>(), new PeriodStore(db, clock), new WorkflowStore(db), new DocumentStore(db),
            new DocumentSheetCopyStore(db));
}
