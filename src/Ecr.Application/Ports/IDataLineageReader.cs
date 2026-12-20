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
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="versionId">Версія.</param>
    /// <param name="ct">Скасування.</param>
    public Task<MethodologyInputSources> ReadMethodologyInputsAsync(int methodologyId, int versionId, CancellationToken ct);
}

/// <summary>Джерело даних.</summary>
/// <param name="Id">Id <c>ext.DataSource</c>.</param>
/// <param name="Code">Код.</param>
public sealed record CollectionSourceNode(int Id, string Code);

/// <summary>Active collection entity.</summary>
/// <param name="Id">Id <c>ext.SourceEntity</c>.</param>
/// <param name="SourceId">Джерело.</param>
/// <param name="Kind">Вид (<c>D-597</c>).</param>
/// <param name="OwnerCode">Код сутності-власника (шаблону) або <c>null</c>.</param>
/// <param name="Code">Код сутності.</param>
public sealed record CollectionEntityNode(int Id, int SourceId, SourceEntityKind Kind, string? OwnerCode, string Code);

/// <summary>Where a collection entity writes.</summary>
public enum CollectTarget : byte
{
    /// <summary>Колонка таблиці шаблону.</summary>
    Template = 0,

    /// <summary>Довідник.</summary>
    Registry = 1,
}

/// <summary>Одне свідчення «сутність збирає в шаблон / довідник».</summary>
/// <param name="EntityId">Сутність.</param>
/// <param name="Target">Вид цілі.</param>
/// <param name="TargetId">Id шаблону / довідника.</param>
/// <param name="TargetCode">Код цілі (вузол додається, якщо графа його не має).</param>
/// <param name="Evidence"><c>entityFieldMap</c>, <c>sourceEventMap</c> або <c>registrySync</c>.</param>
/// <param name="EvidenceId">Id мапінгу / мапи подій / сутності.</param>
/// <param name="Detail">Що саме: <c>таблиця.колонка ← поле</c>.</param>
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

/// <summary>Адреса колонки таблиці шаблону кодами (як у описі звітного набору).</summary>
public sealed record LineageColumnAddress(string TemplateCode, string SheetCode, string TableCode, string ColumnCode);

/// <summary>Хто збирає колонку.</summary>
/// <param name="SourceId">Джерело.</param>
/// <param name="SourceCode">Код джерела.</param>
/// <param name="EntityId">Сутність.</param>
/// <param name="EntityKind">Вид сутності.</param>
/// <param name="OwnerCode">Власник сутності.</param>
/// <param name="EntityCode">Код сутності.</param>
/// <param name="SourceField">Поле (атрибут) джерела.</param>
public sealed record LineageCollector(
    int SourceId, string SourceCode, int EntityId, SourceEntityKind EntityKind, string? OwnerCode, string EntityCode, string SourceField);

/// <summary>Methodology input: a table field read by the script, and who collects it.</summary>
public sealed record LineageInput(string FieldCode, IReadOnlyList<LineageCollector> CollectedBy);

/// <summary>Методологія, що пише в колонку.</summary>
/// <param name="Id">Методологія.</param>
/// <param name="Code">Код.</param>
/// <param name="OutputCode">Вихід, прив'язаний до колонки.</param>
/// <param name="Inputs">Поля, які читає скрипт опублікованих версій (<c>D-568</c>).</param>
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

/// <summary>Потік розрахунку, що читає сутність джерела для методології.</summary>
/// <param name="CalcSubjectId">Потік.</param>
/// <param name="CalcSubjectCode">Код потоку.</param>
/// <param name="Source">Сутність джерела; <c>null</c> — потік читає власним запитом.</param>
/// <param name="SourceCode">Код джерела потоку.</param>
public sealed record LineageStream(int CalcSubjectId, string CalcSubjectCode, LineageCollector? Source, string SourceCode);

/// <summary>Where a methodology gets its data.</summary>
/// <param name="Inputs">Fields of the version script and who collects them.</param>
/// <param name="Streams">Methodology calculation streams.</param>
public sealed record MethodologyInputSources(IReadOnlyList<LineageInput> Inputs, IReadOnlyList<LineageStream> Streams);
