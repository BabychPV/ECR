using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Projects.Archive;

/// <summary>
/// The documents and sheets of a project that a person sees, for the lists about the archive: the panel of the project, the refusals of its actions
/// and the mail name the same sheets. The document, and in it the sheet in that period, as on the page of the document.
/// </summary>
public sealed class ArchiveSheetsSeen
{
    private readonly IReadOnlyDictionary<long, DocumentReadScope> _scopes;

    private ArchiveSheetsSeen(IReadOnlyDictionary<long, DocumentReadScope> scopes) => _scopes = scopes;

    /// <summary>Reads the rights to all the documents at once.</summary>
    /// <param name="access">Access service.</param>
    /// <param name="profile">Profile of the person.</param>
    /// <param name="documentIds">Documents of the lists.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<ArchiveSheetsSeen> ReadAsync(
        IAccessDecisionService access, AccessProfile profile, IEnumerable<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(documentIds);
        var documents = documentIds.Distinct().ToList();
        if (documents.Count == 0)
        {
            return new ArchiveSheetsSeen(new Dictionary<long, DocumentReadScope>());
        }

        var decisions = await access.CanReadDocumentsAsync(profile, documents, ct).ConfigureAwait(false);
        var seen = documents.Where(d => decisions.TryGetValue(d, out var decision) && decision.IsAllowed).ToList();
        return new ArchiveSheetsSeen(
            seen.Count == 0
                ? new Dictionary<long, DocumentReadScope>()
                : await access.ReadScopesAsync(profile, seen, ct).ConfigureAwait(false));
    }

    /// <summary>The sheets of a list that may be named, in the same order.</summary>
    /// <param name="sheets">Sheets.</param>
    public IReadOnlyList<SheetPeriodStatus> Of(IReadOnlyList<SheetPeriodStatus> sheets)
        => [.. sheets.Where(s => Sees(s.DocumentId, s.SheetCode, s.PeriodKey))];

    /// <summary>
    /// Whether a waiver may be named, given and taken back: the document, and in it the sheet in the period of the waiver. A waiver for the year needs
    /// the sheet in any of its periods.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="documentSheetId">Sheet the waiver names; <c>null</c> - the whole document.</param>
    /// <param name="sheetCode">Code of that sheet; <c>null</c> - the document has no such sheet any more, and nobody sees it.</param>
    /// <param name="periodKey">Period; <c>null</c> - the whole year. A period the project lacks is judged as the year.</param>
    /// <param name="periodKeys">Periods of the project.</param>
    public bool SeesWaiver(
        long documentId, long? documentSheetId, string? sheetCode, int? periodKey, IReadOnlyCollection<int> periodKeys)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (documentSheetId is null)
        {
            return _scopes.ContainsKey(documentId);
        }

        return sheetCode is not null
               && (periodKey is { } key && periodKeys.Contains(key)
                   ? Sees(documentId, sheetCode, key)
                   : periodKeys.Any(k => Sees(documentId, sheetCode, k)));
    }

    private bool Sees(long documentId, string sheetCode, int periodKey)
        => _scopes.TryGetValue(documentId, out var scope) && scope.InPeriod(new PeriodKey(periodKey)).CanReadSheetCode(sheetCode);
}
