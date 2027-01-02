using Ecr.Api.Security;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>
/// Звітні набори: стабільні вʼюхи <c>rpt.ds_&lt;Код&gt;</c> для зовнішніх звітів (SSRS), зібрані з таблиць шаблону з
/// мапінгом колонок і межами періодів. Опис редагується чернеткою, публікація перегенеровує вʼюху.
/// </summary>
[ApiController]
[Route("api/v1/report-datasets")]
[Authorize]
public sealed class ReportDatasetsController(
    ReportDatasetQueries queries,
    SaveReportDatasetHandler save,
    PublishReportDatasetHandler publish,
    PreviewReportDatasetHandler preview,
    ReportDatasetLifecycleHandler lifecycle,
    ReportDatasetColumnChainHandler chain) : ControllerBase
{
    /// <summary>Список наборів. Архівні (виведені з ужитку) — лише з <paramref name="includeArchived"/>.</summary>
    /// <param name="templateCode">Лише набори, що читають цей шаблон.</param>
    /// <param name="includeArchived">Показати й архівні набори.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<ReportDatasetListItem>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ReportDatasetListItem>>> List(
        [FromQuery] string? templateCode, [FromQuery] bool includeArchived, CancellationToken ct)
        => Ok(await queries.ListAsync(templateCode, includeArchived, ct).ConfigureAwait(false));

    /// <summary>
    /// Видаляє набір, який ніколи не публікувався, разом із чернеткою. Опублікований набір не видаляється (409): його
    /// архівують. Право <c>ReportDataset.Edit</c>; дія — у журналі публікацій.
    /// </summary>
    /// <param name="id">Набір.</param>
    /// <param name="ct">Скасування.</param>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await lifecycle.DeleteAsync(id, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Архівує опублікований набір: вʼюха <c>rpt.ds_&lt;Код&gt;</c> прибирається, редакції й журнал лишаються. Якщо вʼюху
    /// читає інший обʼєкт бази — 409 зі списком залежних, нічого не змінюється. Право <c>ReportDataset.Edit</c>.
    /// </summary>
    /// <param name="id">Набір.</param>
    /// <param name="request">Причина (у журнал публікацій).</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("{id:int}/archive")]
    [ProducesResponseType<ReportDatasetArchivedDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReportDatasetArchivedDto>> Archive(
        int id, [FromBody] ArchiveReportDatasetRequest request, CancellationToken ct)
        => Ok(await lifecycle.ArchiveAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Створює набір із першою чернеткою. Тіло — опис; файл обміну <c>ecr-report-dataset.json</c> має ту саму форму.</summary>
    [HttpPost]
    [ProducesResponseType<ReportDatasetSavedDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReportDatasetSavedDto>> Create([FromBody] ReportDatasetSpec spec, CancellationToken ct)
        => Ok(await save.CreateAsync(spec, ct).ConfigureAwait(false));

    /// <summary>Опис для редактора: чернетка, а без неї — діюча редакція.</summary>
    [HttpGet("{id:int}/draft")]
    [ProducesResponseType<ReportDatasetEditorDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReportDatasetEditorDto>> GetDraft(int id, CancellationToken ct)
        => Ok(await queries.GetEditorAsync(id, ct).ConfigureAwait(false));

    /// <summary>Зберігає чернетку цілком.</summary>
    [HttpPut("{id:int}/draft")]
    [ProducesResponseType<ReportDatasetSavedDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReportDatasetSavedDto>> SaveDraft(
        int id, [FromBody] SaveReportDatasetDraftRequest request, CancellationToken ct)
        => Ok(await save.SaveDraftAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Перевіряє надісланий опис правилами публікації, нічого не зберігаючи.</summary>
    [HttpPost("{id:int}/draft/validate")]
    [ProducesResponseType<ReportDatasetCheckDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReportDatasetCheckDto>> Validate(int id, [FromBody] ReportDatasetSpec spec, CancellationToken ct)
        => Ok(await queries.CheckAsync(id, spec, ct).ConfigureAwait(false));

    /// <summary>Публікує чернетку й перегенеровує вʼюху набору.</summary>
    [HttpPost("{id:int}/draft/publish")]
    [ProducesResponseType<ReportDatasetPublishedDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReportDatasetPublishedDto>> Publish(
        int id, [FromBody] PublishReportDatasetRequest request, CancellationToken ct)
        => Ok(await publish.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Перші рядки даних набору для одного проєкту. Окреме право <c>ReportDataset.PreviewData</c>; кожен виклик — у
    /// журналі безпеки.
    /// </summary>
    [HttpPost("{id:int}/draft/preview")]
    [ProducesResponseType<DatasetPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DatasetPreview>> Preview(
        int id, [FromBody] PreviewReportDatasetRequest request, CancellationToken ct)
        => Ok(await preview.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>Історія редакцій.</summary>
    [HttpGet("{id:int}/revisions")]
    [ProducesResponseType<IReadOnlyList<ReportDatasetRevisionInfo>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ReportDatasetRevisionInfo>>> Revisions(int id, CancellationToken ct)
        => Ok(await queries.ListRevisionsAsync(id, ct).ConfigureAwait(false));

    /// <summary>Файл опису набору (<c>ecr-report-dataset.json</c>): чернетка, а без неї — діюча редакція.</summary>
    [HttpGet("{id:int}/export")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Export(int id, CancellationToken ct)
    {
        var file = await queries.ExportAsync(id, ct).ConfigureAwait(false);
        Response.Headers.ContentDisposition =
            ExportAttachment.Header(file.FileBaseName, "report-dataset", ReportDatasetQueries.FileExtension);
        return File(file.Content, "application/json");
    }

    /// <summary>
    /// PI-FLOW-B (<c>D-600</c>): «Показати ланцюг» колонки набору — по кожному джерелу: колонка таблиці шаблону → методологія,
    /// що її пише, → поля, які читає скрипт, → сутність збору → джерело даних. За чернеткою, а без неї — за діючою
    /// редакцією. Лише метадані; право <c>ReportDataset.View</c>.
    /// </summary>
    /// <param name="id">Набір.</param>
    /// <param name="column">Код колонки набору.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/column-chain")]
    [ProducesResponseType<ReportDatasetColumnChainDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReportDatasetColumnChainDto>> ColumnChain(int id, [FromQuery] string? column, CancellationToken ct)
        => Ok(await chain.HandleAsync(id, column, ct).ConfigureAwait(false));

    /// <summary>Покриття діючих редакцій при зміні шаблону; з <paramref name="templateVersionId"/> — наперед для версії.</summary>
    /// <param name="datasetId">Один набір; без нього — усі чинні.</param>
    /// <param name="templateVersionId">Версія шаблону-кандидат.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("coverage")]
    [ProducesResponseType<IReadOnlyList<ReportDatasetCoverageItemDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ReportDatasetCoverageItemDto>>> Coverage(
        [FromQuery] int? datasetId, [FromQuery] int? templateVersionId, CancellationToken ct)
        => Ok(await queries.CoverageAsync(datasetId, templateVersionId, ct).ConfigureAwait(false));

    /// <summary>Рядки з даними поза межею джерел діючої редакції: кількості за місяцями. Читає дані — на вимогу.</summary>
    /// <param name="id">Набір.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/out-of-range-rows")]
    [ProducesResponseType<IReadOnlyList<DatasetOutOfRangeRows>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<DatasetOutOfRangeRows>>> OutOfRangeRows(int id, CancellationToken ct)
        => Ok(await queries.OutOfRangeRowsAsync(id, ct).ConfigureAwait(false));

    /// <summary>Підсумок останньої нічної перевірки «рядки поза межею». Даних не читає.</summary>
    /// <param name="id">Набір.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/range-check")]
    [ProducesResponseType<DatasetRangeCheck>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DatasetRangeCheck>> RangeCheck(int id, CancellationToken ct)
        => Ok(await queries.LastRangeCheckAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Наслідки публікації версії шаблону для звітних наборів — для діалогу публікації версії. Право
    /// <c>Template.Publish</c>.
    /// </summary>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("template-version-impact/{templateVersionId:int}")]
    [ProducesResponseType<IReadOnlyList<ReportDatasetCoverageItemDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ReportDatasetCoverageItemDto>>> TemplateVersionImpact(int templateVersionId, CancellationToken ct)
        => Ok(await queries.TemplateVersionImpactAsync(templateVersionId, ct).ConfigureAwait(false));

    /// <summary>Автомапінг нового джерела: пропозиція колонки джерела на кожну колонку набору.</summary>
    /// <param name="request">Колонки набору й таблиця джерела.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("source-columns/automap")]
    [ProducesResponseType<ReportDatasetAutoMapDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ReportDatasetAutoMapDto>> AutoMap([FromBody] ReportDatasetAutoMapRequest request, CancellationToken ct)
        => Ok(await queries.AutoMapAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// Колонки вʼюхи приєднання: шапка чи таблиця дозволу, реєстр; без <paramref name="kind"/> — шапка документа шаблону
    /// <paramref name="code"/>. Лише метадані.
    /// </summary>
    /// <param name="kind">Вид приєднання.</param>
    /// <param name="code">Код типу дозволу, реєстру або шаблону.</param>
    /// <param name="table">Код таблиці типу дозволу.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("join-columns")]
    [ProducesResponseType<DatasetSourceSchema>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DatasetSourceSchema>> JoinColumns(
        [FromQuery] ReportDatasetJoinKind? kind, [FromQuery] string? code, [FromQuery] string? table, CancellationToken ct)
        => Ok(await queries.DescribeJoinAsync(kind, code, table, ct).ConfigureAwait(false));

    /// <summary>
    /// Кратність приєднання збереженої чернетки: рядків джерела, без пари, розмножених. Читає дані — на вимогу. Право
    /// <c>ReportDataset.Edit</c>.
    /// </summary>
    /// <param name="id">Набір.</param>
    /// <param name="request">Джерело й псевдонім приєднання.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("{id:int}/draft/check-join")]
    // ⛔ S-9 (audit 17.12): a heavy query without a rate limit — the same limit as in search (30 per 10 s per user).
    [EnableRateLimiting(SearchRateLimitPolicy.PolicyName)]
    [ProducesResponseType<DatasetJoinCardinality>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DatasetJoinCardinality>> CheckJoin(
        int id, [FromBody] CheckReportDatasetJoinRequest request, CancellationToken ct)
        => Ok(await queries.CheckJoinAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Колонки стабільної вʼюхи таблиці шаблону — для вибору джерела в редакторі; для форми <c>CalcSubject</c> — колонки
    /// вʼюхи потоку розрахунку <c>rpt.cs_&lt;Код&gt;</c> (<paramref name="calcSubjectCode"/>, коди таблиці не потрібні). Лише метадані.
    /// For <c>GasComposition</c> - the columns of a level of the gas composition (<paramref name="gasLevel"/>).
    /// </summary>
    [HttpGet("source-columns")]
    [ProducesResponseType<DatasetSourceSchema>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<DatasetSourceSchema>> SourceColumns(
        [FromQuery] string? templateCode,
        [FromQuery] string? sheetCode,
        [FromQuery] string? tableCode,
        [FromQuery] ReportDatasetSourceShape shape,
        [FromQuery] string? calcSubjectCode,
        [FromQuery] DatasetGasLevel? gasLevel,
        CancellationToken ct)
        => Ok(await queries.DescribeSourceAsync(templateCode, sheetCode, tableCode, shape, ct, calcSubjectCode, gasLevel).ConfigureAwait(false));

    /// <summary>
    /// Потоки розрахунку для джерела «Зовнішній розрахунок» (integ-calc-pi-3): код, назва, чи діє, тип дозволу,
    /// методологія. Лише метадані; право <c>ReportDataset.View</c>.
    /// </summary>
    /// <param name="ct">Скасування.</param>
    [HttpGet("calc-subjects")]
    [ProducesResponseType<IReadOnlyList<DatasetCalcSubject>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<DatasetCalcSubject>>> CalcSubjects(CancellationToken ct)
        => Ok(await queries.ListCalcSubjectsAsync(ct).ConfigureAwait(false));
}
