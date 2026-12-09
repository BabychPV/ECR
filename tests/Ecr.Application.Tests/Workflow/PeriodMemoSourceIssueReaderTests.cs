using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// perf-doc93: проблеми джерела в пакеті цілей подання читаються ОДИН раз на документ за рік, а не на кожен аркуш (doc 96,
/// 20 аркушів: 20 однакових читань). Мутація: читати внутрішнє сховище на кожен виклик → червоне (кількість викликів);
/// втратити фільтр за періодом → червоне (зайві рядки).
/// </summary>
public sealed class PeriodMemoSourceIssueReaderTests
{
    private static SourceIssueRow Row(int period)
        => new(ISourceIssueReader.SourceMonthNotApproved, period, period % 100, period, 7, "P", "K", null, null);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Рік_читається_один_раз_а_аркуші_бачать_лише_свої_періоди()
    {
        var inner = Substitute.For<ISourceIssueReader>();
        inner.ListSourceIssuesAsync(96, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(c => Task.FromResult<IReadOnlyList<SourceIssueRow>>(
                [.. c.ArgAt<IReadOnlyCollection<int>>(1).Where(k => k is 202_602 or 202_605).Select(Row)]));
        var memo = new PeriodMemoSourceIssueReader(inner, 2026);

        for (var sheet = 0; sheet < 20; sheet++)
        {
            var rows = await memo.ListSourceIssuesAsync(96, [202_601, 202_602], CancellationToken.None);
            Assert.Equal([202_602], rows.Select(r => r.PeriodKey));
        }

        var other = await memo.ListSourceIssuesAsync(96, [202_605, 202_612], CancellationToken.None);
        Assert.Equal([202_605], other.Select(r => r.PeriodKey));

        // Період поза роком — дочитується окремо, лише він.
        _ = await memo.ListSourceIssuesAsync(96, [202_701], CancellationToken.None);

        var calls = inner.ReceivedCalls().Select(c => (IReadOnlyCollection<int>)c.GetArguments()[1]!).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal(12, calls[0].Count);
        Assert.Equal([202_701], calls[1]);
    }
}
