using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal (E1, design §3): <see cref="IRecalcOutbox"/> on <c>itg.RecalcOutbox</c> plus its dispatcher.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Every intent is dispatched on its own: its own DI scope (a fresh <see cref="EcrDbContext"/>, so nothing one handler
/// leaves in the change tracker reaches another handler or the caller) and, with the queue in the database
/// (<see cref="IBackgroundJobScheduler.EnlistsInCallerTransaction"/>), its own transaction: the claim, the enqueues of the
/// handler and the «dispatched» mark commit together — exactly once; a failure rolls all of them back. Quartz: claim,
/// enqueue, mark; a crash in between repeats the intent after <see cref="Lease"/>, which is harmless because every handler
/// enqueue is coalesced. A failure — even of the «failed» mark itself — stops only its own intent. ⚠ A handler that returns
/// <see cref="RecalcIntentOutcome.Done"/> = <c>false</c> keeps what it did enqueue; the retry coalesces with the jobs still waiting.
/// </para>
/// <para>
/// ⛔ <c>UX_RecalcOutbox_Dedup</c>: while an intent is claimed, the same change may write a new intent with its key. When the
/// claimed one then fails, it is closed as superseded by the waiting one — same kind and key mean the same work
/// (<see cref="RecalcIntent"/>), and two waiting rows of one key are not allowed.
/// </para>
/// <para>
/// ⛔ Lock order: a change takes the queue first and writes its intent last; the dispatcher claims the intent first, because only its
/// payload says which jobs to queue. The two may therefore deadlock (error 1205) when a change holds the queue key of the job and writes
/// the key next to the claimed intent. Nothing is lost: each side is one transaction, the victim is rolled back whole and run again by
/// its execution strategy, and an intent that still fails keeps waiting for the next cycle.
/// </para>
/// <para>
/// Cost (AC-P): an idle cycle is ONE statement (<c>IX_RecalcOutbox_Pending</c>). A due intent adds two of the outbox (claim,
/// mark) plus those of its handler, up to <see cref="BatchSize"/> intents per cycle: linear in the DUE intents. In the
/// number of documents every intent is constant: a methodology publish (A3) only writes one intent per document and year of the
/// version's range with one statement, and each of them is dispatched in its own short transaction. Measured by
/// <c>RecalcOutboxRealHandlersTests</c>.
/// </para>
/// </remarks>
public sealed partial class RecalcOutbox(
    EcrDbContext db,
    IServiceScopeFactory scopes,
    IClock clock,
    ILogger<RecalcOutbox>? logger = null,

    // Knows which closed months an administrator has written into (AC-45). `null` - direct constructors in tests: none.
    IUnitOfWork? uow = null) : IRecalcOutbox
{
    /// <summary>Intents per dispatcher cycle.</summary>
    public const int BatchSize = 50;

    /// <summary>Dispatched rows deleted per purge statement.</summary>
    public const int PurgeBatchSize = 4000;

    /// <summary>From this attempt on, every failure is logged as an error for the admin.</summary>
    public const int AlertAttempts = 10;

    /// <summary>A new intent waits this long for the caller's fast path before the cycle may take it.</summary>
    public static readonly TimeSpan FastPathGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// An intent whose caller queues the recalculation itself (<see cref="AddForCallerAsync"/>) waits this long for it: a job that
    /// writes much asks for the recalculation at its end.
    /// </summary>
    public static readonly TimeSpan CallerGrace = TimeSpan.FromMinutes(1);

    /// <summary>How long a claim holds an intent (Quartz mode: a dispatcher that died releases it after this).</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>How long dispatched intents are kept when <see cref="RecalcOutboxService.RetentionKey"/> is not set.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    // The waiting row takes over the new payload: its own may be unreadable, and then the new change would never be done.
    // `changedAt`: another change relies on the row now, so it differs from what whoever stored it first has seen.
    private const string AddSql = """
        DECLARE @id bigint = (SELECT TOP (1) Id FROM itg.RecalcOutbox WITH (UPDLOCK, HOLDLOCK)
                              WHERE Kind = @kind AND DedupKey = @key AND DispatchedAt IS NULL AND ClaimedUntil IS NULL);
        IF @id IS NULL
        BEGIN
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
            VALUES (@kind, @key, @payload, @now, @available, 0);
            SET @id = CAST(SCOPE_IDENTITY() AS bigint);
        END
        ELSE
            UPDATE itg.RecalcOutbox
               SET PayloadJson = CASE WHEN ISJSON(@payload) = 1 THEN JSON_MODIFY(@payload, '$.changedAt', CONVERT(varchar(33), SYSUTCDATETIME(), 126)) ELSE @payload END
             WHERE Id = @id;
        SELECT @id AS Value;
        """;

    // The dispatcher and other changes write the same table meanwhile: the seek per key locks only the places of these parts.
    // The same part of an earlier publish still waits: it takes over the new payload. `changedAt` makes it different from the one a running
    // recalculation has seen (RecalculationJob.WaitingParts), and the periods settled for the earlier publish are to be done again. A part that
    // waited for its caller is due now: the caller does not close it any more.
    private const string AddDueSql = $"""
        {TakeOverSetSql}, AvailableAt = CASE WHEN t.Attempts = 0 AND t.AvailableAt > @now THEN @now ELSE t.AvailableAt END
        {TakeOverFromSql}
        INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
        SELECT @kind, n.k, n.p, @now, @now, 0
        {NewPartsSql}
        """;

    private const string AddForCallerSql = $"""
        DECLARE @stored TABLE (Id bigint NOT NULL, PayloadJson nvarchar(max) NOT NULL, TakenOver nvarchar(max) NULL, OfCaller bit NOT NULL);
        {TakeOverSetSql}
        OUTPUT inserted.Id, inserted.PayloadJson, deleted.PayloadJson, IIF(deleted.Attempts = 0 AND deleted.AvailableAt > @now, 1, 0) INTO @stored
        {TakeOverFromSql}
        INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
        OUTPUT inserted.Id, inserted.PayloadJson, NULL, 1 INTO @stored
        SELECT @kind, n.k, n.p, @now, @available, 0
        {NewPartsSql}
        SELECT Id, PayloadJson, TakenOver, OfCaller FROM @stored;
        """;

    // Nobody has claimed it and it still holds the work of the caller only.
    private const string DoneByCallerSql = """
        UPDATE t SET DispatchedAt = @now
        FROM OPENJSON(@tickets) WITH (i bigint, p nvarchar(max)) AS n
        JOIN itg.RecalcOutbox AS t ON t.Id = n.i
        WHERE t.DispatchedAt IS NULL AND t.ClaimedUntil IS NULL AND t.PayloadJson = n.p
        OPTION (LOOP JOIN);
        """;

    private const string TakeOverSetSql = """
        UPDATE t SET PayloadJson = CASE WHEN ISJSON(n.p) = 1 THEN JSON_MODIFY(n.p, '$.changedAt', CONVERT(varchar(33), SYSUTCDATETIME(), 126)) ELSE n.p END
        """;

    private const string TakeOverFromSql = """
        FROM OPENJSON(@parts) WITH (k nvarchar(200), p nvarchar(max)) AS n
        JOIN itg.RecalcOutbox AS t WITH (UPDLOCK, HOLDLOCK, FORCESEEK) ON t.Kind = @kind AND t.DedupKey = n.k
        WHERE t.DispatchedAt IS NULL AND t.ClaimedUntil IS NULL
        OPTION (LOOP JOIN);
        """;

    private const string NewPartsSql = """
        FROM OPENJSON(@parts) WITH (k nvarchar(200), p nvarchar(max)) AS n
        WHERE NOT EXISTS (SELECT 1 FROM itg.RecalcOutbox AS t WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                          WHERE t.Kind = @kind AND t.DedupKey = n.k AND t.DispatchedAt IS NULL AND t.ClaimedUntil IS NULL)
        OPTION (LOOP JOIN);
        """;

    private const string DueSql = """
        /* ecr:recalcoutbox-due */
        SELECT TOP (@batch) Id AS Value FROM itg.RecalcOutbox WITH (READPAST, READCOMMITTEDLOCK)
        WHERE DispatchedAt IS NULL AND AvailableAt <= @now AND (ClaimedUntil IS NULL OR ClaimedUntil < @now)
        ORDER BY AvailableAt, Id;
        """;

    // @force = 1 — the fast path right after the commit: before AvailableAt.
    private const string ClaimSql = """
        UPDATE o SET ClaimedUntil = @lease, Attempts = Attempts + 1
        OUTPUT inserted.Id, inserted.Kind, inserted.PayloadJson, inserted.Attempts
        FROM itg.RecalcOutbox o WITH (READPAST, UPDLOCK, ROWLOCK)
        WHERE o.Id = @id AND o.DispatchedAt IS NULL AND (o.ClaimedUntil IS NULL OR o.ClaimedUntil < @now)
          AND (@force = 1 OR o.AvailableAt <= @now);
        """;

    private const string MarkDispatchedSql =
        "UPDATE itg.RecalcOutbox SET DispatchedAt = @now, ClaimedUntil = NULL, LastError = @reason WHERE Id = @id;";

    // One statement, so no intent with this key can appear between the look for a twin and the update. Attempts is the fence:
    // a dispatcher whose lease expired never touches the claim of the next one.
    private const string MarkFailedSql = """
        UPDATE o SET
            ClaimedUntil = NULL, Attempts = @attempts, AvailableAt = @available,
            DispatchedAt = CASE WHEN twin.Id IS NULL THEN NULL ELSE @now END,
            LastError = CASE WHEN twin.Id IS NULL THEN @error
                             ELSE LEFT(CONCAT(N'Superseded by intent ', twin.Id, N'. ', @error), @max) END
        FROM itg.RecalcOutbox o
        OUTER APPLY (SELECT TOP (1) t.Id FROM itg.RecalcOutbox t WITH (UPDLOCK, HOLDLOCK)
                     WHERE t.Kind = o.Kind AND t.DedupKey = o.DedupKey AND t.Id <> o.Id
                       AND t.DispatchedAt IS NULL AND t.ClaimedUntil IS NULL) AS twin
        WHERE o.Id = @id AND o.DispatchedAt IS NULL AND o.Attempts <= @attempts;
        """;

    private const string PurgeSql = "DELETE TOP (@batch) FROM itg.RecalcOutbox WHERE DispatchedAt < @cutoff;";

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
                KindParameter(intent.Kind), new SqlParameter("@key", intent.DedupKey),
                new SqlParameter("@payload", intent.PayloadJson), new SqlParameter("@now", now),
                new SqlParameter("@available", now + FastPathGrace))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new RecalcIntentRef(ids.Single());
    }

    // varchar as the column: with a SQL collation an nvarchar value converts the column, and there is no seek on the key any more.
    private static SqlParameter KindParameter(string kind)
        => new("@kind", System.Data.SqlDbType.VarChar, RecalcOutboxItem.KindMaxLength) { Value = kind };

    /// <inheritdoc />
    public Task AddDueAsync(string kind, IReadOnlyList<RecalcIntent> parts, CancellationToken ct)
    {
        Check(kind, parts);
        return parts.Count == 0
            ? Task.CompletedTask
            : db.Database.ExecuteSqlRawAsync(AddDueSql, [KindParameter(kind), new SqlParameter("@now", clock.UtcNow), PartsParameter(parts)], ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RecalcIntentTicket>> AddForCallerAsync(
        string kind, IReadOnlyList<RecalcIntent> parts, IReadOnlyCollection<RecalcIntentTicket> held, CancellationToken ct)
        => StoreForCallerAsync(kind, parts, held, doesAllOfIt: true, ct);

    /// <summary><c>doesAllOfIt</c>: the caller queues all the work of the parts, so it also does what another caller has asked for with the same parts.</summary>
    private async Task<IReadOnlyList<RecalcIntentTicket>> StoreForCallerAsync(
        string kind, IReadOnlyList<RecalcIntent> parts, IReadOnlyCollection<RecalcIntentTicket> held, bool doesAllOfIt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(held);
        Check(kind, parts);
        if (parts.Count == 0)
        {
            return [];
        }

        var now = clock.UtcNow;
        var stored = await db.Database
            .SqlQueryRaw<StoredPart>(
                AddForCallerSql,
                KindParameter(kind), new SqlParameter("@now", now), new SqlParameter("@available", now + CallerGrace), PartsParameter(parts))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. stored.Where(s => s.TakenOver is null || held.Contains(new RecalcIntentTicket(s.Id, s.TakenOver))
                                    || (doesAllOfIt && s.OfCaller && SameWork(s.TakenOver, s.PayloadJson)))
                .Select(s => new RecalcIntentTicket(s.Id, s.PayloadJson)),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RecalcIntentTicket>> HoldForCallerAsync(
        IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            return [];
        }

        long[] ids = [.. targets.Select(t => t.DocumentId).Distinct()];
        var projects = await db.Documents.AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .Select(d => new { d.Id, d.ProjectId })
            .ToDictionaryAsync(d => d.Id, d => d.ProjectId, ct)
            .ConfigureAwait(false);

        // Whoever was allowed to change a closed month has its numbers calculated: the dispatcher would skip it as any closed month.
        // An edit queues the formulas of its own cells only, and the part says the month: an earlier edit of other cells is not done by it.
        return await StoreForCallerAsync(
                RecalcIntents.DocumentPeriods,
                [
                    .. targets.Where(t => projects.ContainsKey(t.DocumentId))
                        .GroupBy(t => (ProjectId: projects[t.DocumentId], Closed: uow?.BypassedClosedPeriod(t.PeriodKey.Value) == true))
                        .OrderBy(g => g.Key.ProjectId).ThenBy(g => g.Key.Closed)
                        .Select(g => RecalcIntents.ForDocumentPeriods(g.Key.ProjectId, g, g.Key.Closed)!),
                ],
                [], doesAllOfIt: false, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// F439: the payloads differ in the moment of the change at most. The recalculation this caller queues after its commit then does the work of the
    /// earlier caller too, and the earlier one cannot close the row any more.
    /// </summary>
    private static bool SameWork(string before, string after)
    {
        try
        {
            return JsonNode.DeepEquals(WithoutMoment(before), WithoutMoment(after));
        }
        catch (JsonException)
        {
            return string.Equals(before, after, StringComparison.Ordinal);
        }

        static JsonNode? WithoutMoment(string payload)
        {
            var node = JsonNode.Parse(payload);
            (node as JsonObject)?.Remove("changedAt");
            return node;
        }
    }

    /// <summary>
    /// A row the parts were written to; <c>TakenOver</c> is its payload before, when it was there already, and <c>OfCaller</c> tells that it still
    /// waited for the caller that stored it.
    /// </summary>
    private sealed record StoredPart(long Id, string PayloadJson, string? TakenOver, bool OfCaller);

    /// <inheritdoc />
    public async Task DoneByCallerAsync(IReadOnlyCollection<RecalcIntentTicket> tickets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tickets);
        if (tickets.Count == 0)
        {
            return;
        }

        try
        {
            await db.Database
                .ExecuteSqlRawAsync(
                    DoneByCallerSql,
                    [
                        new SqlParameter("@now", clock.UtcNow),
                        new SqlParameter("@tickets", System.Data.SqlDbType.NVarChar, -1)
                            { Value = JsonSerializer.Serialize(tickets.Select(t => new { i = t.Id, p = t.PayloadJson })) },
                    ],
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            LogNotClosed(_logger, tickets.Count, ex);
        }
    }

    private static void Check(string kind, IReadOnlyList<RecalcIntent> parts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(kind.Length, RecalcOutboxItem.KindMaxLength, nameof(kind));
    }

    private static SqlParameter PartsParameter(IReadOnlyList<RecalcIntent> parts)
        => new("@parts", System.Data.SqlDbType.NVarChar, -1)
            { Value = JsonSerializer.Serialize(parts.Select(p => new { k = p.DedupKey, p = p.PayloadJson })) };

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "{Count} recalculation intents could not be closed after their recalculation was queued; they are dispatched once more.")]
    private static partial void LogNotClosed(ILogger logger, int count, Exception exception);

    /// <inheritdoc />
    public Task<RecalcIntentOutcome?> DispatchNowAsync(RecalcIntentRef intent, CancellationToken ct)
        => DispatchAsync(intent.Id, force: true, ct);

    /// <summary>One dispatcher cycle: dispatches up to <see cref="BatchSize"/> due intents, one by one.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many intents were dispatched completely or closed.</returns>
    public async Task<int> DispatchOnceAsync(CancellationToken ct)
    {
        var due = await db.Database
            .SqlQueryRaw<long>(DueSql, new SqlParameter("@batch", BatchSize), new SqlParameter("@now", clock.UtcNow))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var done = 0;
        foreach (var id in due)
        {
            if (await DispatchAsync(id, force: false, ct).ConfigureAwait(false) is { Done: true })
            {
                done++;
            }
        }

        return done;
    }

    /// <summary>Deletes dispatched intents older than <see cref="Retention"/>, in portions.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Rows deleted.</returns>
    public Task<int> PurgeAsync(CancellationToken ct) => PurgeAsync(Retention, ct);

    /// <summary>Deletes dispatched intents older than <paramref name="retention"/>, in portions.</summary>
    /// <param name="retention">How long a dispatched intent is kept.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Rows deleted.</returns>
    public async Task<int> PurgeAsync(TimeSpan retention, CancellationToken ct)
    {
        var cutoff = clock.UtcNow - retention;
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

    /// <summary>Dispatches one intent in its own scope; throws only when <paramref name="ct"/> is cancelled.</summary>
    /// <returns>The handler outcome; <c>null</c> — not claimed.</returns>
    private async Task<RecalcIntentOutcome?> DispatchAsync(long id, bool force, CancellationToken ct)
    {
        Claimed? claimed = null;
        RecalcIntentOutcome? outcome = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<EcrDbContext>();

            // Assigned from scratch: the execution strategy may run it again after a transient failure.
            async Task RunAsync(CancellationToken token)
            {
                outcome = null;
                claimed = await ClaimAsync(context, id, force, token).ConfigureAwait(false);
                if (claimed is not { } row)
                {
                    return;
                }

                var handler = scope.ServiceProvider.GetServices<IRecalcIntentHandler>().FirstOrDefault(h => h.Kind == row.Kind)
                    ?? throw new InvalidOperationException($"No handler for recalculation intent kind '{row.Kind}'.");
                outcome = await handler.DispatchAsync(row.PayloadJson, token).ConfigureAwait(false);
                if (outcome.Done)
                {
                    await MarkDispatchedAsync(context, id, outcome.ClosedReason ?? outcome.Note, token).ConfigureAwait(false);
                }
                else
                {
                    // What the handler did enqueue stays (reported to the caller); the retry coalesces with it.
                    await MarkFailedAsync(context, row, "The handler did not enqueue every job of the intent.", token)
                        .ConfigureAwait(false);
                }
            }

            if (scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnlistsInCallerTransaction)
            {
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(RunAsync, ct).ConfigureAwait(false);
            }
            else
            {
                await RunAsync(ct).ConfigureAwait(false);
            }

            if (outcome?.ClosedReason is { } reason)
            {
                LogClosed(_logger, id, claimed!.Kind, reason);
            }
            else if (outcome?.Note is { } note)
            {
                LogNote(_logger, id, claimed!.Kind, note);
            }

            return outcome;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            await RecordFailureAsync(id, claimed, ex, ct).ConfigureAwait(false);
            return claimed is null ? null : new RecalcIntentOutcome(false);
        }
    }

    /// <summary>
    /// The «failed» mark after the attempt is over, in a fresh scope: the context of the attempt may be broken. A failure here
    /// is only logged — the intent is still pending (Database: the claim is rolled back; Quartz: its lease expires).
    /// </summary>
    private async Task RecordFailureAsync(long id, Claimed? claimed, Exception failure, CancellationToken ct)
    {
        if (claimed is null)
        {
            LogClaimFailed(_logger, id, failure);
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await MarkFailedAsync(
                    scope.ServiceProvider.GetRequiredService<EcrDbContext>(), claimed, failure.GetBaseException().Message, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            LogMarkFailed(_logger, id, claimed.Kind, failure.Message, ex);
        }
    }

    private async Task<Claimed?> ClaimAsync(EcrDbContext context, long id, bool force, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var rows = await context.Database
            .SqlQueryRaw<Claimed>(
                ClaimSql, new SqlParameter("@id", id), new SqlParameter("@now", now), new SqlParameter("@lease", now + Lease),
                new SqlParameter("@force", force))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows.SingleOrDefault();
    }

    private Task<int> MarkDispatchedAsync(EcrDbContext context, long id, string? reason, CancellationToken ct)
        => context.Database.ExecuteSqlRawAsync(
            MarkDispatchedSql,
            [
                new SqlParameter("@id", id), new SqlParameter("@now", clock.UtcNow),
                new SqlParameter("@reason", System.Data.SqlDbType.NVarChar, RecalcOutboxItem.ErrorMaxLength)
                    { Value = reason is null ? DBNull.Value : Truncate(reason) },
            ],
            ct);

    private async Task MarkFailedAsync(EcrDbContext context, Claimed row, string error, CancellationToken ct)
    {
        var text = Truncate(error);
        var now = clock.UtcNow;
        await context.Database
            .ExecuteSqlRawAsync(
                MarkFailedSql,
                [
                    new SqlParameter("@id", row.Id), new SqlParameter("@attempts", row.Attempts), new SqlParameter("@now", now),
                    new SqlParameter("@available", now + BackoffAfter(row.Attempts)), new SqlParameter("@error", text),
                    new SqlParameter("@max", RecalcOutboxItem.ErrorMaxLength),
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

    private static string Truncate(string text)
        => text.Length > RecalcOutboxItem.ErrorMaxLength ? text[..RecalcOutboxItem.ErrorMaxLength] : text;

    /// <summary>A claimed intent (columns of the claim <c>OUTPUT</c>).</summary>
    private sealed record Claimed(long Id, string Kind, string PayloadJson, int Attempts);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Recalculation intent {IntentId} could not be claimed; the dispatcher retries it.")]
    private static partial void LogClaimFailed(ILogger logger, long intentId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Recalculation intent {IntentId} ({Kind}) failed: {Error}. The failure could not be recorded; the intent stays pending.")]
    private static partial void LogMarkFailed(ILogger logger, long intentId, string kind, string error, Exception exception);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Recalculation intent {IntentId} ({Kind}) closed without a recalculation: {Reason}.")]
    private static partial void LogClosed(ILogger logger, long intentId, string kind, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recalculation intent {IntentId} ({Kind}) dispatched, but not as asked: {Note}.")]
    private static partial void LogNote(ILogger logger, long intentId, string kind, string note);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Recalculation intent {IntentId} ({Kind}) attempt {Attempts} failed: {Error}. It is retried after a backoff.")]
    private static partial void LogRetry(ILogger logger, long intentId, string kind, int attempts, string error);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Recalculation intent {IntentId} ({Kind}) still fails after {Attempts} attempts: {Error}. It stays pending and is retried every 10 minutes.")]
    private static partial void LogStillFailing(ILogger logger, long intentId, string kind, int attempts, string error);
}
