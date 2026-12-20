using Ecr.Application.Integration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>External data sources.</summary>
/// <remarks>
/// ⚠ There is no write to an external source here and there will not be: PI AF is **exclusively
/// a source** (<c>D-44</c>, FR-11.5). There is no paired "publish to AF" endpoint
/// even as a stub.
/// </remarks>
[ApiController]
[Route("api/v1/sources")]
[Authorize]
[RejectTrashedSource(SourceDeletionKind.SourceEntity)] // ✎ L-review #1300 MED-4: in the trash — not changed and not run
public sealed class SourcesController(
    ListSourceEntitiesHandler list,
    CollectFromSourceHandler collect,
    Ecr.Application.Sources.PreviewMappingHandler preview,
    Ecr.Application.Sources.CreateSourceEntityHandler create,
    Ecr.Application.Sources.BindSourceEntityRegistryHandler bindRegistry,
    Ecr.Application.Sources.SetSourceEntityRegistryPolicyHandler registryPolicy,
    Ecr.Application.Sources.SetSourceEntityKeyAttributeHandler keyAttribute,
    Ecr.Application.Sources.ResolveSourceElementIdsHandler elementIds,
    Ecr.Application.Sources.SetSourceEntityColumnsHandler columns,
    Ecr.Application.Sources.SourceDryRunHandler dryRun,
    Ecr.Application.Sources.SourceStreamFromRolesHandler streamFromRoles,
    Ecr.Application.Sources.SetSourceEntityActiveHandler active) : ControllerBase
{
    /// <summary>
    /// Вмикає або вимикає окрему сутність збору (fx-source-entity-active-toggle). Право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">New state.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Вимкнена сутність не збирається ні розкладом, ні кнопкою, ні синком подій, довідника чи потоку розрахунку, і не
    /// рахується у прогалинах здоров'я джерел; розклад лишається в базі й повертається ввімкненням. Повтор того самого
    /// стану — без запису (ідемпотентно). Зміна пишеться в журнал структурних змін.
    /// </remarks>
    [HttpPut("{id:int}/active")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetActive(int id, [FromBody] SetSourceEntityActiveRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await active.HandleAsync(id, request.IsActive, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Пробне читання сутності по місяцях (майстер PI, крок 4; integ-pi-source-wizard lane 4): подій, суми колонок ролі
    /// Value, незіставлені значення колонок ролі Dimension. Нічого не зберігається. Право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity with column roles.</param>
    /// <param name="request">Months <c>yyyy-MM</c> (at most 12), the project for the time zone, dictionaries of Dimension columns.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Місяць події — за роллю Start у поясі майданчика. PI читається по одному місяцю, зі стелею подій на місяць
    /// (<c>truncated</c>) і межею очікування (<c>503 ECR-INT-0503</c>). Без ролей — <c>422</c> (<c>dryRunNoColumns</c>);
    /// неправильні місяці чи словники — <c>422</c> (<c>dryRunInvalid</c>).
    /// </remarks>
    [HttpPost("{id:int}/dry-run")]
    [ProducesResponseType<Ecr.Application.Sources.SourceDryRunDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> DryRun(
        int id, [FromBody] Ecr.Application.Sources.SourceDryRunRequest request, CancellationToken ct)
        => Ok(await dryRun.HandleAsync(id, request, ct).ConfigureAwait(false));

    /// <summary>
    /// Поля потоку розрахунку з ролей колонок сутності (призначення A майстра PI; integ-pi-source-wizard lane 5): ID події,
    /// ключ, діапазон, дата, водяний знак, запит, колонки вигляду. Без запису. Право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpGet("{id:int}/stream-config")]
    [ProducesResponseType<Ecr.Application.Sources.SourceStreamFromRolesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> StreamConfig(int id, CancellationToken ct)
        => Ok(await streamFromRoles.GetAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Замінює спосіб читання й обрані колонки з ролями сутності збору (майстер PI, крок 3; integ-pi-source-wizard).
    /// Право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">Read method, query (<c>Sql</c> only), the columns in full.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Не обрані колонки не зберігаються. Рівно одна <c>Key</c> (пише й атрибут ключа), не більше однієї
    /// <c>Start</c>/<c>End</c>/<c>ChangedAt</c>; вʼюсі, запиту й шаблону подій потрібен <c>Start</c> — інакше
    /// <c>422 ECR-REQ-0422</c> (<c>sourceColumns*</c>). Запит — лише один SELECT (<c>querySelectOnly</c>). Зміна ключа, за
    /// яким уже є синхронізовані записи, — <c>422</c> (<c>keyAttributeLocked</c>). До джерела не звертається.
    /// </remarks>
    [HttpPut("{id:int}/columns")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetColumns(
        int id, [FromBody] SetSourceEntityColumnsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await columns
            .HandleAsync(id, new Ecr.Application.Sources.SetSourceEntityColumnsCommand(request.ReadMethod, request.Sql, request.Columns), ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Задає або знімає атрибут бізнес-ключа сутності збору (PI-FLOW-C2, AC-8). Право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">Key attribute; <c>null</c> — matching by AF <c>ID</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Порожній чи довший за 128 символів атрибут — <c>422 ECR-REQ-0422</c> (<c>keyAttributeInvalid</c>).
    /// Зміна пишеться в журнал структурних змін; повтор того самого значення — без запису.
    /// </remarks>
    [HttpPut("{id:int}/key-attribute")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetKeyAttribute(
        int id, [FromBody] SetSourceEntityKeyAttributeRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await keyAttribute.HandleAsync(id, request.KeyAttribute, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ all1217-pi-data-flow: вибір адміністратора — ID елемента AF для сутності з неоднозначним іменем (лише з
    /// кандидатів цього імені). Право <c>Integration.Manage</c>; запис у журнал структурних змін.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">Element ID.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPut("{id:int}/element-id")]
    [ProducesResponseType<Ecr.Application.Sources.SourceElementIdItem>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetElementId(
        int id, [FromBody] SetSourceEntityElementIdRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await elementIds.ChooseAsync(id, request.ElementId, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Замінює політику синку довідника з цієї сутності збору (<c>D-212</c>).
    /// Право <c>Integration.Manage</c> і право на дані прив'язаного довідника —
    /// <c>Registry.EditData</c> або грант <c>Write</c>.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">The whole policy.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Сутність не прив'язана до довідника — <c>422 ECR-REQ-0422</c>
    /// (<c>registrySyncPolicyNotBound</c>); невалідне тіло — <c>422 ECR-REQ-0422</c>
    /// (<c>registrySyncPolicyInvalid</c>). Зміна пишеться в журнал структурних змін.
    /// </remarks>
    [HttpPut("{id:int}/registry/policy")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SetRegistryPolicy(
        int id, [FromBody] SetRegistrySyncPolicyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await registryPolicy
            .HandleAsync(
                id,
                new Ecr.Application.Sources.SetRegistrySyncPolicyCommand(
                    request.OnMissingInSource, request.ValidFromAttribute, request.ValidToAttribute, request.ValidToInclusive),
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Заводить сутність збору з позиції каталогу джерела (<c>ФВ-13.11</c>).
    /// Право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="request">Connection and catalog position.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Код уже зайнятий у цьому з'єднанні — <c>409 ECR-INT-0409</c>
    /// (<c>err.ECR-INT-0409.sourceEntityDuplicate</c>), а не другий рядок.
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.DataSource, Body = "DataSourceId")]
    [HttpPost]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] CreateSourceEntityRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await create
            .HandleAsync(
                new Ecr.Application.Sources.CreateSourceEntityCommand(
                    request.DataSourceId, request.Code, request.DisplayName, request.EntityPath, request.SourceKind, request.Kind, request.KeyAttribute),
                ct)
            .ConfigureAwait(false);

        return Created(new Uri("/api/v1/sources", UriKind.Relative), created);
    }

    /// <summary>
    /// Прив'язує сутність збору до довідника або відв'язує її (<c>ФВ-8.11</c>).
    /// Право <c>Integration.Manage</c> і, крім того, право редагувати дані
    /// довідника — <c>Registry.EditData</c> або грант <c>Write</c> на цей довідник.
    /// </summary>
    /// <param name="id">Collection entity.</param>
    /// <param name="request">Registry; <c>null</c> — unbind.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Право на дані перевіряється для цільового довідника, а при відв'язці чи
    /// переприв'язці — і для поточного: після прив'язки синк пише в довідник від
    /// <c>svc-integration</c>, тож прив'язка — делегування права на його дані.
    /// Без права — <c>403 ECR-AUTH-0403</c>. <c>D-202</c>, доповнення 2026-09-29
    /// (<c>docs/tz/10-decisions.md</c> §1.19) — судження розробки, на підтвердження.
    /// Одна сутність на довідник у з'єднанні (AN-34 L4-01): довідник, який уже тримає
    /// інша сутність цього з'єднання (активна чи вимкнена), — <c>409 ECR-INT-0409</c>
    /// (<c>err.ECR-INT-0409.registryAlreadyBound</c>); відв'язка першої звільняє довідник.
    /// </remarks>
    [HttpPut("{id:int}/registry")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> BindRegistry(
        int id, [FromBody] BindSourceEntityRegistryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await bindRegistry.HandleAsync(id, request.RegistryDefId, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Перелік сутностей збору. Право <c>Integration.View</c> або <c>Integration.Manage</c> (D9).
    /// </summary>
    /// <remarks>
    /// ⚠ Разом із кожною сутністю віддається найстаріша непокрита прогалина.
    /// Ознака здоров'я інтеграції — журнал покриття, а не тиша (ІНТ-3.3):
    /// джерело, яке щоночі успішно віддає нуль точок, і джерело, яке віддає
    /// дані, у переліку прогонів виглядають однаково.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Ports.SourceEntityStatus>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Запускає збір для сутності джерела. Право <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// Збір ідемпотентний за природним ключем: повторний запуск того самого
    /// діапазону не дублює даних (ФВ-11.3). Відмова джерела — не збій операції:
    /// діапазон іде в catch-up, а прогін завершується успішно.
    /// </remarks>
    [HttpPost("{id:int}/collect")]
    [ProducesResponseType<Contracts.JobAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Collect(int id, [FromBody] CollectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⚠ The bounds go as is: conversion to UTC and rejection of an empty
        // range (422) is done by the handler — AFTER the right check (audit B7).

        // ⚠ 202 with a jobId, not 200 with data: collection goes over the network to someone else's
        // system, and its duration is not determined by our code. A synchronous response
        // here is a proxy timeout exactly when the source is slow.
        var jobId = await collect
            .HandleAsync(id, request.FromUtc, request.ToUtc, ct)
            .ConfigureAwait(false);

        return Accepted(new Contracts.JobAcceptedResponse(jobId));
    }

    /// <summary>
    /// Перегляд мапінгу на реальних рядках джерела (<c>ФВ-13.14</c>).
    /// Право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Source entity.</param>
    /// <param name="fromUtc">Window start; <c>null</c> — a week back.</param>
    /// <param name="toUtc">Window end; <c>null</c> — "now".</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ Відповідь несе не лише зв'язки, що зійшлися, а й **розриви**: поле
    /// джерела, яке не лягає нікуди; мапінг, під який у джерелі немає жодного
    /// рядка; колонку документа, за якою не стоїть нічого. Перегляд самих лише
    /// успішних зв'язків відповідав би на питання, якого ніхто не ставить.
    ///
    /// ⚠ Реальні рядки — це вже зібране (<c>ext.RawDataPoint</c>), а не
    /// читання з джерела наживо: перегляд не має падати разом із мережею до
    /// чужої системи.
    /// </remarks>
    [HttpGet("{id:int}/mapping/preview")]
    [ProducesResponseType<Ecr.Application.Sources.MappingPreview>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MappingPreview(
        int id,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        CancellationToken ct)
        => Ok(await preview.HandleAsync(id, fromUtc, toUtc, ct).ConfigureAwait(false));
}

/// <summary>Request to collect.</summary>
/// <param name="FromUtc">Range start.</param>
/// <param name="ToUtc">Range end.</param>
public sealed record CollectRequest(DateTime FromUtc, DateTime ToUtc);

/// <summary>New collection entity — a source catalog position.</summary>
/// <param name="DataSourceId">Connection.</param>
/// <param name="Code">Code in the source.</param>
/// <param name="DisplayName">Label from the catalog.</param>
/// <param name="EntityPath">Path in the source hierarchy.</param>
/// <param name="SourceKind">Who is master (FR-8.9); <c>null</c> — <c>External</c>.</param>
/// <param name="Kind">Entity kind in the source (D-597); <c>null</c> — by code.</param>
/// <param name="KeyAttribute">Business key attribute of a view or template row (AC-8); <c>null</c> — matching by AF <c>ID</c>.</param>
public sealed record CreateSourceEntityRequest(
    int DataSourceId,
    string? Code,
    string? DisplayName,
    string? EntityPath,
    Ecr.Domain.Enums.RegistrySourceKind? SourceKind,
    Ecr.Domain.Enums.SourceEntityKind? Kind = null,
    string? KeyAttribute = null);

/// <summary>Прив'язка сутності збору до довідника.</summary>
/// <param name="RegistryDefId">Довідник; <c>null</c> — відв'язати.</param>
public sealed record BindSourceEntityRegistryRequest(int? RegistryDefId);

/// <summary>Registry sync policy from AF (<c>D-212</c>).</summary>
/// <param name="OnMissingInSource">What to do with an entry whose element disappeared in the source.</param>
/// <param name="ValidFromAttribute">Validity start attribute; <c>null</c> — do not synchronize.</param>
/// <param name="ValidToAttribute">Validity end attribute; <c>null</c> — do not synchronize.</param>
/// <param name="ValidToInclusive">The end in the source is the last valid day.</param>
public sealed record SetRegistrySyncPolicyRequest(
    Ecr.Domain.Enums.RegistryMissingPolicy OnMissingInSource,
    string? ValidFromAttribute,
    string? ValidToAttribute,
    bool ValidToInclusive);

/// <summary>Стан сутності збору: увімкнено чи вимкнено (fx-source-entity-active-toggle).</summary>
/// <param name="IsActive">Чи збирати з сутності.</param>
public sealed record SetSourceEntityActiveRequest(bool IsActive);

/// <summary>Атрибут бізнес-ключа сутності збору (PI-FLOW-C2, AC-8).</summary>
/// <param name="KeyAttribute">Атрибут ключа; <c>null</c> — зіставлення за <c>ID</c> AF.</param>
public sealed record SetSourceEntityKeyAttributeRequest(string? KeyAttribute);

/// <summary>✎ all1217-pi-data-flow: тіло <c>PUT /sources/{id}/element-id</c>.</summary>
/// <param name="ElementId">ID елемента AF з кандидатів імені.</param>
public sealed record SetSourceEntityElementIdRequest(string? ElementId);

/// <summary>Read method and the chosen columns of a collection entity in full (integ-pi-source-wizard lane 2).</summary>
/// <param name="ReadMethod">Read method.</param>
/// <param name="Sql">Custom query — for <c>Sql</c> only.</param>
/// <param name="Columns">Chosen columns in display order.</param>
public sealed record SetSourceEntityColumnsRequest(
    Ecr.Domain.Enums.SourceReadMethod ReadMethod,
    string? Sql,
    IReadOnlyList<Ecr.Application.Sources.SourceEntityColumnDto>? Columns);
