using Ecr.Application.Common;
using Ecr.Application.Templates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Reporting templates: list, creation, versions.</summary>
/// <remarks>
/// Permission is checked through <c>IAccessDecisionService</c>, not by an attribute with
/// a role name: a role check outside the single decision point is forbidden
/// by architecture rule 7 (`tz/03` §3.3).
/// </remarks>
[ApiController]
[Route("api/v1/templates")]
[Authorize]
public sealed class TemplatesController(
    ListTemplatesHandler list,
    CreateTemplateHandler create,
    ListTemplateVersionsHandler listVersions,
    CreateTemplateVersionHandler createVersion,
    GetTemplateCardHandler card,
    RenameTemplateHandler rename,
    SetTemplateArchivedHandler archive,
    SetTemplateDocumentPolicyHandler documentPolicy) : ControllerBase
{
    /// <summary>Template list. Permission <c>Template.View</c>.</summary>
    /// <remarks>A page, not "everything": no endpoint returns the whole set.</remarks>
    [HttpGet]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.TemplateSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] int limit, [FromQuery] string? cursor, [FromQuery] string? q, CancellationToken ct)
        // The handler checks the permission and the page bounds: the rule must hold
        // regardless of where it was called from.
        => Ok(await list.HandleAsync(new CursorRequest(limit == 0 ? 50 : limit, cursor), q, ct)
            .ConfigureAwait(false));

    /// <summary>Створює шаблон. Право <c>Template.Edit</c>.</summary>
    [HttpPost]
    [ProducesResponseType<Contracts.TemplateIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Create([FromBody] CreateTemplateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var templateId = await create.HandleAsync(request.Code, request.NameL10n, ct).ConfigureAwait(false);
        return Created($"/api/v1/templates/{templateId}", new Contracts.TemplateIdResponse(templateId));
    }

    /// <summary>
    /// Картка шаблону разом із лічильником залежних. Право <c>Template.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Лічильник їде ТУТ, а не окремим ендпоінтом. Архівування без нього —
    /// рішення наосліп: «більше не пропонувати» виглядає безпечно, доки не
    /// видно, що на шаблоні вже сім проєктів і чотири сотні документів.
    /// </remarks>
    [HttpGet("{id:int}")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Card(int id, CancellationToken ct)
        => Ok(await card.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Змінює назву шаблону. Право <c>Template.Edit</c>.</summary>
    /// <remarks>
    /// ⚠ Коду в запиті НЕМАЄ навмисно: він бізнес-ключ і незмінний. Поле, яке
    /// приймають і мовчки ігнорують, гірше за відсутнє — воно обіцяє дію.
    /// Опису мовами в моделі шаблону теж немає (колонки під нього в
    /// <c>cfg.Template</c> не існує), тож картка редагує саме назву.
    /// </remarks>
    [HttpPut("{id:int}")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Rename(
        int id, [FromBody] RenameTemplateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await rename.HandleAsync(id, request.NameL10n, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Архівує шаблон: для нових документів він більше не пропонується.
    /// Право <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Наявні документи працюють далі — документ назавжди лишається на своїй
    /// версії шаблону (рішення людини на <c>Q15-05</c>). Повторне архівування —
    /// <c>409 ECR-TMPL-0409</c> від домену, не від цього контролера.
    /// </remarks>
    [HttpPost("{id:int}/archive")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Archive(int id, CancellationToken ct)
        => Ok(await archive.HandleAsync(id, archived: true, ct).ConfigureAwait(false));

    /// <summary>Повертає архівований шаблон в обіг. Право <c>Template.Edit</c>.</summary>
    /// <remarks>
    /// ⚠ Дія існує, щоб архівування не було дверима в один бік: без неї
    /// помилкове натискання виправлялося б запитом до бази повз продукт.
    /// Шаблон, який і так в обігу, — <c>409 ECR-TMPL-0409</c>.
    /// </remarks>
    [HttpPost("{id:int}/restore")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Restore(int id, CancellationToken ct)
        => Ok(await archive.HandleAsync(id, archived: false, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ B151: скільки документів шаблону дозволено в проєкті — один чи скільки завгодно. Право <c>Template.Edit</c>.
    /// </summary>
    /// <remarks>
    /// Увімкнення «один документ на проєкт», коли в якомусь проєкті документів шаблону вже кілька, —
    /// <c>409 ECR-TMPL-0409</c> (<c>singleDocumentDuplicates</c>) з переліком видимих дублікатів.
    /// ✎ P-1129-ACCESS (AC-7): <c>maxDocumentsPerProject</c> — ліміт числом (без обох полів — без ліміту); менший за наявну
    /// кількість документів у проєкті — <c>409 ECR-TMPL-0409</c> (<c>documentLimitBelowExisting</c>).
    /// ✎ b14 (D-579): <c>yearEditWindow</c> — «вікно редагування = рік проєкту + зміщення» (не передано — без змін).
    /// </remarks>
    [HttpPut("{id:int}/document-policy")]
    [ProducesResponseType<Ecr.Application.Ports.TemplateCard>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SetDocumentPolicy(
        int id, [FromBody] SetTemplateDocumentPolicyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await documentPolicy
            .HandleAsync(
                id,
                // ✎ P-1129-ACCESS (AC-7) + access-med AC-5: the rule for parsing the limit fields is in Application (tested).
                Ecr.Application.Templates.TemplateDocumentLimit.FromRequest(
                    request.SingleDocumentPerProject, request.MaxDocumentsPerProject, request.YearEditWindow),
                request.YearEditWindow,
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>Сторінка версій шаблону. Право <c>Template.View</c>.</summary>
    /// <remarks>
    /// ⛔ Q-225: previously `new CursorRequest()`, always the default limit of 50,
    /// with no way for the client to pass `cursor` or `limit`. A template
    /// version beyond the 50th was permanently unreachable through this endpoint. The same
    /// pattern as already in <see cref="List"/> nearby.
    /// </remarks>
    [HttpGet("{id:int}/versions")]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.TemplateVersionSummary>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListVersions(
        int id, [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await listVersions.HandleAsync(id, new CursorRequest(limit == 0 ? 50 : limit, cursor), ct)
            .ConfigureAwait(false));

    /// <summary>
    /// Версії ДЕКІЛЬКОХ шаблонів ОДНИМ зверненням — не по одному на шаблон.
    /// Право <c>Template.View</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ BR-07: перелік шаблонів (`/admin/templates`) читав версії ОКРЕМИМ
    /// запитом на КОЖЕН рядок (N+1 на клієнті) — підтверджений 2026-09-25
    /// пробіл продуктивності. Тут — один запит на весь видимий перелік.
    ///
    /// ⚠ Repeated <c>ids=</c>, not comma-separated — the same pattern as already
    /// in <c>GET /api/v1/methodologies?ids=</c> (`RD-06`, the standard ASP.NET
    /// binding for an array in the query string). The route is the literal <c>versions</c>,
    /// not <c>{id:int}</c>, so there is no ambiguity with <see cref="ListVersions"/>
    /// nearby.
    /// </remarks>
    /// <param name="ids">Templates whose versions are of interest.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("versions")]
    [ProducesResponseType<IReadOnlyList<TemplateVersionsForTemplate>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListVersionsForTemplates([FromQuery] int[] ids, CancellationToken ct)
        => Ok(await listVersions.HandleBatchAsync(ids ?? [], ct).ConfigureAwait(false));

    /// <summary>Creates a template version. Permission <c>Template.Edit</c>.</summary>
    /// <remarks><c>CloneFromVersionId</c> requests cloning instead of an empty version.</remarks>
    [HttpPost("{id:int}/versions")]
    [ProducesResponseType<Contracts.VersionIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateVersion(
        int id, [FromBody] CreateTemplateVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var versionId = await createVersion
            .HandleAsync(id, request.VersionNumber, request.CloneFromVersionId, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/template-versions/{versionId}", new Contracts.VersionIdResponse(versionId));
    }
}

/// <summary>Request to create a template.</summary>
/// <param name="Code">Template code, unique in the system.</param>
/// <param name="NameL10n">Name in the catalog languages.</param>
public sealed record CreateTemplateRequest(string Code, IReadOnlyDictionary<string, string> NameL10n);

/// <summary>Request to change a template name.</summary>
/// <param name="NameL10n">Name in the catalog languages; at least one non-empty.</param>
public sealed record RenameTemplateRequest(IReadOnlyDictionary<string, string> NameL10n);

/// <summary>✎ B151 / P-1129-ACCESS (AC-7): запит на ліміт документів шаблону на проєкт.</summary>
/// <param name="SingleDocumentPerProject">
/// ⚠ ЗАСТАРІЛО (ще один реліз): <c>true</c> — один документ шаблону на проєкт; <c>false</c> — без ліміту. Діє, лише коли
/// <paramref name="MaxDocumentsPerProject"/> не передано.
/// </param>
/// <param name="YearEditWindow">
/// ✎ b14 (D-579): <c>true</c> — річні дані правляться у вікні «рік проєкту + зміщення»; <c>false</c> — за станом періоду;
/// <c>null</c> (не передано) — без змін.
/// </param>
/// <param name="MaxDocumentsPerProject">Ліміт ≥ 1; <c>null</c> (не передано, разом із булевим) — без ліміту.</param>
public sealed record SetTemplateDocumentPolicyRequest(
    bool? SingleDocumentPerProject = null, bool? YearEditWindow = null, int? MaxDocumentsPerProject = null);

/// <summary>Request to create a template version.</summary>
/// <param name="VersionNumber">Number of the new version.</param>
/// <param name="CloneFromVersionId">Source version; <c>null</c> — an empty version.</param>
public sealed record CreateTemplateVersionRequest(string VersionNumber, int? CloneFromVersionId);
