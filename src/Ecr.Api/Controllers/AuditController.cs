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
    /// Історія змін комірок. Право <c>Security.ViewAudit</c> — або
    /// <c>Document.View</c>, коли задано повну адресу однієї комірки.
    /// </summary>
    /// <remarks>
    /// Таблиця партиційована за <c>ChangedAt</c>, а не за періодом: місяць
    /// зміни і звітний період — різні осі (зміна за січень може статися в
    /// березні). Тому запит **обов'язково** обмежений вікном часу — інакше він
    /// піде по всіх партиціях.
    ///
    /// ⚠ Одна дія, ДВА рівні доступу (D15-16). <c>documentId + rowKey +
    /// columnDefId</c> разом — це історія ОДНІЄЇ комірки, і її бачить той, хто
    /// бачить документ (<c>Document.View</c> плюс грант на проєкт). Будь-який
    /// ширший запит — загальний журнал, і для нього поріг лишається
    /// <c>Security.ViewAudit</c>. Розділяти це на два маршрути означало б
    /// дублювати вікно, курсор і всі п'ять фільтрів заради різниці, яка
    /// виражається самим фільтром.
    ///
    /// ⚠ <c>rowKey</c>/<c>columnDefId</c> без <c>documentId</c> —
    /// <c>422 ECR-REQ-0422</c>: ключ рядка унікальний у межах екземпляра
    /// таблиці, а не системи, тож без документа він не адресує нічого.
    /// Родина <c>REQ</c>, а не <c>AUD</c>/<c>CELL</c>: суб'єкт відмови —
    /// параметр запиту, і саме так тут уже відмовляють обидві перевірки вікна.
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
    /// Пошук (UI-38): підрядок бізнес-ключа документа, ключа рядка чи коду колонки; до 100 знаків (довше
    /// обрізається), спецсимволи <c>LIKE</c> — буквальні. Лише по видимих читачу рядках.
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
    /// Підсумок журналу змін комірок за вікном (UI-38): усього, за сьогодні, імпортом, перерахунком.
    /// Ті самі права й вікно, що в <c>cells</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Лічильники — лише за тим, що читач бачить (R-11): приховані колонки, таблиці й аркуші не рахуються.
    /// ⚠ Лічильника пізніх правок немає навмисно: індексу по <c>IsLateEdit</c> немає, див. <c>ui-cell-changes-ext</c>.
    /// Вікно обмежене (92 дні; 396 для адреси однієї комірки) — підрахунок читає лише партиції вікна.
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
    /// Загальний журнал структурних змін (<c>BE-16</c>). Право <c>Security.ViewAudit</c>.
    /// </summary>
    /// <remarks>
    /// Вікно часу **обов'язкове** й обмежене згори, як у <c>cells</c>:
    /// <c>aud.StructureChange</c> лежить на тій самій схемі партицій. Запит без
    /// вікна — <c>422 ECR-REQ-0422</c>, а не «весь журнал».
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
    /// Журнал подій безпеки (<c>aud.SecurityEvent</c>): зміни прав і ролей, відмови в доступі
    /// (<c>AccessDenied</c>, ФВ-5.24). Право <c>Security.ViewAudit</c>.
    /// </summary>
    /// <remarks>
    /// Вікно часу **обов'язкове** й обмежене згори, як у <c>cells</c> і <c>structure</c>:
    /// таблиця лежить на тій самій схемі партицій. Автор — <c>UserId</c>, не SID.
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
    /// Колонки документа, які змінювали у вікні, — варіанти фільтра «Column» (✎ AC-8), незалежно від завантажених
    /// сторінок журналу. Право, вікно, грант на документ і межі читання — як у <c>cells</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Прихована читачу колонка (заборона колонки, таблиці чи аркуша) у переліку відсутня.
    /// ✎ AC-14: версії однієї колонки (після переносу проєкту зміни до нього лежать на Id старої версії шаблону)
    /// згорнуто за родоводом в ОДИН пункт з Id колонки поточної версії; <c>cells?columnDefId=</c> з цим Id повертає зміни
    /// всіх її версій, а Id старої версії розв'язується в поточний за тими ж межами читання.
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
    /// Типи сутностей журналу структурних змін, що є у вікні, — варіанти фільтра «Entity type» (✎ P-1124-4). Право й
    /// вікно — як у <c>structure</c>.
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
    /// Типи подій безпеки, що є у вікні, — варіанти фільтра «Event type» (✎ P-1124-4). Право й вікно — як у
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
    /// Автори для фільтра «By user» журналів аудиту (✎ P-1124-4): номер і ім'я; логін — лише за збігу імені з іншим
    /// автором (✎ AC-7), SID і e-mail — ніколи. Право
    /// <c>Security.ViewAudit</c> — те саме, що відкриває журнали; <c>GET /users</c> вимагає <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("authors")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Ports.AuditAuthorView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Authors(CancellationToken ct)
        => Ok(await securityEvents.AuthorsAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Експорт журналу структурних змін у CSV (<c>BE-16</c>). Право й фільтри — як у <c>structure</c>.
    /// </summary>
    /// <remarks>
    /// Синхронний потік, а не фонова задача: стеля рядків (<c>Audit:ExportMaxRows</c>,
    /// типово 100 000) тримає файл у межах одного запиту. Понад стелю — <c>422</c>.
    /// Кодування — UTF-8 із BOM, щоб Excel не читав кирилицю як cp1251.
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
    /// Експорт журналу змін комірок у CSV (гаряче + архів). Право й фільтри — як у <c>cells</c>; порядок — <c>sort</c>.
    /// </summary>
    /// <remarks>
    /// Потік сторінками, стеля <c>Audit:ExportMaxRows</c> (типово 100 000); понад неї — <c>422 auditExportTooLarge</c>.
    /// UTF-8 з BOM; час — UTC ISO 8601; значення, що починаються з <c>= + - @</c>, нейтралізуються. Експорт сам
    /// пишеться подією безпеки <c>AuditCellsExported</c>.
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
    /// Експорт журналу подій безпеки у CSV. Право й фільтри — як у <c>security</c>; порядок — <c>sort</c>.
    /// </summary>
    /// <remarks>Ті самі стеля, кодування й захист, що в <c>cells/export.csv</c>; подія безпеки <c>AuditSecurityExported</c>.</remarks>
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
    /// Журнал подій погодження аркушів (<c>wf.ApprovalEvent</c>): подання, затвердження, відхилення, повернення,
    /// відкликання — з коментарем. Право <c>Security.ViewAudit</c>; вікно обов'язкове й обмежене, як у <c>cells</c>.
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

    /// <summary>Експорт журналу подій погодження у CSV; ті самі правила, що в <c>cells/export.csv</c>.</summary>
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
