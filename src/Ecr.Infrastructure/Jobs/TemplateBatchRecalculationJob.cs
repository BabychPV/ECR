// src/Ecr.Infrastructure/Jobs/TemplateBatchRecalculationJob.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Payload of <see cref="ITemplateBatchRecalculationJob"/>.</summary>
/// <param name="ProjectId">Project of every document.</param>
/// <param name="TemplateVersionId">
/// Lowest template version of the documents' instances in the year; every document of a batch has the same set of versions
/// in that year (the batching key of DESIGN §2), so the set-based prefetch reads one structure.
/// </param>
/// <param name="Year">Year recalculated.</param>
/// <param name="Mode">Mass path that planned the batch (<see cref="TemplateBatchModes"/>): it decides the per-document target.</param>
/// <param name="Template">Per-document request; only <c>DocumentId</c> differs between the documents.</param>
/// <param name="DocumentIds">Documents in queue order.</param>
/// <param name="FanOutParentJobId">
/// Parent of the schedule. Top-level on purpose: the queue's persisted column <c>FanOutParentJobId</c> reads
/// <c>$.fanOutParentJobId</c>, so the batch counts against the schedule's ceiling (D-561) and is cancelled with it.
/// </param>
/// <param name="Split">True for a planned batch: the job first splits it into chunks; a chunk runs inline.</param>
public sealed record TemplateBatchRecalculationRequest(
    int ProjectId,
    int TemplateVersionId,
    int Year,
    string Mode,
    RecalculationRequest Template,
    IReadOnlyList<long> DocumentIds,
    string? FanOutParentJobId,
    bool Split = true);

/// <summary>Mass paths that plan template batches.</summary>
public static class TemplateBatchModes
{
    /// <summary>Nightly schedule (<see cref="RecalculationJob.NightlyTargetOf"/> per document).</summary>
    public const string Nightly = "nightly";

    /// <summary>Queue target of the per-document job a batch document falls back to.</summary>
    /// <param name="mode">Mass path.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    public static string FallbackTargetOf(string mode, long documentId, int year)
        => mode switch
        {
            Nightly => RecalculationJob.NightlyTargetOf(documentId, year),
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown template batch mode."),
        };
}

