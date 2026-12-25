// src/Ecr.Infrastructure/Persistence/DocumentSourceNotes.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.DocumentDependencies;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// doc-list-source-issue-kinds: what the document list has to know about source documents to count what the Issues panel counts. One
/// answer for a project, a template and a month, not for a document: 200 documents of a project cost as much as one.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="ISourceIssueReader.SourceMonthNotApproved"/>, <see cref="ISourceIssueReader.SourceProjectMissing"/> — counted
/// here, from the source as it is now: approving the source changes the number at once;</item>
/// <item><see cref="ISourceIssueReader.SourceChangedAfterCalculation"/> — refuses the submission, so a check has it among its findings
/// and it is counted from them;</item>
/// <item><see cref="ISourceIssueReader.SourceMonthEmpty"/>, <see cref="ISourceIssueReader.SourceStreamAmbiguous"/>,
/// <see cref="ISourceIssueReader.SourceChangedInClosedMonth"/> — need the results
/// and cells of the document, so they are counted when a check is saved (<see cref="CheckSourceNote"/>). The note names the state of
/// the source and the run it was counted on; if either is another one now, the list counts them anew (<see cref="Recount"/>) or shows
/// «N+»;</item>
/// <item><see cref="ISourceIssueReader.SourceChangedAfterApproval"/> — only of an approved month; the list row has its own mark for it
/// and shows «N+».</item>
/// </list>
/// </remarks>
/// <param name="db">Context.</param>
/// <param name="graph">Dependency graph of templates: who reads a source document.</param>
/// <param name="mentions">Cache of version texts; <c>null</c> — no cache.</param>
internal sealed class DocumentSourceNotes(EcrDbContext db, IDependencyGraphProvider graph, FormulaMentionCache? mentions)
{
    /// <summary>Counts anew the months whose check is older than the source or the results; <c>null</c> — they stay «at least».</summary>
    public SourceNotesRecount? Recount { get; init; }

