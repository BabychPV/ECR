// src/Ecr.Application/Security/NamedMonths.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>
/// Which approved months a file may name next to a column that was added after their approval: those whose cells of the table its reader
/// may see. The job that writes the file doesn't know the reader, so the limits travel with it.
/// </summary>
/// <param name="All">The limits of the reader are the same in every month.</param>
/// <param name="ClosedTables">
/// Otherwise by month: tables with a column the file has and the reader doesn't see in that month. A month that is not here is not named.
/// </param>
public sealed record NamedMonths(bool All, IReadOnlyDictionary<int, IReadOnlyList<int>> ClosedTables)
{
    /// <summary>No month is named: nobody has said what the reader may see.</summary>
    public static NamedMonths None { get; } = new(false, new Dictionary<int, IReadOnlyList<int>>());

    /// <summary>The limits of a reader.</summary>
    /// <param name="scope">Limits for any period.</param>
    /// <param name="period">Period of the file.</param>
    public static NamedMonths For(DocumentReadScope scope, PeriodKey period)
    {
        ArgumentNullException.ThrowIfNull(scope);

        return scope.DependsOnPeriod
            ? new NamedMonths(
                false,
                Enumerable.Range(1, 12).Select(m => (period.Year * 100) + m).ToDictionary(m => m, m => scope.TablesClosedIn(period, new PeriodKey(m))))
            : None with { All = true };
    }

    /// <summary>The approved months of the late columns of a file; a column none of whose months may be named is absent.</summary>
    /// <param name="late">Late columns of the tables of the file.</param>
    public IReadOnlyDictionary<(long TableInstanceId, int ColumnDefId), IReadOnlyList<int>> Of(IReadOnlyList<LateColumn> late)
    {
        ArgumentNullException.ThrowIfNull(late);

        return late
            .Select(c => (c.TableInstanceId, c.ColumnDefId, Months: (IReadOnlyList<int>)[.. c.Months.Where(m => MayName(c.TableDefId, m)).Order()]))
            .Where(c => c.Months.Count > 0)
            .ToDictionary(c => (c.TableInstanceId, c.ColumnDefId), c => c.Months);
    }

    /// <summary>Whether the reader may be told about a table in a month.</summary>
    /// <param name="tableDefId">Table.</param>
    /// <param name="month">Month.</param>
    public bool MayName(int tableDefId, int month)
        => All || (ClosedTables.TryGetValue(month, out var closed) && !closed.Contains(tableDefId));
}
