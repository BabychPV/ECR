using Ecr.Application.Common;

namespace Ecr.Application.Ports;

/// <summary>Cell change in the journal as the audit reader sees it.</summary>
/// <param name="ChangedAt">Moment of the change in UTC.</param>
/// <param name="PeriodKey">Reporting period.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="RowKey">Row key — so the journal can be read without a join.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="OldValue">Old value.</param>
/// <param name="NewValue">New value.</param>
/// <param name="ChangedByUserId">Author — <b>UserId</b>, not SID (R-A2, D-86).</param>
/// <param name="Origin">Where the change came from: edit, import, recalculation, migration.</param>
/// <param name="IsLateEdit">Change in <c>Grace</c> or after <c>Reopen</c> (D-70).</param>
/// <param name="IsOutOfWindow">Edit under the <c>Warn</c> policy outside the access window (<c>FR-2.16</c>, <c>D-239</c>).</param>
/// <param name="ChangedByDisplayName">
/// Author name (<c>sec.User.DisplayName</c>); <c>null</c> — the user record
/// no longer exists (`R-18`). ⛔ Not the login: showing the login and SID to a person is forbidden
/// (R-A2, D-86). The journal used to show "By user 3" — a number an auditor
/// can do nothing with.
/// </param>
/// <param name="DocumentBusinessKey">Document business key; <c>null</c> = the document no longer exists.</param>
/// <param name="DocumentNameL10n">Human-readable document name, if set.</param>
/// <param name="ColumnCode">Column code; <c>null</c> = the column no longer exists.</param>
/// <param name="ColumnHeaderL10n">Column header in the catalog languages.</param>
/// <param name="ColumnDataType">
/// Column type (<c>Decimal</c>, <c>Date</c>…) — so the client shows the value
/// by the display rule (U-05/U-24), not in the storage format
/// (<c>53.1771000000000000</c>).
/// </param>
/// <param name="SheetCode">Sheet code of the column (UI-38, C1); <c>null</c> = the column no longer exists.</param>
/// <param name="SheetNameL10n">Sheet name in the catalog languages.</param>
/// <param name="TableCode">Table code of the column.</param>
/// <param name="TableNameL10n">Table name in the catalog languages.</param>
/// <param name="RowLabelL10n">
/// Label of a fixed row (<c>cfg.RowDef.LabelL10n</c>) by row key; <c>null</c> = the row is dynamic
/// or the definition no longer exists. Structure only, no cell values here.
/// </param>
/// <param name="FromArchive">
/// NFR-8.9.6 / D-247: the row was read from the audit archive (<c>arc.AuditCellChange</c>, partition moved by
/// <c>arc.usp_ArchiveAudit</c>), not from the hot <c>aud.CellChange</c>. Only a source marker: the value, author and
/// read bounds are the same as for a hot row.
/// </param>
/// <param name="IsOverwrite">
/// ✎ D-447: the edit deliberately overwrote a row changed by someone else after the workbook export
/// (<c>aud.CellChange.IsOverwrite</c>). Separate from <paramref name="Origin"/>: for an approver
/// <c>Origin = ApproverEdit</c>, and the overwrite is visible only from this flag.
/// </param>
/// <param name="Id">Identifier of the journal row (second cursor component); does not reach the API response.</param>
/// <param name="Reason">
/// ✎ D-461: reason for a manual value instead of a formula (<c>aud.CellChange.Reason</c>, <c>Origin = FormulaOverride</c>);
/// <c>null</c> for other origins.
/// </param>
/// <param name="ColumnScale">
/// Column scale (<c>cfg.ColumnDef.Scale</c>): the client shows the number with AT LEAST this many decimal places, like the
/// grid (U-05); <c>null</c> = no scale set or the column no longer exists.
/// </param>
/// <param name="RowOrdinal">
/// ✎ AC-13 / ✎ DOCUX b19: on-screen row number (from 1) — position in the slice order (template rows by <c>RowDef.Ordinal</c>,
/// then those added by a person by <c>TableRow.Id</c>), like "row N" in the formula line; NOT <c>doc.TableRow.Ordinal</c> (0 for an added one) — so that a row added by a person (without
/// a template label, key is a GUID) reads "Row N". <c>null</c> = the row no longer exists in <c>doc.TableRow</c> (physically deleted,
/// period in the archive).
/// </param>
/// <param name="OldValueLabelL10n">
/// ✎ DOCUX (UI review 27.11): lookup column — the name of the old value's record (as in the cell); <c>null</c> = not a
/// lookup, empty or the record no longer exists. The raw id is in the value (CSV export — only it).
/// </param>
/// <param name="NewValueLabelL10n">The same for the new value.</param>
/// <param name="TableInstanceId">
/// ✎ DOCUX (b19): table instance of the row (<c>doc.TableRow.TableInstanceId</c>) — only to compute the on-screen row number
/// (<c>CellChangeRowPositions</c>); not sent in the response. <c>null</c> = the row no longer exists (archive, deleted).
/// </param>
/// <param name="RowAddedByUser">
/// ✎ Debts 27.11 (item 5): the row key is not a row of the column's table template (<c>cfg.RowDef</c>, even a deleted one) — the row
/// was added by a person (dynamic). The client shows "row added by user" when there is neither a label nor an on-screen number
/// (row deleted, period in the archive), not the technical key (GUID or generated <c>p1-T3_00-0020</c>). A template row
/// keeps its code; the column no longer exists — <c>false</c> (unknown).
/// </param>
public sealed record CellChangeView(
    DateTime ChangedAt,
    int PeriodKey,
    long DocumentId,
    string RowKey,
    int ColumnDefId,
    string? OldValue,
    string? NewValue,
    int ChangedByUserId,
    string Origin,
    bool IsLateEdit,
    string? ChangedByDisplayName = null,
    string? DocumentBusinessKey = null,
    Ecr.Domain.ValueObjects.LocalizedText? DocumentNameL10n = null,
    string? ColumnCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? ColumnHeaderL10n = null,
    string? ColumnDataType = null,
    bool IsOutOfWindow = false,
    string? SheetCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? SheetNameL10n = null,
    string? TableCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? TableNameL10n = null,
    Ecr.Domain.ValueObjects.LocalizedText? RowLabelL10n = null,
    bool FromArchive = false,
    bool IsOverwrite = false,
    [property: System.Text.Json.Serialization.JsonIgnore] long Id = 0,
    string? Reason = null,
    int? ColumnScale = null,
    int? RowOrdinal = null,
    Ecr.Domain.ValueObjects.LocalizedText? OldValueLabelL10n = null,
    Ecr.Domain.ValueObjects.LocalizedText? NewValueLabelL10n = null,
    [property: System.Text.Json.Serialization.JsonIgnore] long? TableInstanceId = null,
    bool RowAddedByUser = false);

