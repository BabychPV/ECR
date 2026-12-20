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
/// <param name="Next">Cursor: index of the first document this execution runs (the earlier ones are done).</param>
/// <param name="Step">Cursor: payload of the next chain step of document <c>Next</c> (null: it starts from its request).</param>
public sealed record TemplateBatchRecalculationRequest(
    int ProjectId,
    int TemplateVersionId,
    int Year,
    string Mode,
    RecalculationRequest Template,
    IReadOnlyList<long> DocumentIds,
    string? FanOutParentJobId,
    bool Split = true,
    int Next = 0,
    string? Step = null);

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
/// <remarks>
/// ⛔ Review L #1412 (MED): on the DB queue the child scope is bound to THIS job's claim, so a document takes the queue path of
/// a per-document job: chain steps (PSS-04/D-561: one period per step, the document lock and the executor slot are released
/// between steps, the step is the duration unit) and parking of covered queued jobs of the same document (PSS-06). A step of
/// a document continues THE BATCH row (<see cref="JobContinuedException"/> with the cursor <c>Next</c>/<c>Step</c>), so a
/// crash or a lost lease never repeats documents already done. Without a claim (Quartz) a document runs whole, as a
/// per-document job does there.
/// </remarks>
/// <param name="scopes">Scope per document: the per-document job keeps its own context and caches.</param>
/// <param name="jobs">Queue (chunks, Quartz continuation, per-document fallback).</param>
/// <param name="options">Settings.</param>
/// <param name="clock">Clock of the time budget.</param>
/// <param name="logger">Log.</param>
/// <param name="lease">Claim of this job (DB queue); its after-settle list also takes the work of the document scopes.</param>
/// <param name="queue">Queue: continuation support and unparking at a document boundary.</param>
public sealed partial class TemplateBatchRecalculationJob(
    IServiceScopeFactory scopes,
    IBackgroundJobScheduler jobs,
    TemplateBatchOptions options,
    Domain.Abstractions.IClock clock,
    ILogger<TemplateBatchRecalculationJob>? logger = null,
    IJobLeaseContext? lease = null,
    IJobQueue? queue = null) : ITemplateBatchRecalculationJob
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private enum Outcome
    {
        Done,
        Continued,
        HandedOver,
    }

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

        var claim = lease?.Current;
        var inQueue = claim is not null && queue is { SupportsContinuation: true };
        var started = clock.UtcNow;
        var fellBack = 0;
        var count = request.DocumentIds.Count;
        for (var i = request.Next; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();

            // The budget is checked BETWEEN documents (at least one per execution): the rest continues, so one execution
            // never meets the worker's MaxDuration (30 min). On the DB queue the cursor goes into THIS row (settled with it,
            // nothing is done twice after a crash); without it (Quartz) into a new chunk.
            if (i > request.Next && clock.UtcNow - started >= options.TimeBudget)
            {
                LogContinued(_logger, request.ProjectId, request.TemplateVersionId, request.Year, i, count - i);
                if (inQueue)
                {
                    throw new JobContinuedException(Serialize(request with { Next = i, Step = null }), TimeSpan.Zero, 0);
                }

                await EnqueueChunkAsync(request, [.. request.DocumentIds.Skip(i)], ct).ConfigureAwait(false);
                break;
            }

            var documentId = request.DocumentIds[i];
            var step = i == request.Next ? request.Step : null;
            var (outcome, continued) = await RunDocumentAsync(request, documentId, step, claim, ct).ConfigureAwait(false);
            switch (outcome)
            {
                case Outcome.Continued:
                    // A chain step of the document is committed: the batch row continues with the document's next step; the
                    // document lock and the executor slot are free until the queue gives the row out again.
                    throw new JobContinuedException(
                        Serialize(request with { Next = i, Step = continued!.PayloadJson }), continued.Delay, continued.SettleThrough);
                case Outcome.HandedOver:
                    await EnqueueFallbackAsync(request, documentId, step, ct).ConfigureAwait(false);
                    fellBack++;
                    break;
                case Outcome.Done:
                default:
                    break;
            }

            // Document boundary: whatever the finished document parked and did not settle goes back to the queue now, not
            // at the end of the batch.
            if (inQueue && i < count - 1)
            {
                await queue!.UnparkAsync(claim!, ct).ConfigureAwait(false);
            }

            await progress.ReportAsync((i + 1) * 100 / count, null, ct).ConfigureAwait(false);
        }

        LogDone(_logger, request.ProjectId, request.TemplateVersionId, request.Year, count - request.Next, fellBack);
    }

    /// <summary>One document (or its next chain step), alone, in its own scope bound to this job's claim.</summary>
    private async Task<(Outcome Outcome, JobContinuedException? Continued)> RunDocumentAsync(
        TemplateBatchRecalculationRequest request, long documentId, string? step, JobClaimToken? claim, CancellationToken ct)
    {
        object child = step ?? (object)(request.Template with { DocumentId = documentId, Year = request.Year });
        for (var attempt = 0; ; attempt++)
        {
            var scope = scopes.CreateAsyncScope();
            try
            {
                if (claim is not null)
                {
                    scope.ServiceProvider.GetService<JobLeaseContext>()?.Bind(claim, allowsInPlaceContinuation: false);
                }

                var job = scope.ServiceProvider.GetRequiredService<IRecalculationJob>();
                await job.ExecuteAsync(child, NoProgress.Instance, ct).ConfigureAwait(false);
                return (Outcome.Done, null);
            }
            catch (JobContinuedException continued)
            {
                return (Outcome.Continued, continued);
            }
            catch (JobDeferredException)
            {
                // Document lock busy: the per-document job owns the wait (and the deferral ceiling).
                LogHandedOver(_logger, documentId, "deferred");
                return (Outcome.HandedOver, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                // One document never fails the batch: retry alone, then its own job (its own state, retries and error).
                LogDocumentFailed(_logger, documentId, attempt + 1, ex);
                if (attempt >= options.RetryAloneMax)
                {
                    return (Outcome.HandedOver, null);
                }
            }
            finally
            {
                await ReleaseScopeAsync(scope).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Work the document handed to "after its row settles" (purge of superseded runs outside the document lock) goes to THIS
    /// job's after-settle list with the scope it needs; without a claim it runs now. The scope is disposed after it.
    /// </summary>
    private async Task ReleaseScopeAsync(AsyncServiceScope scope)
    {
        var work = scope.ServiceProvider.GetService<JobLeaseContext>()?.TakeAfterSettle() ?? [];
        if (work.Count > 0 && lease?.TryRunAfterSettle(token => RunAndDisposeAsync(work, scope, token)) == true)
        {
            return;
        }

        await RunAndDisposeAsync(work, scope, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RunAndDisposeAsync(
        IReadOnlyList<Func<CancellationToken, Task>> work, AsyncServiceScope scope, CancellationToken ct)
    {
        try
        {
            foreach (var item in work)
            {
                try
                {
                    await item(ct).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // After-settle work never changes the fate of the job (the nightly pass is its safety net).
                catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
                {
                    LogAfterSettleFailed(_logger, ex);
                }
            }
        }
        finally
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
    }

    private Task<string> EnqueueChunkAsync(
        TemplateBatchRecalculationRequest request, IReadOnlyList<long> chunk, CancellationToken ct)
    {
        var next = request with { DocumentIds = chunk, Split = false, Next = 0, Step = null };
        return jobs.EnqueueCoalescedAsync<ITemplateBatchRecalculationJob>(
            TemplateBatchPlan.TargetOf(next), next, ct, createdByUserId: null);
    }

    private Task<string> EnqueueFallbackAsync(
        TemplateBatchRecalculationRequest request, long documentId, string? step, CancellationToken ct)
        => jobs.EnqueueCoalescedAsync<IRecalculationJob>(
            TemplateBatchModes.FallbackTargetOf(request.Mode, documentId, request.Year),
            (step is null ? null : JsonSerializer.Deserialize<RecalculationRequest>(step, PayloadOptions))
            ?? request.Template with { DocumentId = documentId, Year = request.Year },
            ct,
            createdByUserId: null);

    private static string Serialize(TemplateBatchRecalculationRequest request)
        => JsonSerializer.Serialize(request, PayloadOptions);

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

    [LoggerMessage(Level = LogLevel.Information, Message = "Template batch: project {ProjectId}, template version {TemplateVersionId}, year {Year}: time budget reached after document {Done}; {Left} continue.")]
    private static partial void LogContinued(ILogger logger, int projectId, int templateVersionId, int year, int done, int left);

    [LoggerMessage(Level = LogLevel.Information, Message = "Template batch: project {ProjectId}, template version {TemplateVersionId}, year {Year}: {Done} documents processed in this execution, {FellBack} handed to their own jobs.")]
    private static partial void LogDone(ILogger logger, int projectId, int templateVersionId, int year, int done, int fellBack);

    [LoggerMessage(Level = LogLevel.Information, Message = "Template batch: document {DocumentId} handed to its own job ({Reason}).")]
    private static partial void LogHandedOver(ILogger logger, long documentId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Template batch: document {DocumentId} failed (attempt {Attempt}).")]
    private static partial void LogDocumentFailed(ILogger logger, long documentId, int attempt, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Template batch: after-settle work of a document failed; the nightly pass repeats it.")]
    private static partial void LogAfterSettleFailed(ILogger logger, Exception exception);

    /// <summary>Per-document progress is not shown: the batch reports its own.</summary>
    private sealed class NoProgress : IJobProgress
    {
        public static readonly NoProgress Instance = new();

        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
