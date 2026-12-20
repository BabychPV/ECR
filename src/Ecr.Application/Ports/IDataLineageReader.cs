using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// PI-FLOW-B (<c>D-600</c>): where column data comes from — collection (<c>ext.EntityFieldMap</c>, <c>ext.SourceEventMap</c>),
/// registry sync (<c>ext.SourceEntity.RegistryDefId</c>) and methodologies (<c>cfg.CalculationBinding</c> +
/// <c>calc.MethodologyReadField</c>). Read only.
/// </summary>
/// <remarks>
/// ⚠ Deliberately separate from <see cref="IDependencyGraphProvider"/>: the graph snapshot drives the recalculation cascade (levels, cycles), and
/// collection does not take part in it — source nodes only supplement the screen response.
/// </remarks>
public interface IDataLineageReader
{
    /// <summary>Sources, active collection entities and their "collects into" edges to a template or registry.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<CollectionLinks> ReadCollectLinksAsync(CancellationToken ct);

    /// <summary>Lineage of template table columns (by codes, across all template versions).</summary>
    /// <param name="addresses">Column addresses.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A row for each address in the same order.</returns>
    public Task<IReadOnlyList<LineageColumn>> ReadColumnsAsync(IReadOnlyList<LineageColumnAddress> addresses, CancellationToken ct);

    /// <summary>
    /// ✎ all1217-pi-data-flow: where a methodology gets its data — fields read by the version's script and who collects them (field mappings,
    /// event maps), plus methodology calculation streams that read a source entity.
    /// </summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="versionId">Version.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<MethodologyInputSources> ReadMethodologyInputsAsync(int methodologyId, int versionId, CancellationToken ct);
}

/// <summary>Джерело даних.</summary>
/// <param name="Id">Id <c>ext.DataSource</c>.</param>
/// <param name="Code">Code.</param>
public sealed record CollectionSourceNode(int Id, string Code);

/// <summary>Active collection entity.</summary>
/// <param name="Id">Id <c>ext.SourceEntity</c>.</param>
/// <param name="SourceId">Source.</param>
/// <param name="Kind">Kind (<c>D-597</c>).</param>
/// <param name="OwnerCode">Code of the owner entity (template) or <c>null</c>.</param>
/// <param name="Code">Entity code.</param>
public sealed record CollectionEntityNode(int Id, int SourceId, SourceEntityKind Kind, string? OwnerCode, string Code);

/// <summary>Where a collection entity writes.</summary>
public enum CollectTarget : byte
{
    /// <summary>Колонка таблиці шаблону.</summary>
    Template = 0,

    /// <summary>Довідник.</summary>
    Registry = 1,
}

/// <summary>One piece of evidence "the entity collects into a template / registry".</summary>
/// <param name="EntityId">Entity.</param>
/// <param name="Target">Target kind.</param>
/// <param name="TargetId">Template / registry Id.</param>
/// <param name="TargetCode">Target code (the node is added if the graph does not have it).</param>
/// <param name="Evidence"><c>entityFieldMap</c>, <c>sourceEventMap</c> or <c>registrySync</c>.</param>
/// <param name="EvidenceId">Id of the mapping / event map / entity.</param>
/// <param name="Detail">What exactly: <c>table.column ← field</c>.</param>
public sealed record CollectLink(
    int EntityId, CollectTarget Target, int TargetId, string TargetCode, string Evidence, int EvidenceId, string? Detail);

/// <summary>Raw collection edges.</summary>
/// <param name="Sources">Sources that have at least one active entity.</param>
/// <param name="Entities">Active entities.</param>
/// <param name="Links">Evidence.</param>
public sealed record CollectionLinks(
    IReadOnlyList<CollectionSourceNode> Sources,
    IReadOnlyList<CollectionEntityNode> Entities,
    IReadOnlyList<CollectLink> Links);

/// <summary>Template table column address by codes (as in the report set description).</summary>
public sealed record LineageColumnAddress(string TemplateCode, string SheetCode, string TableCode, string ColumnCode);

/// <summary>Who collects the column.</summary>
/// <param name="SourceId">Source.</param>
/// <param name="SourceCode">Source code.</param>
/// <param name="EntityId">Entity.</param>
/// <param name="EntityKind">Entity kind.</param>
/// <param name="OwnerCode">Entity owner.</param>
/// <param name="EntityCode">Entity code.</param>
/// <param name="SourceField">Source field (attribute).</param>
public sealed record LineageCollector(
    int SourceId, string SourceCode, int EntityId, SourceEntityKind EntityKind, string? OwnerCode, string EntityCode, string SourceField);

/// <summary>Methodology input: a table field read by the script, and who collects it.</summary>
public sealed record LineageInput(string FieldCode, IReadOnlyList<LineageCollector> CollectedBy);

/// <summary>Methodology that writes into the column.</summary>
/// <param name="Id">Methodology.</param>
/// <param name="Code">Code.</param>
/// <param name="OutputCode">Output bound to the column.</param>
/// <param name="Inputs">Fields read by the script of published versions (<c>D-568</c>).</param>
public sealed record LineageMethodology(int Id, string Code, string OutputCode, IReadOnlyList<LineageInput> Inputs);

/// <summary>Lineage of one column.</summary>
/// <param name="Address">Address.</param>
/// <param name="Found">Whether such a column exists in at least one template version.</param>
/// <param name="CollectedBy">Entities that write into the column directly.</param>
/// <param name="WrittenBy">Methodologies that write into the column.</param>
public sealed record LineageColumn(
    LineageColumnAddress Address,
    bool Found,
    IReadOnlyList<LineageCollector> CollectedBy,
    IReadOnlyList<LineageMethodology> WrittenBy);

/// <summary>Calculation stream that reads a source entity for a methodology.</summary>
/// <param name="CalcSubjectId">Stream.</param>
/// <param name="CalcSubjectCode">Stream code.</param>
/// <param name="Source">Source entity; <c>null</c> — the stream reads with its own query.</param>
/// <param name="SourceCode">Stream source code.</param>
public sealed record LineageStream(int CalcSubjectId, string CalcSubjectCode, LineageCollector? Source, string SourceCode);

/// <summary>Where a methodology gets its data.</summary>
/// <param name="Inputs">Fields of the version script and who collects them.</param>
/// <param name="Streams">Methodology calculation streams.</param>
public sealed record MethodologyInputSources(IReadOnlyList<LineageInput> Inputs, IReadOnlyList<LineageStream> Streams);