/// <summary>
/// ✎ AC-8: a column that was changed in the document within the window — a "Column" filter option (independent of the loaded pages
/// of the journal). Structure only: no values here.
/// </summary>
/// <param name="ColumnDefId">Column — the filter value.</param>
/// <param name="ColumnCode">Column code; <c>null</c> = the column no longer exists.</param>
/// <param name="ColumnHeaderL10n">Column header in the catalog languages.</param>
/// <param name="SheetCode">Sheet code of the column.</param>
/// <param name="SheetNameL10n">Sheet name in the catalog languages.</param>
/// <param name="TableCode">Table code of the column.</param>
/// <param name="TableNameL10n">Table name in the catalog languages.</param>
public sealed record CellChangeColumnView(
    int ColumnDefId,
    string? ColumnCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? ColumnHeaderL10n = null,
    string? SheetCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? SheetNameL10n = null,
    string? TableCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? TableNameL10n = null);

/// <summary>Summary of the cell change journal over the window (UI-38, C2) — only what the reader sees.</summary>
/// <param name="Total">Total changes in the window and under the filter.</param>
/// <param name="Today">Of which for the current UTC day (window changes that fall on today).</param>
/// <param name="ByImport">Of which by import (<c>Origin = Import</c>).</param>
/// <param name="ByRecalculation">Of which by recalculation (<c>Origin = Recalculation</c>).</param>
/// <remarks>
/// ⚠ There is deliberately no counter of late edits (<c>late</c>) here — coordinator decision. The filtered index
/// <c>IX_CellChange_LateEdit</c> (<c>IsLateEdit = 1</c>) in <c>aud.CellChange</c> ALREADY exists
/// (<c>11-audit-tables.sql</c>); a separate <c>COUNT</c> over <c>IsLateEdit = 1</c> costs ~8 ms on 6 million rows (measurement AN-55),
/// but counting per column (which is also the first page's <c>totalCount</c>) is more expensive — ~40 thousand reads.
/// </remarks>
public sealed record CellChangeSummaryView(long Total, long Today, long ByImport, long ByRecalculation);

