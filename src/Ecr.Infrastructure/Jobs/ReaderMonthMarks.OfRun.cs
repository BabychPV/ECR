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
    /// <param name="Year">The recalculation of a year it is a step of, if all its months start at one moment.</param>
    private sealed record OfRun(string? JobId, YearInMemory? Year);

    /// <summary>
    /// A recalculation of a year with the queue in memory: the runs of all its months start when the year started. A mark of now would stay on a
    /// month that is calculated later in it and does read the new number. So a month that has not had its turn is marked just before that
    /// moment: its run takes the mark away, and if its turn never comes the mark stays, because its current run is older.
    /// </summary>
    /// <param name="StartedAt">Start of every run of the year.</param>
    /// <param name="Done">Months that have had their turn, this one included: they are marked now.</param>
    internal sealed record YearInMemory(DateTime StartedAt, IReadOnlySet<int> Done)
    {
        /// <summary>The moment before the start, as exact as the journal and the runs keep it (<c>datetime2(3)</c>).</summary>
        public DateTime Before => StartedAt.AddMilliseconds(-2);
    }

    /// <summary>What the scripts read, kept for the steps of one job; an edit reads it anew.</summary>
    private readonly Dictionary<(long DocumentId, int Year), MethodologyReaders> _readersOfRun = [];

    private readonly Dictionary<int, int> _versionsOfRun = [];

    /// <summary>Marks the months that read numbers a run has changed; call it in the transaction that makes the run current.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month of the run.</param>
    /// <param name="columnDefIds">Columns with changed numbers that this month owns.</param>
    /// <param name="jobId">Job of the run; <c>null</c> - not known.</param>
    /// <param name="year">The year in memory the run is a step of; <c>null</c> - it has a start of its own.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether another month that is not marked yet reads one of the columns. An approved month is never marked here, so it always counts.</returns>
    internal async Task<bool> OnRunChangedAsync(
        long documentId, int periodKey, IReadOnlyCollection<int> columnDefIds, string? jobId, YearInMemory? year,
        CancellationToken ct)
    {
        if (columnDefIds.Count == 0 || layouts is not { HasAny: true })
        {
            return false;
        }

        using (Follow(new EditPass([periodKey], run: new OfRun(jobId, year)) { Readers = _readersOfRun, Versions = _versionsOfRun }))
        {
            return await MarkReadersAsync(_pass!, columnDefIds.Select(c => (documentId, periodKey, c)), inputs: false, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// From now until the answer is disposed, what formulas write belongs to a run: the months that read it are marked, also the month that is
    /// written, whose own run read the number of before.
    /// </summary>
    /// <param name="jobId">Job of the run; <c>null</c> - not known.</param>
    /// <param name="calculated">Months whose methodologies the job calculates with these formulas: they have read them.</param>
    /// <param name="year">The year in memory the job is a step of; <c>null</c> - it has a start of its own.</param>
    internal IDisposable FollowFormulasOfRun(string? jobId, IEnumerable<int> calculated, YearInMemory? year = null)
        => Follow(new EditPass([.. calculated], run: new OfRun(jobId, year)) { Readers = _readersOfRun, Versions = _versionsOfRun });

    private Following Follow(EditPass pass)
    {
        var before = _pass;
        _pass = pass;
        return new Following(this, before);
    }
}
