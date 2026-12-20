// src/Ecr.Api/Errors/EcrProblemDetails.cs

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Errors;

/// <summary>
/// API error. Extends the standard <see cref="ProblemDetails"/> with a code and
/// machine-readable details: the client must distinguish causes rather than parse text.
/// </summary>
/// <remarks>
/// ⛔ Typed properties are <b>not serialized</b>. In the response body the code and
/// details sit FLAT — as <c>application/problem+json</c> requires
/// (RFC 9457 §3.2: extension members are top-level fields). Without this
/// ban the same `errorCode` appeared in the JSON twice, with a meaningless
/// `extensions2` field next to it (`A7-15`) — a shape from which
/// a client type generator would describe the error contract incorrectly.
/// </remarks>
public sealed class EcrProblemDetails : ProblemDetails
{
    /// <summary>Code from the catalog <see href="02-contracts.md#error-codes">#error-codes</see>.</summary>
    [JsonIgnore]
    public string ErrorCode { get; init; } = string.Empty;

    /// <summary>End-to-end request identifier for matching against logs.</summary>
    [JsonIgnore]
    public string CorrelationId { get; init; } = string.Empty;

    /// <summary>Code-specific details: conflicts, the list of forbidden cells, etc.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, object?>? Extensions2 { get; init; }
}
