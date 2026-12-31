using Ecr.Application.Calculations;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The intents of <c>itg.RecalcOutbox</c> that will queue a recalculation of documents of a project: a version migration that changed
/// formulas, the months whose rows it changed, or the months that were opened. <see cref="SourceCascadePendingGate"/> reads them like the job they turn into
/// (<see cref="ProjectMonthsJobs"/>).
/// </summary>
/// <remarks>
/// The dispatcher writes the jobs before the "dispatched" mark, with the queue in the database in one transaction. So one statement
/// finds the intent, the job or both, never neither.
/// </remarks>
internal static class ProjectRecalcIntents
{
    /// <summary>The kinds as a list of SQL literals (varchar, as the column).</summary>
    public const string Kinds = $"'{RecalcIntents.MigrationRecalc}', '{RecalcIntents.DocumentPeriods}', '{RecalcIntents.OpenedPeriod}'";

    /// <summary>
    /// Rows <c>(DedupKey, Kind, Id, Attempts, AvailableAt)</c>: the unclaimed intents that hold the document <c>@doc</c> in the year of <c>@period</c>. A seek per
    /// kind with the project in the key; a payload is opened only for intents of this project.
    /// </summary>
    public static readonly string WaitingForDocumentSql = $"""
        SELECT waiting.DedupKey, waiting.Kind, waiting.Id, waiting.Attempts, waiting.AvailableAt
          FROM doc.Document AS owner
         CROSS APPLY (
               {WaitingPart(RecalcIntents.MigrationRecalc, "o.DedupKey = CONCAT(N'project', owner.ProjectId)")}
               UNION ALL
               {WaitingPart(RecalcIntents.DocumentPeriods, "o.DedupKey >= CONCAT(N'project', owner.ProjectId, N':') AND o.DedupKey < CONCAT(N'project', owner.ProjectId, N':z') AND o.DedupKey LIKE CONCAT(N'project', owner.ProjectId, N':%')")}
               UNION ALL
               {WaitingPart(RecalcIntents.OpenedPeriod, "o.DedupKey >= CONCAT(N'project', owner.ProjectId, N':') AND o.DedupKey < CONCAT(N'project', owner.ProjectId, N':z') AND o.DedupKey LIKE CONCAT(N'project', owner.ProjectId, N':%')")}) AS waiting
         WHERE owner.Id = @doc
        """;

    /// <summary>
    /// Rows <c>(DedupKey, Id, Attempts, AvailableAt)</c>: the unclaimed intents of the projects of <c>@projects</c> (JSON list), a seek per
    /// kind and project, without payloads. The intents of other projects are not read.
    /// The range is what the index is sought by: SQL Server 2019 may refuse the forced seek by a pattern put together in the statement (error 8622,
    /// <see cref="ProjectMonthsJobs"/>). After the colon a key goes on with a digit or <c>sha:</c>, so it is below <c>z</c>.
    /// </summary>
    public static readonly string WaitingOfProjectsSql = $"""
        {OfProjectsPart(RecalcIntents.MigrationRecalc, "o.DedupKey = CONCAT(N'project', p.Id)")}
        UNION ALL
        {OfProjectsPart(RecalcIntents.DocumentPeriods, "o.DedupKey >= CONCAT(N'project', p.Id, N':') AND o.DedupKey < CONCAT(N'project', p.Id, N':z') AND o.DedupKey LIKE CONCAT(N'project', p.Id, N':%')")}
        UNION ALL
        {OfProjectsPart(RecalcIntents.OpenedPeriod, "o.DedupKey >= CONCAT(N'project', p.Id, N':') AND o.DedupKey < CONCAT(N'project', p.Id, N':z') AND o.DedupKey LIKE CONCAT(N'project', p.Id, N':%')")}
        """;

    /// <summary>Whether the intent <c>o</c> of one of <see cref="Kinds"/> is of a project of <c>@projects</c>.</summary>
    public const string OfProjects =
        "EXISTS (SELECT 1 FROM OPENJSON(@projects) WITH (Id int '$') AS p WHERE o.DedupKey = CONCAT(N'project', p.Id) OR o.DedupKey LIKE CONCAT(N'project', p.Id, N':%'))";

    /// <summary>
    /// Whether the intent <c>o</c> will queue the document for the year. A payload that is not JSON names nothing: the dispatcher reports it.
    /// </summary>
    /// <remarks>
    /// The intent of opened months names every document of the project, but not one whose opened months have all been calculated since the intent
    /// was stored, their open sheets together (an approved sheet is left out by every run, so waiting for it would never end): a person can release their document with "Recalculate whole document" while the queue fails. Any other opened month of the year still
    /// holds it, because its numbers may be read here. ⛔ Not so for a migration: its intent does not say which months a document has to be calculated in.
    /// </remarks>
    /// <param name="project">SQL of the project of the document.</param>
    /// <param name="document">SQL of the document.</param>
    /// <param name="year">SQL of the year.</param>
    public static string Names(string project, string document, string year) => $"""
        ((o.Kind = '{RecalcIntents.MigrationRecalc}' AND o.DedupKey = CONCAT(N'project', {project}))
          OR (o.Kind = '{RecalcIntents.DocumentPeriods}' AND o.DedupKey LIKE CONCAT(N'project', {project}, N':%')
              AND EXISTS (SELECT 1
                            FROM OPENJSON(CASE WHEN ISJSON(o.PayloadJson) = 1 THEN o.PayloadJson END, '$.documents')
                                 WITH (documentId bigint, periodKeys nvarchar(max) AS JSON) AS named
                           CROSS APPLY OPENJSON(named.periodKeys) AS month
                           WHERE named.documentId = {document} AND CAST(month.[value] AS int) / 100 = {year}))
          OR (o.Kind = '{RecalcIntents.OpenedPeriod}' AND o.DedupKey LIKE CONCAT(N'project', {project}, N':%')
              AND EXISTS (SELECT 1
                            FROM OPENJSON(CASE WHEN ISJSON(o.PayloadJson) = 1 THEN o.PayloadJson END, '$.periodKeys') AS opened
                           WHERE TRY_CAST(opened.[value] AS int) / 100 = {year}
                             AND NOT EXISTS (SELECT 1
                                               FROM calc.CalculationRun AS done
                                              WHERE done.ProjectId = {project} AND done.PeriodKey = TRY_CAST(opened.[value] AS int)
                                                AND done.Status = N'Current' AND (done.DocumentId IS NULL OR done.DocumentId = {document})
                                                AND {FullCalculation.OpenSheetsSince("done")} > o.CreatedAt))))
        """;

    private static string OfProjectsPart(string kind, string key) => $"""
        SELECT o.DedupKey, o.Id, o.Attempts, o.AvailableAt
          FROM OPENJSON(@projects) WITH (Id int '$') AS p
          JOIN itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind, DedupKey))) ON o.Kind = '{kind}' AND {key}
         WHERE o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        """;

    private static string WaitingPart(string kind, string key) => $"""
        SELECT o.DedupKey, o.Kind, o.Id, o.Attempts, o.AvailableAt
          FROM itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind, DedupKey)))
         WHERE o.Kind = '{kind}' AND {key} AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
           AND {Names("owner.ProjectId", "@doc", "@period / 100")}
        """;
}