/// <summary>Journal counters per column: raw, still WITHOUT filtering out what is beyond the read bounds.</summary>
/// <param name="ColumnDefId">Column.</param>
/// <param name="Total">Total changes.</param>
/// <param name="Today">For the current UTC day.</param>
/// <param name="ByImport">By import.</param>
/// <param name="ByRecalculation">By recalculation.</param>
public sealed record CellChangeColumnCount(int ColumnDefId, long Total, long Today, long ByImport, long ByRecalculation);

/// <summary>Structural change in the journal as the reader sees it.</summary>
/// <param name="ChangedAt">Moment of the change in UTC.</param>
/// <param name="EntityType">Entity: <c>cfg.RegistryDef</c>, <c>cfg.RegistryRuleDef</c>.</param>
/// <param name="EntityId">Entity identifier; <c>0</c> = an operation on a set.</param>
/// <param name="Operation">What was done: <c>SaveRules</c>, <c>SwitchSourceSet</c>.</param>
/// <param name="OldJson">State before the change.</param>
/// <param name="NewJson">State after the change.</param>
/// <param name="ChangeReason">Reason, if the operation required one.</param>
/// <param name="ChangedByUserId">Author — <b>UserId</b>, not SID (R-A2, D-86).</param>
/// <param name="ChangedByDisplayName">Author name (`R-18`); <c>null</c> = the user record no longer exists.</param>
/// <param name="EntityLabel">Readable entity label (code/name at that moment); <c>null</c> = undetermined or the entity was deleted: the identifier is shown.</param>
public sealed record StructureChangeView(
    DateTime ChangedAt,
    string EntityType,
    int EntityId,
    string Operation,
    string? OldJson,
    string? NewJson,
    string? ChangeReason,
    int ChangedByUserId,
    string? ChangedByDisplayName = null,
    string? EntityLabel = null);

