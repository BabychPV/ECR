using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>Overview of the reporting campaign for a period (<c>BE-22</c>).</summary>
/// <remarks>
/// ⚠ A separate port, not a method of <see cref="IDocumentListSummaryStore"/>: that one
/// counts documents the user SEES, and the grant boundary is mandatory in it
/// by construction. The campaign overview, on the contrary, deliberately has no project boundary (human
/// decision <c>Q15-07</c>), and combining two opposite responsibilities in one
/// interface would leave a parameter that must be
/// <c>null</c> in half of the calls and not in the other half.
/// </remarks>
public interface ICampaignSummaryStore
{
    /// <summary>Projects of the period with stage counters, by project code.</summary>
    /// <param name="periodKey">Campaign period.</param>
    /// <param name="limit">
    /// List ceiling. The store returns no more rows than this;
    /// <see cref="CampaignProjectPage.Total"/> stays the FULL
    /// number — otherwise a truncated list cannot be told from an exhausted one.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public Task<CampaignProjectPage> ListAsync(int periodKey, int limit, CancellationToken ct);

    /// <summary>
    /// How many project sheets are still not submitted, for each project period (UI-33, D1).
    /// </summary>
    /// <remarks>
    /// ⚠ Not submitted = draft, no state row, or rejected — the same rule as in
    /// <see cref="CampaignProjectFacts.NotSubmittedSheets"/>. Periods without documents are absent from the dictionary (0).
    /// Without narrowing by reader: it is applied by the call (<c>SheetVisibility</c>).
    /// ✎ B144 (B75): a template version sheet without submission and approval (<c>WorkflowMode.None</c>, version — by period)
    /// is not submitted at all and is not "not submitted"; in the campaign overview (<see cref="ListAsync"/>) such a sheet is approved.
    /// </remarks>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<int, int>> NotSubmittedSheetsByPeriodAsync(int projectId, CancellationToken ct);
}

/// <summary>Campaign overview page.</summary>
/// <param name="Total">How many projects have this period in total.</param>
/// <param name="Projects">No more than <c>limit</c> rows, by project code.</param>
/// <param name="Buckets">
/// Aggregate over ALL projects of the period (without a ceiling), grouped by what
/// the classification depends on — so that the totals are computed by the same
/// <c>CampaignProgressRule</c>, not by a second copy of it in SQL.
/// </param>
public sealed record CampaignProjectPage(
    int Total, IReadOnlyList<CampaignProjectFacts> Projects, IReadOnlyList<CampaignBucket> Buckets);

/// <summary>
/// Project row from the store: counters (as in <c>CampaignProjectSummary</c>),
/// submission deadline <c>Period.ComputedGraceAt</c> (<c>null</c> — not computed) and
/// the project's time zone — everything needed for classification.
/// </summary>
public sealed record CampaignProjectFacts(
    int ProjectId,
    string ProjectCode,
    LocalizedText NameL10n,
    int Documents,
    int Draft,
    int Submitted,
    int Approved,
    int Rejected,
    DateTime? SubmissionDeadlineUtc,
    string TimeZoneId,
    int Sheets = 0,
    int NotSubmittedSheets = 0,
    int WaivedSheets = 0);

/// <summary>Group of projects with the same deadline, time zone and readiness; counters are sums over the group.</summary>
public sealed record CampaignBucket(
    DateTime? SubmissionDeadlineUtc,
    string TimeZoneId,
    bool AllApproved,
    int Projects,
    int Documents,
    int Draft,
    int Submitted,
    int Approved,
    int Rejected,
    int Sheets = 0,
    int NotSubmittedSheets = 0,
    int WaivedSheets = 0);
