// src/Ecr.Infrastructure/Jobs/QuartzDelayedJobStore.cs
using System.Collections.Concurrent;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ D-582: довговічний слід відкладеної постановки Quartz (<c>itg.PendingDelayedJob</c>) — щоб автоперерахунок після
/// правки й ланки джерел, що чекали вікна злиття, пережили перезапуск процесу.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Життєвий цикл рядка: <see cref="SaveAsync"/> — ДО планування триґера; <see cref="UpdateAsync"/> — на кожному злитті
/// (тіло, ранній старт); <see cref="DeleteAsync"/> — коли задача стартує (<see cref="QuartzJobAdapter"/>) чи її знято
/// (скасування, витіснення); F372: for a job that is no recalculation, when its run is over. Що лишилось — <see cref="OrphansAsync"/> на старті процесу.
/// </para>
/// <para>
/// ⚠ Запити до бази — лише для задач, які цей процес справді записав (<see cref="Tracked"/>): звичайні постановки (формули
/// після PATCH, натискання) не отримують жодного зайвого походу до СУБД.
/// </para>
/// </remarks>
public sealed class QuartzDelayedJobStore(EcrDbContext db)
{
    /// <summary>Задачі цього процесу, що мають рядок (статично: планувальник scoped, а черга Quartz — на процес).</summary>
    private static readonly ConcurrentDictionary<string, byte> Tracked = new(StringComparer.Ordinal);

    /// <summary>
    /// F372: so many times a process may end while the same job runs. Then the job stays failed until a person starts it: it may be what ends the process.
    /// </summary>
    public const int MaxProcessEnds = 5;

    /// <summary>
    /// F372: so long the heartbeat of a job of another server is silent before its job is queued here. After <see cref="Application.Ports.IJobProgressStore.StaleAfter"/>
    /// its row is closed, but the server may only have lost the database: its job runs on, and <see cref="KeepAsync"/> opens the row again.
    /// </summary>
    public static readonly TimeSpan OtherServerSilence = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How often a process has ended while the job ran. Only the stored payload has it, never the one a job gets: a request that joins the job writes a new
    /// payload, and the number would be gone.
    /// </summary>
    internal const string ProcessEndsProperty = "processEnds";

    /// <summary>Jobs that have failed for good here, but neither their state nor the end of their stored row could be written.</summary>
    private static readonly ConcurrentDictionary<string, byte> FailedUnwritten = new(StringComparer.Ordinal);

    /// <summary>Whether the job has failed for good in this process, and the database does not know it (F372): then it is not one whose process has ended.</summary>
    /// <param name="jobId">The job.</param>
    internal static bool HasFailedHere(string jobId) => FailedUnwritten.ContainsKey(jobId);

    /// <summary>Jobs of another server that <see cref="OrphansAsync"/> has left, because that server may still come back.</summary>
    public int LeftForLater { get; private set; }

    /// <summary>Where the table is.</summary>
    internal string ConnectionString => db.Database.GetConnectionString() ?? throw new InvalidOperationException("The context has no connection string.");

    /// <summary>Чи має задача рядок, записаний цим процесом.</summary>
    /// <param name="jobId">Задача.</param>
    public static bool IsTracked(string jobId) => Tracked.ContainsKey(jobId);

    /// <summary>Записує відкладену постановку (до планування триґера).</summary>
    /// <param name="jobId">Задача.</param>
    /// <param name="jobCode">Код задачі.</param>
    /// <param name="payload">Тіло, JSON.</param>
    /// <param name="dueAt">Коли стартувати, UTC.</param>
    /// <param name="createdByUserId">Хто поставив.</param>
    /// <param name="utcNow">Зараз, UTC.</param>
    /// <param name="ct">Скасування.</param>
    public async Task SaveAsync(
        string jobId, string jobCode, string payload, DateTime dueAt, int? createdByUserId, DateTime utcNow, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobCode);
        ArgumentNullException.ThrowIfNull(payload);

