using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// integ-recalc-self-heal (E1, design §2 group A1–A4): the intents of the changes whose recalculation used to be enqueued
/// only AFTER the commit, with nothing but a log line on failure. Each is now written in the change's transaction.
/// </summary>
public static class RecalcIntents
{
    /// <summary>A1: project recalculation after a version migration (<see cref="MigrationRecalculation"/>).</summary>
    public const string MigrationRecalc = "MigrationRecalc";

    /// <summary>A2: documents of periods that left <c>Scheduled</c> (<see cref="IOpenedPeriodRecalculation"/>).</summary>
    public const string OpenedPeriod = "OpenedPeriod";

    /// <summary>A3: the range of a published methodology version (<see cref="MethodologyPublishRecalculation"/>).</summary>
    public const string MethodologyPublished = "MethodologyPublished";

    /// <summary>A4: dependents of a source sheet approved or reopened (<see cref="ISourceApprovalChangeTrigger"/>).</summary>
    public const string SourceApproval = "SourceApproval";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A1 intent.</summary>
    /// <param name="projectId">Migrated project.</param>
    /// <param name="formulaTables">Tables whose formulas the migration added or changed (for the log).</param>
    /// <param name="requestedAt">When the migration committed.</param>
    public static RecalcIntent ForMigration(int projectId, int formulaTables, DateTime requestedAt)
        => Create(MigrationRecalc, Invariant($"project{projectId}"), new MigrationPayload(projectId, formulaTables, requestedAt));

    /// <summary>A2 intent.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="periodKeys">Periods that were opened.</param>
    public static RecalcIntent ForOpenedPeriods(int projectId, IEnumerable<int> periodKeys)
    {
        int[] keys = [.. periodKeys.Distinct().Order()];
        return Create(OpenedPeriod, Invariant($"project{projectId}:{string.Join(',', keys)}"), new OpenedPeriodPayload(projectId, keys));
    }

    /// <summary>A3 intent.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="versionId">The published version.</param>
    public static RecalcIntent ForMethodologyPublish(int methodologyId, int versionId)
        => Create(MethodologyPublished, Invariant($"version{versionId}"), new MethodologyPublishedPayload(methodologyId, versionId));

    /// <summary>A4 intent.</summary>
    /// <param name="documentId">Source document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="change">Approved or reopened.</param>
    /// <param name="userId">Who acted.</param>
    /// <param name="approvedOverride">Admin override «approved dependents too»; <c>null</c> — none.</param>
    public static RecalcIntent ForSourceApproval(
        long documentId, int sheetDefId, int periodKey, SourceApprovalChange change, int? userId,
        ApprovedRecalculationOverride? approvedOverride)
        => Create(
            SourceApproval,
            Invariant($"doc{documentId}:sheet{sheetDefId}:p{periodKey}:{change}:o{approvedOverride?.UserId}"),
            new SourceApprovalPayload(documentId, sheetDefId, periodKey, change, userId, approvedOverride));

    /// <summary>Reads a payload.</summary>
    /// <typeparam name="T">Payload type of the kind.</typeparam>
    /// <param name="json">Stored payload.</param>
    public static T Read<T>(string json)
        => JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidOperationException($"Empty {typeof(T).Name} payload.");

    private static RecalcIntent Create<T>(string kind, string key, T payload)
        => new(kind, key.Length <= 200 ? key : "sha:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))),
            JsonSerializer.Serialize(payload, Json));

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    /// <summary>A1 payload.</summary>
    public sealed record MigrationPayload(int ProjectId, int FormulaTables, DateTime RequestedAt);

    /// <summary>A2 payload.</summary>
    public sealed record OpenedPeriodPayload(int ProjectId, IReadOnlyList<int> PeriodKeys);

    /// <summary>A3 payload.</summary>
    public sealed record MethodologyPublishedPayload(int MethodologyId, int VersionId);

    /// <summary>A4 payload.</summary>
    public sealed record SourceApprovalPayload(
        long DocumentId, int SheetDefId, int PeriodKey, SourceApprovalChange Change, int? UserId,
        ApprovedRecalculationOverride? ApprovedOverride);
}

/// <summary>A1 handler: the coalesced project recalculation of <see cref="MigrationRecalculation"/>; a failure throws.</summary>
public sealed class MigrationRecalcIntentHandler(IBackgroundJobScheduler jobs, ILogger<MigrationRecalcIntentHandler> log)
    : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.MigrationRecalc;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.MigrationPayload>(payloadJson);
        var jobId = await MigrationRecalculation
            .EnqueueOrThrowAsync(jobs, log, p.RequestedAt, p.ProjectId, p.FormulaTables, ct)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(true, jobId);
    }
}

/// <summary>
/// A3 handler: <see cref="MethodologyPublishRecalculation.EnqueueAsync"/>; done only when nothing failed to queue. Its result
/// is the <see cref="PublishRecalculationOutcome"/> shown to the publisher.
/// </summary>
public sealed class MethodologyPublishedIntentHandler(
    IMethodologyStore methodologies,
    ICalculationBindingStore bindings,
    ICalculationTrigger trigger,
    ILogger<MethodologyPublishedIntentHandler> log) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.MethodologyPublished;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.MethodologyPublishedPayload>(payloadJson);
        var methodology = await methodologies.FindByVersionAsync(p.VersionId, ct).ConfigureAwait(false);
        if (methodology?.Versions.FirstOrDefault(v => v.Id == p.VersionId) is not { } version)
        {
            // The version is gone (draft discarded after a rollback is impossible; deleted later): nothing to recalculate.
            return new RecalcIntentOutcome(true);
        }

        var outcome = await MethodologyPublishRecalculation
            .EnqueueAsync(bindings, trigger, log, methodology, version, ct)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(!outcome.Failed && outcome.FailedPeriods == 0, outcome);
    }
}

/// <summary>Call-site steps of the outbox, so every change site reads the same way.</summary>
public static class RecalcOutboxSteps
{
    /// <summary>Inside the transaction: writes the intent; no outbox (direct constructor in tests) or no intent — nothing.</summary>
    /// <param name="outbox">Outbox; <c>null</c> — none.</param>
    /// <param name="intent">Intent; <c>null</c> — nothing to recalculate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored intent, or <c>null</c>.</returns>
    public static async Task<RecalcIntentRef?> TryAddAsync(this IRecalcOutbox? outbox, RecalcIntent? intent, CancellationToken ct)
        => outbox is null || intent is null ? null : await outbox.AddAsync(intent, ct).ConfigureAwait(false);

    /// <summary>
    /// After the commit: the fast path of the stored intent; without one — the old after-commit call (no outbox).
    /// </summary>
    /// <param name="outbox">Outbox; <c>null</c> — none.</param>
    /// <param name="intent">Stored intent; <c>null</c> — none was written.</param>
    /// <param name="withoutOutbox">The old after-commit enqueue, used only when no intent was written.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task AfterCommitAsync(this IRecalcOutbox? outbox, RecalcIntentRef? intent, Func<Task> withoutOutbox, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(withoutOutbox);
        return outbox is not null && intent is { } stored ? outbox.DispatchNowAsync(stored, ct) : withoutOutbox();
    }
}
