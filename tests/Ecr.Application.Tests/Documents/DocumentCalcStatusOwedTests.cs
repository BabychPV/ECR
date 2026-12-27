using Ecr.Application.Common;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>F199: an owed calculation in the state of a document can last for hours, and everybody who has the document open asks about it.</summary>
public sealed class DocumentCalcStatusOwedTests
{
    private const long DocumentId = 577_702;
    private const int Period = 202609;

    private readonly ISourceCascadePendingGate _gate = Substitute.For<ISourceCascadePendingGate>();
    private readonly IDocumentCalcStatusStore _store = Substitute.For<IDocumentCalcStatusStore>();
    private readonly ManualClock _time = new();

    public DocumentCalcStatusOwedTests()
        => _store.ActiveAsync(DocumentId, Period / 100, Arg.Any<CancellationToken>()).Returns(Read([]));

    private static ActiveRecalculations Read(IReadOnlyList<ActiveRecalculationFact> jobs) => new(DateTime.UnixEpoch, jobs);

    /// <summary>Two people, five questions each: the gate is asked once in the lifetime of the answer, whichever answer it is.</summary>
    /// <remarks>Mutation: do not keep the answer of the gate - 10 questions instead of 1.</remarks>
    [Theory]
    [InlineData(CascadePendingReason.PublishedMethodology, true)]
    [InlineData(CascadePendingReason.None, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task Questions_of_many_people_are_one_question_to_the_gate(CascadePendingReason reason, bool told)
    {
        Holds(reason);
        using var cache = Cache();
        var people = new[] { Handler(7, cache), Handler(8, cache) };
        for (var i = 0; i < 5; i++)
        {
            foreach (var person in people)
            {
                Assert.Equal(told, await TellsAsync(person));
            }
        }

        await _gate.Received(1).GetPendingReasonAsync(DocumentId, Period, Arg.Any<CancellationToken>());

        // Another month is another question.
        _ = await people[0].HandleAsync(DocumentId, Period + 1, CancellationToken.None);
        await _gate.Received(1).GetPendingReasonAsync(DocumentId, Period + 1, Arg.Any<CancellationToken>());
    }

    /// <summary>A publish that cannot be queued for hours is told all the time, beside the failure of the last run, and is gone with its end.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task Owed_calculation_is_told_for_hours_beside_the_failure_and_goes_away()
    {
        IReadOnlyList<RecalculationFailureFact> failed =
            [new RecalculationFailureFact("run-1", DateTime.UnixEpoch, "ECR-SYS-0500", "corr", null, 7, Period)];
        _store.LastFailuresAsync(DocumentId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(failed);
        Holds(CascadePendingReason.PublishedMethodology);
        using var cache = Cache();
        var handler = Handler(7, cache);
        for (var hour = 0; hour < 5; hour++)
        {
            var status = await handler.HandleAsync(DocumentId, Period, CancellationToken.None);
            Assert.Equal([CalcJobKinds.Owed], status.ActiveJobs.Select(j => j.Kind));
            Assert.Equal("run-1", status.LastFailure?.JobId);
            _time.Now += TimeSpan.FromHours(1);
        }

        Holds(CascadePendingReason.None);
        _time.Now += GetDocumentCalcStatusHandler.CacheLifetime;
        Assert.False(await TellsAsync(handler));
        Assert.Equal("run-1", (await handler.HandleAsync(DocumentId, Period, CancellationToken.None)).LastFailure?.JobId);
    }

    /// <summary>An answer from before a job is not one after it: what the job has left behind is asked anew.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task Answer_from_before_a_job_is_not_used_after_it()
    {
        IReadOnlyList<ActiveRecalculationFact> none = [];
        IReadOnlyList<ActiveRecalculationFact> one =
            [new ActiveRecalculationFact("job-1", "Running", 0, null, 7, null, DateTime.UnixEpoch, null, null, null, Period)];
        _store.ActiveAsync(DocumentId, Period / 100, Arg.Any<CancellationToken>()).Returns(Read(none), Read(one), Read(none));
        Holds(CascadePendingReason.None);
        using var cache = Cache();
        var handler = Handler(7, cache);
        Assert.False(await TellsAsync(handler));

        Holds(CascadePendingReason.OwnRecalculation);
        Assert.False(await TellsAsync(handler));
        Assert.True(await TellsAsync(handler));
    }

    /// <summary>
    /// The state that comes with the end of a job (<c>settle</c>): nobody may have seen the job itself, and the page does not ask again after an
    /// answer without anything to wait for.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task State_after_the_end_of_a_job_asks_the_gate_anew()
    {
        Holds(CascadePendingReason.None);
        using var cache = Cache();
        var handler = Handler(7, cache);
        Assert.False(await TellsAsync(handler));

        Holds(CascadePendingReason.SourceCascade);
        var status = await handler.HandleAsync(DocumentId, Period, CancellationToken.None, afterJob: true);
        Assert.Equal([CalcJobKinds.Owed], status.ActiveJobs.Select(j => j.Kind));
        Assert.True(await TellsAsync(handler));
    }

    /// <summary>
    /// F80: the page keeps the answer with the later moment. "Nothing is owed" from the memory of the server is as old as the question to the
    /// gate, so a poll that began later does not win over the end of a job that was read in between.
    /// </summary>
    /// <remarks>Mutation: say the moment of the poll - it is later than that of the end of the job.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F80")]
    public async Task Answer_from_memory_is_as_old_as_the_question_to_the_gate()
    {
        var start = _time.Now.UtcDateTime;
        _store.ActiveAsync(DocumentId, Period / 100, Arg.Any<CancellationToken>()).Returns(
            new ActiveRecalculations(start, []), new ActiveRecalculations(start.AddSeconds(3), []), new ActiveRecalculations(start.AddSeconds(2), []));
        Holds(CascadePendingReason.None);
        using var cache = Cache();
        var handler = Handler(7, cache);

        var asked = await handler.HandleAsync(DocumentId, Period, CancellationToken.None);
        var polled = await handler.HandleAsync(DocumentId, Period, CancellationToken.None);
        Holds(CascadePendingReason.SourceCascade);
        var settled = await handler.HandleAsync(DocumentId, Period, CancellationToken.None, afterJob: true);

        Assert.Equal((start, start), (asked.ReadAt, polled.ReadAt));
        Assert.Empty(polled.ActiveJobs);
        Assert.Equal([CalcJobKinds.Owed], settled.ActiveJobs.Select(j => j.Kind));
        Assert.Equal(start.AddSeconds(2), settled.ReadAt);
        Assert.True(settled.ReadAt > polled.ReadAt);
    }

    /// <summary>
    /// A question to the gate that began before the job ended may be answered after the one that began later. Its answer is about the time before
    /// the job, so it does not take the place of the newer one: the page asks no more after "nothing is owed".
    /// </summary>
    /// <remarks>Mutation: keep whatever answer comes last - the second question is told "nothing is owed".</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-owed-calculation")]
    public async Task Slow_answer_from_before_a_job_does_not_replace_a_newer_one(bool jobHasJustEnded)
    {
        var slow = new TaskCompletionSource<CascadePendingReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        _gate.GetPendingReasonAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => slow.Task, _ => Task.FromResult(CascadePendingReason.SourceCascade));
        using var cache = Cache();
        var handler = Handler(7, cache);
        var before = handler.HandleAsync(DocumentId, Period, CancellationToken.None);

        if (jobHasJustEnded)
        {
            var after = await handler.HandleAsync(DocumentId, Period, CancellationToken.None, afterJob: true);
            Assert.Equal([CalcJobKinds.Owed], after.ActiveJobs.Select(j => j.Kind));
        }
        else
        {
            // The job was seen and has ended since; nobody asked the gate in between.
            IReadOnlyList<ActiveRecalculationFact> none = [];
            IReadOnlyList<ActiveRecalculationFact> one =
                [new ActiveRecalculationFact("job-1", "Running", 0, null, 7, null, DateTime.UnixEpoch, null, null, null, Period)];
            _store.ActiveAsync(DocumentId, Period / 100, Arg.Any<CancellationToken>()).Returns(Read(one), Read(none));
            Assert.False(await TellsAsync(handler));
        }

        slow.SetResult(CascadePendingReason.None);
        Assert.Empty((await before).ActiveJobs);
        Assert.True(await TellsAsync(handler));
    }

    /// <summary>The formulas of an edit are not a run of the methodologies: they do not put a month of results out at once, and they reach other months.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-owed-calculation")]
    [InlineData("IFormulaRecalculationJob~doc7-formula-u5", 5, "formulas")]
    [InlineData("IFormulaRecalculationJob~doc7-formula", null, "formulas")]
    [InlineData("IRecalculationJob~doc7-p202609-auto", 5, "auto")]
    [InlineData("IRecalculationJob~doc7-p202609-dependents", null, "cascade")]
    [InlineData("IRecalculationJob~doc7-p202609", 5, "manual")]
    [InlineData("IRecalculationJob~doc7-p202609", null, "scheduled")]
    public void Formulas_of_an_edit_have_a_kind_of_their_own(string target, int? author, string kind)
        => Assert.Equal(kind, CalcJobKinds.Of(target, author));

    private static async Task<bool> TellsAsync(GetDocumentCalcStatusHandler handler)
        => (await handler.HandleAsync(DocumentId, Period, CancellationToken.None)).ActiveJobs.Any(j => j.Kind == CalcJobKinds.Owed);

    private void Holds(CascadePendingReason reason)
        => _gate.GetPendingReasonAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(reason);

    private MemoryCache Cache() => new(new MemoryCacheOptions { Clock = _time });

    private GetDocumentCalcStatusHandler Handler(int userId, IMemoryCache cache)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(userId, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = userId }
            .Permission(GetDocumentCalcStatusHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read)
            .Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), DocumentId, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.DocumentProjectIdAsync(DocumentId, Arg.Any<CancellationToken>()).Returns(AccessBuilder.ProjectId);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(DocumentId, Arg.Any<int>(), null, Arg.Any<CancellationToken>())
            .Returns(new CalculationFreshness(null, null));
        var stale = new SheetMonthState(methodologies, new DocumentStaleMonths(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), Substitute.For<IDocumentStore>(),
            Substitute.For<IDocumentSheetCopyStore>()));
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(_ => _time.Now.UtcDateTime);
        return new GetDocumentCalcStatusHandler(access, user, _store, stale, clock, cache: cache, gate: _gate);
    }

    private sealed class ManualClock : ISystemClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);

        public DateTimeOffset UtcNow => Now;
    }
}
