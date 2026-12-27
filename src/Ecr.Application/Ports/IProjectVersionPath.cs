namespace Ecr.Application.Ports;

/// <summary>What is known about the versions a project has been on, right before it moves on.</summary>
/// <param name="TemplateId">The template of the version.</param>
/// <param name="Since">Since when the path is known; the smallest time - from its beginning; <c>null</c> - only from this move on.</param>
/// <param name="Version">The number of the version, as people know it.</param>
/// <param name="IsKnown">The whole path is known: for every entry of the journal it can be said which column its number stands in.</param>
public sealed record VersionPathStart(int TemplateId, DateTime? Since, string Version, bool IsKnown);

/// <summary>F187: the kept path of a project through the versions of a template (<c>VersionPathRecord</c>).</summary>
public interface IProjectVersionPath
{
    /// <summary>What is known before a move.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="versionId">The version the project is on.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<VersionPathStart> ReadStartAsync(int projectId, int versionId, CancellationToken ct);

    /// <summary>How many renames of columns the moves of the project have kept in the template.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="templateId">Template.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountRenamesAsync(int projectId, int templateId, CancellationToken ct);
}
