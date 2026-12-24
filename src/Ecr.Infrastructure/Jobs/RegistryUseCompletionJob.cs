// src/Ecr.Infrastructure/Jobs/RegistryUseCompletionJob.cs
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Runs <see cref="RegistryUseCompletionBackfill"/> with progress on the jobs page. A stopped or failed job loses nothing: the place is saved with
/// every version, and the next start (or "Restart" of the job) goes on from there.
/// </summary>
public sealed class RegistryUseCompletionJob(
    EcrDbContext db, PublishedRegistryUseReader reader, IRegistryUseStore store, ILogger<RegistryUseCompletionJob> logger)
    : IRegistryUseCompletionJob
{
    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        await new RegistryUseCompletionBackfill(db, reader, store, logger)
        {
            Report = (percent, token) => progress.ReportAsync(percent, null, token),
        }.RunAsync(ct).ConfigureAwait(false);
        await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
    }
}
