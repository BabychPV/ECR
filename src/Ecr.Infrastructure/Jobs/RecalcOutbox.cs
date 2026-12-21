using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal (E1, design §3): <see cref="IRecalcOutbox"/> on <c>ops.RecalcOutbox</c> plus its dispatcher.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Queue in the database (<see cref="IBackgroundJobScheduler.EnlistsInCallerTransaction"/>): the claim, the enqueues of
/// the handlers and the «dispatched» mark are ONE transaction — exactly once. Quartz: enqueue first, then mark; a crash in
/// between repeats the intent, which is harmless because every handler enqueue is coalesced.
/// </para>
/// <para>
/// Cost per cycle is constant in the number of documents and intents (AC-P): one claim of up to <see cref="BatchSize"/>
/// due rows (<c>IX_RecalcOutbox_Pending</c>), one mark of all dispatched rows; only failures cost a statement each.
/// </para>
/// <para>
/// A batch whose transaction fails as a whole (deadlock, doomed transaction) is retried intent by intent, each in its own
/// transaction, so one bad intent gets its backoff and does not hold back the others.
/// </para>
/// </remarks>
public sealed partial class RecalcOutbox(
    EcrDbContext db,
    IUnitOfWork uow,
    IBackgroundJobScheduler jobs,
    IEnumerable<IRecalcIntentHandler> handlers,
    IClock clock,
    ILogger<RecalcOutbox>? logger = null) : IRecalcOutbox
{
    /// <summary>Intents per dispatcher cycle.</summary>
    public const int BatchSize = 50;

    /// <summary>Dispatched rows deleted per purge statement.</summary>
    public const int PurgeBatchSize = 4000;

    /// <summary>From this attempt on, every failure is logged as an error for the admin.</summary>
    public const int AlertAttempts = 10;

    /// <summary>A new intent waits this long for the caller's fast path before the cycle may take it.</summary>
    public static readonly TimeSpan FastPathGrace = TimeSpan.FromSeconds(10);

    /// <summary>How long a claim holds an intent (Quartz mode: a dispatcher that died releases it after this).</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>How long dispatched intents are kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    private const string AddSql = """
        DECLARE @id bigint = (SELECT TOP (1) Id FROM ops.RecalcOutbox WITH (UPDLOCK, HOLDLOCK)
                              WHERE Kind = @kind AND DedupKey = @key AND DispatchedAt IS NULL AND ClaimedUntil IS NULL);
        IF @id IS NULL
        BEGIN
            INSERT INTO ops.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
            VALUES (@kind, @key, @payload, @now, @available, 0);
            SET @id = CAST(SCOPE_IDENTITY() AS bigint);
        END
        SELECT @id AS Value;
        """;

    private const string ClaimSet = "SET ClaimedUntil = @lease, Attempts = Attempts + 1 OUTPUT inserted.Id, inserted.Kind, inserted.PayloadJson, inserted.Attempts";

    private const string ClaimDueSql = $"""
        WITH due AS (
            SELECT TOP (@batch) * FROM ops.RecalcOutbox WITH (READPAST, UPDLOCK, ROWLOCK)
            WHERE DispatchedAt IS NULL AND AvailableAt <= @now AND (ClaimedUntil IS NULL OR ClaimedUntil < @now)
            ORDER BY AvailableAt, Id)
        UPDATE due {ClaimSet};
        """;

    private const string ClaimOneSql = $"""
        UPDATE o {ClaimSet}
        FROM ops.RecalcOutbox o WITH (READPAST, UPDLOCK, ROWLOCK)
        WHERE o.Id = @id AND o.DispatchedAt IS NULL AND (o.ClaimedUntil IS NULL OR o.ClaimedUntil < @now);
        """;

    private const string MarkDispatchedSql = """
        UPDATE ops.RecalcOutbox SET DispatchedAt = @now, ClaimedUntil = NULL, LastError = NULL
        WHERE Id IN (SELECT CAST([value] AS bigint) FROM OPENJSON(@ids));
        """;

    private const string MarkFailedSql = """
        UPDATE ops.RecalcOutbox SET ClaimedUntil = NULL, Attempts = @attempts, AvailableAt = @available, LastError = @error
        WHERE Id = @id AND DispatchedAt IS NULL;
        """;

    private const string PurgeSql = "DELETE TOP (@batch) FROM ops.RecalcOutbox WHERE DispatchedAt < @cutoff;";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Retry delay after the given number of failed attempts: 5 s, 30 s, 2 min, then every 10 min.</summary>
    /// <param name="attempts">Failed attempts so far (1 — the first failure).</param>
    public static TimeSpan BackoffAfter(int attempts) => Backoff[Math.Clamp(attempts - 1, 0, Backoff.Length - 1)];

    /// <inheritdoc />
    public async Task<RecalcIntentRef> AddAsync(RecalcIntent intent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentException.ThrowIfNullOrWhiteSpace(intent.Kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(intent.DedupKey);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(intent.Kind.Length, RecalcOutboxItem.KindMaxLength, nameof(intent));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(intent.DedupKey.Length, RecalcOutboxItem.DedupKeyMaxLength, nameof(intent));
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                $"Recalculation intent '{intent.Kind}' must be written inside the transaction of the change that needs it.");
        }

        var now = clock.UtcNow;
        var ids = await db.Database
            .SqlQueryRaw<long>(
                AddSql,
                new SqlParameter("@kind", intent.Kind), new SqlParameter("@key", intent.DedupKey),
                new SqlParameter("@payload", intent.PayloadJson), new SqlParameter("@now", now),
                new SqlParameter("@available", now + FastPathGrace))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new RecalcIntentRef(ids.Single());
    }

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome?> DispatchNowAsync(RecalcIntentRef intent, CancellationToken ct)
    {
        try
        {
            var outcomes = await DispatchAsync(ClaimOneSql, () => new SqlParameter("@id", intent.Id), ct).ConfigureAwait(false);
            return outcomes.Count == 1 ? outcomes[0] : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogFastPathFailed(_logger, intent.Id, ex);
            return null;
        }
    }

    /// <summary>One dispatcher cycle: dispatches up to <see cref="BatchSize"/> due intents.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many intents were dispatched completely.</returns>
    public async Task<int> DispatchOnceAsync(CancellationToken ct)
        => (await DispatchAsync(ClaimDueSql, () => new SqlParameter("@batch", BatchSize), ct).ConfigureAwait(false))
            .Count(o => o.Done);

    /// <summary>Deletes dispatched intents older than <see cref="Retention"/>, in portions.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Rows deleted.</returns>
    public async Task<int> PurgeAsync(CancellationToken ct)
    {
        var cutoff = clock.UtcNow - Retention;
        var total = 0;
        int deleted;
        do
        {
            deleted = await db.Database
                .ExecuteSqlRawAsync(PurgeSql, [new SqlParameter("@batch", PurgeBatchSize), new SqlParameter("@cutoff", cutoff)], ct)
                .ConfigureAwait(false);
            total += deleted;
        }
        while (deleted == PurgeBatchSize);

        return total;
    }

    private async Task<IReadOnlyList<RecalcIntentOutcome>> DispatchAsync(
        string claimSql, Func<SqlParameter> bind, CancellationToken ct)
    {
        // Quartz: no transaction — enqueue, then mark. Database: claim + enqueues + mark commit together.
        if (!jobs.EnlistsInCallerTransaction || db.Database.CurrentTransaction is not null)
        {
            return await CycleAsync(claimSql, bind, ct).ConfigureAwait(false);
        }

        List<Claimed> claimed = [];
        try
        {
            IReadOnlyList<RecalcIntentOutcome> outcomes = [];
            await uow.ExecuteInTransactionAsync(
                    async token => outcomes = await CycleAsync(claimSql, bind, token, claimed).ConfigureAwait(false), ct)
                .ConfigureAwait(false);
            return outcomes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException && claimed.Count > 0)
        {
            // The whole batch rolled back: intent by intent, each in its own transaction.
            LogBatchFailed(_logger, claimed.Count, ex);
            var outcomes = new List<RecalcIntentOutcome>();
            foreach (var row in claimed.ToList())
            {
                try
                {
                    await uow.ExecuteInTransactionAsync(
                            async token => outcomes.AddRange(await CycleAsync(
                                ClaimOneSql, () => new SqlParameter("@id", row.Id), token).ConfigureAwait(false)),
                            ct)
                        .ConfigureAwait(false);
                }
                catch (Exception one) when (one is not OperationCanceledException and not OutOfMemoryException)
                {
                    await MarkFailedAsync(row, one.Message, ct).ConfigureAwait(false);
                }
            }

            return outcomes;
        }
    }

    private async Task<IReadOnlyList<RecalcIntentOutcome>> CycleAsync(
        string claimSql, Func<SqlParameter> bind, CancellationToken ct, List<Claimed>? claimedSink = null)
    {
        var now = clock.UtcNow;
        var claimed = await db.Database
            .SqlQueryRaw<Claimed>(claimSql, bind(), new SqlParameter("@now", now), new SqlParameter("@lease", now + Lease))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        claimedSink?.Clear();
        claimedSink?.AddRange(claimed);

        var outcomes = new List<RecalcIntentOutcome>(claimed.Count);
        var done = new List<long>(claimed.Count);
        foreach (var row in claimed)
        {
            RecalcIntentOutcome outcome;
            string? error;
            try
            {
                var handler = handlers.FirstOrDefault(h => h.Kind == row.Kind)
                    ?? throw new InvalidOperationException($"No handler for recalculation intent kind '{row.Kind}'.");
                outcome = await handler.DispatchAsync(row.PayloadJson, ct).ConfigureAwait(false);
                error = outcome.Done ? null : "The handler did not enqueue every job of the intent.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                outcome = new RecalcIntentOutcome(false);
                error = ex.Message;
            }

            outcomes.Add(outcome);
            if (error is null)
            {
                done.Add(row.Id);
            }
            else
            {
                await MarkFailedAsync(row, error, ct).ConfigureAwait(false);
            }
        }

        if (done.Count > 0)
        {
            await db.Database
                .ExecuteSqlRawAsync(
                    MarkDispatchedSql,
                    [new SqlParameter("@now", clock.UtcNow), new SqlParameter("@ids", JsonSerializer.Serialize(done))],
                    ct)
                .ConfigureAwait(false);
        }

        return outcomes;
    }

    private async Task MarkFailedAsync(Claimed row, string error, CancellationToken ct)
    {
        var text = error.Length > RecalcOutboxItem.ErrorMaxLength ? error[..RecalcOutboxItem.ErrorMaxLength] : error;
        await db.Database
            .ExecuteSqlRawAsync(
                MarkFailedSql,
                [
                    new SqlParameter("@id", row.Id), new SqlParameter("@attempts", row.Attempts),
                    new SqlParameter("@available", clock.UtcNow + BackoffAfter(row.Attempts)), new SqlParameter("@error", text),
                ],
                ct)
            .ConfigureAwait(false);
        if (row.Attempts >= AlertAttempts)
        {
            LogStillFailing(_logger, row.Id, row.Kind, row.Attempts, text);
        }
        else
        {
            LogRetry(_logger, row.Id, row.Kind, row.Attempts, text);
        }
    }

    /// <summary>A claimed intent (columns of the claim <c>OUTPUT</c>).</summary>
    private sealed record Claimed(long Id, string Kind, string PayloadJson, int Attempts);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Recalculation intent {IntentId}: the fast path after the commit failed; the dispatcher retries it.")]
    private static partial void LogFastPathFailed(ILogger logger, long intentId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Recalculation outbox: a batch of {Count} intents rolled back as a whole; dispatching them one by one.")]
    private static partial void LogBatchFailed(ILogger logger, int count, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Recalculation intent {IntentId} ({Kind}) attempt {Attempts} failed: {Error}. It is retried after a backoff.")]
    private static partial void LogRetry(ILogger logger, long intentId, string kind, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Recalculation intent {IntentId} ({Kind}) still fails after {Attempts} attempts: {Error}. It stays pending and is retried every 10 minutes.")]
    private static partial void LogStillFailing(ILogger logger, long intentId, string kind, int attempts, string error);
}
