using Ecr.Application.Ports;

namespace Ecr.Application.DocumentDependencies;

/// <summary>
/// PI-FLOW-B (<c>D-600</c>): вузли <c>source</c> / <c>sourceEntity</c> і ребра <c>collects</c> у відповіді графа.
/// </summary>
/// <remarks>
/// <para>
/// Ребра (дані течуть за стрілкою): <c>source → sourceEntity</c> (сутність належить джерелу, доказ <c>membership</c>),
/// <c>sourceEntity → template</c> (мапінг у колонку таблиці шаблону — <c>entityFieldMap</c>, мапа подій —
/// <c>sourceEventMap</c>), <c>sourceEntity → registry</c> (мапінг у поле довідника чи синк довідника — <c>registrySync</c>).
/// </para>
/// <para>
/// ⚠ Не <c>fills</c>: у контракті (<c>02-contracts.md</c>) <c>fills</c> — «документ → довідник». Знімок графа (рівні, цикли)
/// збору не бачить: джерело не є документом і в порядок перерахунку не входить.
/// </para>
/// </remarks>
public static class CollectionGraph
{
    /// <summary>Вид ребра.</summary>
    public const string Collects = "collects";

    /// <summary>Вид вузла «джерело даних».</summary>
    public const string SourceKind = "source";

    /// <summary>Вид вузла «сутність збору».</summary>
    public const string EntityKind = "sourceEntity";

    /// <summary>Доповнює відповідь графа вузлами джерел і ребрами збору; спільна стеля ребер — <see cref="GetDependencyGraphHandler.MaxEdges"/>.</summary>
    /// <param name="graph">Відповідь графа без збору.</param>
    /// <param name="links">Сирі ребра збору.</param>
    public static DependencyGraphDto Append(DependencyGraphDto graph, CollectionLinks links)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(links);

        var entities = links.Entities.ToDictionary(e => e.Id);
        var sources = links.Sources.Where(s => links.Entities.Any(e => e.SourceId == s.Id)).ToList();
        var known = graph.Nodes.Select(n => (n.Kind, n.Id)).ToHashSet();

        var nodes = new List<DependencyNodeDto>(graph.Nodes);
        nodes.AddRange(sources.OrderBy(s => s.Code, StringComparer.OrdinalIgnoreCase).Select(s => new DependencyNodeDto(SourceKind, s.Id, s.Code)));
        nodes.AddRange(links.Entities
            .Where(e => sources.Any(s => s.Id == e.SourceId))
            .OrderBy(e => e.Code, StringComparer.OrdinalIgnoreCase)
            .Select(e => new DependencyNodeDto(EntityKind, e.Id, e.Code, e.Kind.ToString(), e.OwnerCode)));

        var edges = new List<DependencyEdgeDto>();
        foreach (var e in links.Entities.Where(e => sources.Any(s => s.Id == e.SourceId)).OrderBy(e => e.SourceId).ThenBy(e => e.Id))
        {
            edges.Add(Edge(SourceKind, e.SourceId, EntityKind, e.Id, [new DependencyEvidenceDto("membership", e.Id, null, e.Code)], 1));
        }

        foreach (var group in links.Links
            .Where(l => entities.ContainsKey(l.EntityId))
            .GroupBy(l => (l.EntityId, l.Target, l.TargetId))
            .OrderBy(g => g.Key.EntityId).ThenBy(g => g.Key.Target).ThenBy(g => g.Key.TargetId))
        {
            var target = group.Key.Target == CollectTarget.Template ? "template" : "registry";
            if (known.Add((target, group.Key.TargetId)))
            {
                nodes.Add(new DependencyNodeDto(target, group.Key.TargetId, group.First().TargetCode));
            }

            var evidence = group
                .OrderBy(l => l.Evidence, StringComparer.Ordinal).ThenBy(l => l.EvidenceId)
                .Select(l => new DependencyEvidenceDto(l.Evidence, l.EvidenceId, null, l.Detail))
                .ToList();
            edges.Add(Edge(
                EntityKind, group.Key.EntityId, target, group.Key.TargetId,
                [.. evidence.Take(GetDependencyGraphHandler.MaxEvidencePerEdge)], evidence.Count));
        }

        var room = Math.Max(0, GetDependencyGraphHandler.MaxEdges - graph.Edges.Count);
        return graph with
        {
            Nodes = nodes,
            Edges = [.. graph.Edges, .. edges.Take(room)],
            Truncated = graph.Truncated || edges.Count > room,
        };
    }

    private static DependencyEdgeDto Edge(
        string fromKind, int fromId, string toKind, int toId, IReadOnlyList<DependencyEvidenceDto> evidence, int total)
        => new(Collects, fromKind, fromId, toKind, toId, "all", 0, evidence, total);
}
