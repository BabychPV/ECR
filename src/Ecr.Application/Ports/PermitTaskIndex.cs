using System.Runtime.InteropServices;

namespace Ecr.Application.Ports;

/// <summary>
/// F354: permits and where documents need them replaced, as little as the rights of a reader are decided by. A place is a number in <see cref="Kinds"/>:
/// a thousand permits in a thousand documents each are a million numbers, not a million rows.
/// </summary>
/// <param name="Permits">The permits, the earliest end first.</param>
/// <param name="Kinds">The different places, each once.</param>
public sealed record PermitTaskIndex(IReadOnlyList<PermitTaskPermit> Permits, IReadOnlyList<PermitTaskPlaceKind> Kinds)
{
    private const long BytesOfPlace = sizeof(int);
    private const long BytesOfKind = 48;

    /// <summary>Memory of it, about: a permit is an object with a number and a list, a kind is a value, a place is one number.</summary>
    public long Bytes => Permits.Sum(p => BytesOfPermit(p.Number) + (p.Places.Count * BytesOfPlace)) + (Kinds.Count * BytesOfKind);

    private static long BytesOfPermit(string number) => 120L + (number.Length * sizeof(char));

    /// <summary>The same of the places of a look.</summary>
    /// <param name="places">Places in the order of their permits.</param>
    public static PermitTaskIndex Of(IEnumerable<PermitTaskPlace> places)
    {
        ArgumentNullException.ThrowIfNull(places);
        var index = new Builder();
        foreach (var place in places)
        {
            index.AddPermit(place.PermitId, place.RegistryDefId, place.Number, place.EndsOn);
            index.AddPlace(place.PermitId, new PermitTaskPlaceKind(
                place.ProjectId, place.DocumentId, place.PeriodKey, place.ColumnDefId, place.OwnerId, place.IsShared, place.DocumentId));
        }

        return index.Build();
    }

    /// <summary>Collects the permits in their order, then their places in any order.</summary>
    public sealed class Builder
    {
        private readonly Dictionary<PermitTaskPlaceKind, int> _numbers = [];
        private readonly List<PermitTaskPlaceKind> _kinds = [];
        private readonly Dictionary<long, List<int>> _places = [];
        private readonly List<PermitTaskPermit> _permits = [];
        private readonly Dictionary<(int Project, int? Template, int Owner), long> _standing = [];

        /// <summary>Memory of what is collected so far, about, as <see cref="PermitTaskIndex.Bytes"/> will be. While it is collected it takes some times as much.</summary>
        public long Bytes { get; private set; }

        /// <summary>Adds a permit; one that is there already stays as it is.</summary>
        /// <param name="id">The record of the permit.</param>
        /// <param name="registryDefId">The header registry of its type.</param>
        /// <param name="number">Permit number.</param>
        /// <param name="endsOn">The first day it is not in force.</param>
        public void AddPermit(long id, int registryDefId, string number, DateOnly endsOn)
        {
            if (_places.TryAdd(id, []))
            {
                _permits.Add(new PermitTaskPermit(id, registryDefId, number, endsOn, []));
                Bytes += BytesOfPermit(number);
            }
        }

        /// <summary>Adds a place of a permit that was added before.</summary>
        /// <param name="permit">The record of the permit.</param>
        /// <param name="kind">The place.</param>
        public void AddPlace(long permit, PermitTaskPlaceKind kind)
        {
            ref var number = ref CollectionsMarshal.GetValueRefOrAddDefault(_numbers, kind, out var known);
            if (!known)
            {
                number = _kinds.Count;
                _kinds.Add(kind);
                Bytes += BytesOfKind;
            }

            _places[permit].Add(number);
            Bytes += BytesOfPlace;
        }

        /// <summary>
        /// Adds a part of a search, whose permits come after those of the parts before. The document that stands for others in the first part that names one
        /// stands for them in all: the limits of a reader are asked for as few documents as if it were one search. The holder of a permit stays its holder.
        /// </summary>
        /// <param name="part">The part, whole.</param>
        public void AddPart(PermitTaskPart part)
        {
            ArgumentNullException.ThrowIfNull(part);
            foreach (var permit in part.Permits)
            {
                AddPermit(permit.Id, permit.RegistryDefId, permit.Number, permit.EndsOn);
            }

            foreach (var (permit, kind, template) in part.Places)
            {
                if (!kind.IsShared)
                {
                    AddPlace(permit, kind);
                    continue;
                }

                ref var document = ref CollectionsMarshal.GetValueRefOrAddDefault(_standing, (kind.ProjectId, template, kind.OwnerId), out var known);
                document = known ? document : kind.DocumentId;
                AddPlace(permit, kind with { DocumentId = document });
            }
        }

        /// <summary>What was collected.</summary>
        public PermitTaskIndex Build() => new([.. _permits.Select(p => p with { Places = _places[p.Id].ToArray() })], _kinds.ToArray());
    }
}

/// <summary>What one part of a search has found.</summary>
/// <param name="Permits">Its permits with a place, the earliest end first; their places are in <paramref name="Places"/>.</param>
/// <param name="Places">The places, in any order.</param>
public sealed record PermitTaskPart(IReadOnlyList<PermitTaskPermit> Permits, IReadOnlyList<PermitTaskPartPlace> Places);

/// <summary>A place of a part.</summary>
/// <param name="Permit">The record of the permit.</param>
/// <param name="Kind">The place.</param>
/// <param name="TemplateId">Template of the document: with the project and the owner it says for which documents this one stands.</param>
public readonly record struct PermitTaskPartPlace(long Permit, PermitTaskPlaceKind Kind, int? TemplateId);

/// <summary>A permit that documents use and nothing follows.</summary>
/// <param name="Id">The record of the permit.</param>
/// <param name="RegistryDefId">The header registry of its type.</param>
/// <param name="Number">Permit number.</param>
/// <param name="EndsOn">The first day it is not in force.</param>
/// <param name="Places">Its places, as numbers in <see cref="PermitTaskIndex.Kinds"/>.</param>
public sealed record PermitTaskPermit(long Id, int RegistryDefId, string Number, DateOnly EndsOn, IReadOnlyList<int> Places);

/// <summary>All that the rights to a place are decided by.</summary>
/// <param name="ProjectId">Project of the document.</param>
/// <param name="DocumentId">Document, for all that have the same limits.</param>
/// <param name="PeriodKey">Period of the cell; <c>null</c> - a header field.</param>
/// <param name="ColumnDefId">Column of the cell; <c>null</c> - a header field.</param>
/// <param name="OwnerId">Owner of the document when it was found, and of all that it stands for.</param>
/// <param name="IsShared">It stands for others too; otherwise for itself alone.</param>
/// <param name="HolderId">
/// A document that holds the permit itself. ⛔ Who is told of their own documents only is asked by this one: <paramref name="DocumentId"/> may have stayed theirs
/// when the document with the permit was handed over. 0 - not known: the project did not show own documents only when it was found.
/// </param>
public readonly record struct PermitTaskPlaceKind(
    int ProjectId, long DocumentId, int? PeriodKey, int? ColumnDefId, int OwnerId = 0, bool IsShared = false, long HolderId = 0);

/// <summary>What the look of one reader found, for the number on the button.</summary>
/// <param name="Index">The places.</param>
/// <param name="Unfinished">Permits that may have more places than these.</param>
/// <param name="Order">All permits of the look, the earliest end first.</param>
public sealed record PermitTaskLook(PermitTaskIndex Index, IReadOnlyList<long> Unfinished, IReadOnlyList<long> Order);
