using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ campaign-attention (B1): the reporting campaign BY DOCUMENTS — facts of all documents of all projects of the period.
/// </summary>
/// <remarks>
/// ⛔ There is deliberately no grant boundary here — human decision <c>Q15-07</c> (as in <see cref="ICampaignSummaryStore"/>): the overview
/// is opened by a separate right <c>Report.ViewCampaign</c>. The store returns ONLY sheet state counters and metadata
/// (codes, names, deadlines) — no cell value.
/// <para>
/// ⚠ Classification (the deadline in the project's time zone, the template rule), filter, order and page are done by the handler: the class depends on
/// the current moment and the time zone, and a second copy of the rule in SQL would diverge from <c>CampaignProgressRule</c>. Database round-trips are
/// a constant number per query (projects, template rules, documents in one aggregate; names — only for the page).
/// </para>
/// </remarks>
public interface ICampaignDocumentStore
{
    /// <summary>Projects of the period, their template rules and facts of each document — three queries without N+1.</summary>
    /// <param name="periodKey">Campaign period.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<CampaignPeriodFacts> LoadAsync(int periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ B2 (owner decision 16.12): who has to act on each document of the PAGE — names of data entry users and approvers.
    /// </summary>
    /// <param name="periodKey">Period.</param>
    /// <param name="documentIds">Documents of the page (no more than the page size).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A constant number of round-trips regardless of the page size: states, routes, holders of step roles, names.
    /// A document without submitted/rejected sheets and without drafts may be absent from the dictionary (no names).
    /// </remarks>
    public Task<IReadOnlyDictionary<long, CampaignResponsible>> ResponsibleAsync(
        int periodKey, IReadOnlyCollection<long> documentIds, CancellationToken ct);
}

/// <summary>Everything about the period's campaign, from which the handler computes rows, totals and classes.</summary>
/// <param name="Projects">Projects that have this period, by code.</param>
/// <param name="Rules">Template rules of these projects (<c>doc.ProjectTemplate</c>).</param>
/// <param name="Documents">Documents of these projects with sheet counters for the period.</param>
public sealed record CampaignPeriodFacts(
    IReadOnlyList<CampaignProjectFact> Projects,
    IReadOnlyList<CampaignTemplateRuleFact> Rules,
    IReadOnlyList<CampaignDocumentFact> Documents);

/// <summary>Campaign project: window fields, period deadline and owner.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="ProjectCode">Code.</param>
/// <param name="NameL10n">Name.</param>
/// <param name="TimeZoneId">Site time zone.</param>
/// <param name="Status">Project state: template rules apply only in an active one (<c>A7-25</c>).</param>
/// <param name="ProjectStart">First day of the project.</param>
/// <param name="ProjectEnd">Last day of the project.</param>
/// <param name="WindowOffsetDays">Own window offset; <c>null</c> — the system one.</param>
/// <param name="PeriodStart">First day of the period.</param>
/// <param name="PeriodEnd">Last day of the period.</param>
/// <param name="SubmissionDeadlineUtc">Project submission deadline (<c>Period.ComputedGraceAt</c>); <c>null</c> — not computed.</param>
/// <param name="OwnerName">Display name of the project owner (whom to write to for access); <c>null</c> — not set.</param>
public sealed record CampaignProjectFact(
    int ProjectId,
    string ProjectCode,
    LocalizedText NameL10n,
    string TimeZoneId,
    ProjectStatus Status,
    DateOnly ProjectStart,
    DateOnly ProjectEnd,
    int? WindowOffsetDays,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    DateTime? SubmissionDeadlineUtc,
    string? OwnerName);

/// <summary>Template rule in a project (<see cref="ProjectTemplate"/>) with the set of offsets of the monthly rule.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="TemplateId">Template.</param>
/// <param name="Kind">Rule kind.</param>
/// <param name="WindowOffsetDays">Template window offset; <c>null</c> — as in the project.</param>
/// <param name="OpenOffsetDays">Opening offset of the set (monthly only).</param>
/// <param name="GraceOffsetDays">"Late edits" offset of the set (monthly only).</param>
/// <param name="HardCloseOffsetDays">Closing offset of the set (monthly only).</param>
public sealed record CampaignTemplateRuleFact(
    int ProjectId,
    int TemplateId,
    ProjectTemplateRuleKind Kind,
    int? WindowOffsetDays,
    int? OpenOffsetDays,
    int? GraceOffsetDays,
    int? HardCloseOffsetDays);

/// <summary>Campaign document: counters of the composition's sheets for the period (the same rules as in <see cref="ICampaignSummaryStore"/>).</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="ProjectId">Project.</param>
/// <param name="TemplateId">Document template: its own or the template of the period's version; <c>null</c> — not determined.</param>
/// <param name="TemplateNameL10n">Template name (report kind).</param>
/// <param name="BusinessKey">Business key (document code in the project).</param>
/// <param name="NameL10n">Document name; <c>null</c> — not set.</param>
/// <param name="OwnerUserId">Document author (<c>CreatedByUserId</c>).</param>
/// <param name="Sheets">Sheets in the composition for the period.</param>
/// <param name="Draft">Draft or no state (not waived).</param>
/// <param name="Submitted">Submitted, awaiting approval.</param>
/// <param name="Approved">Approved (and version sheets without approval, <c>B144</c>).</param>
/// <param name="Rejected">Rejected (not waived).</param>
/// <param name="Waived">Waived ("not submitted", §10.2).</param>
/// <param name="Returned">Of the drafts, those returned after submission (<c>ApprovalState.ReopenedAt</c> is set).</param>
/// <param name="OldestSubmittedAtUtc">Earliest submission among sheets awaiting approval; <c>null</c> — there are none.</param>
public sealed record CampaignDocumentFact(
    long DocumentId,
    int ProjectId,
    int? TemplateId,
    LocalizedText? TemplateNameL10n,
    string BusinessKey,
    LocalizedText? NameL10n,
    int OwnerUserId,
    int Sheets,
    int Draft,
    int Submitted,
    int Approved,
    int Rejected,
    int Waived,
    int Returned,
    DateTime? OldestSubmittedAtUtc);

/// <summary>Who has to act on a document (B2): names of data entry users and approvers of the current step.</summary>
/// <param name="DataEntry">Data entry: who submitted the rejected sheets, and the document author when there are drafts; by name.</param>
/// <param name="Approvers">Approvers of the current step of submitted sheets (pre-filter, see the store); by name.</param>
/// <param name="Truncated">There were more names than the ceiling — the list was truncated.</param>
public sealed record CampaignResponsible(
    IReadOnlyList<string> DataEntry,
    IReadOnlyList<string> Approvers,
    bool Truncated);
