using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// PI-FLOW-B (<c>D-600</c>): звідки приходять дані колонок — зі збору (<c>ext.EntityFieldMap</c>, <c>ext.SourceEventMap</c>),
/// із синку довідника (<c>ext.SourceEntity.RegistryDefId</c>) і з методологій (<c>cfg.CalculationBinding</c> +
/// <c>calc.MethodologyReadField</c>). Лише читання.
/// </summary>
/// <remarks>
/// ⚠ Окремо від <see cref="IDependencyGraphProvider"/> навмисно: знімок графа веде каскад перерахунку (рівні, цикли), а
/// збір у ньому не бере участі — вузли джерел лише доповнюють відповідь екрана.
/// </remarks>
public interface IDataLineageReader
{
    /// <summary>Джерела, активні сутності збору і їх ребра «збирає в» шаблон чи довідник.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<CollectionLinks> ReadCollectLinksAsync(CancellationToken ct);

    /// <summary>Родовід колонок таблиць шаблонів (за кодами, через усі версії шаблону).</summary>
    /// <param name="addresses">Адреси колонок.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Рядок на кожну адресу в тому самому порядку.</returns>
    public Task<IReadOnlyList<LineageColumn>> ReadColumnsAsync(IReadOnlyList<LineageColumnAddress> addresses, CancellationToken ct);

    /// <summary>
    /// ✎ all1217-pi-data-flow: звідки методологія бере дані — поля, які читає скрипт версії, і хто їх збирає (мапінги полів,
    /// мапи подій), плюс потоки розрахунку методології, що читають сутність джерела.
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

/// <summary>Активна сутність збору.</summary>
/// <param name="Id">Id <c>ext.SourceEntity</c>.</param>
/// <param name="SourceId">Джерело.</param>
/// <param name="Kind">Вид (<c>D-597</c>).</param>
/// <param name="OwnerCode">Код сутності-власника (шаблону) або <c>null</c>.</param>
/// <param name="Code">Код сутності.</param>
public sealed record CollectionEntityNode(int Id, int SourceId, SourceEntityKind Kind, string? OwnerCode, string Code);

/// <summary>Куди сутність збору пише.</summary>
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

/// <summary>Сирі ребра збору.</summary>
/// <param name="Sources">Джерела, що мають хоч одну активну сутність.</param>
/// <param name="Entities">Активні сутності.</param>
/// <param name="Links">Свідчення.</param>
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

/// <summary>Вхід методології: поле таблиці, яке читає скрипт, і хто його збирає.</summary>
public sealed record LineageInput(string FieldCode, IReadOnlyList<LineageCollector> CollectedBy);

/// <summary>Методологія, що пише в колонку.</summary>
/// <param name="Id">Методологія.</param>
/// <param name="Code">Код.</param>
/// <param name="OutputCode">Вихід, прив'язаний до колонки.</param>
/// <param name="Inputs">Поля, які читає скрипт опублікованих версій (<c>D-568</c>).</param>
public sealed record LineageMethodology(int Id, string Code, string OutputCode, IReadOnlyList<LineageInput> Inputs);

/// <summary>Родовід однієї колонки.</summary>
/// <param name="Address">Адреса.</param>
/// <param name="Found">Чи є така колонка хоч в одній версії шаблону.</param>
/// <param name="CollectedBy">Сутності, що пишуть у колонку напряму.</param>
/// <param name="WrittenBy">Методології, що пишуть у колонку.</param>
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

/// <summary>Звідки методологія бере дані.</summary>
/// <param name="Inputs">Поля скрипту версії й хто їх збирає.</param>
/// <param name="Streams">Потоки розрахунку методології.</param>
public sealed record MethodologyInputSources(IReadOnlyList<LineageInput> Inputs, IReadOnlyList<LineageStream> Streams);
