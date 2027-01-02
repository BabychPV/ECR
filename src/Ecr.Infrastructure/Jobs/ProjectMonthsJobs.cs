// src/Ecr.Infrastructure/Jobs/ProjectMonthsJobs.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The one place that finds a live <see cref="IProjectMonthsRecalculationJob"/> by a document it names. Its queue row has no
/// <c>DocumentId</c>, so a reader that shows or holds a document by its recalculation jobs must ask here too.
/// </summary>
/// <remarks>
/// Only live rows of this job type and of the project of the document are read: a seek by the prefix of the target in the two
/// filtered indexes of the target. <c>FORCESEEK</c> fails loudly if the plan ever becomes a scan of the live queue.
/// The prefix is a range up to <c>Z</c> (a fingerprint is hexadecimal): SQL Server has no seek for a <c>LIKE</c> whose pattern is a
/// column.
/// </remarks>
internal static class ProjectMonthsJobs
{
    /// <summary><c>itg.JobProgress.JobCode</c> of the job.</summary>
    public static readonly string Code = typeof(IProjectMonthsRecalculationJob).FullName!;

    /// <summary>Start of <c>TargetKey</c> of every such job.</summary>
    public static readonly string AnyTargetPrefix = DbBackgroundJobScheduler.TargetKeyOf<IProjectMonthsRecalculationJob>("project");

    /// <summary>
    /// Start of <c>TargetKey</c> of every recalculation of a whole project: asked for by a person (<c>RunCalculationHandler</c>), after a
    /// migration (<c>MigrationRecalculation.TargetOf</c>), or any later one that is named after its project. It names no documents - every
    /// document of the project waits for it until it has queued their own jobs.
    /// </summary>
    public static readonly string ProjectPrefix = DbBackgroundJobScheduler.TargetKeyOf<IRecalculationJob>("project");

    /// <summary>How long a recalculation of a project whose payload cannot be read holds the project, minutes: it never runs.</summary>
    public const int UnreadableHoldMinutes = 5;

    /// <summary>
    /// Rows <c>(TargetKey, State)</c>: the live recalculations of the project of the document <c>@doc</c> that cover the year of <c>@period</c>.
    /// </summary>
    public static readonly string LiveProjectSql = LiveProjectPart("Queued") + "\nUNION ALL\n" + LiveProjectPart("Running");

    /// <summary>The same for the in-memory queue: its rows have neither a target nor a payload, the target is in the id.</summary>
    /// <remarks>The id begins with the target and is in the index: by it the jobs of others are left out before their rows are opened (F431).</remarks>
    /// <param name="effectiveTarget">SQL that gives the target of the row <c>q</c> as <c>e.Tk</c>.</param>
    public static string InMemoryProjectSql(string effectiveTarget) => $"""
        SELECT e.Tk AS TargetKey, q.[State]
          FROM doc.Document AS owner
          JOIN itg.JobProgress AS q WITH (INDEX(IX_JobProgress_State_UpdatedAt)) ON q.[State] IN ('Queued', 'Running')
        {effectiveTarget}
         WHERE owner.Id = @doc AND q.JobId LIKE N'{ProjectPrefix}%' AND q.TargetKey IS NULL AND q.Lane IS NULL AND e.Tk LIKE CONCAT(N'{ProjectPrefix}', owner.ProjectId, N'-%')
           AND {CoversYear("q", "e.Tk", "@period / 100")}
        """;

    /// <summary>
    /// Rows <c>(JobId, TargetKey, State, PeriodKey)</c>: the live jobs that name the document <c>@doc</c>, one row per named month.
    /// </summary>
    public static readonly string LiveMonthsOfDocumentSql =
        LiveMonthsPart("Queued") + "\nUNION ALL\n" + LiveMonthsPart("Running");

    /// <summary>
    /// Rows <c>(JobId, TargetKey, State)</c>: the live jobs of this type and the live recalculations of the projects of
    /// <c>@projects</c> (JSON list), from the keys of the indexes, without payloads. The jobs of other projects are not read.
    /// </summary>
    public static readonly string LiveKeysSql = string.Join(
        "\nUNION ALL\n",
        LiveKeysPart("Queued", AnyTargetPrefix), LiveKeysPart("Running", AnyTargetPrefix),
        LiveKeysPart("Queued", ProjectPrefix), LiveKeysPart("Running", ProjectPrefix));

