using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Periods;
using Ecr.Application.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Projects: list, create, clone, current period, calendar.</summary>
[ApiController]
[Route("api/v1/projects")]
[Authorize]
public sealed class ProjectsController(
    ListProjectsHandler list,
    CreateProjectHandler create,
    BuildPeriodCalendarHandler buildCalendar,
    GetPeriodCalendarHandler getCalendar,
    SetCurrentPeriodHandler setCurrentPeriod,
    CurrentPeriodSettingHandlers currentPeriodSetting,
    CloneProjectHandler cloneProject,
    ActivateProjectHandler activate,
    ArchiveProjectHandler archive,
    DeleteProjectHandler delete,
    PurgeProjectHandler purge,
    ListPeriodPoliciesHandler policies,
    CreatePeriodPolicyHandler createPolicy,
    UpdatePeriodPolicyHandler updatePolicy,
    ChangeProjectTimeZoneHandler changeTimeZone,
    RunCalculationHandler recalculate,
    Ecr.Application.Workflow.GetApprovalRouteHandler getRoute,
    Ecr.Application.Workflow.ReplaceApprovalRouteHandler replaceRoute,
    Ecr.Application.Documents.GetDocumentTemplateHandler documentTemplate,
    Ecr.Application.Projects.GetProjectTemplateTimelineHandler templateTimeline,
    ListProjectTemplatesHandler listTemplates,
    AttachProjectTemplateHandler attachTemplate,
    DetachProjectTemplateHandler detachTemplate,
    ChangeDocumentAccessModeHandler changeAccessMode) : ControllerBase
{
    /// <summary>
    /// B74 P3 (D-576): шаблони проєкту — основний і приєднані, з чинною версією кожного. Право <c>Document.View</c> у
    /// проєкті; невидимий проєкт — <c>404</c>, як неіснуючий (S17).
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/templates")]
    [ProducesResponseType<IReadOnlyList<ProjectTemplateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ProjectTemplateDto>>> Templates(int id, CancellationToken ct)
        => Ok(await listTemplates.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// B74 P3 (D-576): приєднує шаблон до проєкту з обраною версією. Право <c>Project.Manage</c> у проєкті й грант
    /// <c>Manage</c>.
    /// </summary>
    /// <remarks>
    /// <c>409 ECR-PRD-0409</c>: <c>templateAlreadyAttached</c>, <c>projectArchivedTemplates</c>; <c>409 ECR-TMPL-0409</c> —
    /// архівований шаблон; <c>422 ECR-TMPL-0422 yearlyProjectNeedsYearLayout</c> — річний проєкт і версія «копія на
    /// місяць».
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="request">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:int}/templates")]
    [ProducesResponseType<ProjectTemplateDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> AttachTemplate(
        int id, [FromBody] AttachProjectTemplateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var attached = await attachTemplate.HandleAsync(id, request.TemplateVersionId, ct).ConfigureAwait(false);
        return Created($"/api/v1/projects/{id}/templates/{attached.TemplateId}", attached);
    }

    /// <summary>
    /// B74 P3 (D-576): від'єднує шаблон від проєкту. Право — як приєднання.
    /// </summary>
    /// <remarks>
    /// <c>404 ECR-TMPL-0404 templateNotInProject</c>; <c>409 ECR-PRD-0409</c>: <c>templateHasDocuments</c> (кількість у
    /// <c>documentCount</c>), <c>primaryTemplate</c>, <c>templateHasRoute</c>, <c>projectArchivedTemplates</c>.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="templateId">Template.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{id:int}/templates/{templateId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DetachTemplate(int id, int templateId, CancellationToken ct)
    {
        await detachTemplate.HandleAsync(id, templateId, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Часова шкала версій шаблону проєкту (RPT-STABLE Part B): з якого періоду яка версія діє. Право
    /// <c>Document.View</c> і видимий проєкт.
    /// </summary>
    /// <remarks>
    /// Порожній <c>items</c> — проєкт на одній (чинній) версії всі періоди. <c>currentVersionId</c> — версія для НОВИХ
    /// періодів. Невидимий проєкт — той самий <c>404</c>, що й неіснуючий.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/template-versions")]
    [ProducesResponseType<Ecr.Application.Projects.ProjectTemplateTimelineDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Ecr.Application.Projects.ProjectTemplateTimelineDto>> TemplateVersions(
        int id, CancellationToken ct)
        => Ok(await templateTimeline.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Перелік проєктів. Право <c>Document.View</c>.</summary>
    [HttpGet]
    // ⛔ The response type is declared explicitly — otherwise the client describes it with a handwritten
    // interface and gets a field name wrong (`A7-16`, `A7-32`).
    [ProducesResponseType<PagedResult<Ecr.Application.Projects.ProjectSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct)
        // Visibility by AccessProfile is in the handler: a list of projects the user
        // has no access to is already reconnaissance of the enterprise structure.
        => Ok(await list.HandleAsync(new CursorRequest(limit == 0 ? 50 : limit, cursor), ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Політики періодів для форми створення проєкту. Право <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього переліку форма не має з чого вибирати політику, надсилає
    /// запит без неї — і сервер відхиляє його з <c>ECR-PRD-0422</c>. Так
    /// створення проєкту, тобто ПЕРШИЙ крок роботи із системою, не працювало
    /// з інтерфейсу взагалі (<c>A7-56</c>).
    /// </remarks>
    [HttpGet("period-policies")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Projects.PeriodPolicyDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<Ecr.Application.Projects.PeriodPolicyDto>>> PeriodPolicies(
        CancellationToken ct)
        => Ok(await policies.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Створює політику періодів. Право <c>Project.Manage</c> (T6/#37).
    /// </summary>
    /// <remarks>
    /// ⛔ До цього годі було завести політику інакше, ніж сідингом або рукою
    /// DBA: річний пільговий строк проєкту (<c>Project.YearGraceOffsetDays</c>)
    /// стояв літералом <c>45</c> незалежно від того, яку політику обрали.
    /// </remarks>
    [HttpPost("period-policies")]
    [ProducesResponseType<Ecr.Application.Projects.PeriodPolicyDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CreatePeriodPolicy(
        [FromBody] CreatePeriodPolicyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await createPolicy
            .HandleAsync(
                request.Code, request.OpenOffsetDays, request.GraceOffsetDays,
                request.HardCloseOffsetDays, request.YearGraceOffsetDays, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/projects/period-policies/{created.Id}", created);
    }

    /// <summary>
    /// Змінює offsets наявної політики періодів. Право <c>Project.Manage</c>
    /// (T6/#37).
    /// </summary>
    /// <remarks>
    /// ⚠ Проєкти, які вже посилаються на цю політику, підхоплюють нові offsets
    /// на наступному ідемпотентному <c>GET …/periods</c> — межі наявних
    /// періодів перераховуються там щоразу (ФВ-1.5).
    /// </remarks>
    [HttpPut("period-policies/{id:int}")]
    [ProducesResponseType<Ecr.Application.Projects.PeriodPolicyDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UpdatePeriodPolicy(
        int id, [FromBody] UpdatePeriodPolicyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var updated = await updatePolicy
            .HandleAsync(
                id, request.OpenOffsetDays, request.GraceOffsetDays,
                request.HardCloseOffsetDays, request.YearGraceOffsetDays, ct)
            .ConfigureAwait(false);

        return Ok(updated);
    }

    /// <summary>
    /// Версія шаблону проєкту й аркуші для нового документа. Право
    /// <c>Document.Create</c> і грант <c>Write</c> на проєкт (V-12).
    /// </summary>
    /// <remarks>
    /// ⚠ Не потребує <c>Template.View</c>: це не перегляд шаблону, а рівно те,
    /// без чого не створити документ, — версію визначає проєкт.
    /// </remarks>
    [HttpGet("{id:int}/document-template")]
    [ProducesResponseType<Ecr.Application.Documents.DocumentTemplateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Ecr.Application.Documents.DocumentTemplateDto>> DocumentTemplate(
        int id, [FromQuery] int? templateId, CancellationToken ct)
        // ✎ B74 P3 (D-576): `templateId` — the project template for the wizard's "Template" step; without it, the primary template.
        => await documentTemplate.HandleAsync(id, templateId, ct).ConfigureAwait(false);

    /// <summary>
    /// Маршрут погодження проєкту. Право <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Відповідь є завжди: «маршруту немає» — стан налаштування, а не
    /// помилка, і `404` змусив би клієнт розрізняти його від «проєкту немає»
    /// за тим самим кодом.
    /// </remarks>
    [HttpGet("{id:int}/approval-route")]
    [ProducesResponseType<Ecr.Application.Workflow.ApprovalRouteDto>(StatusCodes.Status200OK)]
    // ⚠ S17: 404 only means "the project does not exist or is invisible" (`ECR-PRJ-0404`);
    // "no route" stays 200 with an empty set.
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Ecr.Application.Workflow.ApprovalRouteDto>> ApprovalRoute(
        int id, CancellationToken ct)
        => await getRoute.HandleAsync(id, ct).ConfigureAwait(false);

    /// <summary>
    /// Замінює маршрут погодження проєкту. Право <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Заміна НАБОРОМ кроків, а не поштучна правка: маршрут — це
    /// послідовність, і «змінити третій крок» означає змінити те, після чого
    /// він іде.
    ///
    /// ⚠ Порожній набір ПРИБИРАЄ маршрут, і затвердження повертається до
    /// одноетапного. Без цього маршрут, заведений помилково, лишався б назавжди.
    /// </remarks>
    [HttpPut("{id:int}/approval-route")]
    [ProducesResponseType<Contracts.AffectedStepsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceApprovalRoute(
        int id, [FromBody] ReplaceApprovalRouteRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var steps = await replaceRoute.HandleAsync(id, request.RoleIds, ct).ConfigureAwait(false);

        return Ok(new Contracts.AffectedStepsResponse(steps));
    }

    /// <summary>Створює проєкт. Право <c>Project.Manage</c>.</summary>
    /// <remarks>
    /// <c>TimeZoneId</c> задається тут і **не змінюється** після відкриття
    /// першого періоду (<c>ECR-PRD-0409</c>): межі періодів рахуються в поясі
    /// майданчика, і зміна поясу заднім числом зсунула б уже подану звітність.
    ///
    /// ⛔ Тільки ідентифікатор IANA (<c>Asia/Atyrau</c>). Windows-ідентифікатор
    /// (<c>Central Asia Standard Time</c>) і зсув (<c>+05:00</c>) — це
    /// <c>ECR-CFG-4221</c>: зсув міняється переходом на літній час, а
    /// Windows-ідентифікатор на зворотному шляху втрачає державу
    /// (<c>Asia/Aqtau</c> повертається як <c>Asia/Tashkent</c>).
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<Contracts.ProjectIdResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateProjectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.DocumentAccessMode is { } accessMode && !Enum.IsDefined(accessMode))
        {
            throw InvalidAccessMode();
        }

        var kind = Enum.TryParse<Ecr.Domain.Enums.PeriodKind>(request.PeriodKind, out var parsed)
            ? parsed
            : Ecr.Domain.Enums.PeriodKind.Monthly;

        var projectId = await create
            .HandleAsync(
                request.Code, request.NameL10n, request.TimeZoneId, kind,
                // ⛔ The default year is supplied by the HANDLER: time in the system
                // is taken only through IClock (an architectural rule), otherwise
                // a test on "now" would depend on the machine clock.
                request.Year,
                // ✎ B74 P3 (D-576): the primary template is `templateVersionId`, otherwise the first of `templateVersionIds`.
                request.TemplateVersionId ?? (request.TemplateVersionIds is { Count: > 0 } ids ? ids[0] : 0),
                request.PeriodPolicyId ?? 0,
                ct,
                request.CustomPeriodCount,
                request.TemplateVersionIds,
                request.DocumentAccessMode,
                excludeFromSources: request.ExcludeFromSources)
            .ConfigureAwait(false);

        return Created($"/api/v1/projects/{projectId}", new Contracts.ProjectIdResponse(projectId));
    }

    /// <summary>
    /// Активує проєкт. Право <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього маршруту проєкт лишається чернеткою назавжди, періоди не
    /// відкриваються і система не приймає жодного значення (`A7-25`).
    /// </remarks>
    [HttpPost("{id:int}/activate")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Activate(int id, CancellationToken ct)
    {
        await activate.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Позначає проєкт заархівованим. Право <c>Project.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Це позначка, а не перенесення даних: фізично в <c>arc.*</c> їх
    /// переносить окрема задача, і робить це свідомим кроком людини.
    /// Дозволено лише коли всі періоди закриті (`D-123`).
    /// </remarks>
    [HttpPost("{id:int}/archive")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Archive(int id, CancellationToken ct)
    {
        await archive.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Видаляє проєкт. Право <c>Project.Manage</c> і грант <c>Manage</c> на проєкт (UAT 08.11).
    /// </summary>
    /// <remarks>
    /// Лише ЧЕРНЕТКА без документів і без історії (прогони розрахунків, зрізи, архівації); видалення пишеться в
    /// журнал змін. Інакше — <c>409 ECR-PRD-0409</c> з ключем умови: <c>deleteNotDraft</c> (стан і кількість
    /// документів у подробицях), <c>deleteHasDocuments</c>, <c>deleteHasHistory</c>. Невидимий проєкт — <c>404</c>.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await delete.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// ✎ 25.11: попередній перегляд видалення проєкту З ДАНИМИ — документи з ключами, кількості комірок, результатів,
    /// проблем, погоджень, місяці; заархівовані періоди (B69) і документи інших проєктів, що читають цей (B80), — тоді
    /// <c>blocker</c> називає причину. Право <c>Project.DeleteWithData</c> (глобальне, лише SystemAdministrator).
    /// </summary>
    /// <param name="id">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/deletion-preview")]
    [ProducesResponseType<ProjectPurgePreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProjectPurgePreviewDto>> DeletionPreview(int id, CancellationToken ct)
        => Ok(await purge.PreviewAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ 25.11: видаляє проєкт будь-якого стану з УСІМА даними — незворотно. Право <c>Project.DeleteWithData</c>.
    /// </summary>
    /// <remarks>
    /// Тіло — набраний код проєкту (точний збіг) і обов'язкова причина (<c>422 ECR-PRD-0422</c>: <c>purgeCodeMismatch</c>,
    /// <c>purgeReasonRequired</c>). Відмова <c>409 ECR-PRD-0409</c>: <c>purgeArchived</c> (архів незмінний, B69),
    /// <c>purgeHasDependants</c> (документи інших проєктів читають цей, B80). Одна транзакція; подія журналу безпеки
    /// <c>ProjectDeletedWithData</c> з причиною й підсумком.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="request">Code and reason.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{id:int}/purge")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Purge(int id, [FromBody] PurgeProjectRequest request, CancellationToken ct)
    {
        await purge.HandleAsync(id, request, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Клонує проєкт разом із налаштуваннями. Право <c>Project.Manage</c>.</summary>
    [HttpPost("{id:int}/clone")]
    [ProducesResponseType<Contracts.ProjectIdResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Clone(
        int id, [FromBody] CloneProjectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var projectId = await cloneProject.HandleAsync(id, request.Code, ct).ConfigureAwait(false);
        return Created($"/api/v1/projects/{projectId}", new Contracts.ProjectIdResponse(projectId));
    }

    /// <summary>
    /// Встановлює поточний період проєкту. Право <c>Period.Configure</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>CurrentPeriod</c> — підказка UI, а **не** правило доступу
    /// (<c>D-77</c>): на рішення про право запису він не впливає взагалі.
    /// <c>null</c> у <c>PinnedPeriodId</c> повертає режим <c>Auto</c>.
    /// <para>✎ 2026-11-07 (Period clarity, п. c): ЗАСТАРІЛО — налаштування переїхало в налаштування проєкту
    /// (<c>…/settings/current-period</c>); маршрут лишається для старого клієнта.</para>
    /// </remarks>
    [Obsolete("Use PUT /api/v1/projects/{id}/settings/current-period (Period clarity, 2026-11-07).")]
    [HttpPut("{id:int}/current-period")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetCurrentPeriod(
        int id, [FromBody] SetCurrentPeriodRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setCurrentPeriod
            .HandleAsync(id, request.PinnedPeriodId, request.Reason, ct)
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Налаштування «поточний період» проєкту: режим <c>Auto</c> (за датою) або <c>Pinned</c>. Право <c>Document.View</c>.
    /// </summary>
    /// <remarks>✎ 2026-11-07 (Period clarity, п. c). Поточний період — підказка UI, не правило доступу (<c>D-77</c>).</remarks>
    [HttpGet("{id:int}/settings/current-period")]
    [ProducesResponseType<CurrentPeriodSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCurrentPeriodSetting(int id, CancellationToken ct)
        => Ok(await currentPeriodSetting.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Змінює режим поточного періоду: <c>Pinned</c> (період + причина) або <c>Auto</c>. Право <c>Period.Configure</c>
    /// і Manage на проєкт.
    /// </summary>
    [HttpPut("{id:int}/settings/current-period")]
    [ProducesResponseType<CurrentPeriodSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetCurrentPeriodSetting(
        int id, [FromBody] CurrentPeriodSettingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await currentPeriodSetting
            .SetAsync(id, request.Mode, request.PinnedPeriodId, request.Reason, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// «Повернути автоматичний»: знімає закріплення, поточний період одразу — за датою. Право <c>Period.Configure</c>
    /// і Manage на проєкт.
    /// </summary>
    [HttpDelete("{id:int}/settings/current-period/pin")]
    [ProducesResponseType<CurrentPeriodSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResetCurrentPeriodToAutomatic(int id, CancellationToken ct)
        => Ok(await currentPeriodSetting
            .SetAsync(id, Domain.Enums.CurrentPeriodMode.Auto, null, null, ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Змінює пояс майданчика проєкту. Право <c>Project.Manage</c> (T6/#52).
    /// </summary>
    /// <remarks>
    /// ⚠ Allowed only while no project period has left the
    /// <c>Scheduled</c> state (FR-1.1a, <c>ECR-PRD-0409</c>) — the same rule as
    /// on creation (<c>ECR-CFG-4221</c> for an unknown IANA identifier).
    /// Checked by the entity (<see cref="Ecr.Domain.Entities.Documents.Project.ChangeTimeZone"/>),
    /// not by this endpoint.
    /// </remarks>
    [HttpPut("{id:int}/timezone")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ChangeTimeZone(
        int id, [FromBody] ChangeProjectTimeZoneRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await changeTimeZone.HandleAsync(id, request.TimeZoneId, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// ✎ P-1129-ACCESS: перемикає режим доступу до документів проєкту. Права <c>Project.Manage</c> (і грант Manage) та
    /// <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// <c>OwnerScoped</c>: ролі діють лише у власних документах, чужі — за передачами чи <c>Document.ViewAll</c>; погоджує
    /// власник або носій <c>Document.ApproveAny</c>. Увімкнення відмовляє <c>409 ECR-PRJ-4091 accessModeBusy</c> з причинами
    /// (<c>items</c>), поки є подані аркуші, надіслані власникові передачі чи передачі від не-власника. Діє з наступного запиту.
    /// </remarks>
    /// <param name="id">Project.</param>
    /// <param name="request">Mode.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("{id:int}/document-access-mode")]
    [ProducesResponseType<Ecr.Application.Projects.ProjectDocumentAccessModeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ChangeDocumentAccessMode(
        int id, [FromBody] ChangeDocumentAccessModeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⛔ JSON lets a number outside the list through: an unknown mode is 422, not "it will somehow be saved".
        if (request.Mode is not { } mode || !Enum.IsDefined(mode))
        {
            throw InvalidAccessMode();
        }

        return Ok(await changeAccessMode.HandleAsync(id, mode, ct).ConfigureAwait(false));
    }

    private static Ecr.Application.Errors.BusinessRuleException InvalidAccessMode()
        => new(
            Ecr.Domain.Errors.ErrorCodes.RequestInvalid, "Невідомий режим доступу до документів.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.documentAccessModeInvalid" });

    /// <summary>
    /// Перерахунок УСЬОГО проєкту. Право <c>Calculation.Recalculate</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Q-151/Q-162 (аудит фази 1). <c>RunCalculationHandler</c> існував,
    /// був протестований і не мав звідки його викликати: жоден контролер
    /// на нього не посилався. Задача, яку він ставить у чергу
    /// (<c>IRecalculationJob</c>), тепер справді перераховує всі документи
    /// проєкту, коли <c>periodKey</c> — <c>null</c> (повний рік) чи період
    /// охоплює кілька документів (Q-162: раніше `DocumentId = 0` мовчки
    /// повертав нуль перерахованих прив'язок).
    /// <para>
    /// Довга операція — у фон, як і перерахунок документа: повертає
    /// <c>jobId</c>, а не результат.
    /// </para>
    /// </remarks>
    [HttpPost("{id:int}/recalculate")]
    [ProducesResponseType<Contracts.ProjectRecalculationAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<Contracts.ProjectRecalculationAcceptedResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Recalculate(
        int id, [FromBody] ProjectRecalculationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ✎ 07.11 (D-468): approvals for recalculating a closed period are gone — a closed month is first
        // reopened (Reopen), then an ordinary recalculation; a closed period in the request is 422 periodClosed.
        var outcome = await recalculate
            .RequestAsync(id, request.PeriodKey, ct)
            .ConfigureAwait(false);

        // ⚠ 202 convention (ApiConventionTests): 202 carries a jobId; 200 only means "nothing to calculate", no job.
        var jobId = outcome.JobId;
        var body = new Contracts.ProjectRecalculationAcceptedResponse(
            jobId, id, request.PeriodKey, outcome.Skipped, outcome.SkippedTruncated, outcome.NothingToRecalculate);

        // ✎ UAT-recalc-ux: "nothing to calculate" is 200 without a job, with a list of skipped items.
        return outcome.NothingToRecalculate ? Ok(body) : Accepted(body);
    }

    /// <summary>Project period calendar. Right <c>Document.View</c>.</summary>
    /// <param name="id">Project.</param>
    /// <param name="withSheetCounts">
    /// Додати до кожного періоду кількість не поданих аркушів (<c>notSubmittedSheets</c>, UI-33); без прапорця поле
    /// <c>null</c>. Читачу, що має інструменти приховування аркушів, віддається <c>null</c> і з прапорцем.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:int}/periods")]
    [ProducesResponseType<Ecr.Application.Periods.Dto.PeriodCalendarDto>(StatusCodes.Status200OK)]
    // ⚠ S17: an invisible project is 404, like a nonexistent one.
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Periods(int id, [FromQuery] bool withSheetCounts, CancellationToken ct)
    {
        // The calendar is completed before reading: the project may have been created before
        // the states job ran, and an empty list of periods
        // would look like "the project is broken". The call is idempotent — it creates
        // nothing again.
        // ⛔ A1-01: completion is only for someone who can write to the project (Write+ grant), and never in simulation; for
        // the rest (including a role narrowed by sheets or periods, D-214) GET only reads and does not fail at this step.
        await buildCalendar.HandleAsync(id, ct).ConfigureAwait(false);

        // ⚠ Boundaries are returned in the site time zone, not UTC (D-68).
        return Ok(await getCalendar.HandleAsync(id, ct, withSheetCounts).ConfigureAwait(false));
    }
}

/// <summary>✎ P-1129-ACCESS: request for the document access mode.</summary>
/// <param name="Mode"><c>Legacy</c> or <c>OwnerScoped</c>.</param>
public sealed record ChangeDocumentAccessModeRequest(Ecr.Domain.Enums.DocumentAccessMode? Mode);

/// <summary>Request to create a project.</summary>
/// <param name="Code">Project code.</param>
/// <param name="NameL10n">Name in the catalog languages.</param>
/// <param name="TimeZoneId">
/// Пояс майданчика — ідентифікатор IANA (`Asia/Atyrau`). Обов'язковий; після
/// відкриття періоду не змінюється. Windows-ідентифікатор або зсув —
/// `ECR-CFG-4221`.
/// </param>
/// <param name="PeriodKind">Periodicity.</param>
/// <param name="Year">Reporting year; the current one by default.</param>
/// <param name="TemplateVersionId">Template version used to fill documents.</param>
/// <param name="PeriodPolicyId">Period offset policy.</param>
/// <param name="CustomPeriodCount">
/// Кількість періодів для <c>PeriodKind = "Custom"</c> (T6/#36); для решти
/// періодичностей ігнорується. Має ділити рік нарівно (1..12), інакше
/// <c>ECR-PRD-4224</c>.
/// </param>
/// <param name="TemplateVersionIds">
/// ✎ B74 P3 (D-576): версії кількох шаблонів проєкту «рік · об'єкт»; перша (або <c>TemplateVersionId</c>) — основний
/// шаблон, решта приєднуються тим самим комітом. Кожен шаблон — один раз (<c>422 ECR-TMPL-0422 duplicateTemplate</c>).
/// </param>
/// <param name="DocumentAccessMode">
/// ✎ AC-35: режим доступу до документів; типово режим власника. Явний <c>Legacy</c> потребує <c>Security.ManageRoles</c>.
/// </param>
/// <param name="ExcludeFromSources">
/// ✎ no-hardcode-templates PR6: документи проєкту не є джерелом даних для інших шаблонів (проєкт золотих тестів).
/// </param>
/// <remarks>
/// ⚠ The last four fields were added beyond the <c>05h</c> form: without a template version
/// the project has no structure, without a policy — no period boundaries, without a year the calendar
/// has nothing to build on, and without a count <c>Custom</c> stayed declared in the
/// domain and unreachable through the API (T6/#36). The positional prefix of the contract is not
/// changed (<c>D1-01</c>).
/// </remarks>
public sealed record CreateProjectRequest(
    string Code,
    IReadOnlyDictionary<string, string> NameL10n,
    string TimeZoneId,
    string PeriodKind,
    int? Year = null,
    int? TemplateVersionId = null,
    int? PeriodPolicyId = null,
    int? CustomPeriodCount = null,
    IReadOnlyList<int>? TemplateVersionIds = null,
    Ecr.Domain.Enums.DocumentAccessMode? DocumentAccessMode = null,
    bool ExcludeFromSources = false);

/// <summary>B74 P3 (D-576): приєднання шаблону до проєкту.</summary>
/// <param name="TemplateVersionId">Версія шаблону — з нею шаблон стає в проєкт (за нею заводяться нові документи).</param>
public sealed record AttachProjectTemplateRequest(int TemplateVersionId);

/// <summary>Запит на заміну маршруту погодження.</summary>
/// <param name="RoleIds">
/// Ролі кроків у порядку проходження; порожній набір прибирає маршрут і
/// повертає одноетапне затвердження.
/// </param>
public sealed record ReplaceApprovalRouteRequest(IReadOnlyList<int> RoleIds);

/// <summary>Запит на клонування проєкту.</summary>
/// <param name="Code">Код нового проєкту.</param>
public sealed record CloneProjectRequest(string Code);

/// <summary>Request to change the current period.</summary>
/// <param name="PinnedPeriodId">Pinned period; <c>null</c> means the <c>Auto</c> mode.</param>
/// <param name="Reason">Reason for pinning; goes to the audit.</param>
public sealed record SetCurrentPeriodRequest(int? PinnedPeriodId, string? Reason);

/// <summary>Request to change the "current period" setting (✎ 2026-11-07 Period clarity).</summary>
/// <param name="Mode">`Auto` — by date; `Pinned` — pin.</param>
/// <param name="PinnedPeriodId">Period for `Pinned`; ignored for `Auto`.</param>
/// <param name="Reason">Reason for `Pinned` (mandatory, goes to the audit).</param>
public sealed record CurrentPeriodSettingRequest(
    Ecr.Domain.Enums.CurrentPeriodMode Mode, int? PinnedPeriodId = null, string? Reason = null);

/// <summary>Запит на перерахунок усього проєкту (Q-151).</summary>
/// <param name="PeriodKey">Період; <c>null</c> — повний рік, усі документи проєкту.</param>
/// <remarks>
/// ✎ 07.11 (D-468): the <c>approvalId</c> field is gone — approval of recalculating a closed period was removed
/// (there is one path — Reopen). An old client that still sends it gets the same response: the extra field is ignored.
/// </remarks>
public sealed record ProjectRecalculationRequest(int? PeriodKey);

/// <summary>Request to create a period policy (T6/#37).</summary>
/// <param name="Code">Policy code; must be unique.</param>
/// <param name="OpenOffsetDays">When the period opens relative to its start. May be negative.</param>
/// <param name="GraceOffsetDays">Grace period after the end of the period.</param>
/// <param name="HardCloseOffsetDays">When the period closes finally.</param>
/// <param name="YearGraceOffsetDays">Grace period after the end of the year.</param>
/// <remarks>
/// ✎ debt-1109 x2: like <see cref="UpdatePeriodPolicyRequest"/> — without <c>JsonRequired</c> a body with only <c>code</c>
/// created a policy with zero offsets (201). A missing field is 422 <c>err.ECR-REQ-0422.malformedRequest</c>.
/// </remarks>
public sealed record CreatePeriodPolicyRequest(
    [property: System.Text.Json.Serialization.JsonRequired] string Code,
    [property: System.Text.Json.Serialization.JsonRequired] int OpenOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int GraceOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int HardCloseOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int YearGraceOffsetDays);

/// <summary>Request to change the offsets of an existing period policy (T6/#37).</summary>
/// <param name="OpenOffsetDays">When the period opens relative to its start. May be negative.</param>
/// <param name="GraceOffsetDays">Grace period after the end of the period.</param>
/// <param name="HardCloseOffsetDays">When the period closes finally.</param>
/// <param name="YearGraceOffsetDays">Grace period after the end of the year.</param>
/// <remarks>
/// ⛔ UAT 08.11 (line f/g): without <c>JsonRequired</c> a body of <c>{}</c> or with some of the fields bound to
/// zeros, and PUT silently zeroed the policy offsets (200). Now a missing field is 422
/// <c>err.ECR-REQ-0422.malformedRequest</c> (<c>InvalidModelStateResponseFactory</c>, <c>Program.cs</c>).
/// </remarks>
public sealed record UpdatePeriodPolicyRequest(
    [property: System.Text.Json.Serialization.JsonRequired] int OpenOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int GraceOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int HardCloseOffsetDays,
    [property: System.Text.Json.Serialization.JsonRequired] int YearGraceOffsetDays);

/// <summary>Запит на зміну поясу майданчика проєкту (T6/#52).</summary>
/// <param name="TimeZoneId">Новий пояс — ідентифікатор IANA (<c>Asia/Atyrau</c>).</param>
public sealed record ChangeProjectTimeZoneRequest(string TimeZoneId);