    /// <summary>Notes for the documents of a list; empty — none of them reads a source document.</summary>
    /// <param name="documentIds">Documents.</param>
    /// <param name="projectIds">And all documents of these projects; <c>null</c> — of all projects.</param>
    /// <param name="months">Months.</param>
    /// <param name="withState">Also the state of the source (<see cref="SourceNote.State"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<SourceNote>> OfListAsync(
        IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int>? projectIds, IssueMonths months, bool withState, CancellationToken ct)
    {
        // A template that reads a source only through its approvals is one too: the panel shows what is missing there.
        var held = await DirectSourceProjectCheck.HeldAsync(db, versionIds: null, ct).ConfigureAwait(false);
        var consumers = await ConsumersAsync(ct).ConfigureAwait(false);
        consumers.UnionWith(held.Select(h => h.TemplateId));
        if (consumers.Count == 0)
        {
            return [];
        }

        var allProjects = projectIds is null;
        var projects = projectIds?.Distinct().ToList() ?? [];
        var documents = documentIds.Distinct().ToList();
        return await OfAsync(
                db.Documents.AsNoTracking()
                    .Where(d => (allProjects || projects.Contains(d.ProjectId) || documents.Contains(d.Id))
                                && (d.TemplateId == null || consumers.Contains(d.TemplateId.Value))),
                consumers, held, months, withState, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// What a check saves about the source of a document; <c>null</c> — the document reads none in this month. The state and the run
    /// are read first: a change made while the rows are read leaves an older note, which the list does not take for an exact one.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="issues">Reads the notes themselves, as the panel does: kind, source document and month.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<CheckSourceNote?> OfCheckAsync(
        long documentId, int periodKey, Func<Task<IReadOnlyCollection<(string Kind, long SourceDocumentId, int MonthNumber)>>> issues, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(issues);
        var consumers = await ConsumersAsync(ct).ConfigureAwait(false);
        if (consumers.Count == 0)
        {
            return null;
        }

        var note = (await OfAsync(
                    db.Documents.AsNoTracking().Where(d => d.Id == documentId), consumers, held: null, IssueMonths.Month(periodKey), withState: true, ct)
                .ConfigureAwait(false))
            .FirstOrDefault();
        if (note?.State is not { } state)
        {
            return null;
        }

        var run = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join r in db.CalculationRuns.AsNoTracking() on d.ProjectId equals r.ProjectId
                where r.PeriodKey == periodKey && r.Status == CalculationRun.CurrentStatus && r.CalcSubjectId == null
                      && (r.DocumentId == documentId || r.DocumentId == null)
                select (long?)r.Id)
            .MaxAsync(ct).ConfigureAwait(false) ?? 0;

        // The panel: one item for a kind and a source document, its number is the number of months.
        var count = (await issues().ConfigureAwait(false)).Distinct().Count();
        return new CheckSourceNote(count, state, run);
    }

    private async Task<HashSet<int>> ConsumersAsync(CancellationToken ct)
        => (await graph.GetAsync(ct).ConfigureAwait(false)).TemplateDependencies.Select(d => d.ConsumerTemplateId).ToHashSet();

    /// <param name="documents">Documents.</param>
    /// <param name="consumers">Templates that read a source.</param>
    /// <param name="held">Sources of approvals; <c>null</c> — only the state is asked, not what is missing.</param>
    /// <param name="months">Months.</param>
    /// <param name="withState">Also the state.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<List<SourceNote>> OfAsync(
        IQueryable<Domain.Entities.Documents.Document> documents, HashSet<int> consumers,
        IReadOnlyCollection<DirectSourceProjectCheck.HeldSources>? held, IssueMonths months, bool withState, CancellationToken ct)
    {
        var (first, last) = (months.From, months.To);
        var owners = (await (
                    from d in documents.Select(d => new { d.ProjectId, d.TemplateId }).Distinct()
                    join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                    join per in db.Periods.AsNoTracking() on d.ProjectId equals per.ProjectId
                    where per.PeriodKeyValue >= first && per.PeriodKeyValue <= last
                    from pv in db.TemplateVersions.AsNoTracking()
                    where pv.Id == (d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, per.PeriodKeyValue)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, per.PeriodKeyValue))
                    select new
                    {
                        Own = d.TemplateId,
                        Owner = new DirectSourceProjectCheck.Owner
                        {
                            PeriodKey = per.PeriodKeyValue, ProjectId = d.ProjectId, ProjectCode = p.Code, VersionId = pv.Id, Status = pv.Status,
                            TemplateId = d.TemplateId ?? pv.TemplateId, PeriodKind = p.PeriodKind,
                        },
                    })
                .ToListAsync(ct).ConfigureAwait(false))
            .Where(o => consumers.Contains(o.Owner.TemplateId))
            .ToList();
        if (owners.Count == 0)
        {
            return [];
        }

        var missing = held is null ? [] : await MissingAsync(documents, [.. owners.Select(o => o.Owner)], held, months, ct).ConfigureAwait(false);
        var found = await new DocumentSourceIssues(db, graph)
            .OfOwnersAsync([.. owners.Select(o => new OwnTemplate(o.Owner.PeriodKey, o.Owner.TemplateId, o.Owner.PeriodKind, o.Owner.ProjectId))], withState, ct)
            .ConfigureAwait(false);
        return
        [
            .. owners.Select(o =>
            {
                var own = found.GetValueOrDefault((o.Owner.ProjectId, o.Owner.TemplateId, o.Owner.PeriodKey));
                return new SourceNote(o.Owner.ProjectId, o.Own, o.Owner.PeriodKey, own.NotApproved, missing.Contains(o.Owner) ? 1 : 0, own.State);
            }),
            .. missing.Where(m => m.DocumentId is not null)
                .Select(m => new SourceNote(m.ProjectId, m.TemplateId, m.PeriodKey, 0, 1, null) { DocumentId = m.DocumentId }),
        ];
    }

    /// <summary>Owners without a source document, and single documents whose approval alone still reads one that is not there.</summary>
    private async Task<HashSet<DirectSourceProjectCheck.Owner>> MissingAsync(
        IQueryable<Domain.Entities.Documents.Document> documents, List<DirectSourceProjectCheck.Owner> owners,
        IReadOnlyCollection<DirectSourceProjectCheck.HeldSources> held, IssueMonths months, CancellationToken ct)
    {
        var approvals = held.Count == 0
            ? []
            : await DirectSourceProjectCheck.ApprovalsAsync(db, documents, held, months.From, months.To, ct).ConfigureAwait(false);
        var byMonth = owners.ToLookup(o => (o.ProjectId, o.PeriodKey, o.VersionId));
        owners.AddRange([
            .. approvals
                .GroupBy(a => (a.DocumentId, Month: (a.ProjectId, a.PeriodKey, a.Set.VersionId)))
                .SelectMany(g => byMonth[g.Key.Month].Take(1).Select(o => o.Of(g.Key.DocumentId, [.. g.SelectMany(a => a.Set.Codes)]))),
        ]);

        var revision = (await graph.GetAsync(ct).ConfigureAwait(false)).Revision;
        return
        [
            .. (await DirectSourceProjectCheck.MissingAsync(db, owners, mentions, revision, ct).ConfigureAwait(false))
                .Where(m => m.Missing.Count > 0)
                .Select(m => m.Owner),
        ];
    }
}

