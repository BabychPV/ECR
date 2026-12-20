using Ecr.Application.Common;
using Ecr.Application.Registries.Export;
using Ecr.Application.Registries.Rows;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Registry data as rows for the editor (FEATURE-REGISTRY-TABLES §7.1, §8.4): reading — RT-13,
/// batch write — RT-14, entry history — RT-15, export — RT-16.
/// </summary>
/// <remarks>
/// ⚠ A separate controller, not more actions in <see cref="RegistriesController"/>: that one already carries seventeen
/// handlers, while the data editor grows with its own steps.
/// </remarks>
[ApiController]
[Route("api/v1/registries")]
[Authorize]
public sealed class RegistryRowsController(
    GetRegistryRowsHandler getRows,
    RegistryBatchHandler saveBatch,
    GetRegistryEntryHistoryHandler getHistory,
    ExportRegistryHandler export,
    IConfiguration configuration) : ControllerBase
{
    /// <summary>Prefix of a field filter parameter: <c>field.&lt;CODE&gt;=value</c>.</summary>
    private const string FieldFilterPrefix = "field.";

    /// <summary>
    /// Рядки довідника зі значеннями полів, сторінками за курсором. Право <c>Registry.View</c> або
    /// грант <c>Read</c> на довідник.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="asOf">Business validity date; mandatory for a temporal registry.</param>
    /// <param name="asOfUtc">System moment (UTC) — the "as of" value; if absent, the current ones.</param>
    /// <param name="parentEntryId">Parent of a composition or cascade.</param>
    /// <param name="id">Only these entries (the parameter repeats: <c>?id=1&amp;id=2</c>, ≤ 500).</param>
    /// <param name="q">Substring of the code, name or text field.</param>
    /// <param name="cursor">Cursor of the previous page.</param>
    /// <param name="limit">Page size, 1…500.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Field filters — parameters <c>field.&lt;CODE&gt;=value</c> in the <c>values[].value</c> representation.
    /// </remarks>
    [HttpGet("{code}/rows")]
    [ProducesResponseType<PagedResult<RegistryRowDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PagedResult<RegistryRowDto>>> Rows(
        string code,
        [FromQuery] DateOnly asOf,
        [FromQuery] DateTimeOffset? asOfUtc,
        [FromQuery] long? parentEntryId,
        [FromQuery] long[]? id,
        [FromQuery] string? q,
        [FromQuery] string? cursor,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        var fields = Request.Query
            .Where(p => p.Key.StartsWith(FieldFilterPrefix, StringComparison.OrdinalIgnoreCase)
                        && p.Key.Length > FieldFilterPrefix.Length)
            .ToDictionary(p => p.Key[FieldFilterPrefix.Length..], p => p.Value.ToString(), StringComparer.OrdinalIgnoreCase);

        var request = new RegistryRowsRequest(
            code, asOf, asOfUtc?.UtcDateTime, parentEntryId, q, fields, new CursorRequest(limit, cursor))
        {
            EntryIds = id ?? [],
        };

        return Ok(await getRows.HandleAsync(request, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Пакетний запис рядків довідника (RT-14): <c>upsert</c> і <c>delete</c> однією транзакцією.
    /// Право <c>Registry.EditData</c> або грант <c>Write</c> на довідник.
    /// </summary>
    /// <remarks>
    /// Звіт — завжди 200, як імпорт CSV: помилки рядків (зокрема <c>ECR-REG-4093 entryChanged</c> для
    /// застарілого <c>baseVersion</c> і <c>4092 keyTaken</c>) — дані для сітки. Хоч одна помилка або
    /// <c>dryRun</c> — не записано нічого. 409 — лише гонка за ключем під час запису.
    /// </remarks>
    /// <param name="code">Registry code.</param>
    /// <param name="request">Batch rows, ≤ 2000.</param>
    /// <param name="dryRun">Check only — with rollback.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/entries/batch")]
    [ProducesResponseType<RegistryBatchResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RegistryBatchResult>> SaveBatch(
        string code,
        [FromBody] RegistryBatchRequest request,
        [FromQuery] bool dryRun,
        CancellationToken ct = default)
        => Ok(await saveBatch.HandleAsync(code, request, dryRun, ct).ConfigureAwait(false));

    /// <summary>
    /// Історія запису довідника (RT-15): хто, коли й що змінив — від найновішого. Право
    /// <c>Registry.View</c> або грант <c>Read</c> на довідник.
    /// </summary>
    /// <remarks>
    /// Джерело — системні версії запису й значень (<c>FOR SYSTEM_TIME ALL</c>), тож історію має будь-який
    /// шлях запису: форма, пакет, CSV, синк. Видалений запис теж має історію; запис іншого довідника —
    /// <c>404</c>.
    /// </remarks>
    /// <param name="code">Registry code.</param>
    /// <param name="id">Entry.</param>
    /// <param name="cursor">Cursor of the previous page.</param>
    /// <param name="limit">Page size, 1…500.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{code}/entries/{id:long}/history")]
    [ProducesResponseType<PagedResult<RegistryEntryHistoryItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PagedResult<RegistryEntryHistoryItemDto>>> EntryHistory(
        string code,
        long id,
        [FromQuery] string? cursor,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
        => Ok(await getHistory.HandleAsync(code, id, new CursorRequest(limit, cursor), ct).ConfigureAwait(false));

    /// <summary>
    /// Експорт записів довідника в CSV або XLSX (RT-16): записи, чинні на <c>asOf</c>, посилання —
    /// кодами. Право <c>Registry.View</c> або грант <c>Read</c> на довідник.
    /// </summary>
    /// <remarks>
    /// Формат — <c>?format=csv|xlsx</c>; без нього — за <c>Accept</c> (<c>text/csv</c> або тип книги
    /// Excel), інакше CSV. CSV приймає назад імпорт (<c>POST …/entries/import</c>) без змін. Стеля —
    /// <c>Registries:ExportMaxRows</c> (50 000): понад неї — <c>422</c>, а не обрізаний файл.
    /// <c>?includeChildren=true</c> додає дочірні довідники композиції (ФВ-8.16), рекурсивно: CSV — архів
    /// ZIP (<c>01-БАТЬКО.csv</c>, <c>02-ЧАСТИНА.csv</c>…, номер — порядок імпорту), XLSX — аркуш на
    /// довідник. Кожен дочірній вимагає того самого читання; стеля — на всі довідники разом.
    /// </remarks>
    /// <param name="code">Registry code.</param>
    /// <param name="format"><c>csv</c> or <c>xlsx</c>.</param>
    /// <param name="asOf">Business validity date; without it — today (UTC).</param>
    /// <param name="includeChildren">Together with the composition parts.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{code}/export")]
    // ⚠ The response is a FILE, not JSON: it has no schema and cannot have one.
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces(ExportRegistryHandler.CsvContentType, ExportRegistryHandler.XlsxContentType, ExportRegistryHandler.ZipContentType)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Export(
        string code,
        [FromQuery] string? format,
        [FromQuery] DateOnly? asOf,
        [FromQuery] bool includeChildren = false,
        CancellationToken ct = default)
    {
        var maxRows = configuration.GetValue("Registries:ExportMaxRows", ExportRegistryHandler.DefaultExportMaxRows);
        var file = await export
            .HandleAsync(code, format ?? FormatFromAccept(), asOf, includeChildren, maxRows, ct)
            .ConfigureAwait(false);

        // ⚠ A stream, not bytes: the workbook lies in a temporary file, and FileResult closes it itself.
        return File(
            file.Content,
            file.ContentType == ExportRegistryHandler.CsvContentType ? "text/csv; charset=utf-8" : file.ContentType,
            file.FileName);
    }

    /// <summary>Format from <c>Accept</c>; nothing recognizable — <c>null</c> (CSV).</summary>
    private string? FormatFromAccept()
    {
        var accept = Request.Headers.Accept.ToString();
        return accept.Contains(ExportRegistryHandler.XlsxContentType, StringComparison.OrdinalIgnoreCase)
            ? ExportRegistryHandler.Xlsx
            : accept.Contains(ExportRegistryHandler.CsvContentType, StringComparison.OrdinalIgnoreCase)
                ? ExportRegistryHandler.Csv
                : null;
    }
}
