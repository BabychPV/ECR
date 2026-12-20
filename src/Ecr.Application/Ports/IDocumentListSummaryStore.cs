using Ecr.Application.Documents.Dto;

namespace Ecr.Application.Ports;

/// <summary>Summary of the document list for a period (<c>BE-09</c>).</summary>
/// <remarks>
/// ⚠ A separate port, not a method of <see cref="IDocumentStore"/>: a new feature goes into a
/// new file, and the thirteen test fakes of the document store do not need to
/// know about the counter strip.
/// </remarks>
public interface IDocumentListSummaryStore
{
    /// <summary>Counters in ONE aggregated query, without loading the list.</summary>
    /// <param name="projectId">Filter by project; <c>null</c> — all visible.</param>
    /// <param name="periodKey">Period: sheet state and the check summary exist only in it.</param>
    /// <param name="visibleProjectIds">
    /// Projects with a read grant — THE SAME boundary as in
    /// <see cref="IDocumentStore.ListAsync"/>; <c>null</c> — no boundary (only
    /// for checks of the query itself).
    /// </param>
    /// <param name="restrictions">
    /// Sheets hidden from the reader: their state is not counted; documents of projects with narrowing
    /// do not get into "With remarks" (the stored summary is for the whole document).
    /// <c>null</c> — a reader without restrictions, counters as they are.
    /// </param>
    /// <param name="currentUserId">User for <c>StaleResultsMineCount</c> (this user's edits); <c>null</c> — no "mine".</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<DocumentListSummaryResponse> SummarizeAsync(
        int? projectId, int periodKey, IReadOnlyCollection<int>? visibleProjectIds,
        SummaryRestrictions? restrictions, int? currentUserId, CancellationToken ct);

    /// <summary>
    /// ✎ 2026-11-07 Period clarity: counters for the YEAR — in ONE aggregated query, by the same rule as the list's
    /// state filter for the year (<c>02-contracts.md</c>, "Period clarity"): a cell is "a visible composition sheet × a started
    /// (not <c>Scheduled</c>) project period in the year".
    /// </summary>
    /// <param name="projectId">Filter by project; <c>null</c> — all visible.</param>
    /// <param name="year">Year.</param>
    /// <param name="visibleProjectIds">Grant boundary, as in <see cref="SummarizeAsync"/>.</param>
    /// <param name="restrictions">Reader restrictions, as in <see cref="SummarizeAsync"/>.</param>
    /// <param name="currentUserId">
    /// ✎ g4: user for the year's <c>StaleResultsMineCount</c> (stale due to their edits in at least one period of the year);
    /// <c>null</c> — no "mine".
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public Task<DocumentListSummaryResponse> SummarizeYearAsync(
        int? projectId, int year, IReadOnlyCollection<int>? visibleProjectIds,
        SummaryRestrictions? restrictions, int? currentUserId, CancellationToken ct);

    /// <summary>
    /// One document of each "project × document template" slice — to build the slice's read boundaries. ⛔ Not one per
    /// project: the structure of a document of another template differs, and the boundaries of a foreign template would hide its sheets (or fail to hide forbidden ones).
    /// </summary>
    /// <param name="projectIds">Projects.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<DocumentSlice, long>> SampleDocumentPerSliceAsync(
        IReadOnlyCollection<int> projectIds, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3a, B2): one of the user's OWN documents (<c>CreatedByUserId</c>) in each project slice —
    /// role boundaries in an owner-mode project are computed from the own document, not someone else's. No own document — no slice.
    /// </summary>
    /// <param name="projectIds">Owner-mode projects.</param>
    /// <param name="ownerUserId">Owner.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<DocumentSlice, long>> SampleOwnDocumentPerSliceAsync(
        IReadOnlyCollection<int> projectIds, int ownerUserId, CancellationToken ct);
}