        await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO itg.PendingDelayedJob (JobId, JobCode, Payload, DueAt, CreatedByUserId, Revision, CreatedAt)
                SELECT {jobId}, {jobCode}, {payload}, {dueAt}, {createdByUserId}, 0, {utcNow}
                WHERE NOT EXISTS (SELECT 1 FROM itg.PendingDelayedJob WHERE JobId = {jobId});
                """,
                ct)
            .ConfigureAwait(false);
        Tracked[jobId] = 0;
    }

    /// <summary>Злиття в задачу, що чекає: нове тіло і, для постановки без відкладення, ранній старт.</summary>
    /// <param name="jobId">Задача.</param>
    /// <param name="payload">Злите тіло; <c>null</c> — тіло не змінилось.</param>
    /// <param name="revision">Номер злиття (<see cref="QuartzPayloadMerges"/>); старіший запис новішого не затирає.</param>
    /// <param name="startNowAt">Момент раннього старту; <c>null</c> — старт не змінився.</param>
    /// <param name="ct">Скасування.</param>
    public async Task UpdateAsync(string jobId, string? payload, long revision, DateTime? startNowAt, CancellationToken ct)
    {
        if (!IsTracked(jobId) || (payload is null && startNowAt is null))
        {
            return;
        }

        if (payload is not null)
        {
            await db.Database.ExecuteSqlAsync(
                    $"""
                    UPDATE itg.PendingDelayedJob
                    SET Payload = CASE WHEN Payload LIKE N'%"processEnds":%'
                                       THEN JSON_MODIFY({payload}, '$.processEnds', CAST(JSON_VALUE(Payload, '$.processEnds') AS int))
                                       ELSE {payload} END,
                        Revision = {revision}
                    WHERE JobId = {jobId} AND Revision < {revision};
                    """,
                    ct)
                .ConfigureAwait(false);
        }

        if (startNowAt is { } now)
        {
            await db.Database.ExecuteSqlAsync(
                    $"UPDATE itg.PendingDelayedJob SET DueAt = {now} WHERE JobId = {jobId} AND DueAt > {now};", ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// F372: the service stops, and nobody has failed. A job of this process that is not over goes back to those that wait, so the next start does not take
    /// it for one that has ended the process.
    /// </summary>
    /// <param name="instanceId">This process.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many jobs.</returns>
    public Task<int> StoppingAsync(string instanceId, CancellationToken ct)
        => db.Database.ExecuteSqlAsync(
            $"""
            UPDATE j SET [State] = N'Queued', Attempt = NULL
            FROM itg.JobProgress AS j
            WHERE j.InstanceId = {instanceId} AND j.[State] IN (N'Queued', N'Running') AND j.Attempt IS NOT NULL
              AND EXISTS (SELECT 1 FROM itg.PendingDelayedJob AS p WHERE p.JobId = j.JobId);
            """,
            ct);

    /// <summary>F372: these jobs start only when a person says so, and their closed rows say why.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="payload">Its payload with the number of ends.</param>
    /// <param name="error">The reason, for the list of jobs.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>false</c> - it was so already.</returns>
    internal async Task<bool> GiveUpAsync(string jobId, string payload, string error, CancellationToken ct)
        => await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE itg.PendingDelayedJob SET Payload = {payload} WHERE JobId = {jobId} AND Payload <> {payload};
            UPDATE itg.JobProgress SET Error = {error} WHERE JobId = {jobId} AND [State] = N'Failed' AND ISNULL(Error, N'') <> {error};
            """,
            ct).ConfigureAwait(false) > 0;

    /// <summary>F372: a stored job that starts only when a person says so.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>null</c> - it is not stored, or it will be queued without anybody.</returns>
    internal async Task<PendingDelayedJobRow?> GivenUpAsync(string jobId, CancellationToken ct)
    {
        var row = await db.PendingDelayedJobs.AsNoTracking()
            .Where(p => p.JobId == jobId)
            .Select(p => new PendingDelayedJobRow(p.JobId, p.JobCode, p.Payload, p.DueAt, p.CreatedByUserId, true, false))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return row is null || QuartzDelayedJobRecovery.ProcessEndsOf(row.Payload) < MaxProcessEnds ? null : row;
    }

    /// <summary>F372: a person does not want a job that starts only when a person says so: it is cancelled, and its stored row goes.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="utcNow">Now, UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>false</c> - there is no such job, or somebody has started it.</returns>
    internal async Task<bool> DiscardAsync(string jobId, DateTime utcNow, CancellationToken ct)
        => await GivenUpAsync(jobId, ct).ConfigureAwait(false) is not null
           && await db.Database.ExecuteSqlAsync(
               $"""
               SET XACT_ABORT ON;
               BEGIN TRANSACTION;
               UPDATE itg.JobProgress SET [State] = N'Cancelled', Error = NULL, ErrorCode = NULL, [Percent] = 100, UpdatedAt = {utcNow}
               WHERE JobId = {jobId} AND [State] = N'Failed';
               IF @@ROWCOUNT > 0 DELETE FROM itg.PendingDelayedJob WHERE JobId = {jobId};
               COMMIT;
               """,
               ct).ConfigureAwait(false) > 0;

    /// <summary>
    /// F372: this process still runs the job, but its row may have been closed while the database did not answer here. Nobody has queued the job elsewhere
    /// as long as its stored row is there: then the row is open again.
    /// </summary>
    /// <remarks>
    /// A server that is queueing the job in this moment is not seen: then it runs twice, as it does after every end of a process.
    /// </remarks>
    /// <param name="jobId">The job.</param>
    /// <param name="instanceId">This process.</param>
    /// <param name="utcNow">Now, UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether the row was open, is open again, or belongs to the job another server has queued instead.</returns>
    internal async Task<StoredJobHold> KeepAsync(string jobId, string instanceId, DateTime utcNow, CancellationToken ct)
    {
        if (await ReopenAsync([jobId], instanceId, utcNow, ct).ConfigureAwait(false) > 0)
        {
            return StoredJobHold.OpenedAgain;
        }

        return await db.JobProgresses.AnyAsync(j => j.JobId == jobId && j.State == "Failed" && !db.PendingDelayedJobs.Any(p => p.JobId == jobId), ct)
            .ConfigureAwait(false)
            ? StoredJobHold.Taken
            : StoredJobHold.Open;
    }

    /// <summary>
    /// The same for the jobs that only wait here: they have no heartbeat of their own, and after a longer silence another server would queue them too.
    /// One that has run and waits for its next attempt is running, as before.
    /// </summary>
    /// <param name="jobIds">Jobs of this process that have a trigger or run now, a few hundred at most.</param>
    /// <param name="instanceId">This process.</param>
    /// <param name="utcNow">Now, UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many rows are open again.</returns>
    internal Task<int> ReopenAsync(IReadOnlyCollection<string> jobIds, string instanceId, DateTime utcNow, CancellationToken ct)
        => db.JobProgresses
            .Where(j => jobIds.Contains(j.JobId) && j.State == "Failed" && j.InstanceId == instanceId && db.PendingDelayedJobs.Any(p => p.JobId == j.JobId))
            .ExecuteUpdateAsync(
                s => s.SetProperty(j => j.State, j => j.Attempt == null ? "Queued" : "Running")
                    .SetProperty(j => j.Error, (string?)null)
                    .SetProperty(j => j.ErrorCode, (string?)null)
                    .SetProperty(j => j.HeartbeatAt, utcNow)
                    .SetProperty(j => j.UpdatedAt, utcNow),
                ct);

    /// <summary>
    /// F372: a job has failed for good. Its state and the end of its stored row are one transaction: with the state alone it would look like a job whose
    /// process has ended, and run again.
    /// </summary>
    /// <param name="jobId">The job.</param>
    /// <param name="fail">Writes the state, in this context; it may be called again.</param>
    /// <returns>A task.</returns>
    internal async Task FailedAsync(string jobId, Func<Task> fail)
    {
        ArgumentNullException.ThrowIfNull(fail);
        if (!IsTracked(jobId))
        {
            await fail().ConfigureAwait(false);
            return;
        }

        FailedUnwritten[jobId] = 0;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
                await fail().ConfigureAwait(false);
                await db.Database.ExecuteSqlAsync($"DELETE FROM itg.PendingDelayedJob WHERE JobId = {jobId};").ConfigureAwait(false);
                await transaction.CommitAsync().ConfigureAwait(false);
            })
            .ConfigureAwait(false);
        Tracked.TryRemove(jobId, out _);
        FailedUnwritten.TryRemove(jobId, out _);
    }

    /// <summary>F372: from now on this process has the stored job.</summary>
    /// <param name="jobId">The job.</param>
    internal static void Take(string jobId) => Tracked[jobId] = 0;

    /// <summary>Задача стартувала або знята — рядок більше не потрібен.</summary>
    /// <param name="jobId">Задача.</param>
    /// <param name="ct">Скасування.</param>
    public async Task DeleteAsync(string jobId, CancellationToken ct)
    {
        if (!Tracked.TryRemove(jobId, out _))
        {
            return;
        }

        try
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.PendingDelayedJob WHERE JobId = {jobId};", ct)
                .ConfigureAwait(false);
            FailedUnwritten.TryRemove(jobId, out _);
        }
        catch
        {
            Tracked[jobId] = 0; // the row is still there: whoever tries again must not pass it by
            throw;
        }
    }

    /// <summary>
    /// Постановки, чий процес-власник зник, не стартувавши задачі; поставлену знову знімає <see cref="ReplaceAsync"/>.
    /// </summary>
    /// <param name="utcNow">Now, UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Постановки, які треба поставити знову.</returns>
    /// <remarks>
    /// <para>
    /// ⚠ Власника видно з <c>itg.JobProgress</c> тієї самої задачі (рядок-дзеркало пишеться ДО цього рядка):
    /// <list type="bullet">
    /// <item><c>Queued</c>/<c>Running</c> — задача жива деінде (інший інстанс) — не чіпаємо;</item>
    /// <item><c>Failed</c> без спроби (<c>Attempt IS NULL</c>) — прибирання на старті закрило чергу процесу, що зник, — ставимо знову;</item>
    /// <item><c>Failed</c> with an attempt, not a recalculation - the process ended while the job ran (F372), and it is queued again. One of another server
    /// only after <see cref="OtherServerSilence"/>;</item>
    /// <item>рядка прогресу немає (збірка без сховища прогресу) — так само ставимо знову;</item>
    /// <item>решта (<c>Succeeded</c>, <c>Cancelled</c>, <c>Failed</c> після старту) — задача вже стартувала чи її зняли, а рядок
    /// лишився (збій видалення) — видаляється БЕЗ повтору: виконана чи злита робота не повторюється.</item>
    /// </list>
    /// </para>
    /// <para>
    /// F347: the rows stay in the table. They used to be taken out of it before their jobs were queued, so when the database went away in the middle, they
    /// were in no table and in no queue.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<PendingDelayedJobRow>> OrphansAsync(DateTime utcNow, CancellationToken ct)
    {
        var (formulas, document, registry) = LostRecalculations.JobCodes;
        await db.Database.ExecuteSqlAsync(
                $"""
                DELETE p FROM itg.PendingDelayedJob AS p
                WHERE EXISTS (SELECT 1 FROM itg.JobProgress AS j
                              WHERE j.JobId = p.JobId AND j.[State] NOT IN (N'Queued', N'Running')
                                AND NOT (j.[State] = N'Failed' AND (j.Attempt IS NULL OR p.JobCode NOT IN ({formulas}, {document}, {registry}))));
                """,
                ct)
            .ConfigureAwait(false);

        // Another server, if its row has the name of one: the processes before this one on this machine are gone.
        var mine = JobProgressStore.CurrentInstanceId[..(JobProgressStore.CurrentInstanceId.LastIndexOf('/') + 1)];
        var silentSince = utcNow - OtherServerSilence;
        var orphans = await db.Database
            .SqlQuery<PendingDelayedJobRow>(
                $"""
                SELECT p.JobId, p.JobCode, p.Payload, p.DueAt, p.CreatedByUserId,
                       CAST(CASE WHEN EXISTS (SELECT 1 FROM itg.JobProgress AS r WHERE r.JobId = p.JobId AND r.Attempt IS NOT NULL) THEN 1 ELSE 0 END AS bit) AS Started,
                       CAST(CASE WHEN p.JobCode NOT IN ({formulas}, {document}, {registry})
                                  AND EXISTS (SELECT 1 FROM itg.JobProgress AS o
                                              WHERE o.JobId = p.JobId AND LEFT(o.InstanceId, {mine.Length}) <> {mine} AND o.HeartbeatAt > {silentSince})
                                 THEN 1 ELSE 0 END AS bit) AS MayComeBack
                FROM itg.PendingDelayedJob AS p
                WHERE NOT EXISTS (SELECT 1 FROM itg.JobProgress AS j
                                  WHERE j.JobId = p.JobId AND j.[State] IN (N'Queued', N'Running'))
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⚠ L3-01: SqlQuery в ad-hoc тип оминає конвертер UTC — строк приходить Unspecified.
        LeftForLater = orphans.RemoveAll(r => r.MayComeBack);
        return [.. orphans.Select(r => r with { DueAt = DateTime.SpecifyKind(r.DueAt, DateTimeKind.Utc) }).OrderBy(r => r.DueAt)];
    }

    /// <summary>
    /// Deletes the row of an orphan, if the job it became has a row of its own and does not run yet: one that runs may have read the data before.
    /// </summary>
    /// <param name="jobId">The job of the process that is gone.</param>
    /// <param name="newJobId">The job in the queue of this process.</param>
    /// <param name="processEnds">How often a process has ended while the job ran: the new row takes it over.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>false</c> - the row stays.</returns>
    public async Task<bool> ReplaceAsync(string jobId, string newJobId, int processEnds, CancellationToken ct)
    {
        if (processEnds > 0)
        {
            await db.Database.ExecuteSqlAsync(
                    $"""
                    UPDATE itg.PendingDelayedJob SET Payload = JSON_MODIFY(Payload, '$.processEnds', {processEnds})
                    WHERE JobId = {newJobId} AND LEFT(Payload, 1) = NCHAR(123)
                      AND CASE WHEN Payload LIKE N'%"processEnds":%' THEN CAST(JSON_VALUE(Payload, '$.processEnds') AS int) ELSE 0 END < {processEnds};
                    """,
                    ct)
                .ConfigureAwait(false);
        }

        return await db.Database.ExecuteSqlAsync(
                $"""
                DELETE FROM itg.PendingDelayedJob
                WHERE JobId = {jobId} AND EXISTS (SELECT 1 FROM itg.PendingDelayedJob AS n WHERE n.JobId = {newJobId})
                  AND NOT EXISTS (SELECT 1 FROM itg.JobProgress AS j WHERE j.JobId = {newJobId} AND j.[State] = N'Running');
                """,
                ct)
            .ConfigureAwait(false) > 0
        || !await db.PendingDelayedJobs.AnyAsync(p => p.JobId == jobId, ct).ConfigureAwait(false);
    }

    /// <summary>Forgets what a failed attempt to queue left in the context: the next save would write it.</summary>
    internal void Forget() => db.ChangeTracker.Clear();
}

/// <summary>Осиротіла відкладена постановка (<see cref="QuartzDelayedJobStore.OrphansAsync"/>).</summary>
/// <param name="JobId">Задача процесу, що зник.</param>
/// <param name="JobCode">Код задачі.</param>
/// <param name="Payload">Злите тіло.</param>
/// <param name="DueAt">Коли мала стартувати, UTC.</param>
/// <param name="CreatedByUserId">Хто поставив.</param>
/// <param name="Started">It ran when its process ended.</param>
/// <param name="MayComeBack">It is a job of another server, which was heard of not long ago.</param>
public sealed record PendingDelayedJobRow(string JobId, string JobCode, string Payload, DateTime DueAt, int? CreatedByUserId, bool Started, bool MayComeBack);

/// <summary>Whose the job is that this process runs (<see cref="QuartzDelayedJobStore.KeepAsync"/>).</summary>
internal enum StoredJobHold
{
    /// <summary>Nobody has closed its row.</summary>
    Open,

    /// <summary>Its row was closed as that of a process that is gone, and is open again.</summary>
    OpenedAgain,

    /// <summary>Another server has queued the job: it is no longer the one of this process.</summary>
    Taken,
}
