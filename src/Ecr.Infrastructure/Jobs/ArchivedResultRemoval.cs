// src/Ecr.Infrastructure/Jobs/ArchivedResultRemoval.cs
using System.Data;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>An archived month whose live calculation results are not all removed yet.</summary>
/// <param name="PeriodKey">Month.</param>
/// <param name="AgeSeconds">How long the month has been the archive's, by the clock of the database.</param>
public sealed record ArchivedMonthWithLiveResults(int PeriodKey, int AgeSeconds);

/// <summary>
/// H04: removes the live calculation results of archived months (<c>arc.usp_PurgeArchivedCalcResults</c>, in small transactions). The archive is
/// the answer of such a month already, so a stop at any point loses nothing and the next call takes the rest.
/// </summary>
/// <param name="db">Context of the job.</param>
public sealed class ArchivedResultRemoval(EcrDbContext db)
{
    /// <summary>
    /// How old the mark of a month has to be: other processes remember for <see cref="ArchivedCalculationSnapshotStore.MarkerLifetime"/> which months
    /// are archived, and until then they read the live rows. Twice that, because the mark is written shortly before its commit.
    /// </summary>
    public static readonly TimeSpan SettleTime = ArchivedCalculationSnapshotStore.MarkerLifetime * 2;

    /// <summary>How long to wait until the live results of all these months may go.</summary>
    /// <param name="months">Months.</param>
    public static TimeSpan WaitFor(IReadOnlyCollection<ArchivedMonthWithLiveResults> months)
    {
        ArgumentNullException.ThrowIfNull(months);
        var left = months.Count == 0 ? TimeSpan.Zero : SettleTime - TimeSpan.FromSeconds(months.Min(m => m.AgeSeconds));
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>The months of any year that still have such rows, the earliest first.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<List<ArchivedMonthWithLiveResults>> MonthsAsync(CancellationToken ct)
        => db.Database
            .SqlQuery<ArchivedMonthWithLiveResults>($"""
                SELECT m.PeriodKey, DATEDIFF(SECOND, m.TakenAt, SYSUTCDATETIME()) AS AgeSeconds
                  FROM arc.CalcSnapshotPeriod AS m
                 WHERE EXISTS (SELECT 1
                                 FROM arc.CalcSnapshotRun AS s
                                INNER LOOP JOIN calc.CalculationResult AS cr WITH (FORCESEEK)
                                   ON cr.PeriodKey = s.PeriodKey AND cr.CalculationRunId = s.Id
                                WHERE s.PeriodKey = m.PeriodKey AND cr.DocumentId IS NOT NULL)
                 ORDER BY m.PeriodKey
                """)
            .ToListAsync(ct);

    /// <summary>Removes the live results of one month; <c>null</c> - a transfer, a return or another removal is running, nothing was done.</summary>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="SqlException">50019 - a live row differs from the archive: the rows of the month stay, the archive is still the answer.</exception>
    public async Task<long?> RemoveAsync(int periodKey, CancellationToken ct)
    {
        var purged = new SqlParameter("@Purged", SqlDbType.BigInt) { Direction = ParameterDirection.Output };
        var previousTimeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(ArchiveJob.CommandTimeoutSeconds);
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                "EXEC arc.usp_PurgeArchivedCalcResults @PeriodKey, @PeriodKey, @Purged OUTPUT",
                [new SqlParameter("@PeriodKey", periodKey), purged],
                ct).ConfigureAwait(false);
        }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
        }

        return purged.Value as long?;
    }
}
