// src/Ecr.Infrastructure/Jobs/RowMonthFillJob.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Runs <see cref="RowMonthFill"/> with progress on the jobs page; a stopped job is queued again by the next start.</summary>
public sealed class RowMonthFillJob(EcrDbContext db, IMetadataCache metadata, IBackgroundJobScheduler jobs, ILogger<RowMonthFillJob> logger)
    : IRowMonthFillJob
{
    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        await new RowMonthFill(db, metadata, jobs, logger).RunAsync(ct).ConfigureAwait(false);
        await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
    }
}
