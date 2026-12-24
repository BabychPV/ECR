// src/Ecr.Infrastructure/Jobs/RegistryUseCompletionJob.cs
using System.Text.Json;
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
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var work = new RegistryUseCompletionBackfill(db, reader, store, logger)
        {
            Report = (percent, token) => progress.ReportAsync(percent, null, token),
        };
        if (Parse(payload) is not { } task)
        {
            await work.RunAsync(ct).ConfigureAwait(false);
        }
        else if (await work.RefreshBoundAsync(task.TemplateVersionId, ct).ConfigureAwait(false) is null)
        {
            throw new JobDeferredException(RecalculationDocumentLock.DeferDelay, "The registry uses of all published versions are being recorded.");
        }

        await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
    }

    /// <summary>The template version named by the job; <c>null</c> - the work of a start.</summary>
    internal static RegistryUseTask? Parse(object? payload)
        => payload switch
        {
            null => null,
            RegistryUseTask typed => typed,
            string { Length: 0 } => null,
            _ => JsonSerializer.Deserialize<RegistryUseTask>(payload as string ?? JsonSerializer.Serialize(payload), Options)
                is { TemplateVersionId: > 0 } task
                ? task
                : null,
        };
}
