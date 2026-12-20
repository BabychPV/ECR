// src/Ecr.Application/Ports/IExternalEventIdSource.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §1, §3): default query text for the stream view's rows (<see cref="IExternalTableSource"/>)
/// and its default time column. ✎ fx-calc-streams-live-ready (AC-2): there is no separate read of the raw view's IDs any more — ID reconciliation
/// goes through the same stream query as the row read (<c>CalcSubjectSyncHandler</c>).
/// </summary>
/// <remarks>⛔ READ only (<c>D-44</c>): the adapter executes only <c>SELECT</c>.</remarks>
public interface IExternalEventIdSource
{
    /// <summary>Transport implemented by the adapter.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>Time column by which the view is filtered by default, when the stream did not name its own.</summary>
    public string DefaultRangeColumn { get; }

    /// <summary>
    /// Text of the view-row query for <see cref="IExternalTableSource"/>: bounds — <c>@PeriodStart</c> (inclusive) and
    /// <c>@PeriodEnd</c> (exclusive) by <paramref name="rangeColumn"/>; with <paramref name="modifiedColumn"/> — also
    /// <c>@Modified</c> (only those changed after the watermark).
    /// </summary>
    /// <param name="view">View name.</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="modifiedColumn">Watermark column; <c>null</c> — without a change filter.</param>
    public string ViewQuery(string view, string rangeColumn, string? modifiedColumn);

    /// <summary>
    /// ✎ PERF-3 (calc-perf audit): text of a query for ONLY the event ID column of the default view within the same bounds as
    /// <see cref="ViewQuery"/> without a watermark (<c>@PeriodStart</c> inclusive, <c>@PeriodEnd</c> exclusive by
    /// <paramref name="rangeColumn"/>) — for the sync's ID reconciliation when full rows are needed only from the delta. <c>null</c> — the adapter
    /// cannot do projection, the reconciliation reads <see cref="ViewQuery"/> entirely.
    /// </summary>
    /// <remarks>
    /// ⛔ The same rows as <see cref="ViewQuery"/> (the same filter, without a watermark): otherwise an event that is not in the projection
    /// would be considered deleted. Row order is not needed.
    /// </remarks>
    /// <param name="view">View name.</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="idColumn">Stream event ID column.</param>
    public string? IdQuery(string view, string rangeColumn, string idColumn) => null;

    /// <summary>
    /// ✎ integ-pi-read-architecture: text of a change PROBE — only "ID, change time" of the events of the table <paramref name="from"/> (as in the stream's own
    /// query) within the bounds <c>@PeriodStart</c> (inclusive) and <c>@PeriodEnd</c> (exclusive) of the column <paramref name="rangeColumn"/>,
    /// with no other conditions. For AF event views this is the event header without attribute values — orders of magnitude cheaper than a full read.
    /// <c>null</c> — the adapter cannot do a probe, the sync reads each month in full.
    /// </summary>
    /// <param name="from">Table (name chain from the query, verified by parsing).</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="idColumn">Table ID column.</param>
    /// <param name="modifiedColumn">Table change time column.</param>
    public string? ProbeQuery(string from, string rangeColumn, string idColumn, string modifiedColumn) => null;

    /// <summary>
    /// ✎ integ-pi-read-architecture: text of ONE read of the table <paramref name="from"/> for local execution of the branches of the
    /// own query — only the columns <paramref name="columns"/> and the bounds <c>@PeriodStart</c> (inclusive) / <c>@PeriodEnd</c> (exclusive) of the column
    /// <paramref name="rangeColumn"/>, with no other conditions. <c>null</c> — the adapter cannot, the branches are read by the source one by one.
    /// </summary>
    /// <param name="from">Table (name chain from the query, verified by parsing).</param>
    /// <param name="rangeColumn">Time column.</param>
    /// <param name="columns">Columns.</param>
    public string? TableQuery(string from, string rangeColumn, IReadOnlyList<string> columns) => null;

    /// <summary>
    /// ✎ integ-calc-streams-live (review #1118 LOW-3): whether the query is overridden by a server settings key (for a stream —
    /// <c>Sql:CalcSubject:&lt;code&gt;</c>); then the adapter reads it rather than the query from the stream definition. By default — no.
    /// </summary>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="queryKey">Settings key.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// ✎ integ-pi-sync-own-query: fingerprint of the overridden query (<see cref="HasQueryOverrideAsync"/>) for the sync configuration signature —
    /// a change of the override text changes the fingerprint, and the sync re-reads the range in full. <c>null</c> — not overridden.
    /// By default — the override flag itself (an adapter that knows the text gives its hash; the text itself does not leave the port).
    /// </summary>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="queryKey">Settings key.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<string?> QueryOverrideStampAsync(int dataSourceId, string queryKey, CancellationToken ct)
        => await HasQueryOverrideAsync(dataSourceId, queryKey, ct).ConfigureAwait(false) ? "set" : null;
}
