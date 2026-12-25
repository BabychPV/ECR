using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>How the windows of many rows become questions to a source.</summary>
[Trait("Card", "D43")]
public sealed class WindowQuestionsTests
{
    private static readonly DateTime Start = new(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A source that folds windows itself is asked once for each different window, and every row gets the answer to its own.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Rows_with_the_same_window_are_one_question()
    {
        var asked = new System.Collections.Concurrent.ConcurrentQueue<DateTime>();

        var answers = await WindowQuestions.FoldedBySourceAsync(
            (request, _) =>
            {
                asked.Enqueue(request.FromUtc);
                return Task.FromResult(Number(request.FromUtc.Hour));
            },
            [.. Enumerable.Range(0, 200).Select(n => Window("tag", n % 5))],
            atOnce: 4,
            CancellationToken.None);

        Assert.Equal(5, asked.Count);
        Assert.Equal(Enumerable.Range(0, 200).Select(n => (decimal?)(n % 5)), answers.Select(a => a.Result!.Value));
    }

    /// <summary>The refusal of one tag is the answer of its own rows only.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Refusal_of_one_tag_leaves_the_others()
    {
        var answers = await WindowQuestions.FoldedBySourceAsync(
            (request, _) => request.SourcePath == "tag.1" ? throw new BusinessRuleException("ECR-INT-0503", "No answer.") : Task.FromResult(Number(1)),
            [Window("tag.0", 1), Window("tag.1", 1), Window("tag.2", 1)],
            atOnce: 2,
            CancellationToken.None);

        Assert.Equal([false, true, false], answers.Select(a => a.Error is not null));
    }

    /// <summary>A refused login is not tried again for the other tags: several refusals at once may lock the account.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Refused_login_is_tried_once()
    {
        var tries = 0;

        var answers = await WindowQuestions.FoldedHereAsync(
            (_, _) =>
            {
                Interlocked.Increment(ref tries);
                throw new SourceAuthenticationException("ECR-INT-0502", "The login is refused.");
            },
            [.. Enumerable.Range(0, 8).Select(n => Window($"tag.{n}", 1))],
            atOnce: 4,
            CancellationToken.None);

        Assert.Equal(1, tries);
        Assert.All(answers, a => Assert.IsType<SourceAuthenticationException>(a.Error));
    }

    private static WindowRequest Window(string tag, int hour)
        => new(1, 7, tag, Start.AddHours(hour), Start.AddHours(hour + 1), SourceSummaryKind.Average, IsStep: false);

    private static WindowResult Number(decimal value) => new(value, null, 1, 100m, WindowComputedBy.Server, [], null);
}
