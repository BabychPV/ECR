// src/Ecr.Infrastructure/Persistence/CellChangeWatermarks.cs
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ W15z M7 (review b11 no. 3): the committed boundary of the cell journal - the largest <c>aud.CellChange.Id</c> at and below which
/// there is NO uncommitted insert. A run that took the boundary before reading inputs sees every edit with <c>Id</c> ≤ the boundary.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Why not <c>IDENT_CURRENT</c> or <c>MAX(Id)</c> alone: the identity is issued at insert, and the commit comes later;
/// an edit with a smaller <c>Id</c> may still be in flight when a larger one is already committed (or when <c>IDENT_CURRENT</c> has already
/// issued it). A "by time" boundary (<c>ChangedAt</c> - the mark of the START of the edit transaction, the Api clock) has the same flaw and also
/// the clock skew of hosts.
/// </para>
/// <para>
/// How: a short separate transaction takes a table S lock on <c>aud.CellChange</c> (<c>TABLOCK, HOLDLOCK</c>; the table
/// escalation is <c>TABLE</c>). Every writer holds IX on the table from the insert to the commit (the journal is written in the cell
/// transaction, WR-08), so a granted S means: there are no uncommitted inserts, and while it is held there will be no new ones. Under it
/// <c>IDENT_CURRENT</c> is the boundary: everything ≤ it is committed or rolled back (a gap). An empty table - 0.
/// </para>
/// <para>
/// ⚠ The price - journal writers wait for milliseconds of the snapshot. Behind a long writer (an import) the request itself stands in
/// the queue, and new edits of any document stand behind it; so it stands there for <see cref="AttemptMs"/> only, leaves for
/// <see cref="PauseMs"/>, and tries again; the last attempt is longer (<see cref="LastAttemptMs"/>). Not <c>LOCK_TIMEOUT 0</c>: without a queue short edits that follow each other never let the
/// request in. The whole wait is still <see cref="DefaultLockTimeoutMs"/>, and its end gives <c>null</c> ("unknown" - do not clear the marker), not a run error. In an open transaction
/// of the context the snapshot is not taken (<c>null</c>): the transaction's own locks would make S incompatible with itself not
/// always, and rolling back the snapshot would roll it back.
/// </para>
/// </remarks>
internal static partial class CellChangeWatermarks
{
    /// <summary>How long the snapshot tries to get the table lock in all, ms.</summary>
    internal const int DefaultLockTimeoutMs = 2_000;

    /// <summary>One attempt, ms: so long an edit can stand behind it.</summary>
    internal const int AttemptMs = 100;

    /// <summary>
    /// The last attempt, ms, and the longest an edit can stand behind the snapshot at all. Every writer that is running has to end within
    /// one attempt; behind writers of 300 ms the short ones alone missed 12 boundaries of 20.
    /// </summary>
    internal const int LastAttemptMs = 500;

    /// <summary>Pause between attempts, ms: the edits that stood behind the last one go through.</summary>
    internal const int PauseMs = 150;

    /// <summary>The committed boundary of the cell journal; <c>null</c> - not obtained (timeout, an open transaction).</summary>
    /// <param name="db">Context.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="lockTimeoutMs">Wait for the table lock in all, ms.</param>
    /// <param name="logger">Where a failed clean-up after a cancel is written.</param>
    /// <returns>The boundary or <c>null</c>.</returns>
    internal static async Task<long?> CommittedAsync(EcrDbContext db, CancellationToken ct, int lockTimeoutMs = DefaultLockTimeoutMs, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Database.CurrentTransaction is not null)
        {
            return null;
        }

        // One connection for all attempts: after a cancel it is this one that has to be put in order.
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var ended = false;
        try
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var last = waited.ElapsedMilliseconds + AttemptMs + PauseMs + LastAttemptMs > lockTimeoutMs;
                ended = false;
                var found = await db.Database
                    .SqlQueryRaw<long?>(Attempt(Math.Clamp(lockTimeoutMs, 0, last ? LastAttemptMs : AttemptMs)))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                ended = true;
                if (last || found.FirstOrDefault() is not null)
                {
                    return found.FirstOrDefault();
                }

                await Task.Delay(PauseMs, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (!ended && db.Database.GetDbConnection().State == System.Data.ConnectionState.Open)
                {
                    // A cancel stops the batch where it stands, before its own rollback. ⛔ Not the caller's token: it is cancelled.
                    await db.Database.ExecuteSqlRawAsync(Reset, CancellationToken.None).ConfigureAwait(false);
                }
            }
#pragma warning disable CA1031 // The caller has to see why the attempt ended (a cancel), not that putting things in order failed.
            catch (Exception failure)
#pragma warning restore CA1031
            {
                if (logger is not null)
                {
                    LogResetFailed(logger, failure);
                }

                // The transaction may still be open: the connection must not serve anybody else.
                if (db.Database.GetDbConnection() is SqlConnection connection)
                {
                    SqlConnection.ClearPool(connection);
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The connection that read the boundary of the cell journal could not be put in order; it is closed and not used again.")]
    private static partial void LogResetFailed(ILogger logger, Exception exception);

    private const string Reset = "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION; SET LOCK_TIMEOUT -1;";

    // LOCK_TIMEOUT does not accept a variable - an integer is written into the text (not user input).
    private static string Attempt(int timeoutMs)
        => "SET LOCK_TIMEOUT " + timeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";\n" + Body;

    private const string Body = """
                DECLARE @w bigint = NULL;
                IF @@TRANCOUNT = 0
                BEGIN
                    BEGIN TRY
                        BEGIN TRANSACTION;
                        DECLARE @any int = (SELECT TOP (1) 1 FROM aud.CellChange WITH (TABLOCK, HOLDLOCK));
                        SET @w = CASE WHEN @any IS NULL THEN 0 ELSE CAST(IDENT_CURRENT('aud.CellChange') AS bigint) END;
                        COMMIT TRANSACTION;
                    END TRY
                    BEGIN CATCH
                        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                        SET LOCK_TIMEOUT -1;
                        SET @w = NULL;
                        IF ERROR_NUMBER() <> 1222 THROW; -- only a lock not had in time is worth another attempt
                    END CATCH
                END
                SET LOCK_TIMEOUT -1;
                SELECT @w AS Value;
                """;
}
