using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Application.Documents.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Working with document cells.</summary>
[ApiController]
[Route("api/v1/documents/{documentId:long}")]
[Authorize]
public sealed class CellsController(
    PatchCellsHandler patchHandler,
    PatchCellStylesHandler cellStylesHandler,
    GetTableSliceHandler sliceHandler,
    CreateRowHandler rowHandler,
    DeleteRowHandler deleteRowHandler,
    IAccessDecisionService access,
    IRowStore rows,
    Ecr.Api.Auth.CurrentUser currentUser) : ControllerBase
{
    /// <summary>Table slice for the grid.</summary>
    /// <remarks>Budget: p95 1.5 s on 500×60 (tz/08 §8.2).</remarks>
    [HttpGet("tables/{tableInstanceId:long}")]
    [ProducesResponseType<TableSliceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<TableSliceDto>> GetSlice(
        long documentId, long tableInstanceId, CancellationToken ct)
    {
        // The profile is taken from the session cache: it is already built, and a second trip
        // for permissions would eat the table-open budget (FR-6.10).
        var profile = await ProfileAsync(ct).ConfigureAwait(false);

        var slice = await sliceHandler
            .HandleAsync(documentId, tableInstanceId, profile, currentUser.Language, ct)
            .ConfigureAwait(false);

        // ⛔ The number of cells — for the budget metric (audit 2026-09-16, §9).
        // `BudgetMetricsFilter` measures duration, but only the action knows the count;
        // until then the filter passed a literal zero, and the "cells per request" measure
        // showed zero forever — the budget chart claimed that the system
        // reads exactly zero cells.
        Observability.EcrMetrics.ReportCount(
            HttpContext, slice.Rows.Sum(r => r.Cells.Count));

        return slice;
    }

    /// <summary>
    /// ✎ perf-doc93: той самий зріз у компактній формі (<see cref="CompactTableSliceDto"/>) — для сітки документа.
    /// </summary>
    /// <remarks>
    /// The same permissions, visibility and data as <see cref="GetSlice"/> (the same handler); only rows are collapsed: column codes —
    /// once, a cell — an "index, value" pair, decimals without trailing zeros. HSE401 on live: 9.5 MB → 4.4 MB.
    /// ✎ perf-doc93: <c>rows</c> — only the first rows in grid order (the first screen of a large table; limit
    /// 1..2000, outside it — clamped) and <c>totalRows</c> — how many rows
    /// the slice has in total; without <c>rows</c> — the whole slice, no <c>totalRows</c>.
    /// ✎ perf-open (all1217): pages by cursor, not by offset: a response with <c>rows</c> carries <c>nextCursor</c>; the next
    /// page — <c>cursor</c> + <c>limit</c> (rows AFTER the last one served in grid order; <c>limit</c> 1..2000, 0 —
    /// 2000, outside the limits — 422). The cursor is opaque: the client returns what it received.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="rows">First screen: the first rows in grid order (1..2000, clamped).</param>
    /// <param name="cursor">Cursor of the next page from the previous response (<c>nextCursor</c>).</param>
    /// <param name="limit">Page size by cursor: 1..2000, 0 — 2000.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("tables/{tableInstanceId:long}/compact")]
    [ProducesResponseType<CompactTableSliceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CompactTableSliceDto>> GetCompactSlice(
        long documentId, long tableInstanceId, [FromQuery] int? rows, [FromQuery] string? cursor, [FromQuery] int limit,
        CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        var max = Ecr.Application.Documents.GetTableSliceHandler.MaxHeadRows;

        int? take = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            take = limit == 0 ? max : limit;
            if (take is < 1 || take > max)
            {
                throw new Ecr.Application.Errors.BusinessRuleException(
                    Ecr.Domain.Errors.ErrorCodes.RequestInvalid,
                    $"Розмір сторінки поза межами 1..{max.ToString(System.Globalization.CultureInfo.InvariantCulture)}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-REQ-0422.pageSizeOutOfRange",
                        ["max"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
            }
        }
        else if (rows is { } first)
        {
            take = Math.Clamp(first, 1, max);
        }

        if (take is { } size)
        {
            var (page, totalRows, nextCursor) = await sliceHandler
                .HandlePageAsync(documentId, tableInstanceId, profile, currentUser.Language, cursor, size, ct)
                .ConfigureAwait(false);
            Observability.EcrMetrics.ReportCount(HttpContext, page.Rows.Sum(r => r.Cells.Count));
            return CompactTableSliceDto.From(page) with { TotalRows = totalRows, NextCursor = nextCursor };
        }

        var slice = await sliceHandler
            .HandleAsync(documentId, tableInstanceId, profile, currentUser.Language, ct)
            .ConfigureAwait(false);

        Observability.EcrMetrics.ReportCount(HttpContext, slice.Rows.Sum(r => r.Cells.Count));

        return CompactTableSliceDto.From(slice);
    }

    /// <summary>Пакетна зміна комірок.</summary>
    /// <remarks>
    /// Partial application is forbidden: a conflict in any row rejects
    /// the whole batch with a list of discrepancies (409 <c>ECR-CELL-0409</c>).
    /// </remarks>
    [HttpPatch("cells")]
    [ProducesResponseType<PatchCellsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PatchCellsResponse>> Patch(
        long documentId, [FromBody] PatchCellsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⛔ B-05: `origin` from the body is human only. System origins
        // (`Import`, `Integration`, `Recalculation`) reach the handler
        // by other paths, and claiming them over HTTP would forge the log.
        CellChangeOrigins.RequireClientOrigin(request.Origin);

        // ⛔ `WR-11`: the batch cell ceiling — before the first access to the database
        // (`ResolveTableInstanceAsync` below).
        request.EnsureWithinCellLimit();

        // ⚠ Membership of the table instance in the document is checked HERE and before
        // any work. Without this check the path in the URL becomes decorative:
        // a client could specify someone else's TableInstanceId and write into someone else's document,
        // having rights only on their own.
        //
        // ⛔ EA6-D1: a missing/foreign instance and an invisible document are ONE response (`err.ECR-DOC-0404.document`,
        // as in `CreateRowHandler`/`DeleteRowHandler`, D3-A S-4): `DocumentVisibility.ResolveInDocumentAsync`.
        // A throw, not `NotFound(new { errorCode })`: an anonymous object is plain JSON, and
        // `ExceptionHandlingMiddleware` would not see it (`UI-WALKTHROUGH.md`, F4).
        var owner = await Ecr.Application.Documents.DocumentVisibility
            .ResolveInDocumentAsync(rows, documentId, request.TableInstanceId, ct)
            .ConfigureAwait(false);

        // ⚠ Reconciling the period from the body with the table instance's period is in the HANDLER
        // (`PatchCellsHandler.LoadContextAsync`, `DAT-04`), not here: it is
        // called not only by HTTP (`ExcelImporter.ApplyAsync` calls it directly), and in
        // the controller the rule would protect one path out of two.

        // Exceptions are converted by ExceptionHandlingMiddleware — there is no need to catch them here:
        // a baseVersion conflict must go to the client as a 409 with a list.
        //
        // ⚠ `WR-04` item 2: the instance resolved here goes to the handler — there is no second
        // identical query there.
        var response = await patchHandler
            .HandleAsync(request, ct, resolvedInstance: owner)
            .ConfigureAwait(false);

        // Number of cells written — into the budget metric (audit §9).
        Observability.EcrMetrics.ReportCount(HttpContext, response.AppliedCells);

        return response;
    }

    /// <summary>Користувацьке оформлення комірок: заливка, колір тексту, жирність.</summary>
    /// <remarks>
    /// Not data: the value, row version and recalculation are not touched. Non-disclosure — as in
    /// <c>PATCH …/cells</c>: a foreign/invisible instance and document — the same 404.
    /// </remarks>
    [HttpPatch("tables/{tableInstanceId:long}/cell-styles")]
    [ProducesResponseType<PatchCellStylesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PatchCellStylesResponse>> PatchStyles(
        long documentId, long tableInstanceId, [FromBody] PatchCellStylesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The request shape — before the first access to the database (like the `PATCH …/cells` ceiling).
        request.EnsureValid();

        // A foreign/invisible instance and an invisible document — ONE response (EA6-D1).
        var instance = await Ecr.Application.Documents.DocumentVisibility
            .ResolveInDocumentAsync(rows, documentId, tableInstanceId, ct)
            .ConfigureAwait(false);

        var response = await cellStylesHandler
            .HandleAsync(documentId, instance, request, ct)
            .ConfigureAwait(false);

        Observability.EcrMetrics.ReportCount(HttpContext, response.AppliedCells + response.ResetCells);

        return response;
    }

    /// <summary>Додає рядок у динамічну таблицю.</summary>
    [HttpPost("rows")]
    [ProducesResponseType<Contracts.RowKeyResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateRow(
        long documentId, [FromBody] CreateRowRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        var requested = string.IsNullOrWhiteSpace(request.RowKey)
            ? (RowKey?)null
            : RowKey.Create(request.RowKey);

        var created = await rowHandler
            .CreateAsync(documentId, request.TableInstanceId, requested, profile, ct)
            .ConfigureAwait(false);

        return Created(
            $"/api/v1/documents/{documentId}/tables/{request.TableInstanceId}",
            new Contracts.RowKeyResponse(created.RowKey.Value, created.RecalculationJobId));
    }

    /// <summary>М'яко видаляє динамічний рядок таблиці (D3).</summary>
    /// <remarks>
    /// Лише рядки, додані користувачем; лише поки аркуш у Draft/Rejected; право — те саме, що на створення рядка.
    /// Рядка немає або його вже видалено — однакова 404 (нерозкриття).
    /// </remarks>
    [HttpDelete("tables/{tableInstanceId:long}/rows/{rowKey}")]
    [ProducesResponseType<Contracts.DeleteRowResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<Contracts.DeleteRowResponse>> DeleteRow(
        long documentId, long tableInstanceId, string rowKey, CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);

        var result = await deleteRowHandler
            .HandleAsync(documentId, tableInstanceId, rowKey, profile, ct)
            .ConfigureAwait(false);

        return new Contracts.DeleteRowResponse(result.RecalculationJobId);
    }
    /// <summary>Current user's access profile.</summary>
    private Task<AccessProfile> ProfileAsync(CancellationToken ct)
        => access.BuildProfileAsync(
            currentUser.UserId ?? throw new Application.Errors.AccessDeniedException(
                ErrorCodes.Unauthorized, "Сесія не містить користувача.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" }),
            ct);
}

/// <summary>Row creation request.</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="RowKey">Desired key; <c>null</c> — generate a GUID.</param>
public sealed record CreateRowRequest(long TableInstanceId, string? RowKey);