/// <summary>Filter of the cell change journal.</summary>
/// <remarks>
/// ⛔ The time window consists of REQUIRED record fields, not optional parameters:
/// <c>aud.CellChange</c> is partitioned by <c>ChangedAt</c>, and a query without bounds
/// would go over all partitions, including archive ones. The remaining fields only narrow
/// the set already cut by the window and therefore have default values.
///
/// ⚠ Why a record and not seven positional parameters. The signature
/// <c>(from, to, documentId, rowKey, columnDefId, userId, origin, lateOnly, page, ct)</c>
/// consists of four optional identifiers in a row, two of which are
/// integers: <c>columnDefId</c> and <c>changedByUserId</c> swapped
/// compile silently and yield the journal of ANOTHER cell. Named fields make
/// such a swap impossible.
/// </remarks>
/// <param name="From">Start of the window in UTC, inclusive.</param>
/// <param name="To">End of the window in UTC, exclusive.</param>
/// <param name="DocumentId">Filter by document; <c>null</c> = all.</param>
/// <param name="RowKey">Row key; makes sense only together with <paramref name="DocumentId"/>.</param>
/// <param name="ColumnDefId">Column; makes sense only together with <paramref name="DocumentId"/>.</param>
/// <param name="ChangedByUserId">Author of the change — <b>UserId</b>, not SID (R-A2, D-86).</param>
/// <param name="Origin">Origin: <c>UserEdit</c>, <c>Import</c>, <c>Recalculation</c>, <c>Migration</c>.</param>
/// <param name="LateOnly">Only late edits (<c>Grace</c>/after <c>Reopen</c>, D-70).</param>
/// <param name="Query">
/// Search (UI-38, C3): substring of the document business key, row key or column code; the handler truncates it
/// to 100 characters. <c>null</c> = no search. <c>LIKE</c> special characters (<c>% _ [ \</c>) are literal.
/// </param>
/// <param name="VisibleColumnIds">
/// R-11 (S6): columns whose changes the reader SEES; <c>null</c> = no restriction (cross-cutting journal without a document).
/// Applied in SQL BEFORE <c>TOP</c>/the cursor, so the page, <c>nextCursor</c> and the count are computed over the visible ones;
/// an empty list = no rows. A column absent from the list is invisible (closed by default).
/// </param>
/// <param name="HumanOnly">Only the "human" origins (<c>CellChangeOrigins.HumanOriginsSql</c>): without recalculation, integration, migration.</param>
/// <param name="PeriodKey">
/// AN-98 (N3-07): reporting period of the changes; <c>null</c> = all. This is an axis distinct from the <c>ChangedAt</c> window (the month of the change ≠
/// the reporting period), so without it a cell's history collected changes of ALL periods of the document, and the client filtered out the foreign ones
/// only after the server had returned the page.
/// </param>
/// <param name="Sort">Page order; newest first by default (the general journal used to go oldest first).</param>
/// <param name="ColumnLineage">
/// V-4: Ids of the same column in other template versions (<c>IColumnPathMapper.LineageAsync</c>); with <paramref name="ColumnDefId"/>
/// the filter is <c>IN</c> over this list, because the journal before a project transfer stays on the old version's Id. <c>null</c> or
/// one element — plain equality.
/// </param>
/// <param name="OwnerPeriodColumns">
/// Q-17 (LAND-YEAR G1/G2): pairs "owner period → columns" whose changes for the view period <paramref name="PeriodKey"/>
/// lie IN ANOTHER period (a non-monthly column of a "months in columns" table — the year anchor, a monthly M{m} — period m; PATCH
/// writes them there). Works only together with <paramref name="PeriodKey"/>: the period condition becomes "the view's <c>PeriodKey</c> OR a pair
/// (period, column) from the list". The other narrowings (<paramref name="VisibleColumnIds"/>, document, author…) apply to both
/// branches. <c>null</c> or empty — the period condition is verbatim as it was. The list is composed by the handler AFTER the read bounds (logical
/// address + the owner period's D-214 bound), the port does not widen it.
/// </param>
/// <param name="AuthorKey">Author key from the screen address (<c>AuditAuthorView.Key</c>, <c>system</c>, <c>anonymous</c>); the handler derives <c>ChangedByUserId</c> from it.</param>
/// <param name="OtherPeriodKeys">
/// ✎ LAND-YEAR L6 (year journal of a sheet): other periods (months of the year) whose changes are taken together with
/// <paramref name="PeriodKey"/> — only those where the reader sees ALL columns <paramref name="VisibleColumnIds"/> (the handler
/// checks the bounds of each month; a month with narrower bounds goes through pairs <paramref name="OwnerPeriodColumns"/>). Works only
/// together with <paramref name="PeriodKey"/>; <c>null</c> or empty — as without it.
/// </param>
public sealed record CellChangeFilter(
    DateTime From,
    DateTime To,
    long? DocumentId = null,
    string? RowKey = null,
    int? ColumnDefId = null,
    int? ChangedByUserId = null,
    string? Origin = null,
    bool LateOnly = false,
    string? Query = null,
    IReadOnlyList<int>? VisibleColumnIds = null,
    int? PeriodKey = null,
    bool HumanOnly = false,
    AuditSort Sort = AuditSort.ChangedAtDesc,
    IReadOnlyList<int>? ColumnLineage = null,
    IReadOnlyList<CellChangeOwnerColumns>? OwnerPeriodColumns = null,
    IReadOnlyList<int>? OtherPeriodKeys = null,
    string? AuthorKey = null)
{
    /// <summary>The filter addresses EXACTLY ONE cell — document, row and column.</summary>
    /// <remarks>
    /// ⚠ This is not a convenience but an ACCESS BOUNDARY (D15-16): the history of one's own cell
    /// is seen by whoever sees the document, while the general journal only by
    /// <c>Security.ViewAudit</c>. A cell address is complete if and only if
    /// all three components are set: without <c>ColumnDefId</c> the query would return the whole
    /// row, without <c>RowKey</c> — the whole column of the document.
    /// </remarks>
    public bool IsSingleCell
        => DocumentId is not null && RowKey is not null && ColumnDefId is not null;

    /// <summary>The filter mentions a cell address but without a document — there is no address.</summary>
    /// <remarks>
    /// <c>RowKey</c> is unique within a table instance, not within the system:
    /// "R1" exists in every document. A search by it without <c>DocumentId</c> would have collected
    /// rows from other people's documents and looked like an answer.
    /// </remarks>
    public bool IsCellAddressWithoutDocument
        => DocumentId is null && (RowKey is not null || ColumnDefId is not null);

}

