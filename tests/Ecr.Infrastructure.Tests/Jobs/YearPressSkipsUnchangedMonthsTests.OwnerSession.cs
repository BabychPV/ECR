// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.OwnerSession.cs
using Ecr.Application.Ports;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// C05: a press on a whole document reads the numbers people entered in the months of the year once, not once for each month it calculates.
/// </summary>
/// <remarks>
/// MUTATION: no reading session around the months of a claim (<c>RecalculationJob.ExecuteAsync</c>) - the first test is red, one session for
/// each month.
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
        }

        Assert.Equal(2, templates.Distinct().Count());
    }

    /// <summary>Counts the outermost sessions: what is read lives until the last of nested ones is closed.</summary>
    private sealed class OwnerSessions
    {
        public OwnerSessions()
        {
            var reads = (IOwnerReadSession)Cells;
            reads.BeginOwnerReadSession().Returns(_ => Begin());
            reads.BeginOwnerReadSession(Arg.Any<bool>()).Returns(_ => Begin());
        }

        public ICellStore Cells { get; } = Substitute.For<ICellStore, IOwnerReadSession>();

        public int Opened { get; private set; }

        public int Open { get; private set; }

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
