using Ecr.Application.Common;

namespace Ecr.Application.Ports;

/// <summary>Consistency check finding as the reader sees it.</summary>
/// <param name="Id">Log row identifier.</param>
/// <param name="DetectedAt">Detection moment in UTC.</param>
/// <param name="Severity">Severity: 1 information, 2 warning, 3 error.</param>
/// <param name="RuleCode">
/// Rule code: <c>ORPHANED_CELL</c> (a cell references a missing registry
/// entry; <c>doc.CellValue</c>, severity 2), <c>BROKEN_FK</c> (a row references
/// a missing table instance; <c>doc.TableRow</c>, severity 3),
/// <c>ARCHIVE_CHECKSUM</c> (archive and source checksums did not match;
/// <c>itg.ArchiveRun</c>, severity 3), <c>UNBOUND_CALCULATED_COLUMN</c> (a
/// <c>Calculated</c> column of a live project's version without an active methodology binding;
/// <c>cfg.ColumnDef</c>, severity 2), <c>UNSOURCED_FORMULA_COLUMN</c> (a
/// <c>Formula</c> column of a published or retired version without a template formula
/// and without an active methodology binding; <c>cfg.ColumnDef</c>, severity 2).
/// </param>
/// <param name="EntityType">Type of the affected entity: <c>doc.CellValue</c>, <c>doc.TableRow</c>…</param>
/// <param name="EntityId">Identifier of the affected entity.</param>
/// <param name="Message">
/// Текст знахідки, як його записала задача.
/// </param>
/// <param name="ResolvedAt">
/// Moment when the finding was closed; <c>null</c> — it is still current.
/// </param>
/// <param name="ResolvedByUserId">Who closed it; <c>null</c> — nobody.</param>
/// <param name="Where">
/// Location of the finding in the structure (document, sheet, table, row, column) — CODES only.
/// <c>null</c> — the location is unknown or the reader cannot see it (see <c>GetConsistencyIssuesHandler</c>).
/// </param>
/// <param name="PeriodKey">
/// Period of the finding by document row (<c>doc.CellValue</c>, <c>doc.TableRow</c>); <c>null</c> — a finding without a period
/// or recorded before N1-05. ⛔ Only for laying out the location: it does NOT go into the API response (<c>JsonIgnore</c>) — the reader
/// must not see the period of a hidden sheet.
/// </param>
/// <remarks>
/// ⚠ <paramref name="Message"/> comes from <c>aud.ConsistencyIssue</c>
/// in Ukrainian and is NOT localized: the string catalog mechanism exists for API
/// refusals (<c>err.*</c>), not for the findings log. The field is returned as is —
/// translating it would mean creating a second catalog for texts written by a
/// background job, and that is a separate piece of work, not a side effect of showing the log.
/// </remarks>
public sealed record ConsistencyIssueView(
    long Id,
    DateTime DetectedAt,
    byte Severity,
    string RuleCode,
    string? EntityType,
    long? EntityId,
    string Message,
    DateTime? ResolvedAt,
    int? ResolvedByUserId,
    ConsistencyIssueWhere? Where = null,
    [property: System.Text.Json.Serialization.JsonIgnore] int? PeriodKey = null);

/// <summary>Location of a consistency finding: business codes only, without cell values or names.</summary>
/// <param name="DocumentId">Document; <c>null</c> — the finding is about the template structure, not a document.</param>
/// <param name="DocumentBusinessKey">Document business key; <c>null</c> together with <paramref name="DocumentId"/>.</param>
/// <param name="SheetCode">Sheet code.</param>
/// <param name="TableCode">Table code.</param>
/// <param name="RowKey">Row key; <c>null</c> — the finding is not at the row level.</param>
/// <param name="ColumnCode">Column code; <c>null</c> — the column is not determined.</param>
public sealed record ConsistencyIssueWhere(
    long? DocumentId,
    string? DocumentBusinessKey,
    string? SheetCode,
    string? TableCode,
    string? RowKey,
    string? ColumnCode);

/// <summary>
/// Raw location of a finding with the database: identifiers the handler needs to decide on
/// visibility, and codes for the response. NOT returned to the client as is.
/// </summary>
/// <param name="ProjectId">Document project; <c>null</c> — template level.</param>
/// <param name="TemplateVersionId">Template version whose structure sets the read boundaries.</param>
/// <param name="PeriodKey">Row period; <c>null</c> — template level.</param>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="Where">Location codes.</param>
public sealed record ConsistencyLocation(
    int? ProjectId,
    int TemplateVersionId,
    int? PeriodKey,
    int SheetDefId,
    int TableDefId,
    ConsistencyIssueWhere Where);

