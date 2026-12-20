using Ecr.Application.Audit;
using Ecr.Application.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Audit reading.</summary>
/// <remarks>
/// The audit is **read-only**: there are no write, change or delete operations here and there
/// will not be — a log that can be edited is not evidence.
/// </remarks>
[ApiController]
[Route("api/v1/audit")]
[Authorize]
public sealed class AuditController(
    GetCellChangesHandler cellChanges,
    GetStructureChangesHandler structureChanges,
    GetSecurityEventsHandler securityEvents,
    ExportStructureChangesHandler exportStructure,
    GetWorkflowEventsHandler workflowEvents,
    ExportCellChangesHandler exportCells,
    ExportSecurityEventsHandler exportSecurity,
    ExportWorkflowEventsHandler exportWorkflow,
    IConfiguration configuration) : ControllerBase
{
    /// <summary>
    /// Cell change history. Permission <c>Security.ViewAudit</c> — or
    /// <c>Document.View</c> when the full address of a single cell is given.
    /// </summary>
    /// <remarks>
    /// The table is partitioned by <c>ChangedAt</c>, not by period: the month
    /// of the change and the reporting period are different axes (a change for January may happen in
    /// March). Therefore the query is **necessarily** limited by a time window — otherwise it
    /// would scan all partitions.
    ///
    /// ⚠ One action, TWO access levels (D15-16). <c>documentId + rowKey +
    /// columnDefId</c> together are the history of ONE cell, and it is seen by whoever
    /// sees the document (<c>Document.View</c> plus a grant on the project). Any
    /// broader query is the general log, and its threshold remains
    /// <c>Security.ViewAudit</c>. Splitting this into two routes would mean
    /// duplicating the window, the cursor and all five filters for the sake of a difference that
    /// is expressed by the filter itself.
    ///
    /// ⚠ <c>rowKey</c>/<c>columnDefId</c> without <c>documentId</c> —
    /// <c>422 ECR-REQ-0422</c>: the row key is unique within a table
    /// instance, not the system, so without a document it addresses nothing.
    /// The <c>REQ</c> family, not <c>AUD</c>/<c>CELL</c>: the subject of the refusal is a
    /// query parameter, and that is how both window checks here already refuse.
    /// </remarks>
    /// <param name="from">Window start in UTC, inclusive.</param>
    /// <param name="to">Window end in UTC, exclusive.</param>
    /// <param name="documentId">Document; without it — the cross-cutting log.</param>
    /// <param name="rowKey">Row key; only together with <paramref name="documentId"/>.</param>
    /// <param name="columnDefId">Column; only together with <paramref name="documentId"/>.</param>
    /// <param name="author">Change author — <c>UserId</c>, not SID (kept for backward compatibility).</param>
    /// <param name="authorKey">Change author by the key from <c>GET /audit/authors</c> (<c>key</c>), and also <c>system</c>/<c>anonymous</c>; takes precedence over <c>author</c>.</param>
    /// <param name="origin">Origin: <c>UserEdit</c>, <c>Import</c>, <c>Recalculation</c>, <c>Migration</c>.</param>
    /// <param name="lateOnly">Late edits only (<c>Grace</c>/after <c>Reopen</c>).</param>
    /// <param name="limit">Page size; <c>0</c> — 50.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="q">
    /// Search (UI-38): substring of the document business key, row key or column code; up to 100 characters (longer is
    /// truncated), <c>LIKE</c> special characters are literal. Only over rows visible to the reader.
    /// </param>
    /// <param name="periodKey">Reporting period of the changes (AN-98); without it — all. Other periods are filtered out by the server before the page.</param>
    /// <param name="sort">Order: <c>ChangedAtDesc</c> (default, newest first), <c>ChangedAtAsc</c>, <c>UserAsc</c>, <c>UserDesc</c>; the cursor is bound to the order.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("cells")]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.CellChangeView>>(
        StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]

    // ⚠ 422, not only 400. Both window checks and the cell address check
    // throw `BusinessRuleException` with `ECR-REQ-0422`, and this is already today's
    // behavior — the contract simply did not declare it. 400 remains: it
    // comes from BINDING (an unparseable date in the query), before the handler.
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Cells(
        [FromQuery] DateTime from, [FromQuery] DateTime to,
        [FromQuery] long? documentId, [FromQuery] string? rowKey, [FromQuery] int? columnDefId,
        [FromQuery] int? author, [FromQuery] string? authorKey, [FromQuery] string? origin, [FromQuery] bool lateOnly,
        [FromQuery] int limit, [FromQuery] string? cursor, [FromQuery] string? q,
        [FromQuery] int? periodKey, [FromQuery] Ecr.Application.Ports.AuditSort sort,
        CancellationToken ct)
    {
        var page = new CursorRequest(limit == 0 ? 50 : limit, cursor);

        // ⚠ An empty string in the query (`?rowKey=`) is NOT a filter: the browser
        // sends it when the field was cleared. Without this normalization the cleared field
        // would search for a row with an empty key and give an empty result where
        // the person has just removed the filter.
        var filter = new Ecr.Application.Ports.CellChangeFilter(
            from, to, documentId,
            string.IsNullOrWhiteSpace(rowKey) ? null : rowKey,
            columnDefId,
            author,
            string.IsNullOrWhiteSpace(origin) ? null : origin,
            lateOnly,
            string.IsNullOrWhiteSpace(q) ? null : q,
            PeriodKey: periodKey,
            Sort: sort,
            AuthorKey: string.IsNullOrWhiteSpace(authorKey) ? null : authorKey);

        // The window, its width, the page size and both access levels
        // are checked in the handler: the rule "without a window the query scans all
        // partitions" must hold regardless of where it was called from.
        return Ok(await cellChanges.HandleAsync(filter, page, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Summary of the cell change log over the window (UI-38): total, today, by import, by recalculation.
    /// The same permissions and window as in <c>cells</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Counters only cover what the reader sees (R-11): hidden columns, tables and sheets are not counted.
    /// ⚠ There is deliberately no late-edit counter: there is no index on <c>IsLateEdit</c>, see <c>ui-cell-changes-ext</c>.
    /// The window is limited (92 days; 396 for the address of a single cell) — the count reads only the window's partitions.
    /// </remarks>
    /// <param name="from">Window start in UTC, inclusive.</param>
    /// <param name="to">Window end in UTC, exclusive.</param>
    /// <param name="documentId">Document; without it — the cross-cutting log (<c>Security.ViewAudit</c>).</param>
    /// <param name="origin">Origin: <c>UserEdit</c>, <c>Import</c>, <c>Recalculation</c>, <c>Migration</c>.</param>
    /// <param name="lateOnly">Late edits only.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("cells/summary")]
    [ProducesResponseType<Ecr.Application.Ports.CellChangeSummaryView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CellsSummary(
        [FromQuery] DateTime from, [FromQuery] DateTime to,
        [FromQuery] long? documentId, [FromQuery] string? origin, [FromQuery] bool lateOnly,
        CancellationToken ct)
    {
        var filter = new Ecr.Application.Ports.CellChangeFilter(
            from, to, documentId,
            RowKey: null,
            ColumnDefId: null,
            ChangedByUserId: null,
            Origin: string.IsNullOrWhiteSpace(origin) ? null : origin,
            LateOnly: lateOnly);

        return Ok(await cellChanges.SummaryAsync(filter, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// General log of structural changes (<c>BE-16</c>). Permission <c>Security.ViewAudit</c>.
    /// </summary>
    /// <remarks>
    /// The time window is **mandatory** and capped, as in <c>cells</c>:
    /// <c>aud.StructureChange</c> lies on the same partition scheme. A query without a
    /// window — <c>422 ECR-REQ-0422</c>, not "the whole log".
    /// </remarks>
    /// <param name="from">Window start in UTC, inclusive.</param>
    /// <param name="to">Window end in UTC, exclusive.</param>
    /// <param name="entityType">Entity type, e.g. <c>cfg.RegistryDef</c>.</param>
    /// <param name="changedByUserId">Change author — <c>UserId</c>, not SID.</param>
    /// <param name="limit">Page size; <c>0</c> — 50.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="sort">Order: <c>ChangedAtDesc</c> (default, newest first), <c>ChangedAtAsc</c>, <c>UserAsc</c>, <c>UserDesc</c>; the cursor is bound to the order.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("structure")]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.StructureChangeView>>(
        StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Structure(
        [FromQuery] DateTime from, [FromQuery] DateTime to,
        [FromQuery] string? entityType, [FromQuery] int? changedByUserId,
        [FromQuery] int limit, [FromQuery] string? cursor, [FromQuery] Ecr.Application.Ports.AuditSort sort,
        CancellationToken ct)
    {
        var filter = new Ecr.Application.Ports.StructureChangeFilter(
            from, to,
            string.IsNullOrWhiteSpace(entityType) ? null : entityType,
            changedByUserId,
            sort);

        return Ok(await structureChanges
            .HandleAsync(filter, new CursorRequest(limit == 0 ? 50 : limit, cursor), ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Security event log (<c>aud.SecurityEvent</c>): permission and role changes, access denials
    /// (<c>AccessDenied</c>, FR-5.24). Permission <c>Security.ViewAudit</c>.
    /// </summary>
    /// <remarks>
    /// The time window is **mandatory** and capped, as in <c>cells</c> and <c>structure</c>:
    /// the table lies on the same partition scheme. The author is <c>UserId</c>, not SID.
    /// </remarks>
    /// <param name="from">Window start in UTC, inclusive.</param>
    /// <param name="to">Window end in UTC, exclusive.</param>
    /// <param name="eventType">Event type, e.g. <c>AccessDenied</c>.</param>
    /// <param name="changedByUserId">Who caused the event — <c>UserId</c>.</param>
    /// <param name="limit">Page size; <c>0</c> — 50.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="sort">Order: <c>ChangedAtDesc</c> (default, newest first), <c>ChangedAtAsc</c>, <c>UserAsc</c>, <c>UserDesc</c>; the cursor is bound to the order.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("security")]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.SecurityEventView>>(
        StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Security(
        [FromQuery] DateTime from, [FromQuery] DateTime to,
        [FromQuery] string? eventType, [FromQuery] int? changedByUserId,
        [FromQuery] int limit, [FromQuery] string? cursor, [FromQuery] Ecr.Application.Ports.AuditSort sort,
        CancellationToken ct)
    {
        var filter = new Ecr.Application.Ports.SecurityEventFilter(
            from, to,
            string.IsNullOrWhiteSpace(eventType) ? null : eventType,
            changedByUserId,
            sort);

        return Ok(await securityEvents
            .HandleAsync(filter, new CursorRequest(limit == 0 ? 50 : limit, cursor), ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Document columns that were changed in the window — options of the "Column" filter (✎ AC-8), regardless of the loaded
    /// pages of the log. Permission, window, document grant and read limits — as in <c>cells</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ A column hidden from the reader (a column, table or sheet denial) is absent from the list.
    /// ✎ AC-14: versions of one column (after a project transfer the changes to it lie on the Id of the old template version)
    /// are collapsed by lineage into ONE item with the Id of the current version's column; <c>cells?columnDefId=</c> with this Id returns the changes
    /// of all its versions, and the Id of an old version resolves to the current one by the same read limits.
    /// </remarks>
    /// <param name="from">Window start in UTC, inclusive.</param>
    /// <param name="to">Window end in UTC, exclusive.</param>
    /// <param name="documentId">Document; without it — an empty list.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("cells/columns")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Ports.CellChangeColumnView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CellsColumns(
        [FromQuery] DateTime from, [FromQuery] DateTime to, [FromQuery] long? documentId, CancellationToken ct)
        => Ok(await cellChanges.ChangedColumnsAsync(from, to, documentId, ct).ConfigureAwait(false));

    /// <summary>
    /// Entity types of the structural change log present in the window — options of the "Entity type" filter (✎ P-1124-4). Permission and
    /// window — as in <c>structure</c>.
    /// </summary>
    /// <param name="from">Window start in UTC, inclusive.</param>
    /// <param name="to">Window end in UTC, exclusive.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("structure/entity-types")]
    [ProducesResponseType<IReadOnlyList<string>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> StructureEntityTypes(
        [FromQuery] DateTime from, [FromQuery] DateTime to, CancellationToken ct)
        => Ok(await structureChanges.EntityTypesAsync(from, to, ct).ConfigureAwait(false));

    /// <summary>
    /// Security event types present in the window — options of the "Event type" filter (✎ P-1124-4). Permission and window — as in
    /// <c>security</c>.
    /// </summary>
    /// <param name="from">Window start in UTC, inclusive.</param>
    /// <param name="to">Window end in UTC, exclusive.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("security/event-types")]
    [ProducesResponseType<IReadOnlyList<string>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SecurityEventTypes(
        [FromQuery] DateTime from, [FromQuery] DateTime to, CancellationToken ct)
        => Ok(await securityEvents.EventTypesAsync(from, to, ct).ConfigureAwait(false));

    /// <summary>
    /// Authors for the "By user" filter of the audit logs (✎ P-1124-4): number and name; login — only when the name matches another
    /// author (✎ AC-7), SID and e-mail — never. Permission
    /// <c>Security.ViewAudit</c> — the same that opens the logs; <c>GET /users</c> requires <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("authors")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Ports.AuditAuthorView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Authors(CancellationToken ct)
        => Ok(await securityEvents.AuthorsAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Export of the structural change log to CSV (<c>BE-16</c>). Permission and filters — as in <c>structure</c>.
    /// </summary>
    /// <remarks>
    /// A synchronous stream, not a background job: the row ceiling (<c>Audit:ExportMaxRows</c>,
    /// default 100,000) keeps the file within a single request. Above the ceiling — <c>422</c>.
    /// Encoding — UTF-8 with BOM, so that Excel does not read Cyrillic as cp1251.
    /// </remarks>
    /// <param name="from">Window start in UTC, inclusive.</param>
    /// <param name="to">Window end in UTC, exclusive.</param>
    /// <param name="entityType">Entity type.</param>
    /// <param name="changedByUserId">Change author — <c>UserId</c>.</param>
    /// <param name="sort">Order: <c>ChangedAtDesc</c> (default, newest first), <c>ChangedAtAsc</c>, <c>UserAsc</c>, <c>UserDesc</c>; the cursor is bound to the order.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("structure/export.csv")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces("text/csv")]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ExportStructure(
        [FromQuery] DateTime from, [FromQuery] DateTime to,
        [FromQuery] string? entityType, [FromQuery] int? changedByUserId,
        [FromQuery] Ecr.Application.Ports.AuditSort sort,
        CancellationToken ct)
    {
        var filter = new Ecr.Application.Ports.StructureChangeFilter(
            from, to,
            string.IsNullOrWhiteSpace(entityType) ? null : entityType,
            changedByUserId,
            sort);

        var maxRows = configuration.GetValue("Audit:ExportMaxRows", ExportStructureChangesHandler.DefaultMaxRows);

        // All denials (403/422) — here, before the first byte of the response.
        var export = await exportStructure.PrepareAsync(filter, maxRows, ct).ConfigureAwait(false);

        await StreamCsvAsync(
            export.FileName, ExportStructureChangesHandler.Columns, export.Rows, ExportStructureChangesHandler.ToCsv, ct)
            .ConfigureAwait(false);

        return new EmptyResult();
    }

    /// <summary>
    /// Export of the cell change log to CSV (hot + archive). Permission and filters — as in <c>cells</c>; order — <c>sort</c>.
    /// </summary>
    /// <remarks>
    /// Streamed by pages, ceiling <c>Audit:ExportMaxRows</c> (default 100,000); above it — <c>422 auditExportTooLarge</c>.
    /// UTF-8 with BOM; time — UTC ISO 8601; values starting with <c>= + - @</c> are neutralized. The export itself
    /// is recorded as the security event <c>AuditCellsExported</c>.
    /// </remarks>
    [HttpGet("cells/export.csv")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces("text/csv")]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ExportCells(
        [FromQuery] DateTime from, [FromQuery] DateTime to,
        [FromQuery] long? documentId, [FromQuery] string? rowKey, [FromQuery] int? columnDefId,
        [FromQuery] int? author, [FromQuery] string? authorKey, [FromQuery] string? origin, [FromQuery] bool lateOnly,
        [FromQuery] string? q, [FromQuery] int? periodKey, [FromQuery] Ecr.Application.Ports.AuditSort sort,
        CancellationToken ct)
    {
        var filter = new Ecr.Application.Ports.CellChangeFilter(
            from, to, documentId,
            string.IsNullOrWhiteSpace(rowKey) ? null : rowKey,
            columnDefId,
            author,
            string.IsNullOrWhiteSpace(origin) ? null : origin,
            lateOnly,
            string.IsNullOrWhiteSpace(q) ? null : q,
            PeriodKey: periodKey,
            Sort: sort,
            AuthorKey: string.IsNullOrWhiteSpace(authorKey) ? null : authorKey);

        var export = await exportCells.PrepareAsync(filter, MaxRows(), ct).ConfigureAwait(false);

        await StreamCsvAsync(
            export.FileName, ExportCellChangesHandler.Columns, export.Rows, ExportCellChangesHandler.ToCsv, ct)
            .ConfigureAwait(false);

        return new EmptyResult();
    }

    private int MaxRows() => configuration.GetValue("Audit:ExportMaxRows", AuditExportRunner.DefaultMaxRows);

    /// <summary>Returns CSV as a stream: UTF-8 with BOM, header, rows one by one (without full materialization).</summary>
    private async Task StreamCsvAsync<T>(
        string fileName, string[] columns, IAsyncEnumerable<T> rows, Func<T, string> toCsv, CancellationToken ct)
    {
        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
        {
            FileName = fileName,
        }.ToString();

        await using var writer = new StreamWriter(Response.Body, new System.Text.UTF8Encoding(true), 64 * 1024);
        await writer.WriteAsync(Ecr.Application.Common.CsvFormat.Row(columns)).ConfigureAwait(false);

        await foreach (var row in rows.WithCancellation(ct).ConfigureAwait(false))
        {
            await writer.WriteAsync(toCsv(row)).ConfigureAwait(false);
        }

        await writer.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Export of the security event log to CSV. Permission and filters — as in <c>security</c>; order — <c>sort</c>.
    /// </summary>
    /// <remarks>The same ceiling, encoding and protection as in <c>cells/export.csv</c>; security event <c>AuditSecurityExported</c>.</remarks>
    [HttpGet("security/export.csv")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces("text/csv")]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ExportSecurity(
        [FromQuery] DateTime from, [FromQuery] DateTime to,
        [FromQuery] string? eventType, [FromQuery] int? changedByUserId,
        [FromQuery] Ecr.Application.Ports.AuditSort sort,
        CancellationToken ct)
    {
        var filter = new Ecr.Application.Ports.SecurityEventFilter(
            from, to,
            string.IsNullOrWhiteSpace(eventType) ? null : eventType,
            changedByUserId,
            sort);

        var export = await exportSecurity.PrepareAsync(filter, MaxRows(), ct).ConfigureAwait(false);

        await StreamCsvAsync(
            export.FileName, ExportSecurityEventsHandler.Columns, export.Rows, ExportSecurityEventsHandler.ToCsv, ct)
            .ConfigureAwait(false);

        return new EmptyResult();
    }

    /// <summary>
    /// Sheet approval event log (<c>wf.ApprovalEvent</c>): submission, approval, rejection, return,
    /// recall — with a comment. Permission <c>Security.ViewAudit</c>; the window is mandatory and capped, as in <c>cells</c>.
    /// </summary>
    /// <param name="from">Window start in UTC, inclusive.</param>
    /// <param name="to">Window end in UTC, exclusive.</param>
    /// <param name="action">Action: <c>Submit</c>, <c>Approve</c>, <c>ApproveStep</c>, <c>Reject</c>, <c>Reopen</c>, <c>Recall</c>.</param>
    /// <param name="changedByUserId">Action author — <c>UserId</c>.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="limit">Page size; <c>0</c> — 50.</param>
    /// <param name="cursor">Cursor of the next page (bound to <paramref name="sort"/>).</param>
    /// <param name="sort">Order; newest first by default.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("workflow")]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.WorkflowEventView>>(
        StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Workflow(
        [FromQuery] DateTime from, [FromQuery] DateTime to,
        [FromQuery] string? action, [FromQuery] int? changedByUserId, [FromQuery] long? documentId,
        [FromQuery] int limit, [FromQuery] string? cursor, [FromQuery] Ecr.Application.Ports.AuditSort sort,
        CancellationToken ct)
    {
        var filter = new Ecr.Application.Ports.WorkflowEventFilter(
            from, to,
            string.IsNullOrWhiteSpace(action) ? null : action,
            changedByUserId,
            documentId,
            sort);

        return Ok(await workflowEvents
            .HandleAsync(filter, new CursorRequest(limit == 0 ? 50 : limit, cursor), ct)
            .ConfigureAwait(false));
    }

    /// <summary>Export of the approval event log to CSV; the same rules as in <c>cells/export.csv</c>.</summary>
    [HttpGet("workflow/export.csv")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces("text/csv")]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ExportWorkflow(
        [FromQuery] DateTime from, [FromQuery] DateTime to,
        [FromQuery] string? action, [FromQuery] int? changedByUserId, [FromQuery] long? documentId,
        [FromQuery] Ecr.Application.Ports.AuditSort sort,
        CancellationToken ct)
    {
        var filter = new Ecr.Application.Ports.WorkflowEventFilter(
            from, to,
            string.IsNullOrWhiteSpace(action) ? null : action,
            changedByUserId,
            documentId,
            sort);

        var export = await exportWorkflow.PrepareAsync(filter, MaxRows(), ct).ConfigureAwait(false);

        await StreamCsvAsync(
            export.FileName, ExportWorkflowEventsHandler.Columns, export.Rows, ExportWorkflowEventsHandler.ToCsv, ct)
            .ConfigureAwait(false);

        return new EmptyResult();
    }
}
