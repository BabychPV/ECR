// src/Ecr.Application/Ports/IUnarchiveProjectJob.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;

namespace Ecr.Application.Ports;

/// <summary>
/// Marker of the job that opens an archived project whose year came back without its last step: every number a person typed has to be marked first, and
/// that takes minutes in a large project.
/// </summary>
/// <remarks>One transaction, as in the request: a job that is stopped or fails leaves the project in the archive with no mark.</remarks>
public interface IUnarchiveProjectJob : IBackgroundJob;

/// <summary>Payload of <see cref="IUnarchiveProjectJob"/>.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="Reason">Reason the person gave.</param>
/// <param name="WindowOffsetDays">New offset of the window; <c>null</c> - as in the system.</param>
/// <param name="Actor">Who pressed: the rights are asked again when the job runs, and the entries of the journal carry this name.</param>
public sealed record UnarchiveProjectTask(int ProjectId, string Reason, int? WindowOffsetDays, JobActor? Actor)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Reads the payload of the queue: typed or JSON.</summary>
    /// <param name="payload">Payload.</param>
    public static UnarchiveProjectTask Parse(object? payload)
    {
        var task = payload as UnarchiveProjectTask
                   ?? JsonSerializer.Deserialize<UnarchiveProjectTask>(payload as string ?? JsonSerializer.Serialize(payload, Options), Options);
        return task is { ProjectId: > 0, Reason.Length: > 0 }
            ? task
            : throw new InvalidOperationException("The return of a project from the archive names no project or no reason.");
    }
}

/// <summary>Queue target of <see cref="IUnarchiveProjectJob"/>: one for each project, so a second press meets the first.</summary>
public static class UnarchiveProjectTarget
{
    /// <summary>Start of the key of every such job, up to the number of the project.</summary>
    public const string KeyHead = nameof(IUnarchiveProjectJob) + "~project";

    /// <summary><c>project{id}-unarchive</c>.</summary>
    /// <param name="projectId">Project.</param>
    public static string Of(int projectId) => string.Create(CultureInfo.InvariantCulture, $"project{projectId}-unarchive");

    /// <summary>Start of the identifier or of the stored target of the jobs of one project.</summary>
    /// <param name="projectId">Project.</param>
    public static string KeyPrefixOf(int projectId) => string.Create(CultureInfo.InvariantCulture, $"{KeyHead}{projectId}-");
}
