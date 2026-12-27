// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearNumberSubmission.cs
using System.Net;
using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The number of the year is October x 2 and is kept in January. The job of the edit of October left it old, or finds it right at the moment
/// when a submission of January writes another one: in both cases nobody would ask for it again.
/// </summary>
public sealed partial class MonthMirrorYearNumberTests
{
    /// <summary>January is approved, October goes from 4 to 5, and its job ends without a result. October is submitted: the number follows.</summary>
    /// <param name="lost">Nothing of the job is left; otherwise it failed for good.</param>
    /// <remarks>
    /// When nothing says that the number is old, the submission itself asks for it. A job that failed for good left its mark: another one of the
    /// same kind may fail too, after the submission. So the person is told where to calculate, sees whether that works, and submits then.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F22-4a")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_submission_of_october_renews_the_number_of_the_year_its_lost_job_left_old(bool lost)
    {
        JobEnding? ending = null;
        await OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                if (!lost)
                {
                    ending!.Arm(JobEnd.FailsForGood);
                    var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                    await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, ("M10", "5"))).ConfigureAwait(true);
                    await ending.Reached.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);
                    await UntilAsync(() => NothingRunsAsync(s)).ConfigureAwait(true);
                    ending.Arm(JobEnd.Succeeds);
                }

                Assert.Equal((Jan, s.RowKey, 8m), Assert.Single(await CalculatedAsync(s, "YF").ConfigureAwait(true)));
                if (!lost)
                {
                    var (status, text) = await TriedToSubmitOctoberAsync(client, s).ConfigureAwait(true);
                    Assert.True(
                        status == HttpStatusCode.UnprocessableEntity
                        && text.Contains(SubmitBlockChecks.StaleMonthsMessageKey, StringComparison.Ordinal)
                        && text.Contains("2026-01", StringComparison.Ordinal),
                        $"The failed job left the number 8, October x 2 is 10: {(int)status} {text} {await StateAsync(s).ConfigureAwait(true)}");
                    await CalculateAllAsync(app, client, page).ConfigureAwait(true);
                    await ExpectNumberAsync(s, app, client, page, "YF", s.RowKey, 10m, "the document is calculated").ConfigureAwait(true);
                }

                await ExpectAsync(app, HttpStatusCode.NoContent, SubmitMonthAsync(client, s, Oct)).ConfigureAwait(true);

                await ExpectNumberAsync(s, app, client, page, "YF", s.RowKey, 10m, "October is submitted").ConfigureAwait(true);
            },
            beforeStart: async s =>
            {
                await OldNumberOfOctoberAsync(s, monthFormula: false, readsRegistry: false).ConfigureAwait(false);
                if (!lost)
                {
                    await SetOctoberAsync(s, 4m).ConfigureAwait(false);
                }
            },
            services: s =>
            {
                var step = ending = new JobEnding(s.Doc.DocumentId);
                return services => services.AddScoped<IFormulaRecalculationJob>(
                    sp => new EndingFormulaJob(ActivatorUtilities.CreateInstance<FormulaRecalculationJob>(sp), step, s.Doc.DocumentId));
            }).ConfigureAwait(true);
    }

    /// <summary>
    /// The job is asked for with the submission, and only when the number is old: a job that has nothing to do would hold the submission of the
    /// next month until it is over.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F22-4a")]
    [InlineData(true)]
    [InlineData(false)]
    public Task The_submission_of_october_asks_for_the_number_of_the_year_only_when_it_is_old(bool old)
        => OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                var seen = await MeasureAsync(
                    () => ExpectAsync(app, HttpStatusCode.NoContent, SubmitMonthAsync(client, s, Oct))).ConfigureAwait(true);

                output.WriteLine($"old number: {old}, commands of the submission: {seen.Total}");
                Assert.Equal(old ? 1 : 0, await FormulaJobsAsync(s).ConfigureAwait(true));
            },
            databaseQueue: true,
            beforeStart: async s =>
            {
                await OldNumberOfOctoberAsync(s, monthFormula: false, readsRegistry: false).ConfigureAwait(false);
                if (!old)
                {
                    await SetOctoberAsync(s, 4m).ConfigureAwait(false);
                }
            });

    /// <summary>
    /// October went from 4 to 5 before the submission of January and goes back to 4 while it waits for the other months. The job of the way
    /// back finds 8 = 8 and writes nothing. The submission must not write the 10 it has worked out before.
    /// </summary>
    /// <remarks>
    /// The order is fixed: the way back is saved right before the submission asks for the locks of the other months, its job runs right after
    /// the submission has got them.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F22-4d")]
    public async Task January_does_not_get_the_number_of_an_input_that_was_taken_back_while_its_submission_waited()
    {
        var step = new OtherMonthsStep();
        await OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                int? written = null;
                step.Before = () => SetOctoberAsync(s, 4m);
                step.After = async () =>
                {
                    await using var scope = app.Services.CreateAsyncScope();
                    written = await scope.ServiceProvider.GetRequiredService<RecalculationService>().RecalculateFromOtherPeriodsAsync(
                        s.Doc.DocumentId, new PeriodKey(Jan),
                        [new CrossPeriodSource(Oct % 100, s.Doc.TableDefId, s.ColumnIds["M10"], OwnerInput: true)],
                        CancellationToken.None).ConfigureAwait(false);
                };

                await ExpectAsync(app, HttpStatusCode.NoContent, SubmitMonthAsync(client, s, Jan)).ConfigureAwait(true);

                Assert.Equal(0, written);
                Assert.Equal((Jan, s.RowKey, 8m), Assert.Single(await CalculatedAsync(s, "YF").ConfigureAwait(true)));
            },
            databaseQueue: true,
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false, source: "M10").ConfigureAwait(false);
                await OldNumberOfTheYearAsync(s, Oct, "M10").ConfigureAwait(false);
            },
            services: _ => services => StepAtOtherMonths.Register(services, step)).ConfigureAwait(true);
    }

    /// <summary>
    /// F243: January is being submitted and has worked out the number of the year, 10 instead of the old 8; October is approved before the submission has
    /// the locks of the other months. The number is worked out again under them, so the submission knows the approval and goes through: a number that
    /// follows a month is 10, one that reads no month stays the 8 the approved October shows. Without the approval that one is 10 too.
    /// </summary>
    /// <remarks>
    /// No month can be approved after that, so a submission is never refused because of a month. It is refused because of another sheet, and says so:
    /// <see cref="CrossSheetFormulaRecalculationTests.A_submission_refused_because_another_sheet_was_approved_says_so_and_goes_through_the_second_time"/>.
    /// </remarks>
    /// <param name="source">Input the number reads: October's, or one the year has once.</param>
    /// <param name="approves">October is approved meanwhile.</param>
    /// <param name="expected">The number January is submitted with.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F243")]
    [InlineData("M10", true, 10)]
    [InlineData("PLAIN", true, 8)]
    [InlineData("PLAIN", false, 10)]
    public async Task January_is_submitted_with_the_right_number_when_october_was_approved_during_its_submission(string source, bool approves, int expected)
    {
        var step = new OtherMonthsStep();
        await OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                var reached = false;
                step.After = () => Task.CompletedTask;
                step.Before = async () =>
                {
                    reached = true;
                    if (approves)
                    {
                        await ApproveAsync(s, 10, markIsKnown: true).ConfigureAwait(false);
                    }
                };

                await ExpectAsync(app, HttpStatusCode.NoContent, SubmitMonthAsync(client, s, Jan)).ConfigureAwait(true);

                Assert.True(reached, "The submission asked for no locks of the other months");
                Assert.Equal((Jan, s.RowKey, (decimal)expected), Assert.Single(await CalculatedAsync(s, "YF").ConfigureAwait(true)));
                Assert.Equal(expected, (await FrozenAsync(s).ConfigureAwait(true)).OfYear);
                Assert.Equal([Jan], await SubmittedMonthsAsync(s).ConfigureAwait(true));
            },
            databaseQueue: true,
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false, source).ConfigureAwait(false);
                await OldNumberOfTheYearAsync(s, source == "M10" ? Oct : Jan, source).ConfigureAwait(false);
            },
            services: _ => services => StepAtOtherMonths.Register(services, step)).ConfigureAwait(true);
    }
}