/// <summary>Q-17: columns whose changes for the view period lie in the owner period (<see cref="CellChangeFilter.OwnerPeriodColumns"/>).</summary>
/// <param name="PeriodKey">Owner period (key of <c>aud.CellChange.PeriodKey</c>).</param>
/// <param name="ColumnDefIds">Columns of this owner.</param>
public sealed record CellChangeOwnerColumns(int PeriodKey, IReadOnlyList<int> ColumnDefIds);

/// <summary>Filter of the general journal of structural changes (<c>BE-16</c>).</summary>
/// <remarks>
/// ⛔ The time window consists of REQUIRED fields, for the same reason as in
/// <see cref="CellChangeFilter"/>: <c>aud.StructureChange</c> lies on
/// <c>ps_AuditByMonth(ChangedAt)</c> with the clustered key <c>(ChangedAt, Id)</c>
/// (<c>11-audit-tables.sql</c>), so the window cuts the partitions and is also
/// the only indexed access to the table.
/// </remarks>
/// <param name="From">Start of the window in UTC, inclusive.</param>
/// <param name="To">End of the window in UTC, exclusive.</param>
/// <param name="EntityType">Entity type (<c>cfg.RegistryDef</c> etc.); <c>null</c> = all.</param>
/// <param name="ChangedByUserId">Author of the change — <b>UserId</b>, not SID (R-A2, D-86).</param>
/// <param name="Sort">Page order (newest first by default).</param>
public sealed record StructureChangeFilter(
    DateTime From,
    DateTime To,
    string? EntityType = null,
    int? ChangedByUserId = null,
    AuditSort Sort = AuditSort.ChangedAtDesc);

