using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IManualMarkProtection"/> over <see cref="OverrideMarkOwnerRepair"/>.</summary>
/// <remarks>
/// A connection of its own: the caller may be inside a transaction (a submission recalculates in its own one), and the marks
/// are moved whatever becomes of it. After a failure the next attempt waits for <see cref="Pause"/>: with a queue of jobs the
/// database would be asked by every one of them; until then they are refused at once and come back later.
/// </remarks>
public sealed class ManualMarkProtection(
    IServiceScopeFactory scopes, OverrideMarkRepairStatus status, ILogger<ManualMarkProtection> logger) : IManualMarkProtection, IDisposable
{
    /// <summary>Catalogue key of the refusal.</summary>
    public const string MessageKey = "err.ECR-DOC-4091.manualMarksNotMoved";

    private readonly SemaphoreSlim _one = new(1, 1);
    private long _nextAttempt = long.MinValue;

    /// <summary>Pause between the attempts after a failure.</summary>
    internal TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public Task EnsureAsync(CancellationToken ct) => status.Failed ? RunAsync(onlyIfFailed: true, ct) : Task.CompletedTask;

    /// <inheritdoc />
    public Task MoveAsync(CancellationToken ct) => RunAsync(onlyIfFailed: false, ct);

    /// <inheritdoc />
    public void Dispose() => _one.Dispose();

    private async Task RunAsync(bool onlyIfFailed, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (onlyIfFailed && !status.Failed)
            {
                return;
            }

            if (onlyIfFailed && Environment.TickCount64 < _nextAttempt)
            {
                throw Refusal();
            }

            await using var scope = scopes.CreateAsyncScope();
            status.Set(await new OverrideMarkOwnerRepair(scope.ServiceProvider.GetRequiredService<EcrDbContext>(), logger)
                .TryMoveAsync(ct).ConfigureAwait(false));
            if (status.Failed)
            {
                _nextAttempt = Environment.TickCount64 + (long)Pause.TotalMilliseconds;
                throw Refusal();
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private static ConcurrencyConflictException Refusal()
        => new(
            ErrorCodes.SheetBusy,
            "Manual values over formulas are not protected yet (see the health page); recalculation deferred, nothing is written.",
            new Dictionary<string, object?> { ["messageKey"] = MessageKey });
}