/// <summary>Source notes of the documents of one project and template in one month; the names are read by the query of the list.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="TemplateId">Template of the document; <c>null</c> — documents without their own template.</param>
/// <param name="PeriodKey">Month.</param>
/// <param name="NotApproved">Months of the source that are not approved.</param>
/// <param name="Missing">1 — the project has no source document in the year.</param>
/// <param name="State">State of the source, for comparison with a saved check; <c>null</c> — no source document or not asked.</param>
internal sealed record SourceNote(
    [property: JsonPropertyName("j")] int ProjectId,
    [property: JsonPropertyName("t")] int? TemplateId,
    [property: JsonPropertyName("p")] int PeriodKey,
    [property: JsonPropertyName("na")] int NotApproved,
    [property: JsonPropertyName("ms")] int Missing,
    [property: JsonPropertyName("st")] string? State)
{
    /// <summary>Set: only «no source document», and only for this document (its approval reads a source of its own).</summary>
    [JsonPropertyName("d")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? DocumentId { get; init; }

    /// <summary>Notes as the parameter of the query.</summary>
    public static string Json(IReadOnlyList<SourceNote> notes) => JsonSerializer.Serialize(notes);
}

/// <summary>The same rules as <see cref="ListAsync"/>, for many projects and templates at once.</summary>
internal sealed partial class DocumentSourceIssues
{
    /// <summary>
    /// For each owner: how many of its months the source has not approved, and the state of its sources. The number of commands does
    /// not depend on the number of owners.
    /// </summary>
    /// <param name="owners">Template and project in a period.</param>
    /// <param name="withState">Also the state.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An owner without a source document is not in the answer.</returns>
    internal async Task<Dictionary<(int ProjectId, int TemplateId, int PeriodKey), (int NotApproved, string? State)>> OfOwnersAsync(
        IReadOnlyCollection<OwnTemplate> owners, bool withState, CancellationToken ct)
    {
        var result = new Dictionary<(int, int, int), (int, string?)>();
        var snapshot = await graph.GetAsync(ct).ConfigureAwait(false);
        var edges = snapshot.TemplateDependencies.GroupBy(d => d.ConsumerTemplateId).ToDictionary(g => g.Key, g => g.Select(d => d.EdgeKey).ToHashSet());
        var links = await SourceLinks
            .LoadCachedAsync(
                db, snapshot.Revision, ct, [.. snapshot.TemplateDependencies.Where(d => d.Direct).Select(d => d.SourceTemplateId).Distinct()])
            .ConfigureAwait(false);
        var bindings = owners
            .DistinctBy(o => (o.ProjectId, o.TemplateId, o.PeriodKey))
            .SelectMany(o => links
                .Where(l => edges.TryGetValue(o.TemplateId, out var own) && own.Contains(l.EdgeKey) && (withState || l.State == DocumentSourceState.ApprovedOnly))
                .Select(l => (Owner: o, Link: l, Key: (Template: l.SourceTemplateId, Year: o.PeriodKey / 100, Project: (int?)o.ProjectId))))
            .ToList();
        var chosen = await ResolveSourcesAsync([.. bindings.Select(b => b.Key).Distinct()], ct).ConfigureAwait(false);
        var read = bindings.Where(b => chosen.ContainsKey(b.Key)).ToList();
        if (read.Count == 0)
        {
            return result;
        }

        var gated = read.Where(b => b.Link.State == DocumentSourceState.ApprovedOnly).Select(b => chosen[b.Key]).ToList();
        var approved = (await DocumentSourceGate
                .ApprovedMonthTimesAsync(
                    db, [.. gated.Select(s => s.DocumentId).Distinct()], [.. gated.SelectMany(s => s.Tables).Distinct()], ct).ConfigureAwait(false))
            .Keys.Select(k => (k.DocumentId, k.TableDefId, k.Year, k.Month)).ToHashSet();
        bool Approved((long DocumentId, PeriodKind Kind, List<int> Tables) source, int year, int month)
            => source.Tables.Exists(t => approved.Contains((source.DocumentId, t, year, month)));

        Dictionary<(long DocumentId, int Period), string> states = !withState
            ? new()
            : await CurrentStatesAsync(
                    [
                        .. read.GroupBy(b => chosen[b.Key].DocumentId).Select(g =>
                        {
                            // All periods of the year, as other readers ask: one entry of the cache for all of them.
                            var source = chosen[g.First().Key];
                            return new StateSource(
                                source.DocumentId, source.Tables,
                                [.. g.Select(b => b.Key.Year).Distinct().SelectMany(y => Enumerable.Range(1, 12).Select(m => OwnerPeriod(source.Kind, y, m))).Distinct()]);
                        }),
                    ],
                    legacy: false, ct)
                .ConfigureAwait(false);

        foreach (var group in read.GroupBy(b => (b.Owner.ProjectId, b.Owner.TemplateId, b.Owner.PeriodKey)))
        {
            var closed = new HashSet<int>();
            var state = new StringBuilder();
            foreach (var (owner, link, key) in group.OrderBy(b => b.Link.SourceTemplateId))
            {
                var source = chosen[key];
                foreach (var month in DocumentSourceGate.OwnedMonths(owner.PeriodKind, owner.PeriodKey % 100))
                {
                    var open = link.State != DocumentSourceState.ApprovedOnly || Approved(source, key.Year, month);
                    if (!open)
                    {
                        closed.Add(month);
                    }

                    if (withState)
                    {
                        state.Append(CultureInfo.InvariantCulture, $"{source.DocumentId}:{month}:{(open ? 1 : 0)}:")
                            .Append(states.GetValueOrDefault((source.DocumentId, OwnerPeriod(source.Kind, key.Year, month)))).Append(';');
                    }
                }
            }

            result[group.Key] = (
                closed.Count,
                withState ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state.ToString())))[..32] : null);
        }

        return result;
    }
}
