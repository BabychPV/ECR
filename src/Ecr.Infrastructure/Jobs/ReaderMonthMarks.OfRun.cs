// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.OfRun.cs
namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-missed-month-looks-current: a run gave a month other numbers, so the months whose scripts read them are out of date until they are
/// calculated again, whether or not their pass ever runs.
/// </summary>
/// <remarks>
/// <para>
/// Written in the transaction that makes the numbers current. A pass that reads the new numbers starts later and takes the mark away, as any
/// run does. The pass of a reader marks its own readers the same way, and that is all: no pass follows it, so a chain of months ends with a
/// mark that says to recalculate, not with a loop.
/// </para>
/// <para>
/// ⛔ Approved sheets are left out: whether an approved number would be another one today is decided by comparing states
/// (<see cref="Persistence.ApprovedReadsMark"/>), so that a value changed back leaves no mark; an entry would stay.
/// </para>
/// </remarks>
public sealed partial class ReaderMonthMarks
{
    /// <summary>The run whose numbers are being followed.</summary>
    /// <param name="JobId">Its job; it runs while it asks and must not count as a calculation that may take the mark away unseen.</param>
    /// <param name="StillToSwitch">
    /// Months the same job has calculated already and makes current later: they read the old numbers, and their run started before this mark, but
    /// a mark older than their start would go with them. For them an older mark is never enough.
    /// </param>
    private sealed record OfRun(string? JobId, IReadOnlySet<int> StillToSwitch);

    /// <summary>What the scripts read, kept for the steps of one job; an edit reads it anew.</summary>
    private readonly Dictionary<(long DocumentId, int Year), MethodologyReaders> _readersOfRun = [];

    private readonly Dictionary<int, int> _versionsOfRun = [];

    /// <summary>Marks the months that read numbers a run has changed; call it in the transaction that makes the run current.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month of the run.</param>
    /// <param name="columnDefIds">Columns with changed numbers that this month owns.</param>
    /// <param name="jobId">Job of the run; <c>null</c> - not known.</param>
    /// <param name="stillToSwitch">Months the same job makes current later.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task OnRunChangedAsync(
        long documentId, int periodKey, IReadOnlyCollection<int> columnDefIds, string? jobId, IReadOnlySet<int> stillToSwitch,
        CancellationToken ct)
    {
        if (columnDefIds.Count == 0 || layouts is not { HasAny: true })
        {
            return;
        }

        using (Follow(new EditPass([periodKey], run: new OfRun(jobId, stillToSwitch)) { Readers = _readersOfRun, Versions = _versionsOfRun }))
        {
            await MarkReadersAsync(_pass!, columnDefIds.Select(c => (documentId, periodKey, c)), inputs: false, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// From now until the answer is disposed, what formulas write belongs to a run: the months that read it are marked, also the month that is
    /// written, whose own run read the number of before.
    /// </summary>
    /// <param name="jobId">Job of the run; <c>null</c> - not known.</param>
    /// <param name="calculated">Months whose methodologies the job calculates with these formulas: they have read them.</param>
    public IDisposable FollowFormulasOfRun(string? jobId, IEnumerable<int> calculated)
        => Follow(new EditPass([.. calculated], run: new OfRun(jobId, new HashSet<int>())) { Readers = _readersOfRun, Versions = _versionsOfRun });

    private Following Follow(EditPass pass)
    {
        var before = _pass;
        _pass = pass;
        return new Following(this, before);
    }
}
