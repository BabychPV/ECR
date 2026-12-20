// src/Ecr.Infrastructure/Integration/NotificationOutboxStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Integration;

/// <summary>Notification queue on top of <c>itg.NotificationOutbox</c>.</summary>
/// <remarks>
/// ⚠ There is deliberately NO own <c>SaveChanges</c> here: the event must land in the same
/// commit as the change that produced it. Otherwise the system sends an email about
/// a submission that did not happen.
/// </remarks>
public sealed class NotificationOutboxStore(EcrDbContext db, IClock clock) : INotificationOutbox
{
    /// <inheritdoc />
    public Task EnqueueAsync(
        string eventCode, string subject, string body, string? recipients, CancellationToken ct)
    {
        db.NotificationOutbox.Add(
            new NotificationOutboxItem(eventCode, subject, body, recipients, clock.UtcNow));

        return Task.CompletedTask;
    }
}