    /// <summary>
    /// Whether the target belongs to the project. The range is what the index is sought by: SQL Server 2019 cannot seek by a pattern put
    /// together in the statement, and refuses the forced seek (error 8622). The pattern keeps the project 12 out of the range of 1.
    /// </summary>
    private static string OfProject(string target, string prefix, string project)
        => $"{target} >= CONCAT(N'{prefix}', {project}, N'-') AND {target} < CONCAT(N'{prefix}', {project}, N'-Z') AND {target} LIKE CONCAT(N'{prefix}', {project}, N'-%')";

    /// <summary>
    /// Whether a recalculation of a project covers the year: its month from the payload or from the end of the target, without a month every
    /// year. A payload that cannot be read counts only for <see cref="UnreadableHoldMinutes"/>.
    /// </summary>
    private static string CoversYear(string job, string target, string year) => $"""
        CASE WHEN {job}.Payload IS NULL OR ISJSON({job}.Payload) = 1
             THEN CASE WHEN ISNULL(COALESCE(TRY_CAST(JSON_VALUE({job}.Payload, '$.periodKey') AS int),
                                            TRY_CAST(CASE WHEN CHARINDEX(N'-p', {target}) > 0 THEN SUBSTRING({target}, CHARINDEX(N'-p', {target}) + 2, 6) END AS int)) / 100,
                                   {year}) = {year} THEN 1 ELSE 0 END
             WHEN COALESCE({job}.CreatedAt, {job}.StartedAt) > DATEADD(minute, -{UnreadableHoldMinutes}, SYSUTCDATETIME()) THEN 1 ELSE 0 END = 1
        """;

    // The jobs and intents are few and known by key; without the hint the server read the whole queue twice, also for an empty list of jobs.
    private static readonly string NameAnySql = $"""
        SELECT CASE WHEN EXISTS (
            SELECT 1
              FROM (SELECT live.Payload
                      FROM OPENJSON(@jobs) AS j
                      JOIN itg.JobProgress AS live WITH (FORCESEEK (PK_JobProgress (JobId))) ON live.JobId = CAST(j.[value] AS nvarchar(100))
                     WHERE EXISTS (SELECT 1
                                     FROM OPENJSON(@documents) WITH (d bigint) AS s
                                     JOIN doc.Document AS owner ON owner.Id = s.d
                                    WHERE live.TargetKey LIKE CONCAT(N'{AnyTargetPrefix}', owner.ProjectId, N'-months-%'))) AS q
             CROSS APPLY OPENJSON(CASE WHEN ISJSON(q.Payload) = 1 THEN q.Payload END, '$.documents') WITH (document bigint, months nvarchar(max) AS JSON) AS named
             CROSS APPLY OPENJSON(named.months) AS month
              JOIN OPENJSON(@documents) WITH (d bigint, y int) AS w
                ON w.d = named.document AND w.y = TRY_CAST(month.[value] AS int) / 100)
          OR EXISTS (
            SELECT 1
              FROM OPENJSON(@jobs) AS j
              JOIN itg.JobProgress AS live WITH (FORCESEEK (PK_JobProgress (JobId))) ON live.JobId = CAST(j.[value] AS nvarchar(100))
             WHERE EXISTS (SELECT 1
                             FROM OPENJSON(@documents) WITH (d bigint, y int) AS s
                             JOIN doc.Document AS owner ON owner.Id = s.d
                            WHERE live.TargetKey LIKE CONCAT(N'{ProjectPrefix}', owner.ProjectId, N'-%') AND {CoversYear("live", "live.TargetKey", "s.y")}))
          OR EXISTS (
            SELECT 1
              FROM OPENJSON(@jobs) AS j
              JOIN itg.JobProgress AS live WITH (FORCESEEK (PK_JobProgress (JobId))) ON live.JobId = CAST(j.[value] AS nvarchar(100))
             CROSS JOIN OPENJSON(@documents) WITH (d bigint) AS s
             WHERE live.TargetKey LIKE N'{RegistryImpactJobs.AnyTargetPrefix}%' AND {RegistryImpactJobs.Names("live", "s.d")})
          OR EXISTS (
            SELECT 1
              FROM OPENJSON(@intents) AS i
              JOIN itg.RecalcOutbox AS o WITH (FORCESEEK (PK_RecalcOutbox (Id))) ON o.Id = CAST(i.[value] AS bigint)
             CROSS JOIN OPENJSON(@documents) WITH (d bigint, y int) AS s
              JOIN doc.Document AS owner ON owner.Id = s.d
             WHERE {ProjectRecalcIntents.Names("owner.ProjectId", "s.d", "s.y")}) THEN 1 ELSE 0 END AS Value
        """;

