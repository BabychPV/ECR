using Ecr.Application.Common;
using Ecr.Application.Templates;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Шаблони звітності: перелік, створення, версії.</summary>
/// <remarks>
/// Право перевіряється через <c>IAccessDecisionService</c>, а не атрибутом із
/// назвою ролі: перевірка ролі поза єдиною точкою рішення заборонена
/// архітектурним правилом 7 (`tz/03` §3.3).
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
    /// <summary>Перелік шаблонів. Право <c>Template.View</c>.</summary>
    /// <remarks>Сторінка, а не «все»: ендпоінтів, що повертають увесь набір, не існує.</remarks>
    [HttpGet]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Ports.TemplateSummary>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] int limit, [FromQuery] string? cursor, [FromQuery] string? q, CancellationToken ct)
        // Право і межі сторінки перевіряє обробник: правило має діяти
        // незалежно від того, звідки його викликали.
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
                // ✎ P-1129-ACCESS (AC-7): старе булеве — лише коли передано саме його й без числа (один реліз сумісності).
                request is { SingleDocumentPerProject: { } single, MaxDocumentsPerProject: null }
                    ? Ecr.Application.Templates.TemplateDocumentLimit.FromSingle(single)
                    : Ecr.Application.Templates.TemplateDocumentLimit.Of(request.MaxDocumentsPerProject),
                request.YearEditWindow,
                ct)
            .ConfigureAwait(false));
    }

    /// <summary>Сторінка версій шаблону. Право <c>Template.View</c>.</summary>
    /// <remarks>
    /// ⛔ Q-225: раніше — `new CursorRequest()`, завжди дефолтний ліміт 50,
    /// без жодного способу передати `cursor` чи `limit` від клієнта. Версія
    /// шаблону за 50-ту була назавжди недосяжна через цей ендпоінт. Той
    /// самий патерн, що вже в <see cref="List"/> поруч.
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
    /// ⚠ Повторювані <c>ids=</c>, а не через кому — той самий патерн, що вже
    /// в <c>GET /api/v1/methodologies?ids=</c> (`RD-06`, стандартний біндинг
    /// ASP.NET для масиву в query-рядку). Маршрут — літерал <c>versions</c>,
    /// а не <c>{id:int}</c>, тож неоднозначності з <see cref="ListVersions"/>
    /// поруч немає.
    /// </remarks>
    /// <param name="ids">Шаблони, чиї версії цікавлять.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("versions")]
    [ProducesResponseType<IReadOnlyList<TemplateVersionsForTemplate>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListVersionsForTemplates([FromQuery] int[] ids, CancellationToken ct)
        => Ok(await listVersions.HandleBatchAsync(ids ?? [], ct).ConfigureAwait(false));

    /// <summary>Створює версію шаблону. Право <c>Template.Edit</c>.</summary>
    /// <remarks><c>CloneFromVersionId</c> задає клонування замість порожньої версії.</remarks>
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

/// <summary>Запит на створення шаблону.</summary>
/// <param name="Code">Код шаблону, унікальний у системі.</param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
public sealed record CreateTemplateRequest(string Code, IReadOnlyDictionary<string, string> NameL10n);

/// <summary>Запит на зміну назви шаблону.</summary>
/// <param name="NameL10n">Назва мовами каталогу; хоча б одна непорожня.</param>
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

/// <summary>Запит на створення версії шаблону.</summary>
/// <param name="VersionNumber">Номер нової версії.</param>
/// <param name="CloneFromVersionId">Версія-джерело; <c>null</c> — порожня версія.</param>
public sealed record CreateTemplateVersionRequest(string VersionNumber, int? CloneFromVersionId);
