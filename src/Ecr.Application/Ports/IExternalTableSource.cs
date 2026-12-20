// src/Ecr.Application/Ports/IExternalTableSource.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Reading ONE reference table of an external SQL source in full by a configured query (FLERT, gas composition,
/// <c>D-476</c>): not a time series and not element attributes, but a snapshot of the reference that ECR mirrors.
/// </summary>
/// <remarks>
/// ⛔ READ only. The implementation runs the query in a transaction that it always rolls back, and writes nothing to the source
/// (<c>D-44</c>; guard <c>FlertReadOnlyAdapterTests</c>). The query text is configuration: the secrets channel, and in its
/// absence — the caller's <c>fallbackQuery</c> (a non-secret appsettings key). Neither exists — a refusal
/// <c>ECR-INT-0503</c> <c>.queryNotConfigured</c>.
/// </remarks>
public interface IExternalTableSource
{
    /// <summary>Transport implemented by the adapter.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>
    /// ✎ pi-sql-local-time: time zone in which the source driver gives time (the adapter converts it to UTC); <c>null</c> — the adapter
    /// does not convert time. Needed by the sync for forms written before the conversion and for time as text.
    /// </summary>
    public TimeZoneInfo? DriverZone => null;

    /// <summary>Runs the configured query <paramref name="queryKey"/> of the source and returns all rows (up to the ceiling).</summary>
    /// <param name="dataSourceId">Source (<c>ext.DataSource</c>).</param>
    /// <param name="queryKey">Query key in the settings channel, e.g. <c>Sql:CompositionQuery</c>.</param>
    /// <param name="fallbackQuery">Query text when the secrets channel has no key; <c>null</c> — secrets channel only.</param>
    /// <param name="maxRows">Row ceiling; more — <see cref="ExternalTable.Truncated"/>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Errors.BusinessRuleException">
    /// <c>ECR-INT-0503</c> — the source is unavailable, not configured or rejected by the address policy.
    /// </exception>
    public Task<ExternalTable> ReadTableAsync(
        int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct);

    /// <summary>
    /// ✎ integ-calc-subject: the same with query parameters (<c>@PeriodStart</c>, <c>@PeriodEnd</c> of the calculation subject) —
    /// values are passed as command parameters, not by substitution into the text.
    /// </summary>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="queryKey">Query key.</param>
    /// <param name="fallbackQuery">Query text when the settings channel has no key.</param>
    /// <param name="parameters">Parameters: name without <c>@</c> → value.</param>
    /// <param name="maxRows">Row ceiling.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="NotSupportedException">The adapter does not support parameters, but they were passed.</exception>
    public Task<ExternalTable> ReadTableAsync(
        int dataSourceId,
        string queryKey,
        string? fallbackQuery,
        IReadOnlyDictionary<string, object?> parameters,
        int maxRows,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.Count == 0
            ? ReadTableAsync(dataSourceId, queryKey, fallbackQuery, maxRows, ct)
            : throw new NotSupportedException($"Адаптер {Transport} не підтримує параметрів запиту таблиці.");
    }
}

/// <summary>Result of <see cref="IExternalTableSource.ReadTableAsync(int, string, string, int, CancellationToken)"/>.</summary>
/// <param name="Columns">Result column names in query order.</param>
/// <param name="Rows">Rows; values in the order of <paramref name="Columns"/>, <c>DBNull</c> → <c>null</c>.</param>
/// <param name="Truncated">At least one more row remained beyond the ceiling: the snapshot is INCOMPLETE.</param>
public sealed record ExternalTable(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<object?>> Rows,
    bool Truncated);
