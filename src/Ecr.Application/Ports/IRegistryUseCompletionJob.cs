// src/Ecr.Application/Ports/IRegistryUseCompletionJob.cs
namespace Ecr.Application.Ports;

/// <summary>
/// fx-registry-use-complete: records which registries the versions published before this rule read. Queued by the start of the application
/// while something is left; it recalculates nothing and queues nothing.
/// </summary>
public interface IRegistryUseCompletionJob : IBackgroundJob
{
    /// <summary>One target: several starts give one job.</summary>
    public const string Target = "registry-uses";
}
