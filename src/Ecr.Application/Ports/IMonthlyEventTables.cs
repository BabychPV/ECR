using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Ports;

/// <summary>A table of source events in one month of a year document.</summary>
/// <param name="TableDefId">The table in the version that was asked about.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="TableInstanceId">Its instance of that month.</param>
/// <param name="InstanceTableDefId">The table of the instance: another one when the month stands on another version.</param>
/// <param name="TemplateVersionId">Version of the instance.</param>
public sealed record EventTableMonth(int TableDefId, int PeriodKey, long TableInstanceId, int InstanceTableDefId, int TemplateVersionId);

/// <summary>The tables of a year document that source events are written into, each event in its own month.</summary>
/// <param name="TableDefIds">Tables of the version that was asked about.</param>
/// <param name="Months">Their instances that exist, by month.</param>
public sealed record MonthlyEventTables(IReadOnlySet<int> TableDefIds, IReadOnlyList<EventTableMonth> Months)
{
    /// <summary>The document has none.</summary>
    public static MonthlyEventTables None { get; } = new(new HashSet<int>(), []);
}

/// <summary>
/// Which tables of a year document hold other rows in every month because source events are written into them. A year document keeps a table
/// filled in by hand in its first month only; an event goes to the month it happened in, so the first month alone would hide the others.
/// </summary>
public interface IMonthlyEventTables
{
    /// <summary>The event tables of a document and their months.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="snapshot">Version of the period on screen.</param>
    /// <param name="year">Year of that period.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see cref="MonthlyEventTables.None"/> without a command when the version has no table for the whole year or no table without months.</returns>
    public Task<MonthlyEventTables> ReadAsync(long documentId, TemplateVersionSnapshot snapshot, int year, CancellationToken ct);
}
