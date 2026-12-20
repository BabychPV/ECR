// src/Ecr.Api/Errors/EcrProblemDetails.cs

using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Errors;

/// <summary>
/// API error. Extends the standard <see cref="ProblemDetails"/> with a code and
/// machine-readable details: the client must distinguish causes rather than parse text.
/// </summary>
/// <remarks>
/// ⛔ Типізовані властивості <b>не серіалізуються</b>. У тілі відповіді код і
/// подробиці лежать ПЛОСКО — так вимагає <c>application/problem+json</c>
/// (RFC 9457 §3.2: члени-розширення є полями верхнього рівня). Без цієї
/// заборони той самий `errorCode` виходив у JSON двічі, а поруч зʼявлялося
/// беззмістовне для клієнта поле `extensions2` (`A7-15`) — форма, за якою
/// генератор клієнтських типів описав би контракт помилки неправильно.
/// </remarks>
public sealed class EcrProblemDetails : ProblemDetails
{
    /// <summary>Код із каталогу <see href="02-contracts.md#error-codes">#error-codes</see>.</summary>
    [JsonIgnore]
    public string ErrorCode { get; init; } = string.Empty;

    /// <summary>End-to-end request identifier for matching against logs.</summary>
    [JsonIgnore]
    public string CorrelationId { get; init; } = string.Empty;

    /// <summary>Code-specific details: conflicts, the list of forbidden cells, etc.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, object?>? Extensions2 { get; init; }
}
