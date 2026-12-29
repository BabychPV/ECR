using Ecr.Application;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-recalc-self-heal: the four real intent handlers (A1–A4) with the queue in the database
/// (<c>Jobs:Queue:Mode = Database</c>), the product composition and SQL Server — exactly one job after a failed enqueue,
/// nothing for a deleted or archived target, and what a cycle costs.
/// </summary>
/// <remarks>No hosted services run here: a cycle is an explicit call, the clock is the test's.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "integ-recalc-self-heal")]
public sealed partial class RecalcOutboxRealHandlersTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private const int PeriodKeyValue = 202601;
    private const int Gone = 2_000_000_000;
    private static readonly DateTime Now = new(2026, 2, 10, 9, 0, 0, DateTimeKind.Utc);

    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    /// <summary>The change sites of design group A.</summary>
    public static TheoryData<string> Sites => ["A1", "A1 rows", "A2", "A3", "A4"];

    public Task InitializeAsync() => ClearAsync();

    public Task DisposeAsync() => ClearAsync();

    /// <summary>
    /// The change commits with its intent; the first enqueue writes the job and then throws — the rollback leaves neither the
    /// job nor the «dispatched» mark; the cycle enqueues exactly one job and marks the intent; one more cycle adds nothing.
    /// </summary>
    /// <remarks>
    /// A3 is one document and year of a publish; the publish itself enqueues nothing: <see cref="Publish_writes_one_intent_per_document_and_year_once"/>.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Sites))]
    [Trait("AC", "AC-1")]
    [Trait("AC", "AC-D")]
    public async Task Failed_first_enqueue_gives_exactly_one_job(string site)
    {
        var target = await ArrangeAsync(site);
        var clock = new TestClock(Now);
        var plan = new FailFirstEnqueue.Plan(target.JobType, afterInsert: true);
        await using var app = Provider(clock, plan);

        var intent = await CommitAsync(app, target);
        await using (var scope = app.CreateAsyncScope())
        {
            var fast = await scope.ServiceProvider.GetRequiredService<IRecalcOutbox>().DispatchNowAsync(intent, CancellationToken.None);
            Assert.False(fast?.Done);
        }

        Assert.Equal(1, plan.Failures);
        Assert.Empty(await JobsAsync(target));
        Assert.Equal(1, await IntentsAsync("DispatchedAt IS NULL AND ClaimedUntil IS NULL AND Attempts = 1 AND LastError IS NOT NULL"));

        clock.Advance(RecalcOutbox.FastPathGrace);
        Assert.Equal(1, await CycleAsync(app));
        Assert.Single(await JobsAsync(target));
        Assert.Equal(1, await IntentsAsync("DispatchedAt IS NOT NULL AND LastError IS NULL AND Attempts = 2"));

        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await CycleAsync(app));
        Assert.Single(await JobsAsync(target));
    }

    /// <summary>The project is archived before the dispatch: no job, the intent is closed, not retried.</summary>
    [Theory]
    [MemberData(nameof(Sites))]
    public async Task Archived_project_closes_the_intent(string site)
    {
        var target = await ArrangeAsync(site);
        var clock = new TestClock(Now);
        await using var app = Provider(clock);
        await CommitAsync(app, target);
        await ExecuteAsync($"UPDATE doc.Project SET Status = 4 WHERE Id = {target.ProjectId}");

        clock.Advance(RecalcOutbox.FastPathGrace);
        Assert.Equal(1, await CycleAsync(app));
        Assert.Empty(await JobsAsync(target));
        Assert.Equal(1, await IntentsAsync("DispatchedAt IS NOT NULL"));
        Assert.Equal(1, await IntentsAsync("LastError LIKE 'Project % is archived'"));
    }

    /// <summary>The target is deleted before the dispatch: no job (A4: not for every project either), closed with the reason.</summary>
    [Theory]
    [MemberData(nameof(Sites))]
    public async Task Deleted_target_closes_the_intent(string site)
    {
        var live = await ArrangeAsync(site);
        var target = live with
        {
            Intent = site switch
            {
                "A1" => RecalcIntents.ForMigration(Gone, 1, Now),
                "A1 rows" => RecalcIntents.ForDocumentPeriods(Gone, [new(Gone, live.Document.PeriodKey)])!,
                "A2" => RecalcIntents.ForOpenedPeriods(Gone, [PeriodKeyValue]),
                "A3" => RecalcIntents.ForMethodologyDocument(new(Gone, 2026, [PeriodKeyValue])),
                _ => RecalcIntents.ForSourceApproval(Gone, live.Document.SheetDefId, PeriodKeyValue, SourceApprovalChange.Approved, 7, null, Now),
            },
        };
        var clock = new TestClock(Now);
        await using var app = Provider(clock);
        await CommitAsync(app, target);

        clock.Advance(RecalcOutbox.FastPathGrace);
        Assert.Equal(1, await CycleAsync(app));
        await using var db = _builder.CreateContext();
        Assert.Empty(await db.JobProgresses.AsNoTracking().Where(j => j.Lane != null).Select(j => j.TargetKey).ToListAsync());
        Assert.Equal(1, await IntentsAsync("DispatchedAt IS NOT NULL AND LastError LIKE '% no longer exists'"));
    }

    /// <summary>The month was moved to the archive (the project is still active): closed as well.</summary>
    [Theory]
    [InlineData("A1 rows")]
    [InlineData("A2")]
    [InlineData("A3")]
    [InlineData("A4")]
    public async Task Archived_period_closes_the_intent(string site)
    {
        var target = await ArrangeAsync(site);
        await using var db = _builder.CreateContext();
        var run = new ArchiveRun(target.ProjectId, ArchiveRun.ToArchive, 202601, 202612, null, Now);
        run.Complete("Completed", Now, null);
        db.ArchiveRuns.Add(run);
        await db.SaveChangesAsync();
        try
        {
            var clock = new TestClock(Now);
            await using var app = Provider(clock);
            await CommitAsync(app, target);
            clock.Advance(RecalcOutbox.FastPathGrace);
            Assert.Equal(1, await CycleAsync(app));
            Assert.Empty(await JobsAsync(target));
            Assert.Equal(1, await IntentsAsync("DispatchedAt IS NOT NULL AND LastError LIKE 'Periods % are archived'"));
        }
        finally
        {
            // The year is everybody's here: while it is archived, no project of it can be created.
            await db.ArchiveRuns.Where(r => r.Id == run.Id).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// The publish itself enqueues no job: it writes one intent per document and year, and publishing the same again while they wait adds
    /// nothing. The next cycle enqueues one job for each document. A version that is gone closes the intent.
    /// </summary>
    [Fact]
    public async Task Publish_writes_one_intent_per_document_and_year_once()
    {
        var target = await ArrangeAsync("A3 publish", documents: 3);
        var clock = new TestClock(Now);
        await using var app = Provider(clock);
        foreach (var _ in Enumerable.Range(0, 2))
        {
            var intent = await CommitAsync(app, target);
            await using var scope = app.CreateAsyncScope();
            var outcome = await scope.ServiceProvider.GetRequiredService<IRecalcOutbox>().DispatchNowAsync(intent, CancellationToken.None);
            Assert.Equal(new PublishRecalculationOutcome(3, 3, 0, Failed: false), outcome?.Detail);
        }

        Assert.Equal(3, await IntentsAsync("Kind = 'MethodologyDocument' AND DispatchedAt IS NULL"));
        await using var db = _builder.CreateContext();
        Assert.Equal(0, await db.JobProgresses.CountAsync(j => j.Lane != null));

        Assert.Equal(3, await CycleAsync(app));
        Assert.Equal(3, await db.JobProgresses.CountAsync(j => j.Lane != null));

        await CommitAsync(app, target with { Intent = RecalcIntents.ForMethodologyPublish(Gone, Gone) });
        clock.Advance(RecalcOutbox.FastPathGrace);
        Assert.Equal(1, await CycleAsync(app));
        Assert.Equal(1, await IntentsAsync("DispatchedAt IS NOT NULL AND LastError LIKE 'Methodology version % no longer exists'"));
    }

    /// <summary>The archive is still running and may fail: the intent waits; back to active — the job is enqueued.</summary>
    [Fact]
    public async Task Archiving_project_keeps_the_intent_until_the_result()
    {
        var target = await ArrangeAsync("A1");
        await ExecuteAsync($"UPDATE doc.Project SET IsArchiving = 1 WHERE Id = {target.ProjectId}");
        var clock = new TestClock(Now);
        await using var app = Provider(clock);
        await CommitAsync(app, target);
        clock.Advance(RecalcOutbox.FastPathGrace);
        Assert.Equal(0, await CycleAsync(app));
        Assert.Equal(1, await IntentsAsync("DispatchedAt IS NULL AND LastError LIKE '%is being archived%'"));

        await ExecuteAsync($"UPDATE doc.Project SET IsArchiving = 0 WHERE Id = {target.ProjectId}");
        clock.Advance(RecalcOutbox.FastPathGrace);
        Assert.Equal(1, await CycleAsync(app));
        Assert.Single(await JobsAsync(target));
    }

    private sealed record Target(TestDocument Document, RecalcIntent Intent, Type JobType, string TargetPrefix)
    {
        public int ProjectId => Document.ProjectId;
    }

    /// <summary>A target the handler of the site really enqueues a job for.</summary>
    private async Task<Target> ArrangeAsync(string site, int documents = 1)
    {
        var doc = await BuildOpenAsync(site == "A4" ? 1 : 0);
        switch (site)
        {
            case "A1":
                return new(doc, RecalcIntents.ForMigration(doc.ProjectId, 1, Now), typeof(IRecalculationJob),
                    $"{nameof(IRecalculationJob)}~{MigrationRecalculation.TargetOf(doc.ProjectId)}");

            case "A1 rows":
                return new(doc, RecalcIntents.ForDocumentPeriods(doc.ProjectId, [new(doc.DocumentId, doc.PeriodKey)])!,
                    typeof(IProjectMonthsRecalculationJob),
                    DbBackgroundJobScheduler.TargetKeyOf<IProjectMonthsRecalculationJob>(ProjectMonthsRecalculationTarget.PrefixOf(doc.ProjectId)));

            case "A2":
                return new(doc, RecalcIntents.ForOpenedPeriods(doc.ProjectId, [PeriodKeyValue]), typeof(IRecalculationJob),
                    $"{nameof(IRecalculationJob)}~{CalculationTrigger.AutoTargetOf(doc.DocumentId, doc.PeriodKey)}");

            case "A3":
                return new(doc, RecalcIntents.ForMethodologyDocument(new(doc.DocumentId, 2026, [PeriodKeyValue])), typeof(IRecalculationJob),
                    $"{nameof(IRecalculationJob)}~{CalculationTrigger.SourceCascadeTargetOf(doc.DocumentId, 2026)}");

            case "A3 publish":
            {
                await using var db = _builder.CreateContext();
                var methodology = new Methodology(
                    EcrCode.Create($"SH_{Guid.NewGuid():N}"[..12]),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Self-heal" }));
                db.Methodologies.Add(methodology);
                await db.SaveChangesAsync();
                var version = new MethodologyVersion(methodology.Id, "V1", CalculationLevel.Configuration, 1, Now);
                version.Publish(1, "synthetic", new DateOnly(2026, 1, 1), testsPassed: true, Now);
                db.MethodologyVersions.Add(version);
                foreach (var bound in Enumerable.Range(0, documents))
                {
                    var next = bound == 0 ? doc : await BuildOpenAsync(0);
                    db.CalculationBindings.Add(new CalculationBinding(next.TableDefId, next.ColumnDefIds[1], methodology.Id, "Y", "{}"));
                    var run = new CalculationRun(next.ProjectId, PeriodKeyValue, null, Now, next.DocumentId);
                    run.Complete("Succeeded", Now.AddSeconds(5), null, null);
                    db.CalculationRuns.Add(run);
                }

                await db.SaveChangesAsync();
                return new(doc, RecalcIntents.ForMethodologyPublish(methodology.Id, version.Id), typeof(IRecalculationJob),
                    $"{nameof(IRecalculationJob)}~{CalculationTrigger.SourceCascadeTargetOf(doc.DocumentId, 2026)}");
            }

            default:
                await ExecuteAsync(
                    $"""
                    UPDATE cfg.Template SET SingleDocumentPerProject = 1, SourceState = {(int)DocumentSourceState.ApprovedOnly},
                           SourceRecalculateDependents = 1 WHERE Id = {doc.TemplateId}
                    """);
                return new(
                    doc,
                    RecalcIntents.ForSourceApproval(
                        doc.DocumentId, doc.SheetDefId, PeriodKeyValue, SourceApprovalChange.Approved, 7, null, Now),
                    typeof(IRegistryImpactRecalculationJob), $"{nameof(IRegistryImpactRecalculationJob)}~src-t{doc.TemplateId}-");
        }
    }

    private async Task<TestDocument> BuildOpenAsync(int monthColumns)
    {
        var doc = await _builder.BuildAsync(PeriodKeyValue, columnCount: 2, rowCount: 1, monthColumns: monthColumns);
        await _builder.OpenPeriodAsync(doc);
        await using var db = _builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        await db.SaveChangesAsync();
        return doc;
    }

    /// <summary>Copies of the document in its project, each with an instance of its table in the month.</summary>
    private Task CopyDocumentAsync(TestDocument doc, int count)
        => ExecuteAsync(
            $"""
            DECLARE @new TABLE (Id bigint);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new
            SELECT d.ProjectId, CONCAT(d.BusinessKey, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document d CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects) n
             WHERE d.Id = {doc.DocumentId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {PeriodKeyValue}, NEXT VALUE FOR doc.TableInstanceSeq, Id, {doc.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME() FROM @new;
            """);

    /// <summary>A change and its intent in one transaction, as the change sites write them.</summary>
    private static async Task<RecalcIntentRef> CommitAsync(ServiceProvider app, Target target, string keySuffix = "")
    {
        await using var scope = app.CreateAsyncScope();
        var services = scope.ServiceProvider;
        RecalcIntentRef intent = default;
        await services.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
            async ct =>
            {
                await services.GetRequiredService<EcrDbContext>().Database
                    .ExecuteSqlAsync($"UPDATE doc.Document SET ModifiedAt = {Now} WHERE Id = {target.Document.DocumentId}", ct);
                intent = await services.GetRequiredService<IRecalcOutbox>()
                    .AddAsync(target.Intent with { DedupKey = target.Intent.DedupKey + keySuffix }, ct);
            },
            CancellationToken.None);
        return intent;
    }

    private static async Task<int> CycleAsync(ServiceProvider app)
    {
        await using var scope = app.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RecalcOutbox>().DispatchOnceAsync(CancellationToken.None);
    }

    private async Task<List<string>> JobsAsync(Target target)
    {
        await using var db = _builder.CreateContext();
        return await db.JobProgresses.AsNoTracking()
            .Where(j => j.Lane != null && j.TargetKey!.StartsWith(target.TargetPrefix))
            .Select(j => j.TargetKey!)
            .ToListAsync();
    }

    /// <param name="where">Fixed predicate text of the test itself (no input).</param>
    private async Task<int> IntentsAsync(string where)
    {
        await using var db = _builder.CreateContext();
        var text = "SELECT COUNT(*) AS Value FROM itg.RecalcOutbox WHERE " + where;
        return await db.Database.SqlQueryRaw<int>(text).SingleAsync();
    }

    private async Task ExecuteAsync(FormattableString statement)
    {
        await using var db = _builder.CreateContext();
        await db.Database.ExecuteSqlAsync(statement);
    }

    private async Task ClearAsync()
    {
        await ExecuteAsync($"DELETE FROM itg.RecalcOutbox");
        await ExecuteAsync($"DELETE FROM itg.JobProgress WHERE Lane IS NOT NULL");
    }

    private ServiceProvider Provider(TestClock clock, FailFirstEnqueue.Plan? plan = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Ecr"] = sql.ConnectionString,
                [DbBackgroundJobScheduler.ModeKey] = nameof(JobQueueMode.Database),
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton(Substitute.For<ICurrentUser>());
        services.AddSingleton<IClock>(clock);

        // Quartz (schedules only in this mode) keeps the log provider of an earlier host of the process in a static field.
        services.AddScoped(sp => new QuartzJobScheduler(
            null, new JobProgressStore(sp.GetRequiredService<EcrDbContext>()), sp.GetRequiredService<IClock>()));
        if (plan is not null)
        {
            var product = services.Last(d => d.ServiceType == typeof(IBackgroundJobScheduler));
            services.AddScoped(sp => FailFirstEnqueue.Wrap(
                (IBackgroundJobScheduler)(product.ImplementationFactory?.Invoke(sp)
                                          ?? ActivatorUtilities.CreateInstance(sp, product.ImplementationType!)),
                plan));
        }

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }
}
