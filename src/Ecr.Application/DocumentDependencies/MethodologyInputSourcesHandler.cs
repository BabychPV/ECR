using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;

namespace Ecr.Application.DocumentDependencies;

/// <summary>Поле, яке читає скрипт версії, і хто його збирає (порожньо — вводиться в документі чи рахується).</summary>
/// <param name="FieldCode">Код поля.</param>
/// <param name="CollectedBy">Сутності джерел, що пишуть у колонку поля.</param>
public sealed record MethodologyInputSourceDto(string FieldCode, IReadOnlyList<ColumnChainCollectorDto> CollectedBy);

/// <summary>Потік розрахунку методології і сутність джерела, яку він читає.</summary>
/// <param name="CalcSubjectId">Потік.</param>
/// <param name="Code">Код потоку.</param>
/// <param name="SourceCode">Код джерела потоку.</param>
/// <param name="Source">Сутність джерела; <c>null</c> — потік читає власним запитом.</param>
public sealed record MethodologyInputStreamDto(int CalcSubjectId, string Code, string SourceCode, ColumnChainCollectorDto? Source);

/// <summary>Звідки методологія бере дані.</summary>
/// <param name="MethodologyVersionId">Версія.</param>
/// <param name="Fields">Поля скрипту версії.</param>
/// <param name="Streams">Потоки розрахунку методології.</param>
public sealed record MethodologyInputSourcesDto(
    int MethodologyVersionId, IReadOnlyList<MethodologyInputSourceDto> Fields, IReadOnlyList<MethodologyInputStreamDto> Streams);

/// <summary>
/// ✎ all1217-pi-data-flow (PI-FLOW v2, Q3 людини «де видно, звідки методика бере дані»):
/// <c>GET /api/v1/methodologies/{id}/versions/{vid}/input-sources</c> — для кожного поля скрипту, яка сутність джерела (PI тощо)
/// його заповнює. Лише читання метаданих; право — як у переліку входів (<c>Calculation.View</c>), перевіряє
/// <see cref="MethodologyVersionScope"/> у контролері.
/// </summary>
public sealed class MethodologyInputSourcesHandler(IDataLineageReader lineage)
{
    /// <summary>Потрібне право — те саме, що в «Read by the script».</summary>
    public const string Permission = ListMethodologyRequiredInputsHandler.Permission;

    /// <summary>Джерела входів версії.</summary>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="versionId">Версія (належність перевірено).</param>
    /// <param name="ct">Скасування.</param>
    public async Task<MethodologyInputSourcesDto> HandleAsync(int methodologyId, int versionId, CancellationToken ct)
    {
        var sources = await lineage.ReadMethodologyInputsAsync(methodologyId, versionId, ct).ConfigureAwait(false);

        return new MethodologyInputSourcesDto(
            versionId,
            [.. sources.Inputs.Select(i => new MethodologyInputSourceDto(i.FieldCode, [.. i.CollectedBy.Select(ToDto)]))],
            [.. sources.Streams.Select(s => new MethodologyInputStreamDto(
                s.CalcSubjectId, s.CalcSubjectCode, s.SourceCode, s.Source is null ? null : ToDto(s.Source)))]);
    }

    private static ColumnChainCollectorDto ToDto(LineageCollector c)
        => new(c.SourceId, c.SourceCode, c.EntityId, c.EntityKind.ToString(), c.OwnerCode, c.EntityCode, c.SourceField);
}
