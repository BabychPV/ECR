// src/Ecr.Application/Ports/ICorrelationIdAccessor.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Ідентифікатор кореляції поточного запиту — той, що пишеться в лог і
/// повертається в <c>X-Correlation-Id</c> (BE-08).
/// </summary>
/// <remarks>
/// ⚠ A separate port, not <c>ICurrentUser.CorrelationId</c>: that one throws outside
/// a request, while the scheduler enqueues jobs also from background jobs (collection →
/// transfer), where there is no request. Here that is a legitimate state — <c>null</c>.
/// </remarks>
public interface ICorrelationIdAccessor
{
    /// <summary>Кореляція запиту; <c>null</c> — виклик поза HTTP-запитом.</summary>
    public string? CorrelationId { get; }
}