/// <summary>Last change of one cell — who and when (<c>BE-06</c>).</summary>
/// <remarks>
/// ⛔ This is the ANSWER TO THE USER'S QUESTION "whose edit and when", not a journal
/// row: the cell value is deliberately not included. The current value lives in
/// <c>doc.CellValue</c>, and taking it from the audit's <c>NewValue</c> would mean
/// showing what was written LAST within the window, not what the cell
/// holds now. The difference shows exactly when it is the most costly: a change outside the
/// window or a write bypassing the journal.
/// </remarks>
/// <param name="ChangedAt">Moment of the change in UTC.</param>
/// <param name="ChangedByUserId">Author — <b>UserId</b>, not SID (R-A2, D-86).</param>
/// <param name="ChangedByDisplayName">
/// Author display name (<c>sec.User.DisplayName</c>); <c>null</c> —
/// the user record no longer exists. ⛔ Specifically <c>DisplayName</c>, not <c>UserName</c>:
/// showing the login and SID to a person is forbidden (R-A2, D-86), and "whose edit is this"
/// is not answered by a login — the conflict dialog must show a name.
/// </param>
/// <param name="Origin">
/// Origin: <c>UserEdit</c>, <c>Import</c>, <c>ImportOverwrite</c>,
/// <c>Recalculation</c>, <c>Migration</c>. A person is <c>UserEdit</c>,
/// <c>Import</c>, <c>ImportOverwrite</c>
/// (<see cref="Ecr.Application.Documents.CellChangeOrigins.IsHuman"/>); the rest is the system.
/// </param>
public sealed record LastCellChange(
    DateTime ChangedAt,
    int ChangedByUserId,
    string? ChangedByDisplayName,
    string Origin);

