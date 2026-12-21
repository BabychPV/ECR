using Ecr.Api.Security;
using Ecr.Application.Documents.Discussions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>
/// Чат таблиці документа: ОДНА розмова на трійку «документ × код таблиці × копія аркуша», кожне повідомлення несе період,
/// у якому його написано. Простий текст, без HTML. TC02: необов'язковий query <c>sheetCopyId</c> (<c>doc.DocumentSheet.Id</c>
/// копії; немає — оригінал) на кожному маршруті; копія — окремий чат, не мішається з оригіналом. ✎ P-1129-ACCESS (порція 6):
/// <c>sheetCode</c> — аркуш таблиці; код, що є в кількох аркушах, без нього — <c>422 discussionSheetRequired</c>, чати різних
/// аркушів не змішуються; аркуш, у якому такої таблиці немає, — <c>404</c>.
/// </summary>
/// <remarks>
/// ⛔ Читання — те саме рішення про доступ, що й зріз таблиці: невидимий документ і схована таблиця — одна відповідь
/// <c>404 ECR-DOC-0404</c> (існування розмови не розкривається). Запис — право <c>Document.Discuss</c> у проєкті
/// документа + доступ до таблиці; дозволений у будь-якому стані документа (коментар — не дані). Запис у чат НІКОЛИ не
/// торкається комірок, розрахунків і станів аркушів.
/// ⚠ Видалення м'яке: у відповіді <c>body = null</c>, <c>isDeleted = true</c>.
/// </remarks>
[ApiController]
[Route("api/v1/documents/{documentId:long}")]
[Authorize]
public sealed class TableDiscussionsController(
    TableDiscussionQueries queries,
    TableDiscussionCommands commands) : ControllerBase
{
    /// <summary>Підсумок чатів усіх таблиць документа одним запитом (лічильники й «непрочитано»).</summary>
    /// <remarks>
    /// Віддає лише таблиці, які користувач бачить і де є повідомлення. <c>404 ECR-DOC-0404</c> — документ невидимий.
    /// Кожен рядок несе <c>revision</c> чату (росте на нове/правку/видалення). Відповідь несе <c>ETag</c> з усіх
    /// полів; <c>If-None-Match</c> → <c>304</c> без тіла (опитування живого оновлення). TC02: рядки копій несуть
    /// <c>sheetCopyId</c>, а <c>key</c> — «КОД» (оригінал) чи «КОД#sheetCopyId» (копія), як <c>sheetStates</c> у <c>GET …/tables</c>.
    /// </remarks>
    [HttpGet("discussions/summary")]
    [ProducesResponseType<TableDiscussionSummaryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Summary(long documentId, CancellationToken ct)
    {
        var (summary, etag) = await queries
            .GetSummaryIfChangedAsync(documentId, Request.Headers[HeaderNames.IfNoneMatch].ToString(), ct)
            .ConfigureAwait(false);

        Response.Headers[HeaderNames.ETag] = etag;
        // ⛔ WEB-5 (audit 2026-12): no-store, not "private, no-cache" — no-cache let the browser put chat texts into the
        // profile's disk cache (they stayed after sign-out on a shared PC). This does not hinder 304 polling: the client
        // keeps the ETag itself and sends If-None-Match explicitly (features/tableChat/api.ts).
        Response.Headers[HeaderNames.CacheControl] = SecurityHeadersMiddleware.NoStore;

        return summary is null ? StatusCode(StatusCodes.Status304NotModified) : Ok(summary);
    }

    /// <summary>Повідомлення чату таблиці: сторінка за ключем (<c>before</c>) або опитування (<c>after</c>).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="tableCode">Код таблиці (стабільний між версіями шаблону).</param>
    /// <param name="before">Повернути повідомлення з <c>id</c> менше за це (старіші); без параметрів — найновіші.</param>
    /// <param name="after">Повернути повідомлення з <c>id</c> більше за це (опитування; зростання).</param>
    /// <param name="limit">1..100, за замовчуванням 50.</param>
    /// <param name="periodKey">Лише повідомлення цього періоду (фільтр «лише цей період»).</param>
    /// <param name="sheetCopyId">TC02: копія аркуша (<c>sheetCopyId</c> з <c>GET …/tables</c>); немає — оригінал.</param>
    /// <param name="sheetCode">✎ P-1129-ACCESS: код аркуша таблиці; обов'язковий, коли код таблиці є в кількох аркушах.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Відповідь несе <c>ETag</c> (ревізія чату + права читача); <c>If-None-Match</c> → <c>304</c> без тіла.
    /// <c>422 ECR-REQ-0422</c> — <c>before</c> разом з <c>after</c>, недійсні межі. <c>404</c> — документ чи таблиця невидимі,
    /// або <c>sheetCopyId</c> не копія аркуша цієї таблиці (та сама відповідь, що й для схованої таблиці).
    /// </remarks>
    [HttpGet("tables/{tableCode}/messages")]
    [ProducesResponseType<TableDiscussionPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Messages(
        long documentId, string tableCode,
        [FromQuery] long? before, [FromQuery] long? after, [FromQuery] int? limit, [FromQuery] int? periodKey,
        [FromQuery] long? sheetCopyId, [FromQuery] string? sheetCode, CancellationToken ct)
    {
        var (page, etag) = await queries
            .ListMessagesAsync(
                documentId, tableCode, before, after, limit, periodKey,
                Request.Headers[HeaderNames.IfNoneMatch].ToString(), sheetCopyId, sheetCode, ct)
            .ConfigureAwait(false);

        Response.Headers[HeaderNames.ETag] = etag;
        Response.Headers[HeaderNames.CacheControl] = SecurityHeadersMiddleware.NoStore; // WEB-5: see Summary

        return page is null ? StatusCode(StatusCodes.Status304NotModified) : Ok(page);
    }

    /// <summary>Кандидати у згадки: лише користувачі, які самі бачать цю таблицю (і період <c>periodKey</c>, якщо задано) (≥ 2 символи, до 20).</summary>
    /// <remarks>Імена користувачів без доступу не повертаються ніколи. <c>404</c> — таблиця невидима.</remarks>
    [HttpGet("tables/{tableCode}/mention-candidates")]
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)] // S-6: per-user limit, 429 — the same bucket as search and transfer candidates (T8)
    [ProducesResponseType<IReadOnlyList<TableDiscussionMentionCandidateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> MentionCandidates(
        long documentId, string tableCode, [FromQuery] string? q, [FromQuery] int? periodKey,
        [FromQuery] long? sheetCopyId, [FromQuery] string? sheetCode, CancellationToken ct)
        => Ok(await queries.MentionCandidatesAsync(documentId, tableCode, q, periodKey, sheetCopyId, sheetCode, ct).ConfigureAwait(false));

    /// <summary>Пише повідомлення в чат таблиці. Право <c>Document.Discuss</c>.</summary>
    /// <remarks>
    /// <c>403 ECR-AUTH-0403</c> — немає <c>Document.Discuss</c>; <c>403 ECR-ACCS-0403</c> (<c>discussionPeriodForbidden</c>) —\n    /// роль, звужена періодами, не бачить цей період; <c>404 ECR-DOC-0404</c> — документ чи таблиця невидимі;
    /// <c>422 ECR-REQ-0422</c> (<c>discussionBodyInvalid</c>) — порожній чи задовгий текст, недійсний період,
    /// забагато згадок; <c>409 ECR-PRD-0409</c> (<c>projectArchivedNoChat</c>) — проєкт заархівований, чат лише для читання;
    /// <c>429</c> — ліміт запитів. Повтор з тим самим <c>clientMessageId</c> — <c>200</c> з існуючим повідомленням. Згадки користувачів без доступу мовчки відкидаються — у відповіді
    /// лише прийняті.
    /// </remarks>
    [HttpPost("tables/{tableCode}/messages")]
    [EnableRateLimiting(TableDiscussionPostRateLimitPolicy.PolicyName)] // S-6: 20/min per user — as promised in the 429 description
    [ProducesResponseType<TableDiscussionMessageDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<TableDiscussionMessageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Post(
        long documentId, string tableCode, [FromBody] PostTableDiscussionMessageRequest request,
        [FromQuery] long? sheetCopyId, [FromQuery] string? sheetCode, CancellationToken ct)
    {
        var (message, created) = await commands.PostAsync(documentId, tableCode, request, sheetCopyId, sheetCode, ct).ConfigureAwait(false);

        // 201 — a new message; 200 — a retry with the same clientMessageId (the existing one is returned, a second is not created).
        return created ? StatusCode(StatusCodes.Status201Created, message) : Ok(message);
    }

    /// <summary>Правка свого повідомлення впродовж 15 хвилин після створення.</summary>
    /// <remarks>
    /// <c>403 ECR-ACCS-0403</c> (<c>discussionEditForbidden</c>) — повідомлення чуже; <c>422 ECR-REQ-0422</c>
    /// (<c>discussionEditWindowClosed</c>) — вікно закрито, (<c>discussionMessageDeleted</c>) — вже видалено,
    /// (<c>discussionBodyInvalid</c>) — текст недійсний; <c>404</c> — таблиця невидима чи повідомлення немає в цьому чаті.
    /// </remarks>
    [HttpPatch("tables/{tableCode}/messages/{messageId:long}")]
    [ProducesResponseType<TableDiscussionMessageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Edit(
        long documentId, string tableCode, long messageId,
        [FromBody] EditTableDiscussionMessageRequest request, [FromQuery] long? sheetCopyId, [FromQuery] string? sheetCode, CancellationToken ct)
        => Ok(await commands.EditAsync(documentId, tableCode, messageId, request, sheetCopyId, sheetCode, ct).ConfigureAwait(false));

    /// <summary>М'яке видалення: власне повідомлення або будь-яке — з правом <c>Document.DiscussModerate</c>.</summary>
    /// <remarks>
    /// Повторне видалення — <c>204</c> без змін. <c>403 ECR-ACCS-0403</c> (<c>discussionDeleteForbidden</c>) — чуже без
    /// права модерації; <c>404</c> — таблиця невидима чи повідомлення немає в цьому чаті.
    /// </remarks>
    [HttpDelete("tables/{tableCode}/messages/{messageId:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(
        long documentId, string tableCode, long messageId, [FromQuery] long? sheetCopyId, [FromQuery] string? sheetCode, CancellationToken ct)
    {
        await commands.DeleteAsync(documentId, tableCode, messageId, sheetCopyId, sheetCode, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Позначка «прочитано до» (монотонна); знімає згадки користувача до цього повідомлення.</summary>
    /// <remarks>Значення понад найбільший <c>id</c> чату зрізається до нього. <c>404</c> — таблиця невидима.</remarks>
    [HttpPut("tables/{tableCode}/read")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> MarkRead(
        long documentId, string tableCode, [FromBody] MarkTableDiscussionReadRequest request,
        [FromQuery] long? sheetCopyId, [FromQuery] string? sheetCode, CancellationToken ct)
    {
        await commands.MarkReadAsync(documentId, tableCode, request, sheetCopyId, sheetCode, ct).ConfigureAwait(false);
        return NoContent();
    }
}
