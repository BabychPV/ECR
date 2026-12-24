// src/Ecr.Application/Ports/IPublicationOrder.cs
namespace Ecr.Application.Ports;

/// <summary>
/// publish-both-at-once: a template version and a methodology published at the same moment. Each one connects result columns to what the
/// other has already committed, so without an order both could miss each other and the columns stayed empty until the nightly check.
/// </summary>
/// <remarks>
/// <para>
/// The lock belongs to the open transaction: the commit or the rollback gives it back. Take it right before the read it protects, and read
/// with a new command after it: under READ_COMMITTED_SNAPSHOT a command sees what was committed when it began.
/// </para>
/// <para>
/// ⛔ Order: the row of the template version first (<see cref="ITemplateVersionStore.LockVersionForUpdateAsync"/>), then this lock. A
/// publication of a methodology takes only this one and never the row of a template version; otherwise the two could wait for each other.
/// </para>
/// </remarks>
public interface IPublicationOrder
{
    /// <summary>A template publication, before it reads the published methodologies: alone.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">Waited too long; nothing is saved.</exception>
    public Task EnterTemplateAsync(CancellationToken ct);

    /// <summary>A methodology publication, before it reads the live tables: together with other methodologies.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">Waited too long; nothing is saved.</exception>
    public Task EnterMethodologyAsync(CancellationToken ct);
}
