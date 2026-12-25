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
    /// A job for April that a recalculation has put in the queue changes the numbers April and May were calculated from. The test once said that
    /// nothing is marked, because the run would find its own months out of date. It does not: a run that starts after the job takes the mark
    /// away, and a month whose run came before the job was calculated from the old number, so its mark is true. The job alone starts no run.
    /// </summary>
    [Theory]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    [InlineData(true)] // The run of May comes after the job.
    [InlineData(false)] // It came before the job: May stays out of date until its next run, and only until then.
    public async Task A_job_of_a_full_recalculation_marks_the_months_until_their_next_run(bool mayRunsAfter)
    {
        var world = await ArrangeAsync(Chain);
        await CalculatedAsync(world, 3, 4, 5);
        var before = await OutputAsync(world, 4);
        await SetInputAsync(world, 4, 100m); // The job for April writes another number.
        var april = JsonSerializer.Serialize(new FormulaRecalculationRequest(
            0, Period(4), [new DirtyCell(0, world.Doc.ColumnDefIds[3], world.Doc.TableDefId, 3, PeriodKey: Period(4))], world.Doc.DocumentId));
        if (!mayRunsAfter)
        {
            await RunAgainAsync(world, Now.AddMinutes(-1), 5);
        }

        await RunAprilAsync();
        Assert.NotEqual(before, await OutputAsync(world, 4));
        Assert.Equal([Period(4), Period(5)], await OutOfDateAsync(world));

        await RunAgainAsync(world, Now.AddMinutes(1), 4);
        Assert.Equal([Period(5)], await OutOfDateAsync(world));
        await RunAgainAsync(world, Now.AddMinutes(1), 5);
        Assert.Empty(await OutOfDateAsync(world));

        // The same job once more finds the numbers as they are: no mark comes back, so nothing goes round in a circle.
        await RunAprilAsync();
        Assert.Empty(await OutOfDateAsync(world));

        async Task RunAprilAsync()
        {
            await using var db = world.Builder.CreateContext();
            await Job(db, world, Substitute.For<IBackgroundJobScheduler>(), Periods(world), marks: MarksOf(db, world))
                .ExecuteAsync(april, new CapturingJobProgress(), CancellationToken.None);
        }
    }

    /// <summary>
    /// The job for April that a recalculation has put in the queue fails for good, and April keeps the number of before. No journal of a month
    /// says so: April and May, which is calculated from it, are out of date until their next run, as after the lost job of an edit.
    /// </summary>
    /// <param name="approved">
    /// The sheet is approved in April: it keeps its number and says that the formulas were not worked out. The next run of the month takes that
    /// away too: one of its open sheets, or the run that every sheet returned to work gets.
    /// </param>
    [Theory]
    [Trait("Requirement", "fx-missed-month-looks-current")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_job_of_a_full_recalculation_leaves_its_months_out_of_date(bool approved)
    {
        var world = await ArrangeAsync(Chain);
        await CalculatedAsync(world, 3, 4, 5);
        if (approved)
        {
            await ApproveAsync(world, 4);
        }

        var before = await OutputAsync(world, 4);
        Assert.Empty(await OutOfDateAsync(world));

        await FailAsync(world, JsonSerializer.Serialize(new FormulaRecalculationRequest(
            0, Period(4), [new DirtyCell(0, world.Doc.ColumnDefIds[3], world.Doc.TableDefId, 3, PeriodKey: Period(4))], world.Doc.DocumentId)));

        Assert.Equal(before, await OutputAsync(world, 4));
        Assert.Equal([Period(4), Period(5)], await OutOfDateAsync(world));
        await RunAgainAsync(world, Now.AddMinutes(1), 4);
        Assert.Equal([Period(5)], await OutOfDateAsync(world));
        await RunAgainAsync(world, Now.AddMinutes(1), 5);
        Assert.Empty(await OutOfDateAsync(world));
    }

    private static async Task ApproveAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
             VALUES ({world.Doc.DocumentId}, {world.Doc.SheetDefId}, {Period(month)}, {(byte)DocumentStatus.Approved}, {Now.AddHours(-1)})
             """);
    }

    /// <summary>A later run of the month becomes the current one.</summary>
    private static async Task RunAgainAsync(World world, DateTime startedAt, int month)
    {
        await using var db = world.Builder.CreateContext();
        var period = Period(month);
        var last = await db.CalculationRuns.SingleAsync(
            r => r.DocumentId == world.Doc.DocumentId && r.PeriodKey == period && r.Status == CalculationRun.CurrentStatus);
        last.Supersede();
        await db.SaveChangesAsync();
        var run = new CalculationRun(world.Doc.ProjectId, period, triggeredByUserId: null, startedAt, world.Doc.DocumentId);
        run.Complete("Succeeded", startedAt, profileJson: null, errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
    }

    /// <summary>The months with a mark that is younger than the start of their current run: only such a mark counts.</summary>
    private static async Task<List<int>> OutOfDateAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        return await db.Database.SqlQuery<int>(
                $"""
                 SELECT DISTINCT rc.PeriodKey AS Value
                   FROM aud.RowChange AS rc
                   JOIN calc.CalculationRun AS r
                     ON r.DocumentId = rc.DocumentId AND r.PeriodKey = rc.PeriodKey AND r.Status = {CalculationRun.CurrentStatus}
                  WHERE rc.DocumentId = {world.Doc.DocumentId} AND rc.ChangedAt > r.StartedAt
                    AND rc.Origin IN ({CellChangeOrigins.ReadByOtherMonth}, {CellChangeOrigins.FormulasNotWorkedOut})
                 """)
            .OrderBy(p => p).ToListAsync();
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
