// src/Ecr.Application/Ports/ICorrelationIdAccessor.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Correlation identifier of the current request — the one written to the log and
/// returned in <c>X-Correlation-Id</c> (BE-08).
/// </summary>
/// <remarks>
/// ⚠ A separate port, not <c>ICurrentUser.CorrelationId</c>: that one throws outside
/// a request, while the scheduler enqueues jobs also from background jobs (collection →
/// transfer), where there is no request. Here that is a legitimate state — <c>null</c>.
/// </remarks>
public interface ICorrelationIdAccessor
{
    /// <summary>Request correlation; <c>null</c> — a call outside an HTTP request.</summary>
    public string? CorrelationId { get; }
}
