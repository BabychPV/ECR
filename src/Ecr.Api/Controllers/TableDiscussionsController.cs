using Ecr.Api.Security;
using Ecr.Application.Documents.Discussions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>
/// Document table chat: ONE conversation per triple "document × table code × sheet copy", each message carries the period
/// in which it was written. Plain text, no HTML. TC02: an optional query <c>sheetCopyId</c> (<c>doc.DocumentSheet.Id</c>
/// of the copy; absent — the original) on every route; a copy is a separate chat, not mixed with the original. ✎ P-1129-ACCESS (batch 6):
/// <c>sheetCode</c> — the table's sheet; a code present in several sheets, without it — <c>422 discussionSheetRequired</c>, chats of different
/// sheets are not mixed; a sheet that has no such table — <c>404</c>.
/// </summary>
/// <remarks>
/// ⛔ Reading is the same access decision as the table snapshot: an invisible document and a hidden table give one response
/// <c>404 ECR-DOC-0404</c> (the existence of a conversation is not revealed). Writing — the <c>Document.Discuss</c> right in the document's
/// project + access to the table; allowed in any document state (a comment is not data). Writing to the chat NEVER
/// touches cells, calculations or sheet states.
/// ⚠ Deletion is soft: in the response <c>body = null</c>, <c>isDeleted = true</c>.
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

    /// <summary>Table chat messages: a page by key (<c>before</c>) or polling (<c>after</c>).</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableCode">Table code (stable across template versions).</param>
    /// <param name="before">Return messages with <c>id</c> less than this (older); without parameters — the newest.</param>
    /// <param name="after">Return messages with <c>id</c> greater than this (polling; ascending).</param>
    /// <param name="limit">1..100, 50 by default.</param>
    /// <param name="periodKey">Only messages of this period (the "only this period" filter).</param>
    /// <param name="sheetCopyId">TC02: sheet copy (<c>sheetCopyId</c> from <c>GET …/tables</c>); absent — the original.</param>
    /// <param name="sheetCode">✎ P-1129-ACCESS: code of the table's sheet; mandatory when the table code is present in several sheets.</param>
    /// <param name="ct">Cancellation token.</param>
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

    /// <summary>Mention candidates: only users who themselves see this table (and the period <c>periodKey</c>, if given) (≥ 2 characters, up to 20).</summary>
    /// <remarks>Names of users without access are never returned. <c>404</c> — the table is invisible.</remarks>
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

    /// <summary>"Read up to" mark (monotonic); clears the user's mentions up to this message.</summary>
    /// <remarks>A value above the largest <c>id</c> of the chat is clamped to it. <c>404</c> — the table is invisible.</remarks>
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
