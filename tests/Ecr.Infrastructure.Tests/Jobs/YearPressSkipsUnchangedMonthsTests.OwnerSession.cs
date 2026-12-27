// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.OwnerSession.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// C05: a press on a whole document reads the numbers people entered in the months of the year once, not once for each month it calculates.
/// </summary>
/// <remarks>
/// MUTATIONS: (1) no reading session around the months of a claim (<c>RecalculationJob.ExecuteAsync</c>) - the first test is red, one
/// session for each month; (2) <c>formulas.ForgetOwnerReads()</c> removed where a job is parked - the second one is red: the parked job is
/// closed as done and its number would not be seen by anybody.
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>The cells of the next jobs; <c>null</c> - none.</summary>
    private ICellStore? _cells;

    /// <summary>Two documents of two templates, one press each: every press is one claim and one reading session.</summary>
    [Fact]
    [Trait("Finding", "C05")]
    public async Task A_press_on_a_whole_document_opens_one_reading_session_of_the_owner()
    {
        var templates = new List<int>();
        for (var i = 0; i < 2; i++)
        {
            _cells = null;
            _stepBudget = 0;
            var (builder, document) = await ArrangeAsync();
            templates.Add(document.TemplateId);
            var sessions = new OwnerSessions();
            _cells = sessions.Cells;
            _stepBudget = 600_000;

            var claims = await ClaimsOfPressAsync(builder, document, screen: 202601, full: true);

            Assert.Equal(Months, Assert.Single(claims));
            Assert.Equal(1, sessions.Opened);
            Assert.Equal(0, sessions.Open);
            Assert.Equal(0, sessions.Forgotten);
        }

        Assert.Equal(2, templates.Distinct().Count());
    }

    /// <summary>
    /// A number is changed while the press calculates February, and the recalculation it asked for (March) is parked by the press: from then
    /// on nothing read before may be used.
    /// </summary>
    [Fact]
    [Trait("Finding", "C05")]
    public async Task A_parked_job_makes_the_press_read_the_owner_again_in_the_same_session()
    {
        var (builder, document) = await ArrangeAsync();
        var sessions = new OwnerSessions();
        _cells = sessions.Cells;
        string? autoJob = null;
        int? forgottenBeforeMarch = null;
        _runnerFactory = at => new AfterRunRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            async period =>
            {
                if (period == 202603)
                {
                    forgottenBeforeMarch ??= sessions.Forgotten;
                }

                if (period != 202602 || autoJob is not null)
                {
                    return;
                }

                Assert.Equal(0, sessions.Forgotten);
                await using var host = NewHost();
                autoJob = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                    CalculationTrigger.AutoTargetOf(document.DocumentId, new PeriodKey(202603)),
                    new { document.DocumentId, PeriodKey = 202603 },
                    CancellationToken.None);
            });
        _stepBudget = 600_000;

        var claims = await ClaimsOfPressAsync(builder, document, screen: 202601, full: true);

        Assert.NotNull(autoJob);
        Assert.Equal(Months, Assert.Single(claims));
        Assert.NotEqual("Queued", (await RowAsync(autoJob!))!.State);
        Assert.Equal(1, sessions.Opened);
        Assert.Equal(1, forgottenBeforeMarch);
    }

    /// <summary>Counts the outermost sessions: what is read lives until the last of nested ones is closed.</summary>
    private sealed class OwnerSessions
    {
        public OwnerSessions()
        {
            var reads = (IOwnerReadSession)Cells;
            reads.BeginOwnerReadSession().Returns(_ => Begin());
            reads.BeginOwnerReadSession(Arg.Any<bool>()).Returns(_ => Begin());
            reads.When(r => r.ForgetOwnerReads()).Do(_ => Forgotten++);
        }

        public ICellStore Cells { get; } = Substitute.For<ICellStore, IOwnerReadSession>();

        public int Opened { get; private set; }

        public int Open { get; private set; }

        public int Forgotten { get; private set; }

        private End Begin()
        {
            if (Open++ == 0)
            {
                Opened++;
            }

            return new End(this);
        }

        private sealed class End(OwnerSessions sessions) : IDisposable
        {
            public void Dispose() => sessions.Open--;
        }
    }
}
