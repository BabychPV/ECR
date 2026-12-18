// src/Ecr.Infrastructure/Jobs/OutboxRetryJob.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Integration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>fx-notify-outbox-retry: періодичний прохід черги листів (stub для червоного тесту).</summary>
public sealed class OutboxRetryJob(OutboxDispatcher dispatcher) : IBackgroundJob
{
    /// <inheritdoc />
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        _ = dispatcher;
        return Task.CompletedTask;
    }
}