public abstract partial class MonthMirrorTestsBase
{
    private protected static Task<HttpResponseMessage> SubmitMonthAsync(HttpClient client, Scenario s, int period)
        => WorkflowStepAsync(client, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = period, acknowledgeWarnings = true });

    private protected static async Task SetOctoberAsync(Scenario s, decimal value)
    {
        var column = s.ColumnIds["M10"];
        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.CellValue SET ValueNumeric = {value} WHERE PeriodKey = {Oct} AND ColumnDefId = {column}").ConfigureAwait(false));
    }

    private protected static async Task<int> FormulaJobsAsync(Scenario s)
    {
        var target = DbBackgroundJobScheduler.TargetKeyOf<IFormulaRecalculationJob>(
            FormulaRecalculationTarget.OfDocument(s.Doc.DocumentId, createdByUserId: null));
        await using var db = s.Builder.CreateContext();
        return await db.JobProgresses.CountAsync(j => j.TargetKey == target && j.State == "Queued").ConfigureAwait(false);
    }
}

public sealed partial class MonthMirrorYearNumberTests
{
    /// <summary>The real job of the formulas with a step of the test before it.</summary>
    private sealed class EndingFormulaJob(FormulaRecalculationJob inner, JobEnding ending, long documentId) : IFormulaRecalculationJob
    {
        /// <inheritdoc />
        public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            await ending.PassAsync(documentId, ct).ConfigureAwait(false);
            await inner.ExecuteAsync(payload, progress, ct).ConfigureAwait(false);
        }
    }

    /// <summary>What happens around the first request for the locks of the other months.</summary>
    internal sealed class OtherMonthsStep
    {
        private Func<Task>? _before;

        public Func<Task>? Before
        {
            get => _before;
            set => _before = value;
        }

        public Func<Task>? After { get; set; }

        public Func<Task>? Take() => Interlocked.Exchange(ref _before, null);
    }

    /// <summary>The real gate with the step.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
    internal class StepAtOtherMonths : DispatchProxy
#pragma warning restore CA1852
    {
        private SheetEditGate _inner = null!;
        private OtherMonthsStep _step = null!;

        public static void Register(IServiceCollection services, OtherMonthsStep step)
            => services.AddScoped(sp =>
            {
                var proxy = Create<ISheetEditGate, StepAtOtherMonths>();
                var gate = (StepAtOtherMonths)(object)proxy;
                gate._inner = ActivatorUtilities.CreateInstance<SheetEditGate>(sp);
                gate._step = step;
                return proxy;
            });

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            return targetMethod.Name == nameof(ISheetEditGate.EnterOtherMonthsAsync) && _step.Take() is { } before
                ? AroundAsync(before, () => (Task<IReadOnlyList<DocumentStatus>>)Call(targetMethod, args)!)
                : Call(targetMethod, args);
        }

        private async Task<IReadOnlyList<DocumentStatus>> AroundAsync(Func<Task> before, Func<Task<IReadOnlyList<DocumentStatus>>> enter)
        {
            await before().ConfigureAwait(false);
            var states = await enter().ConfigureAwait(false);
            await _step.After!().ConfigureAwait(false);
            return states;
        }

        private object? Call(MethodInfo method, object?[]? args)
            => method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
    }
}
