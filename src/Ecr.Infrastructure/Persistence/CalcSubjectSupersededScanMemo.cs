using System.Collections.Concurrent;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ fx-calc-subject-superseded-scan (MED-2 of review #1167): memory of the "periods on a superseded version" sweep - a subject whose open
/// periods have already been reconciled (none on a superseded version) does not read results every 10 min until the fingerprint changes.
/// </summary>
/// <remarks>
/// A superseded version stays in the database forever, so without memory the sweep would read all current results of the subject forever.
/// Fingerprint: the set of superseded versions, the marker of published ones, the largest run Id of the subject (any new run, including one
/// started before publication and finished after it, changes it) and the set of open periods. Only "clean" is memoized -
/// a stale finding is always read again. Process memory: after a restart - one read per subject.
/// </remarks>
public sealed class CalcSubjectSupersededScanMemo
{
    private readonly ConcurrentDictionary<int, string> _clean = new();

    private long _reads;

    /// <summary>How many times the results of the subject were really read (tests: a reconciled subject - 0 new).</summary>
    public long Reads => Interlocked.Read(ref _reads);

    internal bool IsClean(int subjectId, string fingerprint)
        => _clean.TryGetValue(subjectId, out var known) && string.Equals(known, fingerprint, StringComparison.Ordinal);

    internal void MarkClean(int subjectId, string fingerprint) => _clean[subjectId] = fingerprint;

    internal void Forget(int subjectId) => _clean.TryRemove(subjectId, out _);

    internal void CountRead() => Interlocked.Increment(ref _reads);
}