    /// <summary>Start of <c>TargetKey</c> of the jobs of a project.</summary>
    /// <param name="projectId">Project.</param>
    public static string TargetPrefixOf(int projectId)
        => DbBackgroundJobScheduler.TargetKeyOf<IProjectMonthsRecalculationJob>(ProjectMonthsRecalculationTarget.PrefixOf(projectId));

    /// <summary>
    /// Whether the jobs or intents named one of the documents for its year (the recalculation after a migration names every document of its
    /// project, for every year). By <c>JobId</c>, whatever the state is now: a job that has ended
    /// since its key was read has already queued the documents, and the caller did not see their jobs yet. Payloads are opened only
    /// for the projects of these documents.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="jobIds">Jobs seen alive.</param>
    /// <param name="intentIds">Intents seen waiting (<see cref="ProjectRecalcIntents"/>); like the jobs, whatever became of them since.</param>
    /// <param name="documents">Documents and years.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<bool> NameAnyAsync(
        EcrDbContext db, IReadOnlyCollection<string> jobIds, IReadOnlyCollection<long> intentIds,
        IReadOnlyCollection<(long DocumentId, int Year)> documents, CancellationToken ct)
        => await db.Database
            .SqlQueryRaw<int>(
                NameAnySql,
                new SqlParameter("@jobs", System.Text.Json.JsonSerializer.Serialize(jobIds)),
                new SqlParameter("@intents", System.Text.Json.JsonSerializer.Serialize(intentIds)),
                new SqlParameter("@documents", System.Text.Json.JsonSerializer.Serialize(documents.Select(d => new { d = d.DocumentId, y = d.Year }))))
            .SingleAsync(ct).ConfigureAwait(false) == 1;

    /// <summary>
    /// The failed jobs of this type. The primary key starts with the name of the type, so a range of it reads the jobs of this type and
    /// nothing else, however many others failed. ⛔ Not the index of the state: it reads every failed job of the queue to compare the key
    /// (about 250 pages for 8,000). The jobs of this type are few: one per opening or move of a project.
    /// </summary>
    private static readonly string FailedJobs = $"""
        itg.JobProgress AS q WITH (INDEX(PK_JobProgress), FORCESEEK)
             WHERE q.[State] = 'Failed' AND q.JobId LIKE N'{nameof(IProjectMonthsRecalculationJob)}%' AND q.TargetKey IS NOT NULL
        """;

    /// <summary>
    /// The failed jobs that name the document <c>@doc</c> after <c>@since</c>: the last attempt of the project, so some documents
    /// were not queued. A job started again is live and not found. Columns as of the own job of a document, for
    /// <c>DocumentCalcStatusStore</c>; <c>PeriodKey</c> only when it names one month.
    /// </summary>
    public static readonly string FailuresOfDocumentSql = $"""
        SELECT q.JobId, q.UpdatedAt, q.ErrorCode, q.CorrelationId, q.TargetKey, q.CreatedByUserId,
               (SELECT CASE WHEN COUNT(*) = 1 THEN MIN(CAST(m.[value] AS int)) END FROM OPENJSON(named.months) AS m) AS PeriodKey
          FROM (
            SELECT q.JobId, q.UpdatedAt, q.ErrorCode, q.CorrelationId, q.TargetKey, q.CreatedByUserId, q.Payload
              FROM {FailedJobs}
               AND q.UpdatedAt > @since) AS q
          JOIN doc.Document AS owner
            ON owner.Id = @doc AND q.TargetKey >= CONCAT(N'{AnyTargetPrefix}', owner.ProjectId, N'-months-')
           AND q.TargetKey < CONCAT(N'{AnyTargetPrefix}', owner.ProjectId, N'-months-Z')
         CROSS APPLY OPENJSON(q.Payload, '$.documents') WITH (document bigint, months nvarchar(max) AS JSON) AS named
         WHERE named.document = @doc
        """;

    /// <summary>
    /// One row <c>(FailedAt, ErrorCode, Documents)</c> or none: of the documents named by the <c>@jobs</c> newest failed jobs of the
    /// project (targets from <c>@from</c> to <c>@to</c>), those without a recalculation of their own (<c>@code</c>) after the failure.
    /// The own jobs of a document are sought by the document, whatever number of jobs the server expects.
    /// </summary>
    public static readonly string LastFailureOfProjectSql = $"""
        WITH failed AS (
            SELECT TOP (@jobs) q.UpdatedAt, q.ErrorCode, q.Payload
              FROM {FailedJobs}
               AND q.TargetKey >= @from AND q.TargetKey < @to
             ORDER BY q.UpdatedAt DESC),
        named AS (
            SELECT n.document, f.UpdatedAt, f.ErrorCode, ROW_NUMBER() OVER (PARTITION BY n.document ORDER BY f.UpdatedAt DESC) AS Newest
              FROM failed AS f
             CROSS APPLY OPENJSON(f.Payload, '$.documents') WITH (document bigint) AS n)
        SELECT TOP (1) named.UpdatedAt AS FailedAt, named.ErrorCode, COUNT(*) OVER () AS Documents
          FROM named
          JOIN doc.Document AS d ON d.Id = named.document
         WHERE named.Newest = 1
           AND NOT EXISTS (SELECT 1 FROM itg.JobProgress AS own WITH (INDEX(IX_JobProgress_Document_State_UpdatedAt), FORCESEEK)
                            WHERE own.DocumentId = named.document AND own.DocumentId IS NOT NULL AND own.JobCode = @code
                              AND own.[State] IN ('Queued', 'Running', 'Succeeded') AND own.UpdatedAt > named.UpdatedAt)
         ORDER BY named.UpdatedAt DESC
        """;

    private static string LiveMonthsPart(string state) => $"""
        SELECT live.JobId, live.TargetKey, live.[State], TRY_CAST(month.[value] AS int) AS PeriodKey
          FROM doc.Document AS owner
         CROSS APPLY (SELECT q.JobId, q.TargetKey, q.[State], q.Payload
                        FROM itg.JobProgress AS q WITH (INDEX(UX_JobProgress_Target_{state}), FORCESEEK)
                       WHERE q.[State] = '{state}' AND q.TargetKey IS NOT NULL
                         AND q.TargetKey >= CONCAT(N'{AnyTargetPrefix}', owner.ProjectId, N'-months-')
                         AND q.TargetKey < CONCAT(N'{AnyTargetPrefix}', owner.ProjectId, N'-months-Z')) AS live
         CROSS APPLY OPENJSON(CASE WHEN ISJSON(live.Payload) = 1 THEN live.Payload END, '$.documents') WITH (document bigint, months nvarchar(max) AS JSON) AS named
         CROSS APPLY OPENJSON(named.months) AS month
         WHERE owner.Id = @doc AND named.document = @doc AND TRY_CAST(month.[value] AS int) IS NOT NULL
        """;

    private static string LiveProjectPart(string state) => $"""
        SELECT q.TargetKey, q.[State]
          FROM doc.Document AS owner
          JOIN itg.JobProgress AS q WITH (INDEX(UX_JobProgress_Target_{state}), FORCESEEK)
            ON {OfProject("q.TargetKey", ProjectPrefix, "owner.ProjectId")}
         WHERE owner.Id = @doc AND q.[State] = '{state}' AND q.TargetKey IS NOT NULL AND {CoversYear("q", "q.TargetKey", "@period / 100")}
        """;

    private static string LiveKeysPart(string state, string prefix) => $"""
        SELECT q.JobId, q.TargetKey, q.[State]
          FROM OPENJSON(@projects) WITH (Id int '$') AS p
          JOIN itg.JobProgress AS q WITH (INDEX(UX_JobProgress_Target_{state}), FORCESEEK)
            ON {OfProject("q.TargetKey", prefix, "p.Id")}
         WHERE q.[State] = '{state}' AND q.TargetKey IS NOT NULL
        """;
}
