// src/Ecr.Infrastructure/Persistence/CellChangeWatermarks.cs
using Microsoft.EntityFrameworkCore;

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
/// <see cref="PauseMs"/>, and tries again. Not <c>LOCK_TIMEOUT 0</c>: without a queue short edits that follow each other never let the
/// request in. The whole wait is still <see cref="DefaultLockTimeoutMs"/>, and its end gives <c>null</c> ("unknown" - do not clear the marker), not a run error. In an open transaction
/// of the context the snapshot is not taken (<c>null</c>): the transaction's own locks would make S incompatible with itself not
/// always, and rolling back the snapshot would roll it back.
/// </para>
/// </remarks>
internal static class CellChangeWatermarks
{
    /// <summary>How long the snapshot tries to get the table lock in all, ms.</summary>
    internal const int DefaultLockTimeoutMs = 2_000;

    /// <summary>The longest an edit can stand behind the snapshot, ms: one attempt.</summary>
    internal const int AttemptMs = 100;

    /// <summary>Pause between attempts, ms: the edits that stood behind the last one go through.</summary>
    internal const int PauseMs = 150;

    /// <summary>The committed boundary of the cell journal; <c>null</c> - not obtained (timeout, an open transaction).</summary>
    /// <param name="db">Context.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="lockTimeoutMs">Wait for the table lock in all, ms.</param>
    /// <returns>The boundary or <c>null</c>.</returns>
    internal static async Task<long?> CommittedAsync(EcrDbContext db, CancellationToken ct, int lockTimeoutMs = DefaultLockTimeoutMs)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Database.CurrentTransaction is not null)
        {
            return null;
        }

        // LOCK_TIMEOUT does not accept a variable - an integer is written into the text (not user input).
        var sql = "SET LOCK_TIMEOUT " + Math.Clamp(lockTimeoutMs, 0, AttemptMs).ToString(System.Globalization.CultureInfo.InvariantCulture) + ";\n" + Body;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var found = await db.Database
                .SqlQueryRaw<long?>(sql)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (found.FirstOrDefault() is { } boundary)
            {
                return boundary;
            }

            if (waited.ElapsedMilliseconds + PauseMs >= lockTimeoutMs)
            {
                return null;
            }

            await Task.Delay(PauseMs, ct).ConfigureAwait(false);
        }
    }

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
                        SET @w = NULL;
                    END CATCH
                END
                SET LOCK_TIMEOUT -1;
                SELECT @w AS Value;
                """;
}
