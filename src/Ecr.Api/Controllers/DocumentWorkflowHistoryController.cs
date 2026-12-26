using Ecr.Application.Documents;
using Ecr.Application.Workflow;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Log of document sheet state transitions (<c>BE-11b</c>) and submission recall (<c>BE-31</c>).</summary>
/// <remarks>
/// ⚠ A separate controller under the same prefix as <see cref="DocumentsController"/>:
/// that one already holds sixteen handlers, and reading the log does not belong with them.
/// </remarks>
[ApiController]
[Route("api/v1/documents")]
[Authorize]
public sealed class DocumentWorkflowHistoryController(
    GetWorkflowHistoryHandler history,
    Ecr.Application.Audit.GetSheetActivityHandler sheetActivity,
    RecallSheetHandler recall,
    GetSubmissionTargetHandler submissionTarget,
    GetApproverEditAvailabilityHandler approverEdit,
    Ecr.Application.Audit.SheetChangesSinceSubmission sinceSubmission,
    Ecr.Application.Audit.CellsChangedSinceSubmission changedCells,
    Ecr.Application.Documents.VersionMigration.GetDocumentVersionMovesHandler versionMoves) : ControllerBase
{
    /// <summary>Що подасть «Подати» на аркуші (D-441): найраніший неподаний період у стані <c>Open</c>/<c>Grace</c>, наступний неподаний, відкриті періоди для вибору і статуси місячних колонок. Право <c>Document.View</c>.</summary>
    /// <param name="id">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період, відкритий на екрані; його рік задає місяці колонок.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">Копія аркуша (RS); без нього - оригінал (для журналу - лише події оригіналів).</param>
    [HttpGet("{id:long}/submission-target")]
    [ProducesResponseType<SubmissionTargetDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SubmissionTarget(
        long id, [FromQuery] int sheetDefId, [FromQuery] int periodKey, CancellationToken ct,
        [FromQuery] long? sheetCopyId = null)
        => Ok(await submissionTarget.HandleAsync(id, sheetDefId, periodKey, ct, sheetCopyId).ConfigureAwait(false));

    /// <summary>
    /// ✎ perf-live-doc96 / perf-doc93: цілі подання кількох аркушів одним запитом — для кожного те саме, що
    /// <c>GET …/submission-target</c>; аркуш, для якого той відмовив би, — елемент без <c>target</c>. Компактна форма
    /// (<see cref="CompactSubmissionTargetItemDto"/>): стан місяця — один раз на місяць, а не в кожній місячній колонці
    /// (повна пакетна форма <c>GET …/submission-targets</c> прибрана: її єдиним споживачем був клієнт). Право <c>Document.View</c>.
    /// </summary>
    /// <param name="id">Документ.</param>
    /// <param name="periodKey">Період, відкритий на екрані.</param>
    /// <param name="sheetDefId">Аркуші (повторюваний параметр).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">Копії аркушів у тому самому порядку (<c>0</c> — оригінал); без параметра — усі оригінали.</param>
    [HttpGet("{id:long}/submission-targets/compact")]
    [ProducesResponseType<IReadOnlyList<CompactSubmissionTargetItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CompactSubmissionTargets(
        long id, [FromQuery] int periodKey, [FromQuery] int[] sheetDefId, CancellationToken ct,
        [FromQuery] long[]? sheetCopyId = null)
    {
        ArgumentNullException.ThrowIfNull(sheetDefId);
        var sheets = sheetDefId
            .Select((sheet, i) => new SubmissionSheetRef(
                sheet,
                sheetCopyId is { } copies && i < copies.Length && copies[i] > 0 ? copies[i] : null))
            .ToList();
        var items = await submissionTarget.HandleManyAsync(id, periodKey, sheets, ct).ConfigureAwait(false);
        return Ok(items.Select(CompactSubmissionTargetItemDto.From).ToList());
    }

    /// <summary>
    /// Хто й коли подав, погодив, відхилив або повернув аркуші документа за
    /// період; найновіші перші, не більше 200 подій. Право <c>Document.View</c>.
    /// </summary>
    /// <param name="id">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">Копія аркуша (RS); без нього - оригінал (для журналу - лише події оригіналів).</param>
    /// <param name="year">
    /// ✎ LAND-YEAR L6: документ річної розкладки — події всіх місяців року періоду, кожна з <c>periodKey</c>; інша
    /// розкладка — як без прапора.
    /// </param>
    [HttpGet("{id:long}/workflow/history")]
    [ProducesResponseType<IReadOnlyList<WorkflowEventDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> History(
        long id, [FromQuery] int periodKey, CancellationToken ct, [FromQuery] long? sheetCopyId = null,
        [FromQuery] bool year = false)
        => Ok(await history.HandleAsync(id, periodKey, ct, sheetCopyId, year).ConfigureAwait(false));

    /// <summary>
    /// F191: moves of the project of the document to other versions of the template, newest first: who, when, from what to what, and the columns
    /// whose typed numbers the next load of a source may replace. Right <c>Document.View</c>; only columns the reader may see are named.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="periodKey">Period: only moves that touched it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="year">A document of the year layout: moves that touched any month of the year of the period.</param>
    [HttpGet("{id:long}/version-moves")]
    [ProducesResponseType<Ecr.Application.Documents.VersionMigration.DocumentVersionMovesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> VersionMoves(
        long id, [FromQuery] int periodKey, CancellationToken ct, [FromQuery] bool year = false)
        => Ok(await versionMoves.HandleAsync(id, periodKey, year, ct).ConfigureAwait(false));

    /// <summary>
    /// Журнал дій на аркуші за період (панель History): правки значень людьми (сітка, імпорт, правка погоджувача)
    /// і дії процесу з коментарем; найновіші перші, keyset (50 за замовчуванням, до 100). Право <c>Document.View</c>;
    /// аркуш, закритий читачеві, - <c>404</c>, як неіснуючий документ; закриті таблиці в журнал не потрапляють.
    /// </summary>
    /// <param name="id">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="author">Лише дії цього користувача (<c>UserId</c>); без нього - усі.</param>
    /// <param name="includeSystem">Додати системні зміни значень (перерахунок, інтеграція, міграція); типово - лише дії людей.</param>
    /// <param name="limit">Розмір сторінки; <c>0</c> - 50.</param>
    /// <param name="cursor">Курсор наступної сторінки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="year">
    /// ✎ LAND-YEAR L6: документ річної розкладки — журнал усіх місяців року періоду, злитий за часом; рядок несе свій
    /// <c>periodKey</c>. Інша розкладка — як без прапора.
    /// </param>
    [HttpGet("{id:long}/sheets/{sheetDefId:int}/activity")]
    [ProducesResponseType<Ecr.Application.Audit.SheetActivityPage>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SheetActivity(
        long id, int sheetDefId, [FromQuery] int periodKey, [FromQuery] int? author, [FromQuery] bool includeSystem,
        [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct, [FromQuery] bool year = false)
        => Ok(await sheetActivity.HandleAsync(id, sheetDefId, periodKey, author, includeSystem, limit, cursor, ct, year).ConfigureAwait(false));

    /// <summary>
    /// What changed in a submitted sheet since its submission: totals (first page), then one entry per cell, the submitted value
    /// against the present one, newest first. A sheet that is not submitted — an empty list.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sheetCopyId">Copy of the sheet; without it — the original.</param>
    /// <param name="limit">Page size; <c>0</c> — 50, at most 100.</param>
    /// <param name="cursor">Cursor of the next page.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/sheets/{sheetDefId:int}/changes-since-submission")]
    [ProducesResponseType<Ecr.Application.Audit.ChangesSinceSubmissionPage>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ChangesSinceSubmission(
        long id, int sheetDefId, [FromQuery] int periodKey, [FromQuery] long? sheetCopyId, [FromQuery] int limit,
        [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await sinceSubmission.HandleAsync(id, sheetDefId, periodKey, sheetCopyId, limit, cursor, ct).ConfigureAwait(false));

    /// <summary>
    /// Cells of the opened sheet whose value isn't the submitted one any more, stored values and results of methodologies, each with the
    /// submitted value. A cell is compared with the submission of its own month; months that aren't submitted give nothing.
    /// </summary>
    /// <param name="id">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sheetCopyId">Copy of the sheet; without it — the original.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:long}/sheets/{sheetDefId:int}/cells-changed-since-submission")]
    [ProducesResponseType<Ecr.Application.Audit.ChangedCellsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CellsChangedSinceSubmission(
        long id, int sheetDefId, [FromQuery] int periodKey, [FromQuery] long? sheetCopyId, CancellationToken ct)
        => Ok(await changedCells.HandleAsync(id, sheetDefId, periodKey, sheetCopyId, ct).ConfigureAwait(false));

    /// <summary>
    /// Відкликання поданого аркуша автором: <c>Submitted → Draft</c> з причиною.
    /// Рівень гранта — той самий, що для подання.
    /// </summary>
    /// <remarks><c>409</c> — аркуш не поданий або перший крок маршруту вже підписано.</remarks>
    [HttpPost("{id:long}/recall")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Recall(long id, [FromBody] RecallSheetRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await recall
            .HandleAsync(id, request.SheetDefId, request.PeriodKey, request.Reason, request.SheetCopyId, ct)
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Чи може поточний користувач відкликати аркуш саме зараз — рішення сервера для кнопки.</summary>
    [HttpGet("{id:long}/recall")]
    [ProducesResponseType<RecallAvailabilityDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CanRecall(
        long id, [FromQuery] int sheetDefId, [FromQuery] int periodKey, CancellationToken ct,
        [FromQuery] long? sheetCopyId = null)
        => Ok(await recall.CanRecallAsync(id, sheetDefId, periodKey, ct, sheetCopyId).ConfigureAwait(false));

    /// <summary>
    /// Чи може поточний користувач вирішувати щодо поданого аркуша (Approve/Reject): лише погоджувач поточного кроку
    /// маршруту. Правити подане не може ніхто (P-1201-SUBMIT-LOCK). Право <c>Document.View</c>.
    /// </summary>
    /// <param name="id">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sheetCopyId">Копія аркуша (RS); без нього - оригінал (для журналу - лише події оригіналів).</param>
    [HttpGet("{id:long}/approver-edit")]
    [ProducesResponseType<ApproverEditAvailabilityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ApproverEdit(
        long id, [FromQuery] int sheetDefId, [FromQuery] int periodKey, CancellationToken ct,
        [FromQuery] long? sheetCopyId = null)
        => Ok(await approverEdit.HandleAsync(id, sheetDefId, periodKey, ct, sheetCopyId).ConfigureAwait(false));
}

/// <summary>Тіло відкликання аркуша.</summary>
/// <param name="SheetDefId">Аркуш.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Reason">Причина; обов'язкова.</param>
/// <param name="SheetCopyId">RS: копія аркуша; <c>null</c> — оригінал.</param>
public sealed record RecallSheetRequest(int SheetDefId, int PeriodKey, string Reason, long? SheetCopyId = null);
