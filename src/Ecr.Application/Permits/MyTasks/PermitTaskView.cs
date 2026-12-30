using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.MyTasks;

/// <summary>
/// What one reader sees of places that were found for them or for everybody: the one place where the rights to a permit task are asked. Whoever sees no
/// place of a permit is not told that there is one.
/// </summary>
/// <param name="profile">The reader.</param>
/// <param name="access">Decides about their limits in documents.</param>
/// <param name="registries">Header registries of the permits they maintain.</param>
/// <param name="projects">Projects whose documents they see.</param>
/// <param name="owned">Projects where they are told of their own documents only.</param>
internal sealed class PermitTaskView(
    AccessProfile profile, IAccessDecisionService access, IReadOnlySet<int> registries, IReadOnlySet<int> projects, IReadOnlySet<int> owned)
{
    private readonly Dictionary<long, PermitTaskPermit> _seen = [];
    private readonly Dictionary<(int Registry, int Project), bool> _open = [];
    private readonly Dictionary<(long Document, bool ForOthers), DocumentReadScope> _scopes = [];

    private IReadOnlyList<long> _order = [];

    /// <summary>The permits they see a place of; the earliest end first.</summary>
    public IEnumerable<PermitTaskPermit> InOrder => _order.Where(_seen.ContainsKey).Select(p => _seen[p]);

    /// <summary>
    /// A document of their own that holds a permit is gone or has another owner now, or it is not known which one does: only a new look says what is left.
    /// </summary>
    public bool IsOwnOutdated { get; private set; }

    /// <summary>
    /// Adds the permits of <paramref name="found"/> that this reader sees a place of, until there are more than <paramref name="take"/> of them.
    /// </summary>
    /// <param name="found">The places.</param>
    /// <param name="order">All permits, the earliest end first.</param>
    /// <param name="take">Rows of the answer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> - a document that stands for others is gone or has another owner now, so permits may be missing.</returns>
    /// <remarks>
    /// A permit is named by any of its places that the reader sees; the header is seen by everybody who sees the document. In a project where they are told
    /// of their own documents only, the document that holds the permit is asked for its owner of now, also for a header: it may have been handed over since it
    /// was found. The column is asked by its id: a code that a later version renamed is not known any more, and the place would be hidden from everybody.
    /// ⛔ A document that stands for others is asked without what the reader was given in it alone, and only while its owner is the one of the others: the
    /// answer may be minutes old, and the reader must not be told of permits in documents that are closed to them.
    /// One document of a permit is asked first, the others only when that one does not answer: a permit may have hundreds.
    /// </remarks>
    public async Task<bool> AddAsync(PermitTaskIndex found, IReadOnlyList<long> order, int take, CancellationToken ct)
    {
        _order = order;
        var permits = found.Permits.Where(p => registries.Contains(p.RegistryDefId)).ToDictionary(p => p.Id);
        foreach (var permit in permits.Values.Where(p => p.Places.Any(k => found.Kinds[k] is { } kind && !IsAsked(kind) && IsOpen(p, kind))))
        {
            _seen.TryAdd(permit.Id, permit);
        }

        var answers = new bool?[found.Kinds.Count];
        var whole = true;
        foreach (var most in new[] { 1, int.MaxValue })
        {
            var asked = Missing(permits.Keys, order, take)
                .SelectMany(p => permits[p].Places
                    .Where(k => answers[k] != false && IsAsked(found.Kinds[k]) && IsOpen(permits[p], found.Kinds[k]))
                    .Take(most)
                    .Select(k => (Permit: permits[p], Kind: k)))
                .ToList();
            if (asked.Count == 0)
            {
                break;
            }

            foreach (var group in asked.Select(a => KeyOf(found.Kinds[a.Kind])).Distinct().Where(k => !_scopes.ContainsKey(k)).ToLookup(k => k.ForOthers, k => k.Document))
            {
                var reader = group.Key ? profile.WithoutParticipations() : profile;
                foreach (var (document, scope) in await access.ReadScopesAsync(reader, [.. group], ct).ConfigureAwait(false))
                {
                    _scopes[(document, group.Key)] = scope;
                }
            }

            foreach (var (permit, number) in asked)
            {
                var kind = found.Kinds[number];
                if (!_scopes.TryGetValue(KeyOf(kind), out var scope) || (kind.IsShared && scope.OwnerUserId != kind.OwnerId))
                {
                    whole = false;
                    IsOwnOutdated |= owned.Contains(kind.ProjectId);
                    continue;
                }

                answers[number] ??= (!owned.Contains(kind.ProjectId) || scope.OwnerUserId == profile.UserId)
                                    && (IsHeader(kind) || scope.InPeriod(new PeriodKey(kind.PeriodKey!.Value)).CanReadColumn(kind.ColumnDefId!.Value));
                if (answers[number] == true)
                {
                    _seen.TryAdd(permit.Id, permit);
                }
            }
        }

        return whole;
    }

    /// <summary>Permits of <paramref name="of"/> without a seen place that would still be in the answer, in the order of the answer.</summary>
    /// <param name="of">The permits in question.</param>
    /// <param name="order">All permits, the earliest end first.</param>
    /// <param name="take">Rows of the answer.</param>
    public List<long> Missing(IEnumerable<long> of, IReadOnlyList<long> order, int take)
    {
        var asked = of.ToHashSet();
        var missing = new List<long>();
        var rowsBefore = 0;
        foreach (var permit in order)
        {
            if (_seen.ContainsKey(permit))
            {
                if (++rowsBefore > take)
                {
                    break;
                }
            }
            else if (asked.Contains(permit))
            {
                missing.Add(permit);
            }
        }

        return missing;
    }

    /// <summary>
    /// The document, and whether it is asked for others; without any participation that makes no difference, and all are asked at once. Of their own documents
    /// the one that holds the permit; one that is not known has the number 0 and is not found.
    /// </summary>
    private (long Document, bool ForOthers) KeyOf(PermitTaskPlaceKind kind)
        => (kind.IsShared && owned.Contains(kind.ProjectId) ? kind.HolderId : kind.DocumentId, kind.IsShared && profile.HasDocumentParticipations);

    private static bool IsHeader(PermitTaskPlaceKind kind) => kind.ColumnDefId is null || kind.PeriodKey is null;

    /// <summary>The document itself has to be asked: for the column, or for its owner.</summary>
    private bool IsAsked(PermitTaskPlaceKind kind) => !IsHeader(kind) || owned.Contains(kind.ProjectId);

    private bool IsOpen(PermitTaskPermit permit, PermitTaskPlaceKind kind)
    {
        if (!projects.Contains(kind.ProjectId) && !(kind.OwnerId == profile.UserId && owned.Contains(kind.ProjectId)))
        {
            return false;
        }

        if (!_open.TryGetValue((permit.RegistryDefId, kind.ProjectId), out var open))
        {
            open = !RegistryAccess.IsDeniedIn(profile, permit.RegistryDefId, kind.ProjectId);
            _open[(permit.RegistryDefId, kind.ProjectId)] = open;
        }

        return open;
    }
}
