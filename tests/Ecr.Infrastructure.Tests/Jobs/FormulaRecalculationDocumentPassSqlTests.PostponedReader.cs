// tests/Ecr.Infrastructure.Tests/Jobs/FormulaRecalculationDocumentPassSqlTests.PostponedReader.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-common-column-freshness: an edit of March, and April, which is calculated from it, is busy. April comes back as a job of its own that
/// carries no edited cell, only "a column of March has changed".
/// </summary>
public sealed partial class FormulaRecalculationDocumentPassSqlTests
{
    /// <summary>
    /// The numbers of the formulas of April and May change, or should have. Neither month has the edit in its own journal: whatever becomes of
    /// that job, the results of their methodologies are out of date.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "fx-common-column-freshness")]
    public async Task A_month_that_was_put_off_is_marked_when_its_job_has_run_and_when_it_fails(bool succeeds)
    {
        var world = await ArrangeAsync(Chain);
        await CalculatedAsync(world, 3, 4, 5);
        var april = await PostponedAprilAsync(world);
        Assert.Empty(await MarkedAsync(world));

        if (succeeds)
        {
            await using var db = world.Builder.CreateContext();
            await Job(db, world, Substitute.For<IBackgroundJobScheduler>(), Periods(world), marks: MarksOf(db, world))
                .ExecuteAsync(april, new CapturingJobProgress(), CancellationToken.None);
        }
        else
        {
            await FailAsync(world, april);
        }

        Assert.Equal([Period(4), Period(5)], await MarkedAsync(world));
    }

    /// <summary>
    /// The job of formulas of a full recalculation writes new numbers in April and, in the same pass, in May. The results of the methodologies of
    /// both months were calculated from the old ones, so both are out of date until a run has calculated them. The job alone, as long as it has
    /// written nothing, marks nothing.
    /// </summary>
    /// <remarks>
    /// The test said "not marked", so that the run would not find its own months out of date and work twice. That it calculates them once is in
    /// ScriptOwnerPeriodReadersRunSqlTests.A_month_that_reads_a_changed_one_is_marked_until_its_only_run.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "fx-common-column-freshness")]
    public async Task A_month_put_in_the_queue_by_a_full_recalculation_is_marked_when_its_formulas_have_changed()
    {
        var world = await ArrangeAsync(Chain);
        await CalculatedAsync(world, 3, 4, 5);
        var before = await OutputAsync(world, 4);
        await SetInputAsync(world, 4, 100m); // The job for April writes another number.
        var april = JsonSerializer.Serialize(new FormulaRecalculationRequest(
            0, Period(4), [new DirtyCell(0, world.Doc.ColumnDefIds[3], world.Doc.TableDefId, 3, PeriodKey: Period(4))], world.Doc.DocumentId));
        await FailAsync(world, april);
        Assert.Empty(await MarkedAsync(world));

        await using var db = world.Builder.CreateContext();
        await Job(db, world, Substitute.For<IBackgroundJobScheduler>(), Periods(world), marks: MarksOf(db, world))
            .ExecuteAsync(april, new CapturingJobProgress(), CancellationToken.None);

        Assert.NotEqual(before, await OutputAsync(world, 4));
        Assert.Equal([Period(4), Period(5)], await MarkedAsync(world));
    }

