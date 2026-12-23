namespace Ecr.Application.Ports;

/// <summary>
/// Manual marks an older version left at another month than their value: until they are moved, no recalculation runs and no
/// archived project is opened, or a manual value would be overwritten.
/// </summary>
public interface IManualMarkProtection
{
    /// <summary>Before a recalculation. No command unless the move at the start failed; then it is tried again.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">The marks could not be moved: <c>409 ECR-DOC-4091</c>.</exception>
    public Task EnsureAsync(CancellationToken ct);

    /// <summary>Moves the marks now: before a year that came from the archive is opened. One command.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">The marks could not be moved: <c>409 ECR-DOC-4091</c>.</exception>
    public Task MoveAsync(CancellationToken ct);
}
