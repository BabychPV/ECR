using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ecr.Application.Ports;

/// <summary>
/// "Get the newest values of the source" of one document and month, asked for by a person: reads the sources that feed the month, writes the
/// values into this document and lets its recalculation follow. While it waits or runs, submit and approval of the document are refused
/// (<see cref="CascadePendingReason.SourceRefresh"/>).
/// </summary>
/// <remarks>The reading itself is shared: one collection per source and month, whoever asked for it first.</remarks>
public interface ISourceRefreshJob : IBackgroundJob;

/// <summary>What to refresh.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="RequestedAt">When the person asked (UTC): what a source gave before that, less the reuse time, is not new enough.</param>
/// <param name="Awaited">
/// Jobs this refresh waits for, by the target of the queue: kept from step to step, so that a job that has ended is found by its id.
/// </param>
public sealed record SourceRefreshRequest(
    long DocumentId, int PeriodKey, DateTime RequestedAt, IReadOnlyDictionary<string, string>? Awaited = null)
{
    /// <summary>How many times the write has met a row that was being changed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Repeat { get; init; }

    /// <summary>When it was met last (UTC): what met it before is tried again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? BusyAt { get; init; }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Reads the payload of the queue.</summary>
    /// <param name="payload">Typed or JSON.</param>
    public static SourceRefreshRequest Parse(object? payload)
    {
        var request = payload as SourceRefreshRequest
                      ?? JsonSerializer.Deserialize<SourceRefreshRequest>(payload as string ?? JsonSerializer.Serialize(payload), Options);
        return request is { DocumentId: > 0, PeriodKey: > 0 }
            ? request with { RequestedAt = DateTime.SpecifyKind(request.RequestedAt, DateTimeKind.Utc) }
            : throw new InvalidOperationException("The refresh from the source names no document and month.");
    }

    /// <summary>The payload as the queue stores it.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Options);
}

/// <summary>Merge targets: a second press of the same document and month joins the first one.</summary>
public static class SourceRefreshTarget
{
    /// <summary>Document and month.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    public static string Of(long documentId, int periodKey)
        => string.Create(CultureInfo.InvariantCulture, $"doc{documentId}-p{periodKey}-source-refresh");

    /// <summary>The shared collection of one source for a time range, whoever asked for it.</summary>
    /// <param name="sourceEntityId">Source.</param>
    /// <param name="fromUtc">Start of the month (UTC, in the time zone of the project).</param>
    public static string OfCollection(int sourceEntityId, DateTime fromUtc)
        => string.Create(CultureInfo.InvariantCulture, $"refresh-e{sourceEntityId}-{fromUtc:yyyyMMddHHmm}");
}
