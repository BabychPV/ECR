// src/Ecr.Application/Calculations/CompositionReads.cs
using Ecr.Application.Ports;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Calculations;

/// <summary>
/// The wrong gas compositions one methodology has read in one table. Not for several threads: the rows of a table go one after another.
/// </summary>
/// <param name="registries">The registries of gas composition and the allowed deviation of the sum.</param>
public sealed class CompositionReads(GasRegistriesWithSumCheck registries)
{
    private readonly HashSet<long> _known = [];
    private readonly List<(long CaseEntryId, decimal Sum)> _new = [];

    /// <summary>The registries the rows are calculated with; the reads of a wrong composition are noted.</summary>
    /// <param name="snapshot">The registries on a date.</param>
    /// <returns>The same object when all compositions in it are right.</returns>
    public IRegistrySnapshot Watch(IRegistrySnapshot snapshot)
        => DeviatingCompositions.InSnapshot(snapshot, registries) is { } found ? found.Watch(snapshot, Note) : snapshot;

    /// <summary>The compositions read for the first time since the last call: those of the row that has just been calculated.</summary>
    public IReadOnlyList<(long CaseEntryId, decimal Sum)> TakeNew()
    {
        if (_new.Count == 0)
        {
            return [];
        }

        (long, decimal)[] taken = [.. _new];
        _new.Clear();
        return taken;
    }

    private void Note(long caseEntryId, decimal sum)
    {
        if (_known.Add(caseEntryId))
        {
            _new.Add((caseEntryId, sum));
        }
    }
}

/// <summary>A wrong composition a table was calculated with.</summary>
/// <param name="Row">The first row that read it.</param>
/// <param name="CaseEntryId">The composition; <c>null</c> - the entry stands for the ones that are only counted.</param>
/// <param name="Sum">Sum of its components, mol %; 0 - it has none.</param>
/// <param name="Count">How many compositions the entry stands for.</param>
public sealed record CompositionRead(RejectedRow Row, long? CaseEntryId, decimal Sum, int Count = 1)
{
    /// <summary>How many compositions of one table are named; the others are one entry with their number.</summary>
    public const int MaxNamedPerTable = 20;

    /// <summary>One entry for each composition of a table, and one for those above the limit.</summary>
    /// <param name="reads">All reads of a run.</param>
    public static IEnumerable<CompositionRead> PerTable(IEnumerable<CompositionRead> reads)
    {
        ArgumentNullException.ThrowIfNull(reads);

        foreach (var table in reads.GroupBy(r => r.Row.TableInstanceId).OrderBy(g => g.Key))
        {
            var distinct = table
                .OrderBy(r => r.Row.RowNumber).ThenBy(r => r.CaseEntryId).ThenBy(r => r.Row.MethodologyId)
                .DistinctBy(r => r.CaseEntryId)
                .ToList();
            foreach (var read in distinct.Take(MaxNamedPerTable))
            {
                yield return read;
            }

            if (distinct.Count > MaxNamedPerTable)
            {
                yield return new CompositionRead(
                    distinct[MaxNamedPerTable].Row, CaseEntryId: null, Sum: 0m, distinct.Count - MaxNamedPerTable);
            }
        }
    }
}