    /// <summary>Runs the job of the edit of March while the sheet of April is being submitted; the answer is the body of the job for April.</summary>
    private async Task<string> PostponedAprilAsync(World world)
    {
        await SetInputAsync(world, 3, 100m);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var periods = Periods(world);
        periods.FindPeriodStateAsync(world.Doc.DocumentId, Period(4), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<PeriodState?>(new ConcurrencyConflictException(
                "ECR-DOC-4091", "busy", new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-4091.sheetBeingSubmitted" })));
        await using var db = world.Builder.CreateContext();
        await Assert.ThrowsAsync<JobDeferredException>(() => Job(db, world, jobs, periods, marks: MarksOf(db, world)).ExecuteAsync(
            new FormulaRecalculationRequest(world.Instance(3).InstanceId, Period(3), [Seed(world, 3)], world.Doc.DocumentId),
            new CapturingJobProgress(), CancellationToken.None));
        return JsonSerializer.Serialize(Assert.Single(
                jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync))
            .GetArguments()[1]);
    }

    /// <summary>The last attempt of the job, in the queue in memory, fails.</summary>
    private static async Task FailAsync(World world, string payload)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => world.Builder.CreateContext());
        services.AddSingleton<IClock>(new TestClock(Now));
        services.AddScoped(p => MarksOf(p.GetRequiredService<EcrDbContext>(), world));
        services.AddScoped<FailedFormulaJobMarks>();
        services.AddScoped<IFormulaRecalculationJob, FailingFormulaJob>();
        await using var host = services.BuildServiceProvider();

        var detail = Substitute.For<IJobDetail>();
        detail.Key.Returns(new JobKey($"april-{Guid.NewGuid():N}"));
        detail.JobDataMap.Returns(new JobDataMap
        {
            { QuartzJobScheduler.JobCodeKey, typeof(IFormulaRecalculationJob).FullName! },
            { QuartzJobScheduler.PayloadKey, payload },
        });
        var trigger = Substitute.For<ITrigger>();
        trigger.JobDataMap.Returns(new JobDataMap
        {
            { QuartzJobScheduler.RetryAttemptKey, QuartzJobAdapter.MaxRetryAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        });
        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.Returns(detail);
        context.Trigger.Returns(trigger);
        context.Scheduler.Returns(Substitute.For<IScheduler>());
        await Assert.ThrowsAsync<JobExecutionException>(
            () => new QuartzJobAdapter(host, NullLogger<QuartzJobAdapter>.Instance).Execute(context));
    }

    private static ReaderMonthMarks MarksOf(EcrDbContext db, World world)
        => new(db, new TestClock(Now), scripts: new ScriptRuntimeStore(db), metadata: Metadata(world));

    /// <summary>
    /// The table has a methodology that may read anything, these months have current results, and the formulas of the version are in the
    /// database as they are in <see cref="Versions"/>.
    /// </summary>
    private static async Task CalculatedAsync(World world, params int[] months)
    {
        await using var db = world.Builder.CreateContext();
        var doc = world.Doc;
        var methodology = await ReaderMonthMarksTests.AddMethodologyAsync(db);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[2], methodology.MethodologyId, "OUT", "{}"));
        foreach (var month in months)
        {
            var run = new CalculationRun(doc.ProjectId, Period(month), triggeredByUserId: null, Now.AddDays(-1), doc.DocumentId);
            run.Complete("Succeeded", Now.AddDays(-1), profileJson: null, errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
        }

        await db.SaveChangesAsync();
        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
            .ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, TemplateVersionStatus.Draft));
        await AddAsync(doc.ColumnDefIds[2], (3, doc.ColumnDefIds[3], -1));
        await AddAsync(doc.ColumnDefIds[3], (0, doc.ColumnDefIds[2], null), (0, doc.ColumnDefIds[1], null));

        async Task AddAsync(int column, params (byte Kind, int Reads, short? Offset)[] reads)
        {
            var formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
            formula.AssignColumn(column);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            db.FormulaDependencies.AddRange(reads.Select((r, n) => FormulaDependency.ForFormula(
                formula.Id, r.Kind, doc.TableDefId, rowKey: null, r.Reads, filterJson: null, r.Offset, sortOrder: n)));
            await db.SaveChangesAsync();
        }
    }

    private static async Task<List<int>> MarkedAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        return await db.Database.SqlQuery<int>(
                $"SELECT DISTINCT PeriodKey AS Value FROM aud.RowChange WHERE DocumentId = {world.Doc.DocumentId} AND Origin = {CellChangeOrigins.ReadByOtherMonth}")
            .OrderBy(p => p).ToListAsync();
    }

    private sealed class FailingFormulaJob : IFormulaRecalculationJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => throw new TimeoutException("The job fails.");
    }
}
