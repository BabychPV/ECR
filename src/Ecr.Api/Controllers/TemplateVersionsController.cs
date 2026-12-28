using System.Text.Json;
using Ecr.Application.Localization;
using Ecr.Application.Templates;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Ecr.Api.Controllers;

/// <summary>Операції над версією шаблону: клон, публікація, diff, структура.</summary>
[ApiController]
[Route("api/v1/template-versions/{id:int}")]
[Authorize]
public sealed class TemplateVersionsController(
    CloneTemplateVersionHandler clone,
    PublishTemplateVersionHandler publish,
    GetTemplateConnectionsHandler connections,
    GetTableResultsHandler tableResults,
    SetColumnResultHandler setColumnResult,
    DiffTemplateVersionsHandler diff,
    PatchPresentationHandler patchPresentation,
    ReplaceHeaderGroupsHandler replaceHeaderGroups,
    GetTemplateStructureHandler structure,
    GetAccessMatrixHandler accessMatrix,
    ListTableRelationsHandler listRelations,
    SaveTableRelationHandler saveRelation,
    DeleteTableRelationHandler deleteRelation,
    SaveSheetDefHandler saveSheet,
    DeleteSheetDefHandler deleteSheet,
    SaveTableDefHandler saveTable,
    DeleteTableDefHandler deleteTable,
    SaveTableRowExclusionHandler saveRowExclusion,
    SaveColumnDefHandler saveColumn,
    SaveColumnDefsBatchHandler saveColumns,
    GetColumnDefHandler getColumn,
    DeleteColumnDefHandler deleteColumn,
    GetHeaderFieldDefsHandler headerFields,
    SaveHeaderFieldDefHandler saveHeaderField,
    SaveStyleDefHandler saveStyle,
    ListStyleDefsHandler listStyles,
    SaveRowDefHandler saveRow,
    DeleteRowDefHandler deleteRow,
    SaveFormulaDefHandler saveFormula,
    DeleteFormulaDefHandler deleteFormula,
    SaveValidationRuleHandler saveValidationRule,
    ListValidationRulesHandler listValidationRules,
    DeleteValidationRuleHandler deleteValidationRule,
    CreatePeriodAccessRuleHandler createPeriodAccessRule,
    SavePeriodAccessRuleHandler savePeriodAccessRule,
    DeletePeriodAccessRuleHandler deletePeriodAccessRule,
    DiscardTemplateVersionHandler discard,
    SetTemplateLayoutHandler setLayout,
    SetTemplateWorkflowModeHandler setWorkflowMode,
    MonthInputAliasesHandler monthInputAliases,
    Ecr.Api.Auth.CurrentUser currentUser) : ControllerBase
{
    /// <summary>
    /// ✎ LAND-YEAR L0b: псевдоніми місячних входів методологій версії (<c>cfg.MonthInputAlias</c>). Право
    /// <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("month-input-aliases")]
    [ProducesResponseType<MonthInputAliasesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MonthInputAliasesDto>> GetMonthInputAliases(int id, CancellationToken ct)
        => Ok(await monthInputAliases.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ LAND-YEAR L0b (ADR-B74 Q3): замінює ВЕСЬ набір псевдонімів місячних входів методологій чернетки. Право
    /// <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="request">Повний новий набір (порожній — прибрати всі).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Опублікована/застаріла версія — <c>409 ECR-TMPL-0409</c>. Набір перевіряється правилами публікації: ціль — жива
    /// місячна колонка тієї самої таблиці з тим самим місяцем, ім'я не збігається з кодом колонки, версія
    /// <c>YearWithMonthColumns</c>, таблиця <c>MonthsInColumns</c>; невідома адреса чи дублікат — теж. Будь-яка хиба —
    /// <c>422 ECR-TMPL-0422</c> (<c>monthInputAliasInvalid</c>), нічого не записано.
    /// </remarks>
    [HttpPut("month-input-aliases")]
    [ProducesResponseType<MonthInputAliasesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MonthInputAliasesDto>> ReplaceMonthInputAliases(
        int id, [FromBody] ReplaceMonthInputAliasesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await monthInputAliases.ReplaceAsync(id, request.Items ?? [], ct).ConfigureAwait(false));
    }

    /// <summary>
    /// D-474: задає розкладку чернетки — копія документа на місяць або рік із місяцями в колонках.
    /// Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="request">Нова розкладка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Опублікована версія відхиляє правку (<c>ECR-TMPL-0409</c>); версія з документами —
    /// <c>ECR-SCHM-0409</c>: розкладка визначає, якому періоду належить комірка.
    /// </remarks>
    [HttpPut("layout")]
    [ProducesResponseType<TemplateLayoutDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TemplateLayoutDto>> SetLayout(
        int id, [FromBody] SetTemplateLayoutRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await setLayout.HandleAsync(id, request.Layout, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ B75: задає режим погодження чернетки — з поданням і затвердженням (<c>SubmitApprove</c>) або без них
    /// (<c>None</c>: значення одразу доступні звітності, подання/затвердження/відкликання — <c>422 workflowDisabled</c>).
    /// Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="request">Новий режим.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Опублікована версія відхиляє правку (<c>ECR-TMPL-0409</c>); версія з документами — <c>ECR-SCHM-0409</c>;
    /// <c>None</c> для версії з власним маршрутом погодження — <c>ECR-TMPL-0422</c> (<c>workflowModeHasRoute</c>).
    /// </remarks>
    [HttpPut("workflow-mode")]
    [ProducesResponseType<TemplateWorkflowModeDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TemplateWorkflowModeDto>> SetWorkflowMode(
        int id, [FromBody] SetTemplateWorkflowModeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await setWorkflowMode.HandleAsync(id, request.WorkflowMode, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Відкидає незавершену чернетку разом з її структурою. Право <c>Template.Publish</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Лише <c>Draft</c>, на яку ніщо поза її конфігурацією не посилається (проєкт, документ,
    /// маршрут погодження, мапінг, вхід методики, клон від неї) — інакше <c>409 ECR-TMPL-0409</c> з
    /// переліком використань. Опубліковану версію не видаляють, а виводять з обігу (<c>deprecate</c>).
    /// Аркуші, таблиці, колонки, рядки, формули, правила, стилі, поля шапки й ресурсні гранти
    /// видаляються однією транзакцією разом із записом у журнал безпеки.
    /// </remarks>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Discard(int id, CancellationToken ct)
    {
        await discard.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Клонує версію. Право <c>Template.Edit</c>.</summary>
    [HttpPost("clone")]
    [ProducesResponseType<Contracts.VersionIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Clone(
        int id, [FromBody] CloneVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var versionId = await clone
            .CloneAsync(id, request.NewVersion, UserId, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/template-versions/{versionId}", new Contracts.VersionIdResponse(versionId));
    }

    /// <summary>
    /// Публікує версію. Право <c>Template.Publish</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="request">Причина публікації.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Після публікації структура незмінна: тригер БД відхиляє структурний
    /// <c>UPDATE</c>, презентаційний пропускає. Цикл у графі формул — помилка
    /// **публікації** (<c>ECR-TMPL-4221</c>), а не рантайму (ФВ-9.4).
    ///
    /// ⛔ Причина обов'язкова — той самий патерн, що й <c>PublishMethodologyRequest.ChangeReason</c>
    /// (`ФВ-14.7`, `MethodologiesController`) і сусідній <see cref="DeprecateVersionRequest"/>
    /// нижче: до цього поле не існувало взагалі, і журнал публікацій ніс
    /// літерал <c>"Publish"</c> — рядок, що ВИГЛЯДАЄ як причина, але нею не є,
    /// і однаковий для кожної публікації без винятку. За рік «Publish» у
    /// журналі не відповідає на питання «чому саме цю версію ввели в обіг».
    /// </remarks>
    [HttpPost("publish")]
    [ProducesResponseType<TemplateConnectionsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TemplateConnectionsDto>> Publish(
        int id, [FromBody] PublishVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // A cycle in the formula graph, unresolved references, incompatible units and
        // an empty reason are PUBLICATION errors, and the handler throws them.
        // The controller only passes through.
        return await publish.PublishAsync(id, UserId, request.Reason, ct).ConfigureAwait(false);
    }

    /// <summary>What the publication would connect to the methodologies. Permission <c>Template.Publish</c>.</summary>
    /// <remarks>Changes nothing. The publication answers with the same list, about what it has done.</remarks>
    /// <param name="id">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("publish-connections")]
    [ProducesResponseType<TemplateConnectionsDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<TemplateConnectionsDto>> PublishConnections(int id, CancellationToken ct)
        => await connections.HandleAsync(id, ct).ConfigureAwait(false);

    /// <summary>
    /// Виводить версію з обігу. Право <c>Template.Publish</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Відкат (<c>ФВ-7.8</c>) — це переведення в <c>Deprecated</c>, а НЕ
    /// видалення: на версію посилаються проєкти, подані форми, зрізи й
    /// аудит. Стан існував від Етапу 1 і був недосяжний — перевести
    /// версію в нього не міг ніхто, тобто відкат був неможливий у
    /// принципі, а єдиним «відкатом» лишалося видалення.
    /// </remarks>
    /// <param name="id">Версія.</param>
    /// <param name="request">Причина відкату.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("deprecate")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Deprecate(
        int id, [FromBody] DeprecateVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await publish.DeprecateAsync(id, UserId, request.Reason, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Diff двох версій. Право <c>Template.View</c>.</summary>
    /// <remarks>Зіставлення за ідентичністю (<c>Code</c>, <c>RowKey</c>), не за позицією.</remarks>
    [HttpGet("diff/{otherId:int}")]
    [ProducesResponseType<TemplateDiffDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<TemplateDiffDto>> Diff(int id, int otherId, CancellationToken ct)
        => await diff.HandleAsync(id, otherId, ct).ConfigureAwait(false);

    /// <summary>
    /// Патч презентаційного шару опублікованої версії. Право <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// Єдина зміна, дозволена після публікації. Інкрементує
    /// <c>PresentationRevision</c> одним statement із <c>OUTPUT</c> (R-B7) —
    /// саме тому ключ кешу <c>v{id}:r{rev}</c> не потребує інвалідації.
    /// </remarks>
    [HttpPatch("presentation")]
    // ⛔ The response type is declared EXPLICITLY, and the body is a named record, not an
    // anonymous object. Otherwise the OpenAPI schema is left with an empty 200,
    // there is nothing to generate a client type from, and the client describes the response
    // with a handwritten interface — with an error in a field name that nobody
    // will notice (`A7-16`, `A7-32`).
    [ProducesResponseType<PresentationRevisionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    // `expectedPresentationRevision` — the bulk edit "Edit selected…" (PERMITES §3): the revision the client saw;
    // a different one — 409 `ECR-TMPL-0409` `presentationRevisionConflict`, nothing changed. Without the parameter — as before.
    public async Task<IActionResult> PatchPresentation(
        int id, [FromBody] JsonElement patch, [FromQuery] int? expectedPresentationRevision, CancellationToken ct)
    {
        var revision = await patchPresentation
            .PatchAsync(id, patch.GetRawText(), UserId, expectedPresentationRevision, ct)
            .ConfigureAwait(false);

        // A new revision is a new cache key v{id}:r{rev}. The client must
        // receive it, otherwise it will keep asking for the structure by the old key.
        return Ok(new PresentationRevisionResponse(revision));
    }

    /// <summary>
    /// Замінює ВСЕ дерево груп заголовків колонок таблиці (до 3 рівнів). Право <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// Презентаційна операція: працює й на опублікованій версії, піднімає <c>PresentationRevision</c>.
    /// Групи зіставляються за кодом; прибрані групи звільняють колонки. Колонки групи мають бути суміжними за
    /// <c>Ordinal</c> (<c>ECR-TMPL-4229</c>). Призначення колонки групі — звичайне поле <c>ColumnDef.HeaderGroupId</c>
    /// у <c>PATCH …/presentation</c>.
    /// </remarks>
    [HttpPut("tables/{tableId:int}/header-groups")]
    [ProducesResponseType<ReplaceHeaderGroupsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ReplaceHeaderGroupsResponse>> ReplaceHeaderGroups(
        int id, int tableId, [FromBody] ReplaceHeaderGroupsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = await replaceHeaderGroups
            .HandleAsync(id, tableId, request.Groups, UserId, ct)
            .ConfigureAwait(false);

        return Ok(new ReplaceHeaderGroupsResponse(result.PresentationRevision, result.Groups));
    }

    /// <summary>Структура версії для клієнта. Право <c>Template.View</c>.</summary>
    /// <remarks>
    /// Кешується за ключем <c>v{id}:r{rev}</c> (ФВ-2.5, <c>D-16</c>) — але
    /// лише для ОПУБЛІКОВАНОЇ версії; віддається з <c>ETag</c>.
    /// </remarks>
    [HttpGet("structure")]
    [ProducesResponseType<TemplateStructureDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    public async Task<ActionResult<TemplateStructureDto>> Structure(int id, CancellationToken ct)
    {
        var dto = await structure.HandleAsync(id, ct).ConfigureAwait(false);

        // ⛔ `D-16` says "a published version is structurally immutable" — and that is exactly
        // why caching by `PresentationRevision` is safe: it is raised
        // on EVERY change a published version can undergo at all. But
        // `W5` added structural edits of a DRAFT (`PUT …/sheets`,
        // `…/tables`, `…/columns`…) — they do NOT raise `PresentationRevision`
        // (this is not a presentational edit), so the draft's `ETag` stays
        // "valid" for the client although the structure behind it is already different. Found
        // by a live run (`W5.9`): a sheet just added via `PUT` disappeared
        // from the very next `GET` — a 304 returned the old body out of trust in the ETag,
        // which the structural write did not change. The cache is valid only where the `D-16`
        // invariant is still true — on a published version.
        if (!dto.IsEditable)
        {
            // The symbols of the units are in the language of the reader, as in the unit catalogue.
            var etag = $"\"v{dto.TemplateVersionId}:r{dto.PresentationRevision}:{currentUser.Language}\"";
            Response.Headers[HeaderNames.ETag] = etag;

            if (UiStringResolver.IsNotModified(Request.Headers[HeaderNames.IfNoneMatch], etag))
            {
                return StatusCode(StatusCodes.Status304NotModified);
            }
        }

        return dto;
    }

    /// <summary>
    /// Матриця доступу <c>період × аркуш</c> для конструктора. Право <c>Template.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Будується тим самим обчислювачем, що й доступ у документі
    /// (<c>ФВ-2.18</c>): друга реалізація «для перегляду» показувала б не те,
    /// що система робить насправді, і перегляд перестав би ловити помилку в
    /// правилах — тобто робив би рівно протилежне тому, заради чого існує.
    /// </remarks>
    [HttpGet("access-matrix")]
    [ProducesResponseType<AccessMatrixDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<AccessMatrixDto>> AccessMatrix(int id, CancellationToken ct)
        => await accessMatrix.HandleAsync(id, ct).ConfigureAwait(false);

    /// <summary>
    /// Зв'язки між таблицями версії. Право <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Порожній перелік — законна відповідь: механізм опційний
    /// (<c>ФВ-2.12</c>), і шаблон без жодного зв'язку працює так само.
    ///
    /// ⛔ Саме тому відповідь — конверт із <c>isEditable</c>, а не голий масив:
    /// на порожньому переліку масив нічого не каже про стан версії, і клієнт
    /// показав би кнопку «новий зв'язок» на опублікованій версії, де сервер
    /// однаково відмовить.
    /// </remarks>
    [HttpGet("relations")]
    [ProducesResponseType<TableRelationsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TableRelationsDto>> Relations(
        int id, CancellationToken ct)
        => Ok(await listRelations.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Записує зв'язок між таблицями чернетки. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="code">Код зв'язку.</param>
    /// <param name="request">Налаштування зв'язку.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Це і є <c>ФВ-2.13</c>: зв'язки налаштовуються у вебі, а не в конфігах
    /// чи коді. Тому маршрут існує окремо від патча презентації — той свідомо
    /// відхиляє все структурне, а зв'язок структурний.
    ///
    /// ⚠ <c>PUT</c> за кодом: створення й зміна — та сама дія, бо адресу задає
    /// викликач (<c>D2-147</c>). Стан версії перевіряє домен, а не ця дія:
    /// опублікована відхиляє правку сама (<c>ECR-TMPL-0409</c>, <c>ФВ-7.1</c>).
    /// </remarks>
    [HttpPut("relations/{code}")]
    [ProducesResponseType<TableRelationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TableRelationDto>> SaveRelation(
        int id, string code, [FromBody] SaveTableRelationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveRelation
            .HandleAsync(
                id,
                code,
                new SaveTableRelationCommand(
                    request.SourceTableDefId,
                    request.TargetTableDefId,
                    request.RelationKind,
                    request.MatchJson,
                    request.MapJson,
                    request.OnSourceChange,
                    request.IsActive),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Прибирає зв'язок із чернетки. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="code">Код зв'язку.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("relations/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRelation(int id, string code, CancellationToken ct)
    {
        await deleteRelation.HandleAsync(id, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Записує аркуш чернетки. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="code">Код аркуша.</param>
    /// <param name="request">Налаштування аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Перший вертикальний зріз авторства структури шаблону через API
    /// (`ФВ-2.1`..`ФВ-2.5`): до цього аркуш, таблицю, колонку чи рядок
    /// створював лише офлайновий генератор тестових даних.
    ///
    /// ⚠ <c>PUT</c> за кодом — та сама форма, що й <c>relations/{code}</c>
    /// вище: створення й зміна є однією дією, бо адресу задає викликач
    /// (<c>D2-147</c>). Стан версії перевіряє домен: опублікована відхиляє
    /// правку сама (<c>ECR-TMPL-0409</c>, <c>ФВ-7.1</c>).
    /// </remarks>
    [HttpPut("sheets/{code}")]
    [ProducesResponseType<SheetDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SheetDto>> SaveSheet(
        int id, string code, [FromBody] SaveSheetDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveSheet
            .HandleAsync(
                id,
                code,
                new SaveSheetDefCommand(
                    request.NameL10n, request.Ordinal, request.SheetGroup,
                    request.IsMandatory, request.IsVisible, request.IsCopyable),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Прибирає аркуш із чернетки (м'яко, <c>ФВ-7.6</c>). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="code">Код аркуша.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("sheets/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteSheet(int id, string code, CancellationToken ct)
    {
        await deleteSheet.HandleAsync(id, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Записує таблицю на аркуші чернетки. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="sheetCode">Код аркуша, якому належить таблиця.</param>
    /// <param name="code">Код таблиці.</param>
    /// <param name="request">Налаштування таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Другий вертикальний зріз авторства структури шаблону через API
    /// (<c>W5.1</c>), той самий патерн, що й <c>sheets/{code}</c> вище
    /// (<c>W5.0</c>).
    ///
    /// ⚠ Таблиця адресується ДВОМА кодами — <c>{sheetCode}/tables/{code}</c>,
    /// а не голим кодом версії, як аркуш: код таблиці унікальний лише в межах
    /// свого аркуша (<see cref="Ecr.Domain.Entities.Configuration.SheetDef.AddTable"/>),
    /// тож без коду аркуша в адресі дві таблиці з однаковим кодом на різних
    /// аркушах були б нерозрізнимі маршрутом. Батько — аркуш — адресується
    /// саме своїм кодом, а не ідентифікатором, з тієї самої причини, що й сам
    /// аркуш у `sheets/{code}`: адресу задає викликач (<c>D2-147</c>), а
    /// ідентифікатор аркуша до першого читання структури клієнту невідомий.
    ///
    /// ⚠ <c>PUT</c> за кодом: створення й зміна — одна ідемпотентна дія. Стан
    /// версії перевіряє домен: опублікована відхиляє правку сама
    /// (<c>ECR-TMPL-0409</c>, <c>ФВ-7.1</c>).
    /// </remarks>
    [HttpPut("sheets/{sheetCode}/tables/{code}")]
    [ProducesResponseType<TableDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TableDto>> SaveTable(
        int id, string sheetCode, string code, [FromBody] SaveTableDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveTable
            .HandleAsync(
                id,
                sheetCode,
                code,
                new SaveTableDefCommand(
                    request.NameL10n, request.Ordinal, request.LayoutKind, request.RowMode,
                    request.MaxDynamicRows, request.ZeroInputMonthGivesZeroResults),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ R3 row-active-condition F2 (AC-1): правило таблиці «Rows excluded when» у ЧЕРНЕТЦІ версії шаблону — колонка статусу,
    /// значення, при яких рядок рахується, «порожньо = не рахується», «статус обов'язковий». Право <c>Template.Edit</c>.
    /// Опублікована версія — 409 <c>ECR-TMPL-0409</c> (зміна — новою версією, AC-4).
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="sheetCode">Код аркуша.</param>
    /// <param name="code">Код таблиці.</param>
    /// <param name="request">Правило; <c>statusColumnCode = null</c> — прибрати.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPut("sheets/{sheetCode}/tables/{code}/row-exclusion")]
    [ProducesResponseType<TableRowExclusionStateDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<TableRowExclusionStateDto>> SaveTableRowExclusion(
        int id, string sheetCode, string code, [FromBody] SaveTableRowExclusionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var saved = await saveRowExclusion
            .HandleAsync(
                id, sheetCode, code,
                new SaveTableRowExclusionCommand(
                    request.StatusColumnCode, request.CountedEntryIds, request.EmptyIsExcluded, request.StatusRequired),
                ct)
            .ConfigureAwait(false);
        return Ok(new TableRowExclusionStateDto(saved));
    }

    /// <summary>
    /// Записує формулу колонки чи рядка чернетки (<c>W5.3</c>). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить ціль.</param>
    /// <param name="scope"><c>column</c> чи <c>row</c> — обмежено маршрутом нижче.</param>
    /// <param name="target"><c>ColumnDefId</c> числом при <c>column</c>; <c>RowKey</c> текстом при <c>row</c>.</param>
    /// <param name="request">Вираз і діалект.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Адреса — <c>(tableDefId, scope, target)</c>, а не код: <c>FormulaDef</c>
    /// не має власної ідентичності окремо від колонки чи рядка, який обчислює
    /// (див. <c>FormulaDefHandlers.cs</c>).
    ///
    /// ⛔ <c>target</c> означає РІЗНЕ залежно від <c>scope</c>, і це навмисно:
    /// при <c>column</c> це вже присвоєний сервером числовий
    /// <c>ColumnDefId</c> (той самий, що й <c>TemplateColumnDto.Id</c>), а при
    /// <c>row</c> — <c>RowKey</c> ТЕКСТОМ. <c>RowDef.Id</c> не годиться за
    /// адресу: структура версії (<c>TemplateRowDto</c>) взагалі не показує
    /// клієнту числового ідентифікатора рядка, лише <c>RowKey</c> — адресація
    /// через <c>Id</c> зробила б цю гілку викликаною лише з Swagger. Оскільки
    /// <c>RowKey</c> унікальний лише В МЕЖАХ ТАБЛИЦІ (бізнес-ключ, не
    /// сурогатний), таблицю названо в адресі явно — той самий сегмент
    /// <c>tableDefId</c>, що й для колонки, заради однієї форми адреси на обидві
    /// області.
    ///
    /// ⚠ <c>PUT</c> — та сама форма, що й <c>sheets/{code}</c>: створення й
    /// зміна є однією дією, бо адресу задає викликач, а не сервер (<c>D2-147</c>).
    /// </remarks>
    [HttpPut("tables/{tableDefId:int}/formulas/{scope:regex(^(column|row)$)}/{target}")]
    [ProducesResponseType<FormulaDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<FormulaDto>> SaveFormula(
        int id, int tableDefId, string scope, string target,
        [FromBody] SaveFormulaDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveFormula
            .HandleAsync(
                id,
                tableDefId,
                ParseFormulaScope(scope),
                target,
                new SaveFormulaDefCommand(request.Dialect, request.Expression),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Записує формулу ОДНІЄЇ комірки таблиці версії-чернетки (область
    /// <c>Cell</c>, D1). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить комірка.</param>
    /// <param name="rowKey"><c>RowKey</c> рядка комірки (текстом).</param>
    /// <param name="columnDefId">Числовий <c>ColumnDefId</c> колонки комірки.</param>
    /// <param name="request">Вираз і діалект.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Окремий маршрут, а не ще одне значення <c>{scope}</c>: адреса комірки —
    /// ПАРА (рядок, колонка), і єдиний сегмент <c>{target}</c> її не вміщає без
    /// склеювання, яке довелося б розбирати назад. Колонка комірки мусить бути
    /// обчислюваною (<c>ECR-TMPL-4227</c>, як і для <c>column</c>); перетин із
    /// колонковою чи рядковою формулою тієї ж комірки відхиляє ПУБЛІКАЦІЯ (V-03).
    /// </remarks>
    [HttpPut("tables/{tableDefId:int}/formulas/cell/{rowKey}/{columnDefId:int}")]
    [ProducesResponseType<FormulaDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<FormulaDto>> SaveCellFormula(
        int id, int tableDefId, string rowKey, int columnDefId,
        [FromBody] SaveFormulaDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveFormula
            .HandleAsync(
                id,
                tableDefId,
                Ecr.Domain.Enums.FormulaScope.Cell,
                rowKey,
                new SaveFormulaDefCommand(request.Dialect, request.Expression),
                ct,
                columnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Повний склад однієї колонки — те, що приймає й повертає <c>PUT</c> нижче.
    /// Право <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Версія шаблону.</param>
    /// <param name="tableId">Таблиця, якій належить колонка.</param>
    /// <param name="code">Код колонки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ X-02: форма правки колонки відкривається з цієї відповіді, а не з
    /// бідного опису колонки в <c>GET …/structure</c>. Інакше <c>PUT</c> (заміна
    /// цілком) стирав точність, одиницю, довідник, значення за замовчуванням і
    /// стиль колонки при кожному повторному збереженні.
    /// </remarks>
    [HttpGet("tables/{tableId:int}/columns/{code}")]
    [ProducesResponseType<ColumnDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ColumnDefDto>> GetColumn(
        int id, int tableId, string code, CancellationToken ct)
        => Ok(await getColumn.HandleAsync(id, tableId, code, ct).ConfigureAwait(false));

    /// <summary>
    /// Записує колонку таблиці чернетки. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableId">Таблиця, якій належить колонка.</param>
    /// <param name="code">Код колонки.</param>
    /// <param name="request">Налаштування колонки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Другий вертикальний зріз авторства структури шаблону через API
    /// (`W5.2`, за зразком <c>sheets/{code}</c> вище, `W5.0`).
    ///
    /// ⚠ Таблиця адресується числовим <c>tableId</c>, а не парою кодів
    /// аркуша й таблиці — та сама форма, що й <c>SaveTableRelationRequest</c>
    /// вище (<c>SourceTableDefId</c>/<c>TargetTableDefId</c>): клієнт уже має
    /// <c>TableDto.Id</c> з попереднього <c>GET …/structure</c>.
    /// </remarks>
    [HttpPut("tables/{tableId:int}/columns/{code}")]
    [ProducesResponseType<ColumnDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ColumnDefDto>> SaveColumn(
        int id, int tableId, string code, [FromBody] SaveColumnDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveColumn
            .HandleAsync(
                id,
                tableId,
                code,
                new SaveColumnDefCommand(
                    request.HeaderL10n, request.Ordinal, request.DataType,
                    request.IsRequired, request.IsReadOnly, request.IsHidden,
                    request.Precision, request.Scale,
                    request.DefaultValue, request.DisplayFormat, request.StyleId,
                    request.LookupRegistryDefId, request.LookupFilter, request.UnitId, request.WidthPx,
                    request.IsMonthColumn, request.MonthNumber, request.ShowTotal),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Results of methodologies that the month columns of a table show, and the ones that can be chosen. Permission <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Template version.</param>
    /// <param name="tableId">Table.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("tables/{tableId:int}/results")]
    [ProducesResponseType<TableResultsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TableResultsDto>> TableResults(int id, int tableId, CancellationToken ct)
        => await tableResults.HandleAsync(id, tableId, ct).ConfigureAwait(false);

    /// <summary>Chooses which result a month column of a draft shows. Permission <c>Template.Edit</c>.</summary>
    /// <remarks>
    /// A name no methodology has yet is accepted: the column stays empty until a methodology with such a result is published. An empty name
    /// removes the choice, then the code of the column decides.
    /// </remarks>
    /// <param name="id">Draft.</param>
    /// <param name="tableId">Table.</param>
    /// <param name="code">Column.</param>
    /// <param name="request">The choice.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut("tables/{tableId:int}/columns/{code}/result")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetColumnResult(
        int id, int tableId, string code, [FromBody] SetColumnResultRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var (result, wholeGroup) = request;
        await setColumnResult.HandleAsync(id, tableId, code, result, wholeGroup, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Записує пачку колонок таблиці чернетки одним запитом і однією транзакцією. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableId">Таблиця, якій належать колонки.</param>
    /// <param name="request">Колонки пачки: код і налаштування, як у <c>PUT …/columns/{code}</c>; до 500.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ G13 (Land): по одній колонці 5000 колонок шаблону писалися годинами — кожен <c>PUT</c> читає всю
    /// структуру версії. Тут вона читається раз; перевірки ті самі, що в одиночному <c>PUT</c>, і йдуть ДО запису:
    /// пачка застосовується цілком або не змінює нічого. Створення чи зміна — за кодом, як в одиночному записі.
    /// Відповідь — колонки в порядку запиту.
    /// </remarks>
    [HttpPut("tables/{tableId:int}/columns")]
    [ProducesResponseType<IReadOnlyList<ColumnDefDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<IReadOnlyList<ColumnDefDto>>> SaveColumns(
        int id, int tableId, [FromBody] SaveColumnsBatchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var items = (request.Columns ?? [])
            .Select(c => new SaveColumnDefItem(
                c.Code,
                new SaveColumnDefCommand(
                    c.HeaderL10n, c.Ordinal, c.DataType,
                    c.IsRequired, c.IsReadOnly, c.IsHidden,
                    c.Precision, c.Scale,
                    c.DefaultValue, c.DisplayFormat, c.StyleId,
                    c.LookupRegistryDefId, c.LookupFilter, c.UnitId, c.WidthPx,
                    c.IsMonthColumn, c.MonthNumber, c.ShowTotal)))
            .ToList();

        return Ok(await saveColumns.HandleAsync(id, tableId, items, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Прибирає таблицю з аркуша чернетки (м'яко, <c>ФВ-7.6</c>). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="sheetCode">Код аркуша, якому належить таблиця.</param>
    /// <param name="code">Код таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("sheets/{sheetCode}/tables/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteTable(int id, string sheetCode, string code, CancellationToken ct)
    {
        await deleteTable.HandleAsync(id, sheetCode, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Прибирає колонку з чернетки (м'яко, <c>ФВ-7.6</c>). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableId">Таблиця, якій належить колонка.</param>
    /// <param name="code">Код колонки.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("tables/{tableId:int}/columns/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteColumn(int id, int tableId, string code, CancellationToken ct)
    {
        await deleteColumn.HandleAsync(id, tableId, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Поля шапки документа версії — рівень усього документа, не таблиці.
    /// Право <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Версія шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("header-fields")]
    [ProducesResponseType<IReadOnlyList<HeaderFieldDefDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<HeaderFieldDefDto>>> GetHeaderFields(int id, CancellationToken ct)
        => Ok(await headerFields.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Створює або змінює поле шапки документа версії-чернетки. Право
    /// <c>Template.Edit</c>. Той самий draft→publish шлях, що <c>PUT …/columns/{code}</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="code">Код поля.</param>
    /// <param name="request">Налаштування поля.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPut("header-fields/{code}")]
    [ProducesResponseType<HeaderFieldDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<HeaderFieldDefDto>> SaveHeaderField(
        int id, string code, [FromBody] SaveHeaderFieldDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveHeaderField
            .HandleAsync(
                id,
                code,
                new SaveHeaderFieldDefCommand(
                    request.LabelL10n, request.Ordinal, request.DataType,
                    request.IsRequired, request.LookupRegistryDefId, request.SystemRole),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Перелік стилів версії — для вибору наявного стилю під час
    /// конструювання шаблону. Право <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Директива registry-lookup / cell-style, Частина B (PR B1).
    /// </remarks>
    [HttpGet("styles")]
    [ProducesResponseType<IReadOnlyList<StyleDefDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<StyleDefDto>>> ListStyles(int id, CancellationToken ct)
        => Ok(await listStyles.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Записує стиль версії-чернетки (заводить чи змінює за кодом). Право
    /// <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="code">Код стилю.</param>
    /// <param name="request">Оформлення.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Директива registry-lookup / cell-style, Частина B (PR B1): CRUD
    /// стилю, якого раніше не було жодного — модель і споживач
    /// (`StyleMapper.cs`) уже існували.
    /// </remarks>
    [HttpPut("styles/{code}")]
    [ProducesResponseType<StyleDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<StyleDefDto>> SaveStyle(
        int id, string code, [FromBody] SaveStyleDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveStyle
            .HandleAsync(
                id,
                code,
                new SaveStyleDefCommand(
                    request.FontName, request.FontSize, request.IsBold, request.IsItalic,
                    request.ForegroundArgb, request.BackgroundArgb, request.BorderJson,
                    request.HorizontalAlign, request.VerticalAlign, request.WrapText, request.NumberFormat),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Записує рядок фіксованої таблиці чернетки. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableId">Таблиця, якій належить рядок.</param>
    /// <param name="code">Ключ рядка.</param>
    /// <param name="request">Налаштування рядка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Третій вертикальний зріз авторства структури шаблону через API
    /// (`W5.2`). Рядок і колонка — сиблінги під тією самою таблицею, тому
    /// адресуються однаково: <c>tables/{tableId}</c>, а не кодом таблиці.
    /// </remarks>
    [HttpPut("tables/{tableId:int}/rows/{code}")]
    [ProducesResponseType<RowDefDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RowDefDto>> SaveRow(
        int id, int tableId, string code, [FromBody] SaveRowDefRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveRow
            .HandleAsync(
                id,
                tableId,
                code,
                new SaveRowDefCommand(
                    request.LabelL10n, request.Ordinal, request.RowKind,
                    request.ParentRowKey, request.IsReadOnly, request.StyleId, request.CellDefaults,
                    request.ExportName, request.ExportAliases, request.CalculationRole, request.CalculationTarget,
                    request.MonthNumber, request.UnitId),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Прибирає рядок із чернетки (м'яко, <c>ФВ-7.6</c>). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableId">Таблиця, якій належить рядок.</param>
    /// <param name="code">Ключ рядка.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("tables/{tableId:int}/rows/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRow(int id, int tableId, string code, CancellationToken ct)
    {
        await deleteRow.HandleAsync(id, tableId, code, ct).ConfigureAwait(false);

        return NoContent();
    }
    /// <summary>
    /// Прибирає формулу з чернетки (м'яко, <c>ФВ-7.6</c>). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить ціль.</param>
    /// <param name="scope"><c>column</c> чи <c>row</c>.</param>
    /// <param name="target"><c>ColumnDefId</c> числом при <c>column</c>; <c>RowKey</c> текстом при <c>row</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("tables/{tableDefId:int}/formulas/{scope:regex(^(column|row)$)}/{target}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteFormula(
        int id, int tableDefId, string scope, string target, CancellationToken ct)
    {
        await deleteFormula
            .HandleAsync(id, tableDefId, ParseFormulaScope(scope), target, ct)
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Прибирає формулу комірки з чернетки (м'яко, <c>ФВ-7.6</c>). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableDefId">Таблиця, якій належить комірка.</param>
    /// <param name="rowKey"><c>RowKey</c> рядка комірки.</param>
    /// <param name="columnDefId">Числовий <c>ColumnDefId</c> колонки комірки.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("tables/{tableDefId:int}/formulas/cell/{rowKey}/{columnDefId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteCellFormula(
        int id, int tableDefId, string rowKey, int columnDefId, CancellationToken ct)
    {
        await deleteFormula
            .HandleAsync(
                id, tableDefId, Ecr.Domain.Enums.FormulaScope.Cell, rowKey, ct,
                columnDefId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Parses a route segment into a formula scope.</summary>
    /// <remarks>
    /// ⚠ A safeguard in case the route constraint (<c>regex</c>) is ever
    /// loosened: without it an unknown value would fall through the switch silently.
    /// </remarks>
    private static Ecr.Domain.Enums.FormulaScope ParseFormulaScope(string scope) => scope switch
    {
        "column" => Ecr.Domain.Enums.FormulaScope.Column,
        "row" => Ecr.Domain.Enums.FormulaScope.Row,
        _ => throw new Application.Errors.BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Невідома область формули «{scope}»: очікується column або row.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0422.formulaScopeInvalid",
                ["scope"] = scope,
            }),
    };

    /// <summary>
    /// Правила валідації таблиці. Право <c>Template.View</c>.
    /// </summary>
    /// <param name="id">Версія шаблону.</param>
    /// <param name="tableId">Таблиця.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ X-15: без цього переліку діалог видаляв правило введеним з пам'яті
    /// кодом, якого екран ніде не показував.
    /// </remarks>
    [HttpGet("tables/{tableId:int}/validation-rules")]
    [ProducesResponseType<IReadOnlyList<ValidationRuleDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ValidationRuleDto>>> ListValidationRules(
        int id, int tableId, CancellationToken ct)
        => Ok(await listValidationRules.HandleAsync(id, tableId, ct).ConfigureAwait(false));

    /// <summary>
    /// Записує правило валідації таблиці чернетки. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableId">Таблиця, якій належить правило.</param>
    /// <param name="code">Код правила; унікальний у межах таблиці.</param>
    /// <param name="request">Налаштування правила.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Вкладено в ТАБЛИЦЮ (<c>tables/{tableId}</c>), а не в аркуш чи версію:
    /// сама сутність адресується таблицею
    /// (<c>UQ_ValidationRule</c> на <c>(TableDefId, Code)</c>), і той самий код
    /// у різних таблицях версії — різні правила. <c>PUT</c> за кодом — та сама
    /// форма, що й <c>sheets/{code}</c> вище (<c>D2-147</c>).
    /// </remarks>
    [HttpPut("tables/{tableId:int}/validation-rules/{code}")]
    [ProducesResponseType<ValidationRuleDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ValidationRuleDto>> SaveValidationRule(
        int id, int tableId, string code, [FromBody] SaveValidationRuleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveValidationRule
            .HandleAsync(
                id,
                tableId,
                code,
                new SaveValidationRuleCommand(
                    request.Severity, request.Scope, request.Expression, request.MessageL10n,
                    request.ColumnDefId, request.IsActive),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Прибирає правило валідації з таблиці чернетки (фізично). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="tableId">Таблиця, якій належить правило.</param>
    /// <param name="code">Код правила.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("tables/{tableId:int}/validation-rules/{code}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteValidationRule(int id, int tableId, string code, CancellationToken ct)
    {
        await deleteValidationRule.HandleAsync(id, tableId, code, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Заводить нове правило доступу до періоду чернетки. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="request">Вид і налаштування правила.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ <c>POST</c>, а НЕ <c>PUT</c> за кодом, на відміну від
    /// <c>sheets/{code}</c> і <c>validation-rules/{code}</c> вище:
    /// <c>PeriodAccessRuleDef</c> не має поля <c>Code</c> і жодного
    /// унікального індексу (лише <c>CK_PAR_Target</c>/<c>CK_PAR_Range</c>/
    /// <c>CK_PAR_Kind</c>) — єдина адреса, яку сутність має, це <c>Id</c>,
    /// призначений базою вже ПІСЛЯ створення. Детальніше —
    /// <c>PeriodAccessRuleHandlers.cs</c>.
    /// </remarks>
    [HttpPost("period-access-rules")]
    [ProducesResponseType<PeriodAccessRuleDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PeriodAccessRuleDto>> CreatePeriodAccessRule(
        int id, [FromBody] SavePeriodAccessRuleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await createPeriodAccessRule
            .HandleAsync(
                id,
                new CreatePeriodAccessRuleCommand(
                    request.RuleKind, request.OnOutOfWindow, request.SheetDefId, request.TableDefId,
                    request.RoleId, request.RowKind, request.FromSequence, request.ToSequence,
                    request.SourceColumnDefId, request.RelativeOffset, request.ConditionExpr),
                ct)
            .ConfigureAwait(false);

        return Created(
            $"/api/v1/template-versions/{id}/period-access-rules/{created.Id}", created);
    }

    /// <summary>
    /// Змінює наявне правило доступу до періоду. Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="ruleId">Правило.</param>
    /// <param name="request">Нові прив'язка й поведінка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ <c>PUT</c> за <c>id</c>, а не за кодом: <c>id</c> — єдина адреса, яку
    /// правило має ПІСЛЯ створення. Вид правила (<see cref="Ecr.Domain.Enums.PeriodAccessRuleKind"/>)
    /// і його специфічний параметр тут не редагуються — див.
    /// <c>PeriodAccessRuleHandlers.cs</c>.
    /// </remarks>
    [HttpPut("period-access-rules/{ruleId:int}")]
    [ProducesResponseType<PeriodAccessRuleDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PeriodAccessRuleDto>> SavePeriodAccessRule(
        int id, int ruleId, [FromBody] UpdatePeriodAccessRuleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await savePeriodAccessRule
            .HandleAsync(
                id,
                ruleId,
                new UpdatePeriodAccessRuleCommand(
                    request.OnOutOfWindow, request.SheetDefId, request.TableDefId, request.RoleId,
                    request.RowKind),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Прибирає правило доступу до періоду (фізично). Право <c>Template.Edit</c>.
    /// </summary>
    /// <param name="id">Версія-чернетка.</param>
    /// <param name="ruleId">Правило.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("period-access-rules/{ruleId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeletePeriodAccessRule(int id, int ruleId, CancellationToken ct)
    {
        await deletePeriodAccessRule.HandleAsync(id, ruleId, ct).ConfigureAwait(false);

        return NoContent();
    }


    /// <summary>Поточний користувач; анонім сюди не доходить через [Authorize].</summary>
    private int UserId => currentUser.UserId
        ?? throw new Application.Errors.AccessDeniedException(
            ErrorCodes.Unauthorized, "The session contains no user.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });
}

/// <summary>Запит на публікацію версії.</summary>
/// <param name="Reason">
/// Причина; потрапляє в журнал публікацій. Обов'язкова і непорожня —
/// той самий патерн, що й <c>PublishMethodologyRequest.ChangeReason</c>
/// (ФВ-14.7): «чому цю версію ввели в обіг» — питання, на яке через рік
/// має бути відповідь, а не літерал <c>"Publish"</c>, однаковий для кожної
/// публікації.
/// </param>
public sealed record PublishVersionRequest(string Reason);

/// <summary>Запит на виведення версії з обігу.</summary>
/// <param name="Reason">
/// Причина; потрапляє в журнал публікацій. Обов'язкова: «чому цю версію
/// більше не використовують» — питання, на яке через рік має бути
/// відповідь.
/// </param>
public sealed record DeprecateVersionRequest(string Reason);

/// <summary>Запит на клонування версії.</summary>
/// <param name="NewVersion">Номер нової версії.</param>
public sealed record CloneVersionRequest(string NewVersion);

/// <summary>✎ R3 F2 (AC-1): тіло <c>PUT …/tables/{code}/row-exclusion</c>.</summary>
/// <param name="StatusColumnCode">Код колонки статусу (Lookup); <c>null</c> — прибрати правило.</param>
/// <param name="CountedEntryIds">Записи довідника колонки, при яких рядок рахується.</param>
/// <param name="EmptyIsExcluded">Порожній статус — рядок не рахується (за замовчуванням так).</param>
/// <param name="StatusRequired">Статус обов'язковий у рядку з даними (блокує подання).</param>
public sealed record SaveTableRowExclusionRequest(
    string? StatusColumnCode, IReadOnlyList<long>? CountedEntryIds, bool EmptyIsExcluded = true, bool StatusRequired = false);

/// <summary>✎ R3 F2: відповідь — збережене правило таблиці.</summary>
/// <param name="RowExclusion">Правило; <c>null</c> — правила немає.</param>
public sealed record TableRowExclusionStateDto(TableRowExclusionDto? RowExclusion);

/// <summary>Налаштування зв'язку між таблицями (<c>ФВ-2.12</c>).</summary>
/// <param name="SourceTableDefId">Таблиця-джерело; має належати цій версії.</param>
/// <param name="TargetTableDefId">Таблиця-приймач; має належати цій версії.</param>
/// <param name="RelationKind">Вид зв'язку.</param>
/// <param name="MatchJson">Як зіставляються рядки джерела і приймача.</param>
/// <param name="MapJson">Які колонки на які; <c>null</c> — перенесення немає.</param>
/// <param name="OnSourceChange">Реакція на зміну джерела: 0 Recalc, 1 Warn, 2 Block.</param>
/// <param name="IsActive">Чи діє зв'язок.</param>
public sealed record SaveTableRelationRequest(
    int SourceTableDefId,
    int TargetTableDefId,
    Ecr.Domain.Enums.TableRelationKind RelationKind,
    string MatchJson,
    string? MapJson,
    byte OnSourceChange,
    bool IsActive);

/// <summary>Нова ревізія презентаційного шару.</summary>
/// <param name="PresentationRevision">Ревізія; входить у ключ кешу метаданих (D-16).</param>
public sealed record PresentationRevisionResponse(int PresentationRevision);

/// <summary>Запит заміни дерева груп заголовків колонок таблиці.</summary>
/// <param name="Groups">Усе дерево (плоский список); порожній список прибирає всі групи.</param>
public sealed record ReplaceHeaderGroupsRequest(IReadOnlyList<HeaderGroupInputDto> Groups);

/// <summary>Дерево груп після заміни й нова ревізія презентаційного шару.</summary>
/// <param name="PresentationRevision">Нова ревізія (ключ кешу метаданих).</param>
/// <param name="Groups">Групи таблиці: <c>id</c>, <c>code</c>, <c>parentId</c>, <c>ordinal</c>, <c>labelL10n</c>.</param>
public sealed record ReplaceHeaderGroupsResponse(int PresentationRevision, IReadOnlyList<TemplateHeaderGroupDto> Groups);

/// <summary>Налаштування аркуша чернетки (<c>ФВ-2.1</c>).</summary>
/// <param name="NameL10n">Назва аркуша мовами каталогу.</param>
/// <param name="Ordinal"><c>null</c> — новий аркуш стає останнім за порядком.</param>
/// <param name="SheetGroup">Група для правил складу документа; <c>null</c> — поза групами.</param>
/// <param name="IsMandatory">Чи обов'язковий аркуш для складу документа.</param>
/// <param name="IsVisible">Видимість аркуша.</param>
/// <param name="IsCopyable">
/// RS: аркуш можна копіювати в документі. <c>null</c> — не змінювати (новий аркуш — ні); так старий клієнт, що поля не знає,
/// не скидає позначку при збереженні. Зняття позначки наявних копій не видаляє.
/// </param>
public sealed record SaveSheetDefRequest(
    IReadOnlyDictionary<string, string> NameL10n,
    int? Ordinal,
    string? SheetGroup,
    bool IsMandatory,
    bool IsVisible,
    bool? IsCopyable = null);

/// <summary>Розкладка версії-чернетки (D-474).</summary>
/// <param name="Layout">Копія документа на місяць або рік із місяцями в колонках.</param>
public sealed record SetTemplateLayoutRequest(Ecr.Domain.Enums.TemplateLayout Layout);

/// <summary>Режим погодження версії-чернетки (B75).</summary>
/// <param name="WorkflowMode">З поданням і затвердженням або без них.</param>
public sealed record SetTemplateWorkflowModeRequest(Ecr.Domain.Enums.WorkflowMode WorkflowMode);

/// <summary>Налаштування таблиці на аркуші чернетки (<c>W5.1</c>).</summary>
/// <param name="NameL10n">Назва таблиці мовами каталогу.</param>
/// <param name="Ordinal"><c>null</c> — нова таблиця стає останньою на аркуші за порядком.</param>
/// <param name="LayoutKind">Розкладка: як періоди лягають на структуру.</param>
/// <param name="RowMode">Спосіб формування рядків.</param>
/// <param name="MaxDynamicRows">Стеля кількості рядків, якщо таблиця приймає додані користувачем; <c>null</c> — без стелі.</param>
/// <param name="ZeroInputMonthGivesZeroResults">
/// Read as a source, an all-zero input month gives zero calculated results; <c>null</c> - keep (a new table: off).
/// </param>
public sealed record SaveTableDefRequest(
    IReadOnlyDictionary<string, string> NameL10n,
    int? Ordinal,
    Ecr.Domain.Enums.TableLayoutKind LayoutKind,
    Ecr.Domain.Enums.TableRowMode RowMode,
    int? MaxDynamicRows,
    bool? ZeroInputMonthGivesZeroResults = null);

/// <summary>Налаштування колонки таблиці чернетки (<c>W5.2</c>).</summary>
/// <param name="HeaderL10n">Заголовок колонки мовами каталогу.</param>
/// <param name="Ordinal"><c>null</c> — нова колонка стає останньою за порядком.</param>
/// <param name="DataType">Тип даних; незмінний після створення.</param>
/// <param name="IsRequired">Обов'язковість заповнення.</param>
/// <param name="IsReadOnly">Заборона ручного вводу.</param>
/// <param name="IsHidden">Видимість колонки; презентаційне поле.</param>
/// <param name="Precision">Точність для <c>Decimal</c>.</param>
/// <param name="Scale">Масштаб для <c>Decimal</c>.</param>
/// <param name="DefaultValue">Значення за замовчуванням порожньої комірки.</param>
/// <param name="DisplayFormat">Формат відображення; презентаційне поле.</param>
/// <param name="StyleId">Стиль показу; презентаційне поле.</param>
/// <param name="LookupRegistryDefId">Довідник; лише для колонки типу <c>Lookup</c>.</param>
/// <param name="LookupFilter">Звуження списку довідника.</param>
/// <param name="UnitId">Одиниця значень колонки (ФВ-16.1); не для типу <c>Unit</c>.</param>
/// <param name="WidthPx">Типова ширина, px, 40..800 (D-234); <c>null</c> — типова за типом.</param>
/// <param name="IsMonthColumn">Колонка прив'язана до календарного місяця; вимагає <c>MonthNumber</c>; без обох полів місяць не змінюється.</param>
/// <param name="MonthNumber">Місяць 1..12; лише разом з <c>IsMonthColumn</c>.</param>
/// <param name="ShowTotal">Whether the page shows the total under the column; <c>null</c> - not sent, stays as it is.</param>
public sealed record SaveColumnDefRequest(
    IReadOnlyDictionary<string, string> HeaderL10n,
    int? Ordinal,
    Ecr.Domain.Enums.CellDataType DataType,
    bool IsRequired,
    bool IsReadOnly,
    bool IsHidden,
    byte? Precision,
    byte? Scale,
    string? DefaultValue,
    string? DisplayFormat,
    int? StyleId,
    int? LookupRegistryDefId,
    string? LookupFilter,
    int? UnitId,
    int? WidthPx = null,
    bool? IsMonthColumn = null,
    byte? MonthNumber = null,
    bool? ShowTotal = null);

/// <summary>Тіло пакетного запису колонок таблиці (<c>PUT …/tables/{tableId}/columns</c>, G13).</summary>
/// <param name="Columns">Колонки пачки; не більше 500; коди різні.</param>
public sealed record SaveColumnsBatchRequest(IReadOnlyList<SaveColumnBatchItem> Columns);

/// <summary>Which result a month column shows.</summary>
/// <param name="Result">Name of the result; empty - no choice.</param>
/// <param name="WholeGroup">The same for the other month columns of its header group, each in its own month.</param>
public sealed record SetColumnResultRequest(string? Result, bool WholeGroup = false);

/// <summary>Колонка пачки: код і ті самі налаштування, що в <see cref="SaveColumnDefRequest"/>.</summary>
/// <param name="Code">Код колонки.</param>
/// <param name="HeaderL10n">Заголовок колонки мовами каталогу.</param>
/// <param name="Ordinal"><c>null</c> — нова колонка стає останньою за порядком.</param>
/// <param name="DataType">Тип даних; незмінний після створення.</param>
/// <param name="IsRequired">Обов'язковість заповнення.</param>
/// <param name="IsReadOnly">Заборона ручного вводу.</param>
/// <param name="IsHidden">Видимість колонки; презентаційне поле.</param>
/// <param name="Precision">Точність для <c>Decimal</c>.</param>
/// <param name="Scale">Масштаб для <c>Decimal</c>.</param>
/// <param name="DefaultValue">Значення за замовчуванням порожньої комірки.</param>
/// <param name="DisplayFormat">Формат відображення; презентаційне поле.</param>
/// <param name="StyleId">Стиль показу; презентаційне поле.</param>
/// <param name="LookupRegistryDefId">Довідник; лише для колонки типу <c>Lookup</c>.</param>
/// <param name="LookupFilter">Звуження списку довідника.</param>
/// <param name="UnitId">Одиниця значень колонки (ФВ-16.1); не для типу <c>Unit</c>.</param>
/// <param name="WidthPx">Типова ширина, px, 40..800; <c>null</c> — типова за типом.</param>
/// <param name="IsMonthColumn">Колонка прив'язана до календарного місяця; вимагає <c>MonthNumber</c>.</param>
/// <param name="MonthNumber">Місяць 1..12; лише разом з <c>IsMonthColumn</c>.</param>
/// <param name="ShowTotal">Whether the page shows the total under the column; <c>null</c> - not sent, stays as it is.</param>
public sealed record SaveColumnBatchItem(
    string Code,
    IReadOnlyDictionary<string, string> HeaderL10n,
    int? Ordinal,
    Ecr.Domain.Enums.CellDataType DataType,
    bool IsRequired,
    bool IsReadOnly,
    bool IsHidden,
    byte? Precision,
    byte? Scale,
    string? DefaultValue,
    string? DisplayFormat,
    int? StyleId,
    int? LookupRegistryDefId,
    string? LookupFilter,
    int? UnitId,
    int? WidthPx = null,
    bool? IsMonthColumn = null,
    byte? MonthNumber = null,
    bool? ShowTotal = null);

/// <summary>Налаштування поля шапки документа версії-чернетки.</summary>
/// <param name="LabelL10n">Підпис поля мовами каталогу.</param>
/// <param name="Ordinal"><c>null</c> — нове поле стає останнім за порядком.</param>
/// <param name="DataType">Тип даних; незмінний після створення.</param>
/// <param name="IsRequired">Обов'язковість заповнення.</param>
/// <param name="LookupRegistryDefId">Довідник; лише для поля типу <c>Lookup</c>.</param>
/// <param name="SystemRole">Role of the field for the application (<c>document.facility</c>); empty string - remove, <c>null</c> - unchanged.</param>
public sealed record SaveHeaderFieldDefRequest(
    IReadOnlyDictionary<string, string> LabelL10n,
    int? Ordinal,
    Ecr.Domain.Enums.CellDataType DataType,
    bool IsRequired,
    int? LookupRegistryDefId,
    string? SystemRole = null);

/// <summary>Оформлення стилю чернетки (директива registry-lookup / cell-style, Частина B).</summary>
/// <param name="FontName"><c>null</c>/порожнє — шрифт теми за замовчуванням.</param>
/// <param name="FontSize"><c>null</c> — розмір теми за замовчуванням.</param>
/// <param name="IsBold">Жирний.</param>
/// <param name="IsItalic">Курсив.</param>
/// <param name="ForegroundArgb">Колір тексту, ARGB.</param>
/// <param name="BackgroundArgb">Колір заливки, ARGB.</param>
/// <param name="BorderJson">Межі за стороною, товщина 0..3 (`StyleMapper.ApplyBorders`).</param>
/// <param name="HorizontalAlign">0 Left, 1 Center, 2 Right, 3 Justify.</param>
/// <param name="VerticalAlign">0 Top, 1 Center, 2 Bottom.</param>
/// <param name="WrapText">Перенос тексту в комірці.</param>
/// <param name="NumberFormat">Формат числа Excel; <c>null</c> — формат теми.</param>
public sealed record SaveStyleDefRequest(
    string? FontName,
    decimal? FontSize,
    bool IsBold,
    bool IsItalic,
    int? ForegroundArgb,
    int? BackgroundArgb,
    string? BorderJson,
    byte? HorizontalAlign,
    byte? VerticalAlign,
    bool WrapText,
    string? NumberFormat);

/// <summary>Налаштування рядка фіксованої таблиці чернетки (<c>W5.2</c>).</summary>
/// <param name="LabelL10n">Підпис рядка мовами каталогу.</param>
/// <param name="Ordinal"><c>null</c> — новий рядок стає останнім за порядком.</param>
/// <param name="RowKind">Роль рядка; незмінна після створення.</param>
/// <param name="ParentRowKey">Ключ батьківського рядка в тій самій таблиці; <c>null</c> — корінь.</param>
/// <param name="IsReadOnly">Заборона ручного вводу.</param>
/// <param name="StyleId">Стиль рядка (<c>cfg.StyleDef</c> цієї версії); <c>null</c> — без стилю.</param>
/// <param name="CellDefaults">
/// ✎ B175: значення комірок рядка за замовчуванням, код колонки → текст (Lookup — код запису; <c>""</c> — прибрати
/// дефолт колонки). <c>null</c> — не чіпати наявні; <c>{}</c> — прибрати всі.
/// </param>
/// <param name="ExportName">
/// ✎ no-hardcode-templates: «назва для розрахунків» — ім'я показника, під яким рядок читають методології з документа-джерела
/// (<c>DOCVALUE</c>); <c>""</c> — рядок не експортується; ключ рядка — назва за замовчуванням. <c>null</c>/відсутній — НЕ
/// чіпати наявну.
/// </param>
/// <param name="ExportAliases">
/// ✎ no-hardcode-templates: імена, які рядок дає як запасне джерело, → пріоритет (менше — раніше). <c>null</c> — не чіпати;
/// <c>{}</c> — прибрати.
/// </param>
/// <param name="CalculationRole">
/// ✎ no-hardcode PR11: роль рядка в розрахунку таблиці «місяці в колонках» (вхід / розрахунковий / розрахунковий-запобіжник, чий
/// нуль обнуляє таблицю місяця). <c>null</c>/відсутній — НЕ чіпати наявну.
/// </param>
/// <param name="CalculationTarget">
/// Short formula target of a calculated row (<c>&lt;ns&gt;_&lt;table&gt;_&lt;target&gt;</c>); <c>""</c> - remove; <c>null</c> - keep.
/// </param>
/// <param name="MonthNumber">Month of the row in a year table with months in rows (1-12); 0 - remove; <c>null</c> - keep.</param>
/// <param name="UnitId">Unit of the numbers of the row, for its cells in columns without a unit; 0 - remove; <c>null</c> - keep.</param>
public sealed record SaveRowDefRequest(
    IReadOnlyDictionary<string, string> LabelL10n,
    int? Ordinal,
    Ecr.Domain.Enums.RowKind RowKind,
    string? ParentRowKey,
    bool IsReadOnly,
    int? StyleId = null,
    IReadOnlyDictionary<string, string>? CellDefaults = null,
    string? ExportName = null,
    IReadOnlyDictionary<string, int>? ExportAliases = null,
    Ecr.Domain.Enums.RowCalculationRole? CalculationRole = null,
    string? CalculationTarget = null,
    byte? MonthNumber = null,
    int? UnitId = null);

/// <summary>Налаштування формули чернетки (<c>W5.3</c>).</summary>
/// <param name="Dialect">Діалект, за яким читається вираз.</param>
/// <param name="Expression">Текст виразу.</param>
public sealed record SaveFormulaDefRequest(
    Ecr.Domain.Enums.ExpressionDialect Dialect,
    string Expression);


/// <summary>Налаштування правила валідації (<c>ФВ-2.1</c>, продовжено на <c>ValidationRule</c>).</summary>
/// <param name="Severity">Рівень: <c>Info</c>, <c>Warning</c>, <c>Error</c>.</param>
/// <param name="Scope">0 Cell, 1 Row, 2 Table, 3 Document.</param>
/// <param name="Expression">Предикат нашою мовою.</param>
/// <param name="MessageL10n">Текст порушення мовами каталогу.</param>
/// <param name="ColumnDefId">Колонка, до якої прив'язане правило; <c>null</c> — до всіх колонок таблиці.</param>
/// <param name="IsActive">Чи діє правило.</param>
public sealed record SaveValidationRuleRequest(
    ValidationSeverity Severity,
    byte Scope,
    string Expression,
    IReadOnlyDictionary<string, string> MessageL10n,
    int? ColumnDefId,
    bool IsActive);

/// <summary>Вид і налаштування нового правила доступу до періоду (<c>ФВ-2.15</c>).</summary>
/// <param name="RuleKind">Вид правила; визначає обов'язковий параметр нижче.</param>
/// <param name="OnOutOfWindow">Поведінка поза вікном; не <c>Hide</c>.</param>
/// <param name="SheetDefId">Аркуш, якого стосується правило.</param>
/// <param name="TableDefId">Таблиця, якої стосується правило.</param>
/// <param name="RoleId"><c>null</c> — правило діє для всіх ролей.</param>
/// <param name="RowKind"><c>null</c> — на всі види рядків.</param>
/// <param name="FromSequence">Для <c>EditablePeriodOnly</c>: від якого номера періоду.</param>
/// <param name="ToSequence">Для <c>EditablePeriodOnly</c>: до якого номера періоду.</param>
/// <param name="SourceColumnDefId">Для <c>SourceWindow</c>: колонка-джерело вікна; обов'язкова.</param>
/// <param name="RelativeOffset">Для <c>RelativeWindow</c>: зсув ±N періодів; обов'язковий, додатний.</param>
/// <param name="ConditionExpr">Для <c>Expression</c>: булевий вираз; обов'язковий.</param>
public sealed record SavePeriodAccessRuleRequest(
    PeriodAccessRuleKind RuleKind,
    OutOfWindowBehavior OnOutOfWindow,
    int? SheetDefId,
    int? TableDefId,
    int? RoleId,
    RowKind? RowKind,
    byte? FromSequence,
    byte? ToSequence,
    int? SourceColumnDefId,
    short? RelativeOffset,
    string? ConditionExpr);

/// <summary>Прив'язка й поведінка наявного правила доступу до періоду (<c>ФВ-2.15</c>).</summary>
/// <param name="OnOutOfWindow">Поведінка поза вікном; не <c>Hide</c>.</param>
/// <param name="SheetDefId">Аркуш, якого стосується правило.</param>
/// <param name="TableDefId">Таблиця, якої стосується правило.</param>
/// <param name="RoleId"><c>null</c> — правило діє для всіх ролей.</param>
/// <param name="RowKind"><c>null</c> — на всі види рядків.</param>
public sealed record UpdatePeriodAccessRuleRequest(
    OutOfWindowBehavior OnOutOfWindow,
    int? SheetDefId,
    int? TableDefId,
    int? RoleId,
    RowKind? RowKind);