/// <summary>
/// Audit reads. The journal is **read only**: there are no mutating methods here and there
/// will not be — a journal that can be edited is not evidence.
/// </summary>
public interface IAuditReader
{
    /// <summary>
    /// History of cell changes in a time window.
    /// </summary>
    /// <remarks>
    /// ⚠ The window <see cref="CellChangeFilter.From"/>…<see cref="CellChangeFilter.To"/>
    /// is **required**: <c>aud.CellChange</c> is partitioned by <c>ChangedAt</c>,
    /// and a query without bounds would go over all partitions, including archive ones. The month
    /// of the change and the reporting period are different axes: an edit for January can happen in March.
    ///
    /// ⛔ NFR-8.9.6 / D-247: the reader sees both the HOT journal (<c>aud.CellChange</c>) and the ARCHIVE
    /// (<c>arc.AuditCellChange</c>, partitions moved by <c>arc.usp_ArchiveAudit</c>): changes that the window
    /// covers in both tables come in ONE feed by the key <c>(ChangedAt, Id)</c> (Ids in the archive are the same as they were
    /// in the hot table — SWITCH preserves them), so the cursor does not notice the "hot/archive" boundary. All narrowings of the filter,
    /// including <see cref="CellChangeFilter.VisibleColumnIds"/>, are applied to both tables with ONE condition
    /// text: the archive cannot be weaker than the hot journal. An archive row carries <see cref="CellChangeView.FromArchive"/>.
    /// </remarks>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PagedResult<CellChangeView>> ReadCellChangesAsync(
        CellChangeFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>
    /// Counters of cell changes in the window per column (UI-38, C2/C4).
    /// </summary>
    /// <remarks>
    /// ⚠ Raw counters over ALL columns of the window: filtering out what is beyond the read bounds (S6) is done by the caller over the column
    /// dictionary — the reader never gets a sum that includes hidden ones. One pass over the window, no N+1.
    ///
    /// ⚠ NFR-8.9.6: counts the same as <see cref="ReadCellChangesAsync"/> returns — the hot journal plus the
    /// archive (<c>arc.AuditCellChange</c>) within the window; the page sum and the total do not diverge at the archive boundary.
    /// </remarks>
    /// <param name="filter">Window and narrowing of the journal (the cursor is not applied).</param>
    /// <param name="todayStartUtc">Start of the current UTC day.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<CellChangeColumnCount>> CountCellChangesByColumnAsync(
        CellChangeFilter filter, DateTime todayStartUtc, CancellationToken ct);

    /// <summary>
    /// ✎ AC-8: distinct columns of the cell change journal in the window and under the filter (hot + archive) with labels — filter options
    /// «Column».
    /// </summary>
    /// <remarks>
    /// ⛔ The read bounds <see cref="CellChangeFilter.VisibleColumnIds"/> are in the QUERY with the same condition text as in
    /// the page (<c>@visibleSet</c>): a hidden column does not get into the list even by its label. An empty list = none.
    /// </remarks>
    /// <param name="filter">Window and narrowing of the journal (the cursor is not applied).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<CellChangeColumnView>> ReadChangedColumnsAsync(CellChangeFilter filter, CancellationToken ct);

    /// <summary>
    /// History of structural changes of one configuration entity.
    /// </summary>
    /// <remarks>
    /// ⚠ The lookup key is a "type + identifier" pair, and
    /// <b>several</b> types are passed: the history of a registry consists of changes of the
    /// <c>cfg.RegistryDef</c> itself and of its rules. Asking for them in separate queries
    /// would mean stitching two ordered streams in the application and
    /// shuffling the pages.
    ///
    /// ⚠ The window is not required here, although <c>aud.StructureChange</c> lies on
    /// <c>ps_AuditByMonth</c>, like <c>aud.CellChange</c>: structural changes
    /// are a handful per day. The volume is limited by <paramref name="limit"/>.
    /// </remarks>
    /// <param name="entityTypes">Entity types; an empty set = nothing.</param>
    /// <param name="entityId">Entity identifier.</param>
    /// <param name="limit">How many latest records to return.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<StructureChangeView>> ReadStructureChangesAsync(
        IReadOnlyList<string> entityTypes, int entityId, int limit, CancellationToken ct);

    /// <summary>
    /// Source set switches (<c>SwitchSourceSet</c>, <c>FR-13.10</c>) that name a registry.
    /// </summary>
    /// <remarks>
    /// ⛔ S18: the filter by code is in the QUERY, before <paramref name="limit"/>. A switch is written as one
    /// record for the whole set with <c>EntityId = 0</c>, and "last N, then filter" lost a registry's switch
    /// as soon as N foreign ones came after it.
    /// </remarks>
    /// <param name="registryCode">Registry code in <c>NewJson.registryCodes</c> (exact element match, not a substring).</param>
    /// <param name="limit">How many latest records to return.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<StructureChangeView>> ReadRegistrySetSwitchesAsync(
        string registryCode, int limit, CancellationToken ct);

    /// <summary>
    /// General journal of structural changes in a time window (<c>BE-16</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ A separate method, not an extension of <see cref="ReadStructureChangesAsync"/>:
    /// that one answers "the history of THIS entity" (last N, no window), this one —
    /// "what was changed in the system over a week" (window + cursor). Merging them
    /// would make the window optional for both.
    /// </remarks>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PagedResult<StructureChangeView>> ReadStructureJournalAsync(
        StructureChangeFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>Number of journal records under the same filter — for the export ceiling.</summary>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountStructureJournalAsync(StructureChangeFilter filter, CancellationToken ct);

    /// <summary>Number of security events under the same filter — for the export ceiling.</summary>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountSecurityEventsAsync(SecurityEventFilter filter, CancellationToken ct);

    /// <summary>Number of approval events under the same filter — for the export ceiling.</summary>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountWorkflowEventsAsync(WorkflowEventFilter filter, CancellationToken ct);

    /// <summary>Journal of approval events (<c>wf.ApprovalEvent</c>) in a time window, cursor pagination, order from the filter.</summary>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PagedResult<WorkflowEventView>> ReadWorkflowEventsAsync(
        WorkflowEventFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>Journal of security events (<c>aud.SecurityEvent</c>) in a time window, cursor pagination.</summary>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PagedResult<SecurityEventView>> ReadSecurityEventsAsync(
        SecurityEventFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>
    /// ✎ P-1124-4: distinct security event types in the window — for choosing in the "Event type" filter (exact code match instead of
    /// free text that a person does not know).
    /// </summary>
    /// <param name="from">Start of the window in UTC, inclusive.</param>
    /// <param name="to">End of the window in UTC, exclusive.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<string>> ReadSecurityEventTypesAsync(DateTime from, DateTime to, CancellationToken ct);

    /// <summary>✎ P-1124-4: distinct entity types of the structural change journal in the window — for choosing in the "Entity type" filter.</summary>
    /// <param name="from">Start of the window in UTC, inclusive.</param>
    /// <param name="to">End of the window in UTC, exclusive.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<string>> ReadStructureEntityTypesAsync(DateTime from, DateTime to, CancellationToken ct);

    /// <summary>
    /// ✎ P-1124-4: all users (Id + name; login only when the name matches, AC-7; SID never) — for the "By user" filter of the audit journals with the right
    /// <c>Security.ViewAudit</c>, without <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<AuditAuthorView>> ReadAuditAuthorsAsync(CancellationToken ct);

    /// <summary>
    /// Last change of every named cell — in ONE query for the whole list
    /// (<c>BE-06</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ The window <paramref name="since"/> is a REQUIRED parameter, not an
    /// optional one, and for the same reason as in
    /// <see cref="ReadCellChangesAsync"/>: <c>aud.CellChange</c> is partitioned by
    /// <c>ChangedAt</c>, the index <c>IX_CellChange_Cell</c> is aligned to the same
    /// scheme, so a probe by <c>(DocumentId, TableRowId, ColumnDefId)</c> without a
    /// time bound hits EVERY partition, including archive ones. The cell address
    /// does not narrow the partition — only time does.
    ///
    /// ⚠ Cells are a list, not one: a parallel edit conflict
    /// concerns a batch, and asking the journal cell by cell would mean a hundred
    /// database round trips per one rejection.
    ///
    /// ⚠ A cell that nobody changed within the window is ABSENT from the result.
    /// There is deliberately no empty <see cref="LastCellChange"/> here: "no changes
    /// found" and "nobody changed it at the zero date" are different statements, and the second
    /// would be an invention.
    /// </remarks>
    /// <param name="documentId">Document — the first column of <c>IX_CellChange_Cell</c>.</param>
    /// <param name="cells">Cell addresses within the document.</param>
    /// <param name="since">Start of the window in UTC, inclusive.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<(long TableRowId, int ColumnDefId), LastCellChange>> ReadLastChangesAsync(
        long documentId,
        IReadOnlyCollection<(long TableRowId, int ColumnDefId)> cells,
        DateTime since,
        CancellationToken ct);

    /// <summary>
    /// Cells of a document for a period whose LAST change in the journal is an edit
    /// outside the access window (<c>FR-2.16</c>, <c>D-239</c>), in ONE query.
    /// </summary>
    /// <remarks>
    /// ⛔ Needed by the slice (<c>GetTableSliceHandler</c>): the "outside the window" badge
    /// was set only from the <c>PATCH</c> response and disappeared after the page was
    /// reloaded, although the mark has long been in <c>aud.CellChange.IsOutOfWindow</c>.
    ///
    /// ⚠ "Last", not "at least once": a later ordinary change (import, an edit in a
    /// reopened window) means the cell already holds another value, and the badge
    /// about it would lie.
    ///
    /// ⚠ There is no time window here, unlike <see cref="ReadLastChangesAsync"/>:
    /// the claim's bound is "the last change at all", and a window would cut it. The cost
    /// is held by the filtered index <c>IX_CellChange_OutOfWindow</c>
    /// (<c>11-audit-tables.sql</c>): such edits are rare, so in every partition
    /// the probe goes over an almost empty index.
    ///
    /// ⚠ The whole document, not a table instance: <c>aud.CellChange</c>
    /// does not know the instance. Other tables are cut off by the caller — by the slice rows.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Reporting period.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyCollection<(long TableRowId, int ColumnDefId)>> ReadOutOfWindowCellsAsync(
        long documentId, int periodKey, CancellationToken ct);
}