/// <summary>Settings of <see cref="TemplateBatchRecalculationJob"/> (<c>Jobs:Recalculation:TemplateBatch:*</c>).</summary>
public sealed class TemplateBatchOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Jobs:Recalculation:TemplateBatch";

    /// <summary>Most documents in one chunk (decision Q4: 200).</summary>
    public int Size { get; init; } = 200;

    /// <summary>
    /// Fewest chunks a planned batch is split into (capped by its document count). Default: the schedule's ceiling
    /// <c>Jobs:Recalculation:FanOutMaxConcurrency</c>, so a batch keeps the parallelism of the per-document children it
    /// replaces and never exceeds the ceiling (each chunk is one child of the schedule).
    /// </summary>
    public int Spread { get; init; } = 4;

    /// <summary>Time a chunk computes before it hands the rest over to a continuation (below the worker's 30 min limit).</summary>
    public TimeSpan TimeBudget { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Extra in-batch attempts of a failed document before it falls back to its own per-document job.</summary>
    public int RetryAloneMax { get; init; } = 1;

    /// <summary>Reads the settings; a missing or invalid value keeps its default.</summary>
    /// <param name="configuration">Configuration.</param>
    public static TemplateBatchOptions From(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(SectionName);
        var defaults = new TemplateBatchOptions();
        return new TemplateBatchOptions
        {
            Size = Positive(section["Size"]) ?? defaults.Size,
            Spread = Positive(section["Spread"])
                     ?? Positive(configuration["Jobs:Recalculation:FanOutMaxConcurrency"])
                     ?? defaults.Spread,
            TimeBudget = TimeSpan.TryParse(section["TimeBudget"], CultureInfo.InvariantCulture, out var budget)
                         && budget > TimeSpan.Zero
                ? budget
                : defaults.TimeBudget,
            RetryAloneMax = int.TryParse(section["RetryAloneMax"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var retry)
                            && retry >= 0
                ? retry
                : defaults.RetryAloneMax,
        };
    }

    private static int? Positive(string? text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 1 ? value : null;
}

/// <summary>Chunking and queue targets of template batches (pure).</summary>
public static class TemplateBatchPlan
{
    /// <summary>
    /// Splits <paramref name="documentIds"/> into <c>max(ceil(n / size), min(spread, n))</c> chunks of near-equal size,
    /// keeping the order.
    /// </summary>
    /// <param name="documentIds">Documents.</param>
    /// <param name="size">Most documents per chunk.</param>
    /// <param name="spread">Fewest chunks.</param>
    public static IReadOnlyList<IReadOnlyList<long>> Chunks(IReadOnlyList<long> documentIds, int size, int spread)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(spread, 1);

        var n = documentIds.Count;
        if (n == 0)
        {
            return [];
        }

        var count = Math.Max((n + size - 1) / size, Math.Min(spread, n));
        var chunks = new List<IReadOnlyList<long>>(count);
        var start = 0;
        for (var i = 0; i < count; i++)
        {
            var length = (n - start) / (count - i);
            chunks.Add([.. documentIds.Skip(start).Take(length)]);
            start += length;
        }

        return chunks;
    }

    /// <summary>
    /// Queue target of a batch: the first document keeps two batches apart (documents of different batches are disjoint, a
    /// planned batch and its first chunk differ by the suffix), so coalescing never merges two batches.
    /// </summary>
    /// <param name="request">Batch.</param>
    public static string TargetOf(TemplateBatchRecalculationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var head = string.Create(
            CultureInfo.InvariantCulture, $"project{request.ProjectId}-v{request.TemplateVersionId}-y{request.Year}-{request.Mode}");
        return head + string.Create(
            CultureInfo.InvariantCulture, $"-{(request.Split ? "plan" : "chunk")}-d{request.DocumentIds[0]}");
    }
}

/// <summary>
/// Runs <see cref="ITemplateBatchRecalculationJob"/>: a planned batch is split into chunks; a chunk recalculates its
/// documents one by one, each through the per-document <see cref="IRecalculationJob"/> in its own scope, so the results are
/// exactly those of the per-document jobs it replaces (the set-based prefetch of PR5 drops in behind this shell later).
/// </summary>
/// <param name="scopes">Scope per document: the per-document job keeps its own context and caches.</param>
/// <param name="jobs">Queue (chunks, continuation, per-document fallback).</param>
/// <param name="options">Settings.</param>
/// <param name="clock">Clock of the time budget.</param>
/// <param name="logger">Log.</param>
public sealed partial class TemplateBatchRecalculationJob(
    IServiceScopeFactory scopes,
    IBackgroundJobScheduler jobs,
    TemplateBatchOptions options,
    Domain.Abstractions.IClock clock,
    ILogger<TemplateBatchRecalculationJob>? logger = null) : ITemplateBatchRecalculationJob
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = Parse(payload);
        if (request.DocumentIds.Count == 0)
        {
            return;
        }

        if (request.Split)
        {
            var chunks = TemplateBatchPlan.Chunks(request.DocumentIds, options.Size, options.Spread);
            if (chunks.Count > 1)
            {
                foreach (var chunk in chunks)
                {
                    await EnqueueChunkAsync(request, chunk, ct).ConfigureAwait(false);
                }

                LogSplit(_logger, request.ProjectId, request.TemplateVersionId, request.Year, request.DocumentIds.Count, chunks.Count);
                return;
            }
        }

        var started = clock.UtcNow;
        var done = 0;
        var fellBack = 0;
        for (var i = 0; i < request.DocumentIds.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            // The budget is checked BETWEEN documents: the rest goes to a continuation chunk, so one chunk never meets the
            // worker's MaxDuration (30 min) and the schedule's ceiling frees a slot between steps.
            if (i > 0 && clock.UtcNow - started >= options.TimeBudget)
            {
                await EnqueueChunkAsync(request, [.. request.DocumentIds.Skip(i)], ct).ConfigureAwait(false);
                LogContinued(_logger, request.ProjectId, request.TemplateVersionId, request.Year, i, request.DocumentIds.Count - i);
                break;
            }

            var documentId = request.DocumentIds[i];
            if (!await RunDocumentAsync(request, documentId, ct).ConfigureAwait(false))
            {
                await EnqueueFallbackAsync(request, documentId, ct).ConfigureAwait(false);
                fellBack++;
            }

            done++;
            await progress
                .ReportAsync(done * 100 / request.DocumentIds.Count, null, ct)
                .ConfigureAwait(false);
        }

        LogDone(_logger, request.ProjectId, request.TemplateVersionId, request.Year, done, fellBack);
    }

    /// <summary>One document, alone, in its own scope; false: it falls back to its own per-document job.</summary>
    private async Task<bool> RunDocumentAsync(TemplateBatchRecalculationRequest request, long documentId, CancellationToken ct)
    {
        var child = request.Template with { DocumentId = documentId, Year = request.Year };
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var scope = scopes.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    var job = scope.ServiceProvider.GetRequiredService<IRecalculationJob>();
                    await job.ExecuteAsync(child, NoProgress.Instance, ct).ConfigureAwait(false);
                }

                return true;
            }
            catch (Exception ex) when (ex is JobDeferredException or JobContinuedException)
            {
                // Document lock busy or a step continuation: the per-document job owns the wait and the next step.
                LogHandedOver(_logger, documentId, ex is JobDeferredException ? "deferred" : "continued");
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                // One document never fails the batch: retry alone, then its own job (its own state, retries and error).
                LogDocumentFailed(_logger, documentId, attempt + 1, ex);
                if (attempt >= options.RetryAloneMax)
                {
                    return false;
                }
            }
        }
    }

    private Task<string> EnqueueChunkAsync(
        TemplateBatchRecalculationRequest request, IReadOnlyList<long> chunk, CancellationToken ct)
    {
        var next = request with { DocumentIds = chunk, Split = false };
        return jobs.EnqueueCoalescedAsync<ITemplateBatchRecalculationJob>(
            TemplateBatchPlan.TargetOf(next), next, ct, createdByUserId: null);
    }

    private Task<string> EnqueueFallbackAsync(TemplateBatchRecalculationRequest request, long documentId, CancellationToken ct)
        => jobs.EnqueueCoalescedAsync<IRecalculationJob>(
            TemplateBatchModes.FallbackTargetOf(request.Mode, documentId, request.Year),
            request.Template with { DocumentId = documentId, Year = request.Year },
            ct,
            createdByUserId: null);

    private static TemplateBatchRecalculationRequest Parse(object? payload)
    {
        if (payload is TemplateBatchRecalculationRequest typed)
        {
            return typed;
        }

        var json = payload as string ?? JsonSerializer.Serialize(payload, PayloadOptions);
        return JsonSerializer.Deserialize<TemplateBatchRecalculationRequest>(json, PayloadOptions)
               ?? throw new InvalidOperationException("Template batch recalculation cannot be parsed: unknown payload shape.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Template batch: project {ProjectId}, template version {TemplateVersionId}, year {Year}: {Documents} documents split into {Chunks} chunks.")]
    private static partial void LogSplit(ILogger logger, int projectId, int templateVersionId, int year, int documents, int chunks);

    [LoggerMessage(Level = LogLevel.Information, Message = "Template batch: project {ProjectId}, template version {TemplateVersionId}, year {Year}: time budget reached after {Done} documents; {Left} continue in a new chunk.")]
    private static partial void LogContinued(ILogger logger, int projectId, int templateVersionId, int year, int done, int left);

    [LoggerMessage(Level = LogLevel.Information, Message = "Template batch: project {ProjectId}, template version {TemplateVersionId}, year {Year}: {Done} documents processed, {FellBack} handed to their own jobs.")]
    private static partial void LogDone(ILogger logger, int projectId, int templateVersionId, int year, int done, int fellBack);

    [LoggerMessage(Level = LogLevel.Information, Message = "Template batch: document {DocumentId} handed to its own job ({Reason}).")]
    private static partial void LogHandedOver(ILogger logger, long documentId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Template batch: document {DocumentId} failed (attempt {Attempt}).")]
    private static partial void LogDocumentFailed(ILogger logger, long documentId, int attempt, Exception exception);

    /// <summary>Per-document progress is not shown: the batch reports its own.</summary>
    private sealed class NoProgress : IJobProgress
    {
        public static readonly NoProgress Instance = new();

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
