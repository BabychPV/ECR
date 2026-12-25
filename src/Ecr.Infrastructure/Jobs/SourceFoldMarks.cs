namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// What the newest fold of the bound cells of a table came to: "read, nothing to write" and "read, the sheet refused it" are answers too, and
/// nothing in the database tells them from "not folded yet" (<c>ext.CellSourceValue.FoldedAt</c> moves only when the value changes). Without it
/// every press of the refresh would fold the same windows again, for all documents of the project.
/// </summary>
/// <remarks>
/// In the memory of the process: a lost mark costs one more fold and never a wrong answer. Bounded in number and age, so it cannot grow; a mark
/// is of use only while a reading may be used again (<see cref="SourceRefreshSettings.Reuse"/>).
/// </remarks>
public sealed class SourceFoldMarks : IDisposable
{
    /// <summary>The most marks that are kept.</summary>
    internal const int Most = 512;

    /// <summary>How long a mark is kept.</summary>
    internal static readonly TimeSpan Kept = TimeSpan.FromMinutes(30);

    // A fixed number: tables that share one only wait for each other, and nothing has to be removed.
    private readonly SemaphoreSlim[] _turns = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];
    private readonly Dictionary<Key, Mark> _marks = [];
    private readonly Lock _gate = new();

    /// <summary>The bound cells of a table that one source feeds in one period, in all documents of the project.</summary>
    internal readonly record struct Key(int SourceEntityId, int ProjectId, int TableDefId, int PeriodKey);

    /// <summary>A fold that has ended.</summary>
    /// <param name="StartedAt">When it began: the readings that ended before are in it.</param>
    /// <param name="Bindings">What was folded, as text: a binding that was added or changed since then is not in it.</param>
    /// <param name="Instances">Table instances it was written to; the ones with a row that was being changed are left out.</param>
    /// <param name="Refused">Cells the sheet did not take, by table instance.</param>
    /// <param name="Failures">Bindings whose value cannot be converted; the job fails with them.</param>
    internal sealed record Mark(
        DateTime StartedAt, string Bindings, IReadOnlySet<long> Instances, IReadOnlyDictionary<long, HashSet<(string RowKey, int ColumnDefId)>> Refused,
        IReadOnlyList<string> Failures);

    /// <summary>How many marks there are.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _marks.Count;
            }
        }
    }

    /// <summary>One refresh of a table at a time folds it: the others wait and find the mark.</summary>
    internal async Task<IDisposable> EnterAsync(Key key, CancellationToken ct)
    {
        var turn = _turns[(key.GetHashCode() & int.MaxValue) % _turns.Length];
        await turn.WaitAsync(ct).ConfigureAwait(false);
        return new Turn(turn);
    }

    internal Mark? Find(Key key)
    {
        lock (_gate)
        {
            return _marks.GetValueOrDefault(key);
        }
    }

    internal void Set(Key key, Mark mark)
    {
        lock (_gate)
        {
            if (_marks.TryGetValue(key, out var known) && known.StartedAt > mark.StartedAt)
            {
                return;
            }

            _marks[key] = mark;
            foreach (var old in _marks.Where(m => m.Value.StartedAt < mark.StartedAt - Kept).Select(m => m.Key).ToList())
            {
                _marks.Remove(old);
            }

            if (_marks.Count > Most)
            {
                _marks.Remove(_marks.MinBy(m => m.Value.StartedAt).Key);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var turn in _turns)
        {
            turn.Dispose();
        }
    }

    private sealed class Turn(SemaphoreSlim turn) : IDisposable
    {
        public void Dispose() => turn.Release();
    }
}
