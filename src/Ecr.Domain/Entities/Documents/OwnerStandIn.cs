// src/Ecr.Domain/Entities/Documents/OwnerStandIn.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Documents;

/// <summary>
/// One person works for some days in the documents of one owner in their place (<c>doc.OwnerStandIn</c>): in all of them or in chosen
/// ones, in one project where owners see only their own documents.
/// </summary>
/// <remarks>
/// ⚠ Days, not moments: they run in the time zone of the project, the first and the last one included. The entry ends by itself; an ended
/// or an expired one stays as history. What the person may do is never kept here - it follows what the owner may do at the moment.
/// <para>Two entries of one document on one day are refused by the store, which sees the others.</para>
/// </remarks>
public sealed class OwnerStandIn : Entity<int>
{
    /// <summary>The most days of one entry.</summary>
    public const int MaxDays = 366;

    /// <summary>The most chosen documents; for more there is "all".</summary>
    public const int MaxDocuments = 100;

    private readonly List<OwnerStandInDocument> _documents = [];

    private OwnerStandIn() { }

    /// <summary>Project of the documents.</summary>
    public int ProjectId { get; private set; }

    /// <summary>Whose documents.</summary>
    public int OwnerUserId { get; private set; }

    /// <summary>Who works in place of the owner.</summary>
    public int StandInUserId { get; private set; }

    /// <summary>First day, included.</summary>
    public DateOnly FirstDay { get; private set; }

    /// <summary>Last day, included.</summary>
    public DateOnly LastDay { get; private set; }

    /// <summary>All documents of the owner, those that come later too; otherwise <see cref="Documents"/>.</summary>
    public bool AllDocuments { get; private set; }

    /// <summary>The person may approve as well.</summary>
    public bool MayApprove { get; private set; }

    /// <summary>Who made the entry.</summary>
    public int CreatedByUserId { get; private set; }

    /// <summary>When it was made, UTC.</summary>
    public DateTime CreatedAt { get; private set; }

    /// <summary>Who ended it before the last day; <c>null</c> - nobody.</summary>
    public int? EndedByUserId { get; private set; }

    /// <summary>When it was ended, UTC; <c>null</c> - it was not.</summary>
    public DateTime? EndedAt { get; private set; }

    /// <summary>Version of the row.</summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>The chosen documents; empty for <see cref="AllDocuments"/>.</summary>
    public IReadOnlyList<OwnerStandInDocument> Documents => _documents;

    /// <summary>Makes an entry.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ownerUserId">Whose documents.</param>
    /// <param name="standInUserId">Who works in place of the owner.</param>
    /// <param name="terms">Days, documents, approval.</param>
    /// <param name="byUserId">Who makes it.</param>
    /// <param name="today">Today in the project.</param>
    /// <param name="utcNow">Now.</param>
    /// <exception cref="DomainException">The terms are refused (<c>ECR-DOC-0422</c>).</exception>
    public static OwnerStandIn Create(
        int projectId, int ownerUserId, int standInUserId, OwnerStandInTerms terms, int byUserId, DateOnly today, DateTime utcNow)
    {
        if (standInUserId == ownerUserId)
        {
            throw Refused("err.ECR-DOC-0422.standInIsOwner", "The owner cannot stand in for themselves.");
        }

        RefuseOwnEntry(standInUserId, byUserId);
        var entry = new OwnerStandIn
        {
            ProjectId = projectId,
            OwnerUserId = ownerUserId,
            StandInUserId = standInUserId,
            CreatedByUserId = byUserId,
            CreatedAt = utcNow,
        };
        entry.Take(terms, today);
        return entry;
    }

    /// <summary>Changes the days, the documents or the approval.</summary>
    /// <param name="terms">All the terms as they become.</param>
    /// <param name="byUserId">Who changes it.</param>
    /// <param name="today">Today in the project.</param>
    /// <exception cref="DomainException">It was ended or is over (<c>ECR-DOC-0409</c>), or the terms are refused (<c>ECR-DOC-0422</c>).</exception>
    public void Change(OwnerStandInTerms terms, int byUserId, DateOnly today)
    {
        if (EndedAt is not null || LastDay < today)
        {
            throw new DomainException(
                "ECR-DOC-0409", "The entry is over and cannot be changed.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-0409.standInOver" });
        }

