// src/Ecr.Infrastructure/Jobs/RecalculationBatchOrder.cs
using Ecr.Application.DocumentDependencies;

namespace Ecr.Infrastructure.Jobs;

/// <summary>A document of a batch and its template (<c>null</c> - a document without one).</summary>
internal readonly record struct BatchDocument(long DocumentId, int? TemplateId);

/// <summary>The place of a document in a batch.</summary>
/// <param name="DocumentId">The document.</param>
/// <param name="IsSource">Another document of the batch reads it.</param>
/// <param name="Sources">Documents of the batch it reads itself, without those it is in a cycle with.</param>
internal sealed record BatchPlace(long DocumentId, bool IsSource, IReadOnlyList<long> Sources);

/// <summary>
/// The order of a recalculation of many documents: a document that reads another document of the batch comes after it. Otherwise its
/// months are calculated from the old numbers and a second time by the cascade of the source.
/// </summary>
internal static class RecalculationBatchOrder
{
    /// <summary>
    /// Sources first, by depth; then the documents that wait for nobody (they use the free places meanwhile), then the readers by depth.
    /// Inside a step by id, as before. The documents belong to one project: a document is read inside its own project only.
    /// </summary>
    /// <param name="documents">The documents of the batch.</param>
    /// <param name="graph">Who reads whom; <c>null</c> - not known: the order is by id.</param>
    /// <remarks>Templates of one cycle do not wait for each other: nobody would ever start.</remarks>
    public static IReadOnlyList<BatchPlace> Plan(IReadOnlyList<BatchDocument> documents, DependencyGraphSnapshot? graph)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var ofTemplate = documents.Where(d => d.TemplateId is not null).ToLookup(d => d.TemplateId!.Value, d => d.DocumentId);
        var cycleOf = new Dictionary<int, int>();
        for (var i = 0; i < (graph?.Cycles.Count ?? 0); i++)
        {
            foreach (var template in graph!.Cycles[i])
            {
                cycleOf[template] = i;
            }
        }

        var sourcesOf = (graph?.TemplateDependencies ?? [])
            .Where(e => e.SourceTemplateId != e.ConsumerTemplateId && ofTemplate.Contains(e.SourceTemplateId) && ofTemplate.Contains(e.ConsumerTemplateId)
                        && !(cycleOf.TryGetValue(e.SourceTemplateId, out var a) && cycleOf.TryGetValue(e.ConsumerTemplateId, out var b) && a == b))
            .Select(e => (e.ConsumerTemplateId, e.SourceTemplateId))
            .Distinct()
            .ToLookup(e => e.ConsumerTemplateId, e => e.SourceTemplateId);
        var read = sourcesOf.SelectMany(s => s).ToHashSet();

        // Without the cycles the longest way has fewer steps than there are templates.
        var depth = ofTemplate.ToDictionary(t => t.Key, _ => 0);
        for (var (step, moved) = (0, true); moved && step < depth.Count; step++)
        {
            moved = false;
            foreach (var reader in sourcesOf)
            {
                var after = reader.Max(s => depth[s]) + 1;
                if (after > depth[reader.Key])
                {
                    depth[reader.Key] = after;
                    moved = true;
                }
            }
        }

        return
        [
            .. documents
                .Select(d => (
                    Place: new BatchPlace(
                        d.DocumentId, d.TemplateId is { } own && read.Contains(own),
                        d.TemplateId is { } reader ? [.. sourcesOf[reader].SelectMany(s => ofTemplate[s]).Order()] : []),
                    Depth: d.TemplateId is { } template ? depth[template] : 0))
                .OrderBy(d => d.Depth)
                .ThenBy(d => d.Place.IsSource ? 0 : 1)
                .ThenBy(d => d.Place.DocumentId)
                .Select(d => d.Place),
        ];
    }
}
