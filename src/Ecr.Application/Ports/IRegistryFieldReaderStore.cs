namespace Ecr.Application.Ports;

/// <summary>What the retirement of a registry field has to know about its readers.</summary>
public interface IRegistryFieldReaderStore
{
    /// <summary>
    /// Recorded field reads of everything that is current: formulas of published template versions, formulas of the newest published
    /// version of every methodology, and active rules of registries. The number of commands does not depend on entries or templates.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<RegistryPathUse>> ListCurrentPathUsesAsync(CancellationToken ct);

    /// <summary>Entries that hold a value of the field.</summary>
    /// <param name="registryFieldDefId">Field.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountEntriesWithValueAsync(int registryFieldDefId, CancellationToken ct);
}

/// <summary>One recorded read of a field path.</summary>
/// <param name="RegistryDefId">Registry the path starts at.</param>
/// <param name="FieldPath">Field codes joined by dots.</param>
/// <param name="Kind">One of <c>UsageKinds</c>.</param>
/// <param name="Id">Id of the reader.</param>
/// <param name="Label">What a person knows the reader by.</param>
/// <param name="Route">Route of the client to it; <c>null</c> - no screen of its own.</param>
public sealed record RegistryPathUse(int RegistryDefId, string FieldPath, string Kind, string Id, string Label, string? Route);
