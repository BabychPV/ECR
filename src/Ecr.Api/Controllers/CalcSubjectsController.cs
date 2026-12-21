using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// ✎ integ-calc-subject: розрахунки без документа — суб'єкти (типи факельних розрахунків FLERT_INT_SG…), їхні періоди,
/// прогін і погодження (DESIGN-pi-composition-methodology §4, людина 09.12 Q4 «окремі сутності»).
/// </summary>
/// <remarks>
/// Права: читання <c>Calculation.View</c>, прогін <c>Calculation.Recalculate</c>, погодження <c>Document.ApproveAny</c>,
/// повернення погодженого місяця в роботу <c>Calculation.ReopenSubjectPeriod</c>, записи «рік → проєкт-джерело» —
/// <c>Integration.Manage</c> + <c>Calculation.ManageSourceBinding</c> (як зміна потоку).
/// ⛔ Погоджений період незмінний: прогін і повторне погодження — 409.
/// </remarks>
[ApiController]
[Route("api/v1/calc-subjects")]
[Authorize]
[RejectTrashedSource(SourceDeletionKind.CalcSubject)] // ✎ L-review #1300 MED-4: in the trash — neither changed nor run
public sealed class CalcSubjectsController(
    CalcSubjectService service,
    ExportCalcSubjectResultsHandler export,
    CalcSubjectStreamService streams,
    Ecr.Application.Sources.SourceStreamFromRolesHandler inputs,
    ReopenCalcSubjectPeriodHandler reopen) : ControllerBase
{
    /// <summary>
    /// ✎ integ-pi-source-wizard lane 5: «Add input from PI» — сутність збору з ролями колонок стає входом потоку (джерело,
    /// ID події, ключ, діапазон, дата, водяний знак і колонки вигляду <c>Input</c> — з ролей; решта конфігурації без змін).
    /// Право <c>Integration.Manage</c>; колонки перевіряються на перших рядках вʼюхи, як при зміні потоку.
    /// </summary>
    /// <param name="id">Потік.</param>
    /// <param name="body">Сутність збору.</param>
    /// <param name="ct">Скасування.</param>
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost("{id:int}/inputs")]
    [ProducesResponseType<CalcSubjectStreamDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AddInput(
        int id, [FromBody] Ecr.Application.Sources.AddCalcSubjectInputRequest body, CancellationToken ct)
        => Ok(await inputs.AddInputAsync(id, body, ct).ConfigureAwait(false));

    /// <summary>✎ integ-calc-pi-1: конфігурація потоку з PI (<c>Calculation.View</c>; текст запиту — лише з <c>Integration.View</c>/<c>Integration.Manage</c>, SRC-4).</summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/stream")]
    [ProducesResponseType<CalcSubjectStreamDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStream(int id, CancellationToken ct)
        => Ok(await streams.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>✎ integ-calc-pi-1: створює потік (<c>Integration.Manage</c> + <c>Calculation.ManageSourceBinding</c>, SRC-4); колонки перевіряються на перших рядках вʼюхи.</summary>
    /// <param name="body">Конфігурація.</param>
    /// <param name="ct">Скасування.</param>
    [RejectTrashedSource(SourceDeletionKind.DataSource, Body = "DataSourceId")]
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPost("streams")]
    [ProducesResponseType<CalcSubjectStreamDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreateStream([FromBody] CalcSubjectStreamDto body, CancellationToken ct)
    {
        var created = await streams.CreateAsync(body, ct).ConfigureAwait(false);
        return Created($"/api/v1/calc-subjects/{created.Id}/stream", created);
    }

    /// <summary>✎ integ-calc-pi-1: змінює потік цілком (<c>Integration.Manage</c> + <c>Calculation.ManageSourceBinding</c>, SRC-4).</summary>
    /// <param name="id">Потік.</param>
    /// <param name="body">Конфігурація.</param>
    /// <param name="ct">Скасування.</param>
    [RejectTrashedSource(SourceDeletionKind.DataSource, Body = "DataSourceId")]
    [RejectTrashedSource(SourceDeletionKind.SourceEntity, Body = "SourceEntityId")]
    [HttpPut("{id:int}/stream")]
    [ProducesResponseType<CalcSubjectStreamDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdateStream(int id, [FromBody] CalcSubjectStreamDto body, CancellationToken ct)
        => Ok(await streams.UpdateAsync(id, body, ct).ConfigureAwait(false));

    /// <summary>✎ integ-calc-pi-1: ставить синк потоку (<c>Integration.Manage</c> + <c>Calculation.ManageSourceBinding</c>, SRC-4): 202 з <c>jobId</c>.</summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("{id:int}/sync")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Sync(int id, CancellationToken ct)
    {
        var jobId = await streams.StartSyncAsync(id, ct).ConfigureAwait(false);
        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>✎ integ-calc-pi-1: стан синку потоку (<c>Calculation.View</c>).</summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/sync-state")]
    [ProducesResponseType<CalcSubjectSyncStateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SyncState(int id, CancellationToken ct)
        => Ok(await streams.SyncStateAsync(id, ct).ConfigureAwait(false));

    /// <summary>✎ integ-calc-pi-1: ланцюг стану потоку з лічильниками, включно з «поза проєктами» (<c>Calculation.View</c>).</summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/pipeline")]
    [ProducesResponseType<CalcSubjectPipelineDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Pipeline(int id, CancellationToken ct)
        => Ok(await streams.PipelineAsync(id, ct).ConfigureAwait(false));

    /// <summary>Перелік суб'єктів і права поточного користувача.</summary>
    /// <param name="ct">Скасування.</param>
    [HttpGet]
    [ProducesResponseType<CalcSubjectListDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await service.ListAsync(ct).ConfigureAwait(false));

    /// <summary>Періоди суб'єкта (стан, останній прогін), від нових до старих.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/periods")]
    [ProducesResponseType<IReadOnlyList<CalcSubjectPeriodDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Periods(int id, CancellationToken ct)
        => Ok(await service.ListPeriodsAsync(id, ct).ConfigureAwait(false));

    /// <summary>Результати актуального прогону суб'єкта за період.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/periods/{periodKey:int}/results")]
    [ProducesResponseType<CalcSubjectResultsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Results(int id, int periodKey, CancellationToken ct)
        => Ok(await service.ResultsAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ fx-flert-sync-months-outside-project (AC-2): rows the methodology rejected in the last finished run of the period, each
    /// with its reason (the missing source document and month, or the rule).
    /// </summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/periods/{periodKey:int}/rejections")]
    [ProducesResponseType<CalcSubjectRejectionsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Rejections(int id, int periodKey, CancellationToken ct)
        => Ok(await service.RejectionsAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>Ставить прогін суб'єкта за період: 202 з <c>jobId</c>.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("{id:int}/periods/{periodKey:int}/run")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Run(int id, int periodKey, CancellationToken ct)
    {
        var jobId = await service.StartRunAsync(id, periodKey, ct).ConfigureAwait(false);
        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>Погоджує період: після цього результати незмінні.</summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("{id:int}/periods/{periodKey:int}/approve")]
    [ProducesResponseType<CalcSubjectPeriodDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Approve(int id, int periodKey, CancellationToken ct)
        => Ok(await service.ApproveAsync(id, periodKey, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ project-window (етап 4, §7.6): повертає погоджений період у роботу (Approved → Open) з обов'язковою причиною. Право
    /// <c>Calculation.ReopenSubjectPeriod</c>; 409 — період не погоджено, місяць не має єдиного проєкту-власника, власник
    /// поза вікном проєкту або в архіві; 422 — причини немає. Запис — у журнал структурних змін.
    /// </summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="request">Причина.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPost("{id:int}/periods/{periodKey:int}/reopen")]
    [ProducesResponseType<CalcSubjectPeriodDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Reopen(
        int id, int periodKey, [FromBody] ReopenCalcSubjectPeriodRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await reopen.HandleAsync(id, periodKey, request.Reason, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ project-window (екран «рік → проєкт-джерело»): записи проєкту-джерела документів розрахунку за роками періоду
    /// (<c>Calculation.View</c>); <c>canManage</c> — чи може викликач їх змінювати.
    /// </summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/source-projects")]
    [ProducesResponseType<CalcSubjectSourceYearsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SourceProjects(int id, CancellationToken ct)
        => Ok(await service.ListSourceYearsAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ project-window: проєкти, які можна поставити джерелом на рік, — видимі викликачеві, не в архіві й відповідають
    /// рокові (права — як у зміни потоку). 422 — рік поза межами.
    /// </summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="year">Рік періоду.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("{id:int}/source-projects/{year:int}/candidates")]
    [ProducesResponseType<IReadOnlyList<CalcSubjectSourceCandidateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SourceProjectCandidates(int id, int year, CancellationToken ct)
        => Ok(await service.ListSourceYearCandidatesAsync(id, year, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ project-window: ставить проєкт-джерело на рік — додає запис або заміняє проєкт (<c>Integration.Manage</c> +
    /// <c>Calculation.ManageSourceBinding</c>, як зміна потоку). 422 — рік поза межами, проєкту немає, проєкт не відповідає
    /// рокові, немає причини зміни (<c>reason</c> обов'язкова, до 400 символів, іде в журнал); 409 — проєкт в архіві, рік
    /// має погоджені місяці або запис на цей рік щойно створив інший запит. Той самий проєкт повторно — без змін. Запис — у журнал
    /// структурних змін.
    /// </summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="year">Рік періоду.</param>
    /// <param name="request">Проєкт і причина зміни.</param>
    /// <param name="ct">Скасування.</param>
    [HttpPut("{id:int}/source-projects/{year:int}")]
    [ProducesResponseType<CalcSubjectSourceYearsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetSourceProject(
        int id, int year, [FromBody] SetCalcSubjectSourceYearRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Ok(await service.SetSourceYearAsync(id, year, request.ProjectId, request.Reason, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ project-window: прибирає запис проєкту-джерела на рік (права — як у зміни потоку). 409 — рік має погоджені місяці;
    /// 422 — немає причини (<c>reason</c> у тілі запиту обов'язкова, до 400 символів, іде в журнал) або рік поза межами;
    /// запису немає — без змін. Запис — у журнал структурних змін.
    /// </summary>
    /// <param name="id">Суб'єкт.</param>
    /// <param name="year">Рік періоду.</param>
    /// <param name="request">Причина видалення; без тіла — та сама відмова 422, що й без причини.</param>
    /// <param name="ct">Скасування.</param>
    [HttpDelete("{id:int}/source-projects/{year:int}")]
    [ProducesResponseType<CalcSubjectSourceYearsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RemoveSourceProject(
        int id, int year, [FromBody] RemoveCalcSubjectSourceYearRequest? request, CancellationToken ct)
        => Ok(await service.RemoveSourceYearAsync(id, year, request?.Reason, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ integ-flert-ui: книга Excel результатів суб'єктів за період (фільтр «Flaring»: усі суб'єкти або один), з
    /// <c>rpt.v_FlaringResults</c>.
    /// </summary>
    /// <param name="periodKey">Період РРРРММ.</param>
    /// <param name="subjectId">Суб'єкт; без нього — усі.</param>
    /// <param name="ct">Скасування.</param>
    [HttpGet("export")]
    // ✎ AZ-7: a workbook of up to 200,000 rows per request synchronously — the same bucket of 6/min per user as the other downloads (PT-6).
    [EnableRateLimiting(Security.DocumentExportRateLimitPolicy.PolicyName)]
    // ⚠ The response is a FILE, not JSON.
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(FileResult))]
    [Produces(ExportCalcSubjectResultsHandler.ContentType)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Export([FromQuery] int periodKey, [FromQuery] int? subjectId, CancellationToken ct)
    {
        var file = await export.HandleAsync(periodKey, subjectId, ct).ConfigureAwait(false);

        // ⚠ A stream, not bytes: the workbook lies in a temporary file, and FileResult closes it itself.
        return File(file.Content, file.ContentType, file.FileName);
    }
}