        RefuseOwnEntry(StandInUserId, byUserId);
        Take(terms, today);
    }

    /// <summary>Ends the entry now. Anybody it concerns may, the person who stands in as well; ending twice changes nothing.</summary>
    /// <param name="byUserId">Who ends it.</param>
    /// <param name="utcNow">Now.</param>
    public void End(int byUserId, DateTime utcNow)
    {
        if (EndedAt is null)
        {
            EndedAt = utcNow;
            EndedByUserId = byUserId;
        }
    }

    /// <summary>Whether it is in force on the day.</summary>
    /// <param name="day">Day in the project.</param>
    public bool IsInForce(DateOnly day) => EndedAt is null && FirstDay <= day && day <= LastDay;

    /// <summary>
    /// Whether the new terms let the person approve anything they could not approve by this entry: only who may approve these documents
    /// themselves may set such terms. Taking the approval off, fewer days and fewer documents never do.
    /// </summary>
    /// <param name="terms">The terms as they become.</param>
    public bool WidensApproval(OwnerStandInTerms terms)
    {
        ArgumentNullException.ThrowIfNull(terms);

        if (!terms.MayApprove)
        {
            return false;
        }

        var coversDocuments = AllDocuments
                              || (terms.DocumentIds is not null && terms.DocumentIds.All(id => _documents.Exists(d => d.DocumentId == id)));
        return !MayApprove || EndedAt is not null || terms.FirstDay < FirstDay || terms.LastDay > LastDay || !coversDocuments;
    }

    private void Take(OwnerStandInTerms terms, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(terms);

        if (terms.LastDay < terms.FirstDay)
        {
            throw Refused("err.ECR-DOC-0422.standInDays", "The last day is before the first one.");
        }

        if (terms.LastDay < today)
        {
            throw Refused("err.ECR-DOC-0422.standInPast", "The last day has passed already.");
        }

        if (terms.LastDay.DayNumber - terms.FirstDay.DayNumber >= MaxDays)
        {
            throw Refused("err.ECR-DOC-0422.standInTooLong", $"More than {MaxDays} days.", MaxDays);
        }

        var ids = terms.DocumentIds?.Distinct().ToList();
        if (ids is { Count: 0 })
        {
            throw Refused("err.ECR-DOC-0422.standInNoDocuments", "No document is chosen.");
        }

        if (ids is { Count: > MaxDocuments })
        {
            throw Refused("err.ECR-DOC-0422.standInTooManyDocuments", $"More than {MaxDocuments} documents are chosen.", MaxDocuments);
        }

        FirstDay = terms.FirstDay;
        LastDay = terms.LastDay;
        MayApprove = terms.MayApprove;
        AllDocuments = ids is null;
        _documents.RemoveAll(d => ids?.Contains(d.DocumentId) != true);
        _documents.AddRange((ids ?? []).Where(id => !_documents.Exists(d => d.DocumentId == id)).Select(id => new OwnerStandInDocument(id)).ToList());
    }

    private static void RefuseOwnEntry(int standInUserId, int byUserId)
    {
        if (standInUserId == byUserId)
        {
            throw Refused("err.ECR-DOC-0422.standInNamesSelf", "A person cannot name themselves or change an entry about themselves.");
        }
    }

    private static DomainException Refused(string key, string text, int? max = null)
    {
        var details = new Dictionary<string, object?> { ["messageKey"] = key };
        if (max is { } limit)
        {
            details["max"] = limit;
        }

        return new DomainException("ECR-DOC-0422", text, details);
    }
}

/// <summary>What an entry is about: the days, the documents and whether the person may approve.</summary>
/// <param name="FirstDay">First day, included.</param>
/// <param name="LastDay">Last day, included.</param>
/// <param name="DocumentIds">The chosen documents; <c>null</c> - all.</param>
/// <param name="MayApprove">The person may approve as well.</param>
public sealed record OwnerStandInTerms(DateOnly FirstDay, DateOnly LastDay, IReadOnlyCollection<long>? DocumentIds, bool MayApprove);

/// <summary>A document chosen in an entry (<c>doc.OwnerStandInDocument</c>).</summary>
public sealed class OwnerStandInDocument
{
    private OwnerStandInDocument() { }

    internal OwnerStandInDocument(long documentId) => DocumentId = documentId;

    /// <summary>The entry.</summary>
    public int StandInId { get; private set; }

    /// <summary>The document.</summary>
    public long DocumentId { get; private set; }
}
