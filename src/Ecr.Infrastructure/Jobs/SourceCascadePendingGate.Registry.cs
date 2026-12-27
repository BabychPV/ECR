using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Live jobs after a change of a registry (<see cref="RegistryImpactJobs"/>), and which live jobs of sources are looked up at all.</summary>
public sealed partial class SourceCascadePendingGate
{
    // With the clock, as the job has it: a closed month reopened for one document counts.
    private readonly RegistryImpactStore _impact = new(db, periods, clock);

    private bool InMemory => scheduler is not { EnlistsInCallerTransaction: true };

    /// <summary>
    /// Whether one of the jobs will recalculate one of the documents in its year although it does not name it: the question the job itself
    /// asks, for these documents only. No command without such a job.
    /// </summary>
    private async Task<bool> RegistryReachesAsync(
        IReadOnlyCollection<GateRow> jobs, IReadOnlyCollection<(long DocumentId, int Year)> documents, CancellationToken ct)
    {
        var meanings = jobs.Select(j => RegistryImpactJobs.Of(j.TargetKey, j.Payload)).OfType<RegistryImpactJobs.Meaning>()
            .SelectMany(m => m.RegistryDefIds.Select(registry => (Registry: registry, m.Year)))
            .Distinct();
        foreach (var (registry, year) in meanings)
        {
            long[] asked = [.. documents.Where(d => year is null || d.Year == year).Select(d => d.DocumentId).Distinct()];
            if (asked.Length > 0
                && (year is { } known
                    ? await _impact.ListImpactedForYearAsync(registry, known, asked, ct).ConfigureAwait(false)
                    : await _impact.ListImpactedForDocumentsAsync(registry, asked, ct).ConfigureAwait(false)).Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The templates that are sources in the graph as JSON, and the documents a test names as sources.</summary>
    private async Task<(string Templates, string Also)> SourceFilterAsync(Upstream? upstream, CancellationToken ct)
    {
        if (upstream is null)
        {
            return ("[]", "[]");
        }

        var sources = upstream.Edges.Where(e => upstream.AutoSources.Contains(e.EdgeKey) || upstream.ApprovedSources.Contains(e.EdgeKey)).ToList();
        long[] named = ChosenSourcesProbe is null
            ? []
            : [.. (await ChosenSourcesProbe([.. sources.Select(e => e.EdgeKey).Distinct()], ct).ConfigureAwait(false)).Values.Distinct()];
        return (JsonSerializer.Serialize(sources.Select(e => e.SourceTemplateId).Distinct()), JsonSerializer.Serialize(named));
    }
}
