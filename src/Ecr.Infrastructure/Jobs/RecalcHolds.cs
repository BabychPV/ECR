using System.Data;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal: the statements of <see cref="IRecalcOutbox.HoldAsync"/> and <see cref="IRecalcOutbox.ReleaseAsync"/>.
/// Static, because a change site inside the persistence layer has only its context and its clock.
/// </summary>
/// <remarks>
/// <para>
/// A held document-year is a part of <see cref="RecalcIntents.MethodologyDocument"/> WITHOUT a methodology: the gate of submit and
/// approval holds the document and its consumers for it as for a change of a source, without a time limit; a recalculation of the whole
/// document settles it (<c>RecalculationJob.WaitingParts</c>); its handler enqueues the cascade of the document-year.
/// </para>
/// <para>
/// ⛔ Only the change that INSERTED a row may take it away again, and only while nobody else needed the same row: a second change that
/// meets a waiting row clears its stamp, so the dispatcher does the work for both. The row of a publish is never taken over.
/// </para>
/// <para>Cost: one statement each, whatever the number of documents; the locks are only the places of these keys.</para>
/// </remarks>
internal static partial class RecalcHolds
{
    private const string HoldSql = """
        /* ecr:recalcoutbox-hold */
        UPDATE t SET PayloadJson = CASE WHEN ISJSON(t.PayloadJson) = 1
            THEN JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(t.PayloadJson,
                     '$.changedAt', CONVERT(varchar(33), SYSUTCDATETIME(), 126)),
                     '$.settledPeriodKeys', NULL),
                     '$.stamp', CASE WHEN JSON_VALUE(t.PayloadJson, '$.stamp') = @stamp THEN @stamp END)
            ELSE n.p END
        FROM OPENJSON(@parts) WITH (k nvarchar(200), p nvarchar(max)) AS n
        JOIN itg.RecalcOutbox AS t WITH (UPDLOCK, HOLDLOCK, FORCESEEK) ON t.Kind = @kind AND t.DedupKey = n.k
        WHERE t.DispatchedAt IS NULL AND t.ClaimedUntil IS NULL
        OPTION (LOOP JOIN);
        INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
        SELECT @kind, n.k, JSON_MODIFY(n.p, '$.stamp', @stamp), @now, @available, 0
        FROM OPENJSON(@parts) WITH (k nvarchar(200), p nvarchar(max)) AS n
        WHERE NOT EXISTS (SELECT 1 FROM itg.RecalcOutbox AS t WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                          WHERE t.Kind = @kind AND t.DedupKey = n.k AND t.DispatchedAt IS NULL AND t.ClaimedUntil IS NULL)
        ORDER BY n.k
        OPTION (LOOP JOIN);
        """;

    // Deleted, not marked: a collection from PI holds and releases its documents every few minutes, and nobody needs that history.
    private const string ReleaseSql = """
        /* ecr:recalcoutbox-release */
        DELETE t
        FROM OPENJSON(@keys) WITH (k nvarchar(200) '$') AS n
        JOIN itg.RecalcOutbox AS t WITH (READPAST, UPDLOCK, ROWLOCK, FORCESEEK) ON t.Kind = @kind AND t.DedupKey = n.k
        WHERE t.DispatchedAt IS NULL AND t.ClaimedUntil IS NULL
          AND CASE WHEN ISJSON(t.PayloadJson) = 1 THEN JSON_VALUE(t.PayloadJson, '$.stamp') END = @stamp
        OPTION (LOOP JOIN);
        """;

    /// <summary>Holds the document-years of the pairs in the current transaction of the context.</summary>
    /// <param name="db">Context with the open transaction of the change.</param>
    /// <param name="now">Now, UTC.</param>
    /// <param name="targets">Documents × periods whose numbers the change makes old.</param>
    /// <param name="stamp">Stamp of the caller; <c>null</c> — a new one.</param>
    /// <param name="grace">How long the caller has for its own enqueue; <c>null</c> — <see cref="RecalcOutbox.FastPathGrace"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What is held; <c>null</c> — no pairs, nothing was written.</returns>
    public static async Task<RecalcHold?> HoldAsync(
        EcrDbContext db, DateTime now, IReadOnlyCollection<CalculationTarget> targets, string? stamp, TimeSpan? grace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            return null;
        }

        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Documents must be held inside the transaction of the change that makes their numbers old.");
        }

        PublishRecalculationPart[] parts = [.. targets
            .GroupBy(t => (t.DocumentId, Year: t.PeriodKey.Value / 100))
            .OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
            .Select(g => new PublishRecalculationPart(
                g.Key.DocumentId, g.Key.Year, [.. g.Select(t => t.PeriodKey.Value).Distinct().Order()]))];
        var hold = new RecalcHold(stamp ?? Guid.NewGuid().ToString("N"), parts);
        await db.Database
            .ExecuteSqlRawAsync(
                HoldSql,
                [
                    Kind(), Stamp(hold), new SqlParameter("@now", now),
                    new SqlParameter("@available", now + (grace ?? RecalcOutbox.FastPathGrace)),
                    new SqlParameter("@parts", SqlDbType.NVarChar, -1)
                    {
                        Value = JsonSerializer.Serialize(
                            parts.Select(RecalcIntents.ForMethodologyDocument).Select(i => new { k = i.DedupKey, p = i.PayloadJson })),
                    },
                ],
                ct)
            .ConfigureAwait(false);
        return hold;
    }

    /// <summary>
    /// Takes the hold away: the ordinary jobs are enqueued. Never throws except on cancellation: what stays is only recalculated again.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="hold">What was held; <c>null</c> or empty — nothing to do.</param>
    /// <param name="log">Log; <c>null</c> — none.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task ReleaseAsync(EcrDbContext db, RecalcHold? hold, ILogger? log, CancellationToken ct)
    {
        if (hold is null || hold.Parts.Count == 0)
        {
            return;
        }

        try
        {
            await db.Database
                .ExecuteSqlRawAsync(
                    ReleaseSql,
                    [
                        Kind(), Stamp(hold),
                        new SqlParameter("@keys", SqlDbType.NVarChar, -1)
                            { Value = JsonSerializer.Serialize(hold.Parts.Select(p => RecalcIntents.ForMethodologyDocument(p).DedupKey)) },
                    ],
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            if (log is not null)
            {
                LogReleaseFailed(log, hold.Parts.Count, ex);
            }
        }
    }

    // varchar as the column: see RecalcOutbox.KindParameter.
    private static SqlParameter Kind()
        => new("@kind", SqlDbType.VarChar, RecalcOutboxItem.KindMaxLength) { Value = RecalcIntents.MethodologyDocument };

    private static SqlParameter Stamp(RecalcHold hold) => new("@stamp", SqlDbType.NVarChar, 64) { Value = hold.Stamp };

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Count} document-years stay held although their recalculation is enqueued; the dispatcher recalculates them once more and frees them.")]
    private static partial void LogReleaseFailed(ILogger logger, int count, Exception exception);
}
