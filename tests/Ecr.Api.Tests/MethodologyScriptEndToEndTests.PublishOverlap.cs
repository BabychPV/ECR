using System.Reflection;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The first calculation of a month begins after the publication has marked its months and before it commits, so it reads the version from before. The
    /// look for such a calculation after the commit fails once. The month must be marked all the same: nobody else knows that its numbers are old.
    /// </summary>
    /// <remarks>Mutation: publish without the moment in the intent - red, as before the repair.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G06")]
    public async Task A_calculation_begun_in_the_last_moment_of_a_publication_is_marked_although_the_look_for_it_fails_once()
    {
        const int periodKey = 209904;
        var s = await ArrangeAsync(periodKey, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var plan = new OverlapPlan(s.Builder.CreateContext, s.Document.ProjectId, s.Document.DocumentId, periodKey);
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.AddScoped(
                sp => LastMomentRun.Wrap(ActivatorUtilities.CreateInstance<BindingMonthStore>(sp), plan)),
        };
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var first = await PublishedAsync(u, s, "LM", ["OUT_A"]).ConfigureAwait(true);
        await DrainDocumentJobsAsync(app, u.Worker, s).ConfigureAwait(true);
        var next = await NewVersionAsync(u.Author, first).ConfigureAwait(true);
        await SaveTextAsync(u.Author, next, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, next, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":30}""").ConfigureAwait(true);

        plan.Arm();
        using (var published = await PublishRawAsync(u.Publisher, next, "2099-02-01").ConfigureAwait(true))
        {
            Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync().ConfigureAwait(true));
        }

        var begun = plan.BegunAt ?? throw new InvalidOperationException("The publication has not looked for calculations after its commit.");
        var deadline = DateTime.UtcNow.AddMinutes(1);
        List<DateTime> marks;
        await using var db = s.Builder.CreateContext();
        do
        {
            await Task.Delay(250).ConfigureAwait(true);
            marks = await db.Database
                .SqlQuery<DateTime>(
                    $"SELECT ChangedAt AS Value FROM aud.RowChange WHERE DocumentId = {s.Document.DocumentId} AND PeriodKey = {periodKey} AND TableRowId = 0 AND Origin = {CellChangeOrigins.MethodologyPublished}")
                .ToListAsync().ConfigureAwait(true);
        }
        while (!marks.Exists(m => m > begun) && DateTime.UtcNow < deadline);

        Assert.True(plan.Failed, "The mark after the commit has not failed.");
        Assert.True(marks.Exists(m => m > begun), $"The month was calculated with the version from before, and nothing says so.\n{app.ErrorsText}");
    }

    /// <summary>What happens in the last moment of the next publication.</summary>
    private sealed class OverlapPlan(Func<EcrDbContext> context, int projectId, long documentId, int periodKey)
    {
        private int _begins;
        private int _fails;

        public DateTime? BegunAt { get; private set; }

        public bool Failed { get; private set; }

        public void Arm() => (_begins, _fails) = (1, 1);

        /// <summary>A calculation that began right after the moment of the publication and still goes on.</summary>
        public async Task BeginAsync(DateTime published)
        {
            if (Interlocked.Exchange(ref _begins, 0) == 0)
            {
                return;
            }

            var at = published.AddMilliseconds(2);
            await using var db = context();
            db.CalculationRuns.Add(new CalculationRun(projectId, periodKey, triggeredByUserId: null, at, documentId));
            await db.SaveChangesAsync().ConfigureAwait(false);
            BegunAt = at;
        }

        public void FailOnce()
        {
            if (BegunAt is not null && Interlocked.Exchange(ref _fails, 0) == 1)
            {
                Failed = true;
                throw new InvalidOperationException("injected: the mark after the commit is not written");
            }
        }
    }

    /// <summary>The store of the marks, with the calculation of the plan in the last moment and the first mark after it refused.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
    private class LastMomentRun : DispatchProxy
#pragma warning restore CA1852
    {
        private IBindingMonthStore _inner = null!;
        private OverlapPlan _plan = null!;

        public static IBindingMonthStore Wrap(IBindingMonthStore inner, OverlapPlan plan)
        {
            var proxy = Create<IBindingMonthStore, LastMomentRun>();
            (((LastMomentRun)(object)proxy)._inner, ((LastMomentRun)(object)proxy)._plan) = (inner, plan);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            switch (targetMethod.Name)
            {
                case nameof(IBindingMonthStore.RunOverlapsAsync):
                    return RunThenLookAsync(targetMethod, args!);
                case nameof(IBindingMonthStore.MarkPublishedAsync):
                    _plan.FailOnce();
                    break;
                default:
                    break;
            }

            return Call(targetMethod, args);
        }

        private async Task<bool> RunThenLookAsync(MethodInfo method, object?[] args)
        {
            await _plan.BeginAsync((DateTime)args[1]!).ConfigureAwait(false);
            return await ((Task<bool>)Call(method, args)!).ConfigureAwait(false);
        }

        private object? Call(MethodInfo method, object?[]? args)
            => method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
    }
}
