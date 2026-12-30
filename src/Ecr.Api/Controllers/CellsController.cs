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
    Ecr.Application.Documents.Paging.GetTableTotalsHandler totalsHandler,
    CreateRowHandler rowHandler,
    DeleteRowHandler deleteRowHandler,
    IAccessDecisionService access,
    IRowStore rows,
    Ecr.Api.Auth.CurrentUser currentUser,
    Microsoft.Extensions.Options.IOptions<Ecr.Api.Options.DocumentPagingOptions> paging) : ControllerBase
{
    /// <summary>Зріз таблиці для grid.</summary>
    /// <remarks>Бюджет: p95 1.5 с на 500×60 (tz/08 §8.2).</remarks>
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
    /// Ті самі права, видимість і дані, що <see cref="GetSlice"/> (той самий обробник); лише рядки згорнуто: коди колонок —
    /// один раз, комірка — пара «індекс, значення», десяткові без хвостових нулів. HSE401 на live: 9,5 МБ → 4,4 МБ.
    /// ✎ perf-doc93: <c>rows</c> — лише перші рядки в порядку сітки (перший екран великої таблиці; межа
    /// 1..2000, поза нею — притискається) і <c>totalRows</c> — скільки рядків
    /// у зрізі всього; без <c>rows</c> — увесь зріз, <c>totalRows</c> немає.
    /// ✎ perf-open (all1217): сторінки — курсором, не зсувом: відповідь з <c>rows</c> несе <c>nextCursor</c>; наступна
    /// сторінка — <c>cursor</c> + <c>limit</c> (рядки ПІСЛЯ останнього виданого в порядку сітки; <c>limit</c> 1..2000, 0 —
    /// 2000, поза межами — 422). Курсор непрозорий: клієнт віддає те, що отримав.
    /// </remarks>
    /// <param name="documentId">Документ.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="rows">Перший екран: перші рядки в порядку сітки (1..2000, притискається).</param>
    /// <param name="cursor">Курсор наступної сторінки з попередньої відповіді (<c>nextCursor</c>).</param>
    /// <param name="limit">Розмір сторінки за курсором: 1..2000, 0 — 2000.</param>
    /// <param name="ct">Скасування.</param>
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
            // doc-server-paging (PR 1): rows = 0 is the frame - columns, maps, row count, rowsetToken and paging, no rows.
            take = Math.Clamp(first, 0, max);
        }

        if (take is { } size)
        {
            var (page, totalRows, nextCursor, rowsetToken, hasRowLabels) = await sliceHandler
                .HandleOpenAsync(documentId, tableInstanceId, profile, currentUser.Language, cursor, size, ct)
                .ConfigureAwait(false);
            Observability.EcrMetrics.ReportCount(HttpContext, page.Rows.Sum(r => r.Cells.Count));
            return CompactTableSliceDto.From(page) with
            {
                TotalRows = totalRows, NextCursor = nextCursor, RowsetToken = rowsetToken,
                Paging = paging.Value.For(page.Columns.Count), HasRowLabels = hasRowLabels,
            };
        }

        var slice = await sliceHandler
            .HandleAsync(documentId, tableInstanceId, profile, currentUser.Language, ct)
            .ConfigureAwait(false);

        Observability.EcrMetrics.ReportCount(HttpContext, slice.Rows.Sum(r => r.Cells.Count));

        return CompactTableSliceDto.From(slice);
    }

    /// <summary>doc-server-paging (PR 1): rows of the table at grid position <paramref name="from"/>.</summary>
    /// <remarks>
    /// Same rights, masking and maps as the slice, only for these rows. Columns come from the frame
    /// (<c>/compact?rows=0</c>). <paramref name="rowset"/> is the token the client's other pages were fetched with: if
    /// the row order changed since, the page is of the CURRENT order and <c>rowsetChanged</c> is <c>true</c>.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="from">Grid position of the first row, 0 or more.</param>
    /// <param name="count">Rows, 1..<c>Documents:Paging:MaxRows</c>.</param>
    /// <param name="rowset">Token of the client's pages; absent - none.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("tables/{tableInstanceId:long}/rows")]
    [ProducesResponseType<CompactRowsPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CompactRowsPageDto>> GetRows(
        long documentId, long tableInstanceId, [FromQuery] int from, [FromQuery] int count, [FromQuery] string? rowset,
        CancellationToken ct)
    {
        var max = paging.Value.For(1).MaxRows;
        if (from < 0 || count < 1 || count > max)
        {
            throw PageSizeOutOfRange(max);
        }

        return await RowsPageAsync(documentId, tableInstanceId, from, count, keys: null, rowset, ct).ConfigureAwait(false);
    }

    /// <summary>doc-server-paging (PR 1): rows of the table by row key, in grid order; unknown keys are skipped.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="request">Row keys (1..<c>Documents:Paging:MaxRows</c>) and the client's token.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("tables/{tableInstanceId:long}/rows/by-keys")]
    [ProducesResponseType<CompactRowsPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CompactRowsPageDto>> GetRowsByKeys(
        long documentId, long tableInstanceId, [FromBody] RowsByKeysRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var max = paging.Value.For(1).MaxRows;
        var keys = (request.RowKeys ?? []).Where(k => !string.IsNullOrEmpty(k)).ToHashSet(StringComparer.Ordinal);
        if (keys.Count < 1 || keys.Count > max)
        {
            throw PageSizeOutOfRange(max);
        }

        return await RowsPageAsync(documentId, tableInstanceId, 0, keys.Count, keys, request.Rowset, ct).ConfigureAwait(false);
    }

    /// <summary>doc-server-paging: rows of the whole table whose reference is lost, for the list of document problems.</summary>
    /// <remarks>
    /// Same rights, masking and maps as the slice. At most <c>Documents:Paging:MaxRows</c> rows, the first in grid order; <c>total</c> counts all.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("tables/{tableInstanceId:long}/rows/lost-references")]
    [ProducesResponseType<LostReferenceRowsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<LostReferenceRowsDto>> GetLostReferenceRows(long documentId, long tableInstanceId, CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        var (page, totalRows, token, lost, positions) = await sliceHandler
            .HandleLostReferencesAsync(documentId, tableInstanceId, profile, currentUser.Language, paging.Value.For(1).MaxRows, ct)
            .ConfigureAwait(false);
        Observability.EcrMetrics.ReportCount(HttpContext, page.Rows.Sum(r => r.Cells.Count));
        return new LostReferenceRowsDto(lost, positions, new CompactRowsPageDto(
            From: null, totalRows, token, RowsetChanged: false, CompactTableSliceDto.From(page with { Columns = [], HeaderGroups = [] })));
    }

    /// <summary>doc-server-paging §4: totals row of the whole table, with the watermark for own edits (R5).</summary>
    /// <remarks>Same rights and masking as the slice; a masked cell takes no part. Read lazily after the first screen.</remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("tables/{tableInstanceId:long}/totals")]
    [ProducesResponseType<TableTotalsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TableTotalsDto>> GetTotals(long documentId, long tableInstanceId, CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        return await totalsHandler.HandleAsync(documentId, tableInstanceId, profile, currentUser.Language, ct).ConfigureAwait(false);
    }

    private async Task<CompactRowsPageDto> RowsPageAsync(
        long documentId, long tableInstanceId, int from, int count, IReadOnlySet<string>? keys, string? rowset,
        CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        var (page, totalRows, token, position) = await sliceHandler
            .HandleRowsAsync(documentId, tableInstanceId, profile, currentUser.Language, from, count, keys, ct)
            .ConfigureAwait(false);
        Observability.EcrMetrics.ReportCount(HttpContext, page.Rows.Sum(r => r.Cells.Count));
        return new CompactRowsPageDto(
            keys is null ? from : position,
            totalRows,
            token,
            rowset is not null && !string.Equals(rowset, token, StringComparison.Ordinal),
            CompactTableSliceDto.From(page with { Columns = [], HeaderGroups = [] }));
    }

    private static Ecr.Application.Errors.BusinessRuleException PageSizeOutOfRange(int max)
        => new(
            Ecr.Domain.Errors.ErrorCodes.RequestInvalid,
            $"Page size out of range 1..{max.ToString(System.Globalization.CultureInfo.InvariantCulture)}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-REQ-0422.pageSizeOutOfRange",
                ["max"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    /// <summary>Пакетна зміна комірок.</summary>
    /// <remarks>
    /// Часткове застосування заборонене: конфлікт у будь-якому рядку відхиляє
    /// весь батч із переліком розбіжностей (409 <c>ECR-CELL-0409</c>).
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
    /// Не дані: значення, версія рядка й перерахунок не зачіпаються. Нерозкриття — як у
    /// <c>PATCH …/cells</c>: чужий/невидимий екземпляр і документ — однакова 404.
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
            .CreateAsync(documentId, request.TableInstanceId, requested, profile, ct, request.TemplateVersionId)
            .ConfigureAwait(false);

        return Created(
            $"/api/v1/documents/{documentId}/tables/{request.TableInstanceId}",
            new Contracts.RowKeyResponse(created.RowKey.Value, created.RecalculationJobId, created.LeftOut));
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
        long documentId, long tableInstanceId, string rowKey, [FromQuery] int? templateVersionId, CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);

        var result = await deleteRowHandler
            .HandleAsync(documentId, tableInstanceId, rowKey, profile, ct, templateVersionId)
            .ConfigureAwait(false);

        return new Contracts.DeleteRowResponse(result.RecalculationJobId);
    }
    /// <summary>Профіль доступу поточного користувача.</summary>
    private Task<AccessProfile> ProfileAsync(CancellationToken ct)
        => access.BuildProfileAsync(
            currentUser.UserId ?? throw new Application.Errors.AccessDeniedException(
                ErrorCodes.Unauthorized, "The session contains no user.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" }),
            ct);
}

/// <summary>Запит на створення рядка.</summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="RowKey">Бажаний ключ; <c>null</c> — згенерувати GUID.</param>
/// <param name="TemplateVersionId">
/// Template version the page shows (<c>templateVersionId</c> of the slice). The table is on another one: <c>409 ECR-DOC-4091</c>
/// (<c>structureChanged</c>), no row is added. Without the field the version is not compared.
/// </param>
public sealed record CreateRowRequest(long TableInstanceId, string? RowKey, int? TemplateVersionId = null);
