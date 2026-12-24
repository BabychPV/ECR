// src/Ecr.Infrastructure/Jobs/RecalculationBatchRelease.cs
using System.Data;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Starts the documents of a batch that waited for their sources (<see cref="RecalculationRequest.WaitsFor"/>). A waiting job holds no
/// worker: it is queued with a later start, and the end of its last source brings the start forward.
/// </summary>
/// <remarks>
/// <para>
/// A source is still open while its row waits or runs, also between two of its months, and while a job for source changes of the
/// project is open: that job queues the cascade, and only a cascade that is in the queue before the reader's first month is done by the
/// reader's own run. Both kinds of jobs therefore ask here after their row is closed; whoever is last sees everybody closed.
/// </para>
/// <para>
/// How the source ended does not matter: a failed one does not stop its readers. If nobody asks (the source was cancelled before it
/// began, the process ended between the two steps), the job starts by itself after <see cref="LongestWait"/>: at worst a month is
/// calculated twice, as without the order.
/// </para>
/// </remarks>
public sealed class RecalculationBatchRelease(EcrDbContext db, IJobLeaseContext? lease = null)
{
    /// <summary>A waiting job starts after this time even if nobody has brought it forward.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(30);

    /// <summary>Catalog key of what a waiting job says about itself.</summary>
    public const string WaitingKey = "jobs.recalcWaitsForSources";

    // The waiting jobs of the recalculation lane are the ones with a later start: a short range of IX_JobProgress_Claim, whatever the
    // history holds. A job between two attempts (Attempt > 0) keeps its pause.
    private const string Waiting = """
        c.Lane = @lane AND c.Lane IS NOT NULL AND c.[State] = 'Queued'
           AND c.AvailableAt > SYSUTCDATETIME() AND c.AvailableAt < CAST(N'9999-12-31T00:00:00' AS datetime2(3))
           AND ISNULL(c.Attempt, 0) = 0 AND ISJSON(c.Payload) = 1
           AND JSON_QUERY(CASE WHEN ISJSON(c.Payload) = 1 THEN c.Payload END, '$.waitsFor') IS NOT NULL
           AND TRY_CAST(JSON_VALUE(CASE WHEN ISJSON(c.Payload) = 1 THEN c.Payload END, '$.projectId') AS int) = @project
        """;

    private const string ReleaseSql = $$"""
        UPDATE c SET AvailableAt = SYSUTCDATETIME(), [Message] = NULL
          FROM itg.JobProgress AS c
         WHERE {{Waiting}}
           AND NOT EXISTS (
               SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(c.Payload) = 1 THEN c.Payload END, '$.waitsFor') AS w
                 JOIN itg.JobProgress AS s ON s.DocumentId = TRY_CAST(w.[value] AS bigint)
                WHERE s.DocumentId IS NOT NULL AND s.[State] IN ('Queued', 'Running') AND s.Lane = @lane
                  AND JSON_VALUE(CASE WHEN ISJSON(s.Payload) = 1 THEN s.Payload END, '$.batchSource') = N'true')
           AND NOT EXISTS (
               SELECT 1 FROM itg.JobProgress AS i
                WHERE i.Lane = @changeLane AND i.Lane IS NOT NULL AND i.[State] IN ('Queued', 'Running')
                  AND (i.TargetKey LIKE @change OR i.TargetKey LIKE @change + N'-%'));
        """;

    private const string SayWaitingSql = $"""
        UPDATE c SET [Message] = @message FROM itg.JobProgress AS c WHERE {Waiting};
        """;

    /// <summary>Asks after the row of the running job is closed; without a queue in the database there is nothing that waits.</summary>
    /// <param name="projectId">The project of the batch.</param>
    public void AfterThisJob(int projectId) => lease?.TryRunAfterSettle(ct => ReleaseAsync(projectId, ct));

    /// <summary>Starts every waiting document of the project that has no open source; one statement for any number of them.</summary>
    /// <param name="projectId">The project of the batch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many were started.</returns>
    public Task<int> ReleaseAsync(int projectId, CancellationToken ct)
        => db.Database.ExecuteSqlRawAsync(
            ReleaseSql,
            [
                Lane(), Project(projectId),
                new SqlParameter("@changeLane", SqlDbType.VarChar, JobLanes.MaxLength) { Value = JobLaneMap.Of<IRegistryImpactRecalculationJob>() },
                new SqlParameter("@change", SqlDbType.NVarChar, 200)
                {
                    Value = string.Create(
                        System.Globalization.CultureInfo.InvariantCulture, $"{nameof(IRegistryImpactRecalculationJob)}~src-t%-p{projectId}"),
                },
            ],
            ct);

    /// <summary>The jobs that wait say so in the list of jobs, instead of standing there without a reason.</summary>
    /// <param name="projectId">The project of the batch.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task SayWaitingAsync(int projectId, CancellationToken ct)
        => db.Database.ExecuteSqlRawAsync(
            SayWaitingSql,
            [
                Lane(), Project(projectId),
                new SqlParameter("@message", SqlDbType.NVarChar, JobProgressMessageCodec.MaxEncodedLength)
                {
                    Value = JobProgressMessageCodec.Encode(
                        new JobProgressMessageEnvelope(WaitingKey, new Dictionary<string, string>(StringComparer.Ordinal))),
                },
            ],
            ct);

    private static SqlParameter Lane()
        => new("@lane", SqlDbType.VarChar, JobLanes.MaxLength) { Value = JobLaneMap.Of<IRecalculationJob>() };

    private static SqlParameter Project(int projectId) => new("@project", SqlDbType.Int) { Value = projectId };
}
