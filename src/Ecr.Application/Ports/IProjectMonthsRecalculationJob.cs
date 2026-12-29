// src/Ecr.Application/Ports/IProjectMonthsRecalculationJob.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Marker of the job that requests the recalculation of the named months of many documents of one project. The transaction that
/// opens the months writes this one job; the documents are asked after the commit, outside the lock of the project.
/// </summary>
/// <remarks>
/// While it is alive, <see cref="ISourceCascadePendingGate"/> holds the documents it names as their own jobs would. It ends only
/// after every named document has its own job, so there is no moment without either.
/// </remarks>
public interface IProjectMonthsRecalculationJob : IBackgroundJob;

/// <summary>The months of one document.</summary>
/// <param name="Document">Document.</param>
/// <param name="Months">Months (<c>yyyyMM</c>), ascending.</param>
/// <remarks>
/// Not named <c>documentId</c>: the queue reads that name in the root of a payload as the one document of the job.
/// </remarks>
public sealed record DocumentMonths(long Document, IReadOnlyList<int> Months);

/// <summary>Payload of <see cref="IProjectMonthsRecalculationJob"/>.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="Documents">
/// The exact months, not the scope they were found by: the gate must know which documents wait, and a later run or opening changes
/// what the scope would find. About 110 characters for a document with 12 months (22 KB for 200 documents).
/// </param>
/// <param name="Attempt">0 for an opening; 1, 2, 3 for the job that tries the failed documents of the previous one again.</param>
/// <param name="SourceMonths">
/// F217: the months of the pages a number was taken from; 0 - none. <c>null</c>, left out of the payload - not known: the whole year.
/// </param>
public sealed record ProjectMonthsRecalculationRequest(
    int ProjectId, IReadOnlyList<DocumentMonths> Documents, int Attempt = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? SourceMonths = null)
{
    /// <summary>Most documents in one job: about 110 KB with 12 months each, far below the limit of the queue (1 MB).</summary>
    public const int MaxDocuments = 1000;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Requests with every target exactly once, at most <see cref="MaxDocuments"/> documents in each.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="targets">Months; duplicates are merged.</param>
    /// <param name="sourceMonths">Months a number was taken from.</param>
    public static IReadOnlyList<ProjectMonthsRecalculationRequest> Of(
        int projectId, IEnumerable<CalculationTarget> targets, IReadOnlyList<int>? sourceMonths = null)
    {
        ArgumentNullException.ThrowIfNull(targets);

        return
        [
            .. targets
                .GroupBy(t => t.DocumentId)
                .OrderBy(g => g.Key)
                .Select(g => new DocumentMonths(g.Key, [.. g.Select(t => t.PeriodKey.Value).Distinct().Order()]))
                .Chunk(MaxDocuments)
                .Select(chunk => new ProjectMonthsRecalculationRequest(projectId, chunk, SourceMonths: sourceMonths)),
        ];
    }

    /// <summary>The named months as targets of the trigger.</summary>
    public IReadOnlyList<CalculationTarget> Targets()
        => [.. Documents.SelectMany(d => d.Months.Select(m => new CalculationTarget(d.Document, new PeriodKey(m))))];

    /// <summary>Reads the payload of the queue: typed or JSON.</summary>
    /// <param name="payload">Payload.</param>
    public static ProjectMonthsRecalculationRequest Parse(object? payload)
    {
        var request = payload as ProjectMonthsRecalculationRequest
                      ?? JsonSerializer.Deserialize<ProjectMonthsRecalculationRequest>(
                          payload as string ?? JsonSerializer.Serialize(payload, Options), Options);
        return request is { ProjectId: > 0, Documents.Count: > 0 }
            ? request
            : throw new InvalidOperationException("The recalculation of project months names no project or no document.");
    }
}

/// <summary>Queue target of <see cref="IProjectMonthsRecalculationJob"/>.</summary>
public static class ProjectMonthsRecalculationTarget
{
    /// <summary><c>project{id}-months-{fingerprint of the named months}</c>, for a repeated attempt with <c>-r{attempt}</c>.</summary>
    /// <param name="request">Request.</param>
    /// <remarks>
    /// The same months merge into the waiting job (its payload is identical), so opening and closing a window many times leaves one
    /// waiting job. Different months get a job of their own: a merge would lose the months of one of them. 128 bits of the hash,
    /// because a collision would lose months too. The attempt is a part of the target: a new opening must not merge into the last
    /// attempt of an old one. So are the source months: a job that knows them must not stand for one that asks for the whole year.
    /// </remarks>
    public static string Of(ProjectMonthsRecalculationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var named = string.Join(';', request.Documents.Select(d => string.Create(
            CultureInfo.InvariantCulture, $"{d.Document}:{string.Join(',', d.Months)}")));
        if (request.SourceMonths is { } months)
        {
            named += "|" + string.Join(',', months);
        }

        return PrefixOf(request.ProjectId) + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(named)))[..32]
               + (request.Attempt == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $"-r{request.Attempt}"));
    }

    /// <summary>Start of the target of every such job of the project.</summary>
    /// <param name="projectId">Project.</param>
    public static string PrefixOf(int projectId)
        => string.Create(CultureInfo.InvariantCulture, $"project{projectId}-months-");
}
