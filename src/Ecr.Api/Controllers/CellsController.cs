using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Application.Documents.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Робота з комірками документа.</summary>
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
    /// <summary>Зріз таблиці для grid.</summary>
    /// <remarks>Бюджет: p95 1.5 с на 500×60 (tz/08 §8.2).</remarks>
    [HttpGet("tables/{tableInstanceId:long}")]
    [ProducesResponseType<TableSliceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<TableSliceDto>> GetSlice(
        long documentId, long tableInstanceId, CancellationToken ct)
    {
        // Профіль береться з кешу сесії: він уже побудований, і другий похід
        // за правами з'їв би бюджет відкриття таблиці (ФВ-6.10).
        var profile = await ProfileAsync(ct).ConfigureAwait(false);

        var slice = await sliceHandler
            .HandleAsync(documentId, tableInstanceId, profile, currentUser.Language, ct)
            .ConfigureAwait(false);

        // ⛔ Кількість комірок — для метрики бюджету (аудит 2026-09-16, §9).
        // `BudgetMetricsFilter` міряє тривалість, але кількість знає лише дія;
        // доти фільтр передавав літеральний нуль, і вимір «комірок на запит»
        // назавжди показував нуль — графік бюджету стверджував, що система
        // читає рівно нуль комірок.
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

        // ⛔ B-05: `origin` з тіла — лише людський. Системні походження
        // (`Import`, `Integration`, `Recalculation`) приходять у обробник
        // іншими шляхами, і через HTTP заявити їх означало б підробити журнал.
        CellChangeOrigins.RequireClientOrigin(request.Origin);

        // ⛔ `WR-11`: стеля комірок батчу — до першого звернення до бази
        // (`ResolveTableInstanceAsync` нижче).
        request.EnsureWithinCellLimit();

        // ⚠ Належність екземпляра таблиці документові перевіряється ТУТ і до
        // будь-якої роботи. Без цієї перевірки шлях у URL стає декоративним:
        // клієнт указав би чужий TableInstanceId і писав би в чужий документ,
        // маючи право лише на свій.
        //
        // ⛔ EA6-D1: відсутній/чужий екземпляр і невидимий документ — ОДНА відповідь (`err.ECR-DOC-0404.document`,
        // як у `CreateRowHandler`/`DeleteRowHandler`, D3-A S-4): `DocumentVisibility.ResolveInDocumentAsync`.
        // Кидок, а не `NotFound(new { errorCode })`: анонімний об'єкт — звичайний JSON, і
        // `ExceptionHandlingMiddleware` його б не бачив (`UI-WALKTHROUGH.md`, F4).
        var owner = await Ecr.Application.Documents.DocumentVisibility
            .ResolveInDocumentAsync(rows, documentId, request.TableInstanceId, ct)
            .ConfigureAwait(false);

        // ⚠ Звірка періоду з тіла з періодом екземпляра таблиці — в ОБРОБНИКУ
        // (`PatchCellsHandler.LoadContextAsync`, `DAT-04`), а не тут: його
        // кличе не лише HTTP (`ExcelImporter.ApplyAsync` ходить напряму), і в
        // контролері правило захищало б один шлях із двох.

        // Винятки перетворює ExceptionHandlingMiddleware — ловити їх тут не
        // треба: конфлікт baseVersion має піти клієнту як 409 із переліком.
        //
        // ⚠ `WR-04` п. 2: розв'язаний тут екземпляр іде в обробник — другого
        // такого самого запиту там немає.
        var response = await patchHandler
            .HandleAsync(request, ct, resolvedInstance: owner)
            .ConfigureAwait(false);

        // Кількість записаних комірок — у метрику бюджету (аудит §9).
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

        // Форма запиту — до першого звернення до бази (як стеля `PATCH …/cells`).
        request.EnsureValid();

        // Чужий/невидимий екземпляр і невидимий документ — ОДНА відповідь (EA6-D1).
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
public sealed record CreateRowRequest(long TableInstanceId, string? RowKey);