/// <summary>Reader restrictions for the summary: hidden sheets and "project × template" slices with narrowing.</summary>
/// <param name="HiddenSheets">"Slice, sheet code" pairs the reader does not see (the sheet code belongs to the template, not the project).</param>
/// <param name="NarrowedSlices">Slices where the reader does not see at least something (a sheet, table or column).</param>
/// <param name="Participants">
/// D-444 (AN-131): documents opened to the reader by a participant grant — IN ADDITION to projects; <c>null</c> — none.
/// </param>
/// <param name="OwnedProjects">
/// ✎ P-1129-ACCESS (3a): owner-mode projects where the reader (<c>currentUserId</c> of the summary) sees only OWN documents —
/// in addition to "full" projects, as the pair "project ∧ <c>CreatedByUserId</c> = reader"; the boundaries are the same
/// <paramref name="HiddenSheets"/>/<paramref name="NarrowedSlices"/> pairs (computed from the own document). <c>null</c> — none.
/// </param>
/// <param name="RoleScope">✎ P-1201-LIMITS (R3): boundary of a narrowed deputy or supervisor role (as in the list); <c>null</c> — none.</param>
public sealed record SummaryRestrictions(
    IReadOnlyCollection<(DocumentSlice Slice, string SheetCode)> HiddenSheets,
    IReadOnlyCollection<DocumentSlice> NarrowedSlices,
    ParticipantSummaryScope? Participants = null,
    IReadOnlyCollection<int>? OwnedProjects = null,
    DocumentRoleScope? RoleScope = null);

/// <summary>
/// D-444 (AN-131): participant documents in the summary — the same set the list adds (<c>DocumentParticipationFilter</c>).
/// </summary>
/// <param name="DocumentIds">Documents with an active participant grant.</param>
/// <param name="DeniedProjectIds">Projects with a role denial: no grant opens their documents.</param>
/// <param name="HiddenSheets">
/// "Document, sheet code" pairs that the participant does not see in THIS document: the grant document's boundaries are its own (not the project's).
/// </param>
/// <param name="WholeDocumentIds">
/// ✎ D-446: grant documents that the participant sees ENTIRELY (no hidden sheet, table or column) — only these
/// go into the stale-results counters (the same set as in the list under the <c>resultsStale</c> filter);
/// <c>null</c> — none.
/// </param>
/// <param name="IssueDocumentIds">
/// ✎ P45: grant documents within whose boundaries the participant has no hidden table or column — candidates for "With
/// remarks"; the query additionally drops a document where at least one sheet of its COMPOSITION is hidden. Together this is exactly the condition under
/// which a list row shows <c>errorCount</c> (<c>DocumentSheetVisibility.For</c>: <c>IsNarrowed</c> over the
/// composition sheets); <c>null</c> — none.
/// </param>
/// <remarks>
/// ✎ P45 (debt D-446): a grant document goes into "With remarks" by the same rule as the error counter in its
/// row: visible to the participant entirely within the composition — counted; a hidden table, column or sheet of the composition — not (the stored
/// summary is for the WHOLE document, and the row also shows <c>null</c>). A grant document is counted by its own boundaries even
/// when its project is visible by role: the participant's row takes the document's boundaries, not the project's.
/// ✎ D-446: staleness is also for the whole document, so a grant document enters the stale counter only when
/// the participant sees it entirely (<paramref name="WholeDocumentIds"/>); a partially hidden one — neither here nor in the list filter
/// <c>resultsStale</c> (the row — <c>null</c>). The strip has no late-edits counter.
/// </remarks>
public sealed record ParticipantSummaryScope(
    IReadOnlyCollection<long> DocumentIds,
    IReadOnlyCollection<int> DeniedProjectIds,
    IReadOnlyCollection<(long DocumentId, string SheetCode)> HiddenSheets,
    IReadOnlyCollection<long>? WholeDocumentIds = null,
    IReadOnlyCollection<long>? IssueDocumentIds = null);
