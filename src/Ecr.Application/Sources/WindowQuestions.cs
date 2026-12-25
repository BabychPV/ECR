using Ecr.Application.Errors;
using Ecr.Application.Ports;

namespace Ecr.Application.Sources;

/// <summary>Puts the windows of many rows into few questions and asks a limited number of them at once (<see cref="IWindowBatchSource"/>).</summary>
public static class WindowQuestions
{
    /// <summary>Windows folded here: one question for each tag, its points serve all windows of the tag (<see cref="WindowFold"/>).</summary>
    /// <param name="read">Reads raw points; it may be called several times at once.</param>
    /// <param name="requests">Windows of one source.</param>
    /// <param name="atOnce">How many tags are read at the same time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>One answer for each request, in the same order.</returns>
    public static Task<IReadOnlyList<WindowReadItem>> FoldedHereAsync(
        Func<CollectionRequest, CancellationToken, Task<CollectionResult>> read, IReadOnlyList<WindowRequest> requests, int atOnce, CancellationToken ct)
        => AskAsync(
            requests, r => (r.SourceEntityId, r.SourcePath, r.ElementId), (windows, token) => WindowFold.FromRawAsync(read, windows, token), atOnce, ct);

    /// <summary>Windows folded by the source: one question for each different window, however many rows have it.</summary>
    /// <param name="read">Reads one window; it may be called several times at once.</param>
    /// <param name="requests">Windows of one source.</param>
    /// <param name="atOnce">How many windows are read at the same time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>One answer for each request, in the same order.</returns>
    public static Task<IReadOnlyList<WindowReadItem>> FoldedBySourceAsync(
        Func<WindowRequest, CancellationToken, Task<WindowResult>> read, IReadOnlyList<WindowRequest> requests, int atOnce, CancellationToken ct)
        => AskAsync(
            requests,
            r => r,
            async (windows, token) =>
            {
                var answer = new WindowReadItem(await read(windows[0], token).ConfigureAwait(false), null);
                return [.. windows.Select(_ => answer)];
            },
            atOnce,
            ct);

    private static async Task<IReadOnlyList<WindowReadItem>> AskAsync<TQuestion>(
        IReadOnlyList<WindowRequest> requests,
        Func<WindowRequest, TQuestion> questionOf,
        Func<IReadOnlyList<WindowRequest>, CancellationToken, Task<IReadOnlyList<WindowReadItem>>> ask,
        int atOnce,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentOutOfRangeException.ThrowIfLessThan(atOnce, 1);

        var answers = new WindowReadItem[requests.Count];
        var questions = Enumerable.Range(0, requests.Count).GroupBy(i => questionOf(requests[i])).Select(g => g.ToList()).ToList();
        if (questions.Count == 0)
        {
            return answers;
        }

        // The first one goes alone. When the source refuses the login, nobody else tries it: several refusals at once may lock the account, and
        // the refusal is written down through the database context of the job, which takes one command at a time.
        await OneAsync(questions[0], ct).ConfigureAwait(false);
        if (answers[questions[0][0]].Error is SourceAuthenticationException refused)
        {
            Array.Fill(answers, new WindowReadItem(null, refused));
            return answers;
        }

        await Parallel
            .ForEachAsync(
                questions.Skip(1), new ParallelOptions { MaxDegreeOfParallelism = atOnce, CancellationToken = ct },
                async (question, token) => await OneAsync(question, token).ConfigureAwait(false))
            .ConfigureAwait(false);
        return answers;

        async Task OneAsync(List<int> question, CancellationToken token)
        {
            IReadOnlyList<WindowReadItem> items;
            try
            {
                items = await ask([.. question.Select(i => requests[i])], token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The refusal of one tag does not take the others down.
                items = [.. question.Select(_ => new WindowReadItem(null, ex))];
            }

            for (var n = 0; n < question.Count; n++)
            {
                answers[question[n]] = items[n];
            }
        }
    }
}
