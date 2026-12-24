using Ecr.Application.Calculations.RegistryReads;

namespace Ecr.Application.Ports;

/// <summary>
/// What the retirement of a registry field has to know about its readers. The number of commands of every method does not depend
/// on entries or templates.
/// </summary>
public interface IRegistryFieldReaderStore
{
    /// <summary>Formulas and validation rules of published template versions whose text reads a registry field.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<TemplateReaderText>> ListTemplateReadersAsync(CancellationToken ct);

    /// <summary>Lookup columns and header fields of template versions; a header field has the resolver's header code.</summary>
    /// <param name="templateVersionIds">Versions.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ILookup<int, LookupColumn>> ListLookupColumnsAsync(IReadOnlyCollection<int> templateVersionIds, CancellationToken ct);

    /// <summary>Every published methodology version, with what tells whether it can read a field of the registries.</summary>
    /// <param name="registryDefIds">The registry of the field and every registry that links to it, at any depth.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<MethodologyReaderVersion>> ListMethodologyVersionsAsync(
        IReadOnlyCollection<int> registryDefIds, CancellationToken ct);

    /// <summary>
    /// Recorded field paths (<c>cfg.RegistryUse</c>) of formula methodology versions and of active rules of registries.
    /// </summary>
    /// <param name="methodologyVersionIds">Versions that are current.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<RegistryPathUse>> ListRecordedPathUsesAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct);

    /// <summary>Active rules of active registries whose text calls <c>REGFIELD</c>, with the code of their registry.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<(string OwnerCode, Domain.Entities.Configuration.RegistryRuleDef Rule)>> ListFieldRulesAsync(
        CancellationToken ct);

    /// <summary>Start of the earliest month that is still open or reopened; <c>null</c> - there is none.</summary>
    /// <param name="utcNow">Now.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<DateOnly?> EarliestOpenMonthAsync(DateTime utcNow, CancellationToken ct);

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

/// <summary>A template expression of a published version that reads a registry field.</summary>
/// <param name="TemplateVersionId">Version.</param>
/// <param name="Kind">One of <c>UsageKinds</c>.</param>
/// <param name="Id">Id of the formula or rule.</param>
/// <param name="Expression">Its text.</param>
/// <param name="Dialect">Dialect of the text.</param>
/// <param name="Label">Template, version, sheet and table.</param>
public sealed record TemplateReaderText(
    int TemplateVersionId, string Kind, string Id, string Expression, Domain.Enums.ExpressionDialect Dialect, string Label);

/// <summary>A published methodology version.</summary>
/// <param name="Id">Version.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="Code">Code of the methodology.</param>
/// <param name="Version">Version number.</param>
/// <param name="EffectiveFrom">First day it is used for; <c>null</c> - never selected.</param>
/// <param name="IsScript">Calculated by a script.</param>
/// <param name="MayReadField">A script that names a recorded registry and whose text can read a field.</param>
public sealed record MethodologyReaderVersion(
    int Id, int MethodologyId, string Code, string Version, DateOnly? EffectiveFrom, bool IsScript, bool MayReadField);
