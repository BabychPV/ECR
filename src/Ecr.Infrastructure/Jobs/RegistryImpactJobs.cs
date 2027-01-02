using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The live jobs after a change of a registry (<see cref="IRegistryImpactRecalculationJob"/>) for <see cref="SourceCascadePendingGate"/>:
/// every job of the type except the changes of a source document, which the gate follows through the graph. Which documents a job means is
/// taken from its payload, not from the form of its key, so a new key is not overlooked.
/// </summary>
internal static partial class RegistryImpactJobs
{
    /// <summary>Start of <c>TargetKey</c> of every such job.</summary>
    public static readonly string AnyTargetPrefix = DbBackgroundJobScheduler.TargetKeyOf<IRegistryImpactRecalculationJob>(string.Empty);

    /// <summary>What a job means when it names no documents: every document of the year that reads one of the registries.</summary>
    /// <param name="RegistryDefIds">Registries.</param>
    /// <param name="Year">Year; <c>null</c> - only the target is known, and it names no year.</param>
    public sealed record Meaning(IReadOnlyList<int> RegistryDefIds, int? Year);

    /// <summary>
    /// Rows of the gate (13 columns): kind <c>G</c>, target, id of the job, a short payload without the list of documents, and
    /// <c>@doc</c> when that list names it. A job whose payload cannot be read never runs: it counts for
    /// <see cref="ProjectMonthsJobs.UnreadableHoldMinutes"/>.
    /// </summary>
    /// <param name="effectiveTarget">
    /// SQL that gives the target of the row <c>q</c> as <c>e.Tk</c>, for the in-memory queue; <c>null</c> - the queue in the database only.
    /// </param>
    public static string LiveSql(string? effectiveTarget)
        => Part("UX_JobProgress_Target_Queued", "q.[State] = 'Queued' AND q.TargetKey IS NOT NULL", "q.TargetKey", string.Empty)
           + "\nUNION ALL\n"
           + Part("UX_JobProgress_Target_Running", "q.[State] = 'Running' AND q.TargetKey IS NOT NULL", "q.TargetKey", string.Empty)
           + (effectiveTarget is null
               ? string.Empty
               : "\nUNION ALL\n" + Part(
                   // The id begins with the target and is in the index: the jobs of others are left out before their rows are opened (F431).
                   "IX_JobProgress_State_UpdatedAt",
                   $"q.[State] IN ('Queued', 'Running') AND q.JobId LIKE N'{AnyTargetPrefix}%' AND q.TargetKey IS NULL AND q.Lane IS NULL", "e.Tk",
                   effectiveTarget));

    /// <summary>Whether the list of documents in the payload of the job names the document.</summary>
    /// <param name="job">Alias of the job.</param>
    /// <param name="document">SQL of the document.</param>
    public static string Names(string job, string document)
        => $"EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON({job}.Payload) = 1 THEN {job}.Payload END, '$.documentIds') AS named WHERE TRY_CAST(named.[value] AS bigint) = {document})";

    /// <summary>What the job means besides the documents it names; <c>null</c> - nothing more, or nobody can tell.</summary>
    /// <param name="target">Target of the job.</param>
    /// <param name="summary">Short payload of <see cref="LiveSql"/>; <c>null</c> - there is none, or it cannot be read.</param>
    public static Meaning? Of(string? target, string? summary)
    {
        if (summary is not null)
        {
            try
            {
                var read = JsonSerializer.Deserialize<Summary>(summary, JsonSerializerOptions.Web);
                return read is { Year: > 0 and { } year }
                    ? new Meaning([.. new[] { read.RegistryDefId ?? 0 }.Concat(read.AlsoRegistryDefIds ?? []).Where(id => id > 0).Distinct()], year)
                    : null;
            }
            catch (JsonException)
            {
                // Something else than numbers in the list: the target tells.
            }
        }

        // The in-memory queue keeps no payload where another process could read it, and a payload may be damaged: the target still names the
        // registries.
        return target is not null && Target().Match(target) is { Success: true } match
            ? new Meaning(
                [.. match.Groups[1].Value.Split('+').Select(id => int.Parse(id, CultureInfo.InvariantCulture))],
                match.Groups[2].Success ? int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture) : null)
            : null;
    }

    private static string Part(string index, string where, string target, string apply) => $"""
        SELECT N'G', {target}, q.JobId,
               CASE WHEN ISJSON(q.Payload) = 1
                    THEN (SELECT TRY_CAST(JSON_VALUE(q.Payload, '$.registryDefId') AS int) AS registryDefId,
                                 TRY_CAST(JSON_VALUE(q.Payload, '$.year') AS int) AS [year],
                                 JSON_QUERY(q.Payload, '$.alsoRegistryDefIds') AS alsoRegistryDefIds
                             FOR JSON PATH, WITHOUT_ARRAY_WRAPPER) END,
               NULL, NULL, NULL, NULL, CASE WHEN {Names("q", "@doc")} THEN @doc END, NULL, NULL, NULL, NULL
          FROM itg.JobProgress AS q WITH (INDEX({index}))
        {apply}
         WHERE {where} AND {target} LIKE N'{AnyTargetPrefix}%'
           AND {target} NOT LIKE N'{AnyTargetPrefix}src-t%' AND {target} NOT LIKE N'{AnyTargetPrefix}source-change-b%'
           AND (q.Payload IS NULL OR ISJSON(q.Payload) = 1
                OR COALESCE(q.CreatedAt, q.StartedAt) > DATEADD(minute, -{ProjectMonthsJobs.UnreadableHoldMinutes}, SYSUTCDATETIME()))
        """;

    private sealed record Summary(int? RegistryDefId, int? Year, IReadOnlyList<int>? AlsoRegistryDefIds);

    [GeneratedRegex(@"~registry-impact-r(\d+(?:\+\d+)*)-(?:y(\d{4})\z)?", RegexOptions.CultureInvariant)]
    private static partial Regex Target();
}