/// <summary>
/// Reading the findings log <c>aud.ConsistencyIssue</c>.
/// </summary>
/// <remarks>
/// ⛔ The log is **read only** — the same as audit (<see cref="IAuditReader"/>):
/// a finding is closed by whoever removed the cause, not by whoever looks at it.
/// A modification method would appear here only together with such a scenario.
///
/// ⚠ A separate port from <see cref="IAuditReader"/>, although the table is in the
/// <c>aud</c> schema: audit answers "who changed this number", while here it is "what in the data
/// is broken". One interface for two different questions would mean that every
/// consumer drags along half that it does not ask for.
/// </remarks>
public interface IConsistencyIssueReader
{
    /// <summary>
    /// Page of findings, from newest to oldest.
    /// </summary>
    /// <param name="ruleCode">Filter by rule code; <c>null</c> — all.</param>
    /// <param name="openOnly">
    /// <c>true</c> — only those not yet closed (<c>ResolvedAt IS NULL</c>).
    /// </param>
    /// <param name="severity">Severity 1..3; <c>null</c> — any.</param>
    /// <param name="query">
    /// Substring, already trimmed and non-empty, or <c>null</c>. Searched in the text,
    /// rule code and entity identifier by the QUERY, before <c>TOP</c>: a post-filter
    /// over the page would give a wrong cursor and "there is more".
    /// </param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ The order is by <c>Id DESC</c>, and the cursor goes in the same direction: the log is
    /// read from the end ("what was found tonight"), not from the beginning.
    /// </remarks>
    public Task<ConsistencyIssuePage> ReadIssuesAsync(
        string? ruleCode, bool openOnly, byte? severity, string? query, CursorRequest page, CancellationToken ct);

    /// <summary>
    /// Counters of findings by severity (all rule codes) — for the metrics strip of the screen.
    /// </summary>
    /// <param name="openOnly"><c>true</c> — only those not yet closed.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ConsistencySummary> ReadSummaryAsync(bool openOnly, CancellationToken ct);

    /// <summary>
    /// Resolves finding entities to a location in the structure — IN BATCH, no more than one query
    /// per entity type, regardless of the number of findings.
    /// </summary>
    /// <param name="entities">
    /// Triples <c>(EntityType, EntityId, PeriodKey)</c> of the findings of one page. N1-05: the period is the partition key of
    /// <c>doc.TableRow</c>, with it the row lookup reads one partition, not all; <c>null</c> (a finding recorded before N1-05)
    /// — a safe fallback path: lookup by <c>Id</c> alone.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Only the resolved pairs. <c>doc.CellValue</c> (row id) → document/sheet/table/row
    /// (the column cannot be determined: the finding records only the row id); <c>cfg.ColumnDef</c> → sheet/table/column.
    /// <c>doc.TableRow</c> (the table instance no longer exists), <c>itg.ArchiveRun</c> and unknown types
    /// are absent. A pair whose entity disappeared is also absent.
    /// </returns>
    public Task<IReadOnlyDictionary<(string EntityType, long EntityId), ConsistencyLocation>> ResolveLocationsAsync(
        IReadOnlyCollection<(string EntityType, long EntityId, int? PeriodKey)> entities, CancellationToken ct);
}

/// <summary>Counters of findings by severity within the list filter (without the severity filter).</summary>
/// <param name="Info">Severity 1.</param>
/// <param name="Warnings">Severity 2.</param>
/// <param name="Errors">Severity 3.</param>
public sealed record ConsistencySeverityTotals(int Info, int Warnings, int Errors);

/// <summary>Page of findings with overall counters.</summary>
/// <param name="Items">Page items.</param>
/// <param name="NextCursor">Cursor of the next page; <c>null</c> — the end.</param>
/// <param name="TotalCount">How many findings match ALL filters (including severity).</param>
/// <param name="Totals">Breakdown by severity under the filters without severity.</param>
public sealed record ConsistencyIssuePage(
    IReadOnlyList<ConsistencyIssueView> Items,
    string? NextCursor,
    int? TotalCount,
    ConsistencySeverityTotals Totals);

/// <summary>Overall counters of the findings log.</summary>
/// <param name="Info">Findings of severity 1 (information).</param>
/// <param name="Warnings">Findings of severity 2 (warning).</param>
/// <param name="Errors">Findings of severity 3 (error).</param>
/// <param name="Total">Total (another severity, if one appears, goes only here).</param>
/// <param name="LastDetectedAt">Moment of the newest finding in UTC; <c>null</c> — the log is empty.</param>
/// <param name="LastRun">
/// ✎ 24.11: the last COMPLETED check run with the list of rules and the number of findings of each — the screen shows
/// WHAT was checked, not just "0 findings"; <c>null</c> — there have been no completed runs yet.
/// </param>
public sealed record ConsistencySummary(
    int Info, int Warnings, int Errors, int Total, DateTime? LastDetectedAt, ConsistencyLastRun? LastRun = null);

/// <summary>Last completed consistency check run (<c>itg.MaintenanceRun</c>, <c>consistency-check</c>).</summary>
/// <param name="StartedAt">Start, UTC.</param>
/// <param name="FinishedAt">End, UTC.</param>
/// <param name="Status"><c>Succeeded</c> (no findings), <c>Degraded</c> (there are findings) or <c>Failed</c>.</param>
/// <param name="Checks">Run rules in display order; empty — a run before 24.11 (details without a list) or a failure.</param>
public sealed record ConsistencyLastRun(
    DateTime StartedAt, DateTime FinishedAt, string Status, IReadOnlyList<ConsistencyCheckTally> Checks);

/// <summary>One run rule.</summary>
/// <param name="RuleCode">Rule code.</param>
/// <param name="Found">Findings of this run.</param>
/// <param name="Complete">Checked completely (D-480); <c>false</c> — hit the ceiling, old findings of the rule remain.</param>
/// <param name="Skipped">Not executed (the condition is off, e.g. purging superseded runs).</param>
public sealed record ConsistencyCheckTally(string RuleCode, int Found, bool Complete, bool Skipped);
