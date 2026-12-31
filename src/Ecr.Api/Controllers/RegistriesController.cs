using Ecr.Application.Common;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Registries: list, entries, editing, validity window.</summary>
[ApiController]
[Route("api/v1/registries")]
[Authorize]
public sealed class RegistriesController(
    ListRegistriesHandler listRegistries,
    GetDocumentLookupTargetsHandler documentTargets,
    CreateRegistryHandler createRegistry,
    GetRegistryEntriesHandler getEntries,
    UpsertRegistryEntryHandler upsert,
    GetRegistryEntryHandler getEntry,
    SetEntryValidityHandler setValidity,
    SwitchRegistrySourceHandler switchSource,
    GetRegistryDefinitionHandler getDefinition,
    SaveRegistryDefinitionHandler saveDefinition,
    DeleteRegistryEntryHandler deleteEntry,
    GetRegistryHistoryHandler getHistory,
    GetRegistryUsageHandler getUsage,
    GetRegistryEntryUsageHandler getEntryUsage,
    GetRegistryDefinitionDraftHandler getDraft,
    SaveRegistryDefinitionDraftHandler saveDraft,
    PublishRegistryDefinitionHandler publish,
    DiscardRegistryDefinitionDraftHandler discardDraft,
    ImportRegistryEntriesHandler importEntries,
    IConfiguration configuration,
    GetRegistryTargetHandler getTarget,
    RegistryWriteRetry retry,
    GetSystemRegistryCodesHandler systemCodes) : ControllerBase
{
    /// <summary>
    /// ✎ no-hardcode-templates PR9: коди системних довідників за роллю (склад газу, НАЕ, регіони, райони…) — клієнт не тримає
    /// кодів довідників у коді. Будь-який автентифікований користувач: код не розкриває записів довідника.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("system-codes")]
    [ProducesResponseType<IReadOnlyList<SystemRegistryCodeDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<SystemRegistryCodeDto>>> SystemCodes(CancellationToken ct)
        => Ok(await systemCodes.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Мінімальні відомості про довідник-ЦІЛЬ Lookup за Id - для показу поточної цілі колонки чи поля шапки, якої немає
    /// в переліку (<c>unlisted</c>). Право <c>Registry.View</c> або грант <c>Read</c> на цей довідник.
    /// </summary>
    /// <remarks>
    /// ⛔ S18: неіснуючий Id і довідник під забороною дають ОДНУ <c>404 ECR-REG-0404</c> (у відповіді лише переданий Id);
    /// без права й без гранта - <c>403</c> однаково для існуючого й неіснуючого Id.
    /// </remarks>
    /// <param name="id">Ідентифікатор довідника (<c>lookupRegistryDefId</c> колонки чи поля).</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("by-id/{id:int}")]
    [ProducesResponseType<RegistryTargetDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryTargetDto>> Target(int id, CancellationToken ct)
        => Ok(await getTarget.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Перелік довідників. Право <c>Registry.View</c>.</summary>
    /// <param name="includePermitHeaders">
    /// <c>true</c> - додатково віддати реєстри шапок опублікованих типів дозволів (код <c>PRM_</c> + код типу) як ціль Lookup
    /// поля шапки й колонки шаблону. Права ті самі; за замовчуванням ці реєстри приховані.
    /// </param>
    /// <param name="documentId">
    /// Лише цілі Lookup цього документа (колонки й шапка), які читач може обирати: право - <c>Registry.View</c> (глобально чи з
    /// ролі на проєкт документа) або грант; без полів опису й лічильників. Невидимий документ - 404.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<RegistryDefDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<RegistryDefDto>>> List(
        [FromQuery] bool includePermitHeaders, [FromQuery] long? documentId, CancellationToken ct)
        => Ok(documentId is { } document
            ? await documentTargets.HandleAsync(document, includePermitHeaders, ct).ConfigureAwait(false)
            : await listRegistries.HandleAsync(includePermitHeaders, ct).ConfigureAwait(false));

    /// <summary>
    /// Заводить довідник-контейнер, без жодного поля. Право
    /// <c>Registry.EditDefinition</c>.
    /// </summary>
    /// <param name="dto">Код, назва мовами каталогу і темпоральність.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Поля заводяться ОКРЕМОЮ дією — тим самим <c>PUT …/{code}/definition</c>,
    /// що вже редагує наявний довідник (`ФВ-8.12`). Довідник без жодного поля
    /// нічого не порушує: обов'язковість ключового поля перевіряється лише при
    /// збереженні опису, коли поля вже є що перевіряти.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<RegistryDefDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create([FromBody] CreateRegistryDto dto, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dto);

        var created = await createRegistry
            .HandleAsync(dto.Code, dto.NameL10n, dto.IsTemporal, ct)
            .ConfigureAwait(false);

        return CreatedAtAction(nameof(Definition), new { code = created.Code }, created);
    }

    /// <summary>
    /// Записи довідника на дату. Право <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="asOf">Дата періоду.</param>
    /// <param name="parentEntryId">Обраний батьківський запис для каскаду.</param>
    /// <param name="documentId">
    /// Документ, у шапку якого обирається запис: перелік звужується до записів, придатних у вікні проєкту документа
    /// (активні, чинні бодай один день вікна), а <paramref name="asOf"/> не потрібен. Невидимий документ - 404.
    /// </param>
    /// <param name="level">
    /// HSE401: код рівня ієрархічного довідника (<c>level=</c> із фільтра колонки) - лише записи цього рівня.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="accessDocumentId">
    /// Документ, у комірку якого обирається запис: право <c>Registry.View</c> береться й з ролі на його проєкт. Набір записів
    /// не змінює (на відміну від <paramref name="documentId"/>) - діє <paramref name="asOf"/>. Невидимий документ - 404.
    /// </param>
    /// <remarks>
    /// <paramref name="asOf"/> обов'язковий за змістом: довідники темпоральні,
    /// і «поточний» набір записів залежить від дати періоду, а не від «сьогодні».
    /// Мовчазна підстановка сьогоднішньої дати давала б інші числа при
    /// перерахунку старого періоду.
    /// </remarks>
    [HttpGet("{code}/entries")]
    [ProducesResponseType<IReadOnlyList<RegistryEntryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<RegistryEntryDto>>> Entries(
        string code,
        [FromQuery] DateOnly asOf,
        [FromQuery] long? parentEntryId,
        [FromQuery] long? documentId,
        [FromQuery] string? level,
        CancellationToken ct,
        [FromQuery] long? accessDocumentId = null)
        => Ok(await getEntries.HandleAsync(code, asOf, parentEntryId, documentId, level, ct, accessDocumentId).ConfigureAwait(false));

    /// <summary>
    /// Повний опис довідника для конструктора. Право <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Поля, зв'язки, правила і мапінг — ОДНІЄЮ відповіддю (<c>ФВ-8.12</c>).
    /// Вони описують один об'єкт і читаються разом; чотири запити давали б
    /// чотири різні моменти часу на одному екрані.
    /// </remarks>
    [HttpGet("{code}/definition")]
    [ProducesResponseType<RegistryDefinitionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryDefinitionDto>> Definition(
        string code, CancellationToken ct)
        => Ok(await getDefinition.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Зберігає і одразу публікує опис довідника: поля і правила. Права
    /// <c>Registry.EditDefinition</c> і <c>Registry.Publish</c> (`BE-24`: без
    /// другого маршрут обходив би публікацію чернетки).
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="dto">Повний стан опису після правки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Приймається ПОВНИЙ стан, а не набір правок. Опис довідника — це
    /// кілька десятків полів і одиниці правил; часткова правка вимагала б від
    /// клієнта тримати список того, що він змінив, і перша ж помилка в цьому
    /// списку давала б розбіжність, яку видно лише через рік.
    /// </remarks>
    [HttpPut("{code}/definition")]
    [ProducesResponseType<RegistryDefinitionVersionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SaveDefinition(
        string code, [FromBody] SaveRegistryDefinitionDto dto, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dto);

        // ⛔ FR-8.12 (debt): `If-Match` = the `definitionVersion` the person saw is REQUIRED:
        // missing — `422 ECR-REQ-0422` (`definitionVersionRequired`), someone else's version — `409 ECR-REG-0409`
        // (`definitionChanged`). The header is read manually, as in other endpoints.
        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();
        var version = await saveDefinition.HandleAsync(code, dto, ct, ifMatch).ConfigureAwait(false);

        // The new definition version is returned: it distinguishes "saved" from
        // "saved and nothing changed" for someone who opened the screen a second time.
        return Ok(new RegistryDefinitionVersionResponse(version));
    }

    /// <summary>Чернетка опису довідника, якщо є. Право <c>Registry.View</c> (`BE-24`).</summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{code}/definition/draft")]
    [ProducesResponseType<RegistryDefinitionDraftStateResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryDefinitionDraftStateResponse>> Draft(string code, CancellationToken ct)
        => Ok(await getDraft.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Зберігає чернетку опису; опублікований опис не змінюється. Право
    /// <c>Registry.EditDefinition</c> (`BE-24`). Потребує заголовок <c>If-Match</c> з
    /// <c>definitionVersion</c> опису, з якого збудовано форму: без нього <c>422 ECR-REQ-0422</c>
    /// (<c>definitionVersionRequired</c>), інша версія — <c>409 ECR-REG-0409</c> (<c>definitionChanged</c>).
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="request">Повний стан полів і правил, причина, версія чернетки.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPut("{code}/definition/draft")]
    [ProducesResponseType<RegistryDefinitionDraftDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<RegistryDefinitionDraftDto>> SaveDraft(
        string code, [FromBody] SaveRegistryDefinitionDraftRequest request, CancellationToken ct)
    {
        // L5-02: `If-Match` = `definitionVersion` of the definition the form was built from; read manually, as in `SaveDefinition`.
        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();
        return Ok(await saveDraft.HandleAsync(code, request, ct, ifMatch).ConfigureAwait(false));
    }

    /// <summary>
    /// Скасовує чернетку опису без публікації. Право <c>Registry.EditDefinition</c> (`BE-24`).
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="rowVersion">
    /// Версія чернетки. У query, а не в тілі: тіло DELETE частина клієнтів і
    /// проксі відкидає, а більше нічого запит не несе.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("{code}/definition/draft")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DiscardDraft(string code, [FromQuery] string? rowVersion, CancellationToken ct)
    {
        await discardDraft.HandleAsync(code, rowVersion, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Публікує чернетку опису. Право <c>Registry.Publish</c> (`BE-24`).
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="request">Версія чернетки, яку публікують.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("{code}/definition/publish")]
    [ProducesResponseType<RegistryDefinitionVersionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Publish(
        string code, [FromBody] PublishRegistryDefinitionRequest request, CancellationToken ct)
        => Ok(new RegistryDefinitionVersionResponse(
            await publish.HandleAsync(code, request, ct).ConfigureAwait(false)));

    /// <summary>
    /// Історія змін опису довідника. Право <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Історія ОПИСУ, а не записів: зміни записів живуть у журналі комірок і
    /// в самих вікнах чинності. Питання, на яке відповідає цей маршрут, —
    /// «чому тут з'явилося це поле».
    /// </remarks>
    [HttpGet("{code}/history")]
    [ProducesResponseType<RegistryHistoryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryHistoryDto>> History(
        string code, CancellationToken ct)
        => Ok(await getHistory.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Де використано довідник. Право <c>Registry.EditDefinition</c> (`BE-24`).
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Посилання на сам ДОВІДНИК, а не на окремий його запис: колонки
    /// шаблонів типу <c>Lookup</c>, поля сусідніх довідників, речовини
    /// методологій, сутності зовнішніх джерел. Відповідь потрібна ДО зміни
    /// опису — сьогодні перевипустити довідник можна наосліп.
    /// <para>
    /// ⚠ <c>total</c> і довжина <c>items</c> — різні числа: перелік обрізаний
    /// сторінкою, лічильник чесний.
    /// </para>
    /// </remarks>
    [HttpGet("{code}/usage")]
    [ProducesResponseType<UsageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UsageResponse>> Usage(string code, CancellationToken ct)
        => Ok(await getUsage.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Де використовується ОДИН запис довідника: документи, у комірках чи шапці яких він стоїть (ФВ-8.14).
    /// Право <c>Registry.EditDefinition</c>; документи — лише проєктів, де читач має <c>Document.View</c>.
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="entryId">Запис цього довідника.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Один рядок на документ (вид <c>document</c>), перші <c>20</c>; <c>total</c> — усі видимі документи.
    /// Чужий або неіснуючий запис — <c>404 ECR-REG-0404</c>, а не «нуль документів».
    /// </remarks>
    [HttpGet("{code}/entries/{entryId:long}/usage")]
    [ProducesResponseType<UsageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UsageResponse>> EntryUsage(string code, long entryId, CancellationToken ct)
        => Ok(await getEntryUsage.HandleAsync(code, entryId, ct).ConfigureAwait(false));

    /// <summary>Створює або оновлює запис. Право <c>Registry.EditData</c>.</summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="dto">Опис запису.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// <c>Registry.EditData</c> і <c>Registry.EditDefinition</c> — різні права:
    /// змінювати значення і змінювати склад полів довідника може не той самий
    /// користувач.
    /// </remarks>
    [HttpPost("{code}/entries")]
    // ⛔ The response type is declared EXPLICITLY, and the body is a named record, not an
    // anonymous object. Otherwise the OpenAPI schema keeps an empty 200,
    // there is nothing to generate the client type from, and the client describes the response with a
    // handwritten interface — with a mistake in a field name that nobody
    // will see (`A7-16`, `A7-32`).
    [ProducesResponseType<RegistryEntryIdResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<RegistryEntryIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Upsert(
        string code, [FromBody] RegistryEntryUpsertDto dto, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dto);

        var isNew = dto.Id is null;
        // B167: losing to a concurrent identical request — retry in a fresh scope (RegistryWriteRetry), the response of the sequential retry.
        // ⚠ The lambda parameter is named like the handler: the EndpointCoverageTests guard (STATIC) sees a call of the same type.
        var result = await retry.RunAsync(upsert, upsert => upsert.HandleWithWarningsAsync(dto, code, ct)).ConfigureAwait(false);
        var id = result.Id;
        var body = new RegistryEntryIdResponse(id) { Warnings = result.Warnings };

        // 201 for a new entry, 200 for an update: the difference is visible to the client and
        // means whether a new Id appeared that will now sit in cells.
        // ⚠ One and the same NAMED record in both branches. Here stood an
        // anonymous `new { id }` for 201 — exactly what the comment above
        // warns against: the shape matched by chance, and the first rename of a
        // field would silently make 200 and 201 diverge.
        return isNew
            ? CreatedAtAction(nameof(Entries), new { code }, body)
            : Ok(body);
    }

    /// <summary>Ceiling of <c>baseVersions</c> of an import: 27 characters for a row, a million rows; the default of a form field is 4 MB.</summary>
    private const int MaxBaseVersionsLength = 32 * 1024 * 1024;

    /// <summary>
    /// Імпорт записів довідника з CSV. Право <c>Registry.EditData</c> (`BE-24`).
    /// </summary>
    /// <remarks>
    /// Звіт — завжди 200: помилки рядків є даними для того, хто імпортує.
    /// Хоч одна помилка або <c>dryRun</c> — не записано нічого. Стеля файлу —
    /// <c>Registries:ImportMaxBytes</c>. Колонки — коди полів ОПУБЛІКОВАНОГО
    /// опису плюс <c>code</c>; валідація значень — та сама, що при ручному
    /// редагуванні запису (<see cref="UpsertRegistryEntryHandler"/>).
    /// </remarks>
    /// <param name="code">Код довідника.</param>
    /// <param name="dryRun">Лише перевірка.</param>
    /// <param name="file">CSV у кодуванні UTF-8.</param>
    /// <param name="baseVersions">
    /// <c>baseVersions</c> from the check of this file (<c>dryRun=true</c>): a record that was changed since is left as it is and named in <c>conflicts</c>, the
    /// other rows are written. Without it the file is applied to the records as they are.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    [HttpPost("{code}/entries/import")]
    [RequestFormLimits(ValueLengthLimit = MaxBaseVersionsLength)]
    [ProducesResponseType<RegistryEntryImportReport>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ImportEntries(
        string code, [FromQuery] bool dryRun, IFormFile file, [FromForm] string? baseVersions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);

        var maxBytes = configuration.GetValue(
            "Registries:ImportMaxBytes", ImportRegistryEntriesHandler.DefaultMaxBytes);

        // Beyond the ceiling the file is not read — the handler will reject after the right check.
        var content = string.Empty;
        var notUtf8 = false;
        if (file.Length <= maxBytes)
        {
            // ⛔ L5-11: strict decoding. A file from Excel in cp1251 used to be read with the substitution character «�» and
            // Cyrillic was silently corrupted; now — 422 `entriesCsvNotUtf8` (after the right check in the handler).
            using var reader = new StreamReader(
                file.OpenReadStream(), new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true));
            try
            {
                content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            }
            catch (System.Text.DecoderFallbackException)
            {
                notUtf8 = true;
            }
        }

        // B167: losing to a concurrent identical file — retry in a fresh scope (RegistryWriteRetry): the report of the sequential retry.
        // dryRun writes nothing and does not conflict, so the retry does not apply to it.
        return Ok(await retry
            .RunAsync(importEntries, importEntries => importEntries.HandleAsync(code, content, file.Length, maxBytes, dryRun, ct, notUtf8, baseVersions))
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Один запис довідника цілком: назва всіма мовами й значення полів.
    /// Право <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="id">Запис.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="accessDocumentId">
    /// Документ, у якому показується назва запису: право <c>Registry.View</c> береться й з ролі на його проєкт - тоді без значень
    /// полів. Невидимий документ - 404.
    /// </param>
    /// <remarks>
    /// ⛔ X-03/R-04: форма правки запису відкривається з цієї відповіді, а не з
    /// рядка переліку, де назва лише однією мовою, а значень полів немає.
    /// </remarks>
    [HttpGet("{code}/entries/{id:long}")]
    [ProducesResponseType<RegistryEntryDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<RegistryEntryDetailDto>> Entry(
        string code, long id, CancellationToken ct, [FromQuery] long? accessDocumentId = null)
        => Ok(await getEntry.HandleAsync(code, id, ct, accessDocumentId).ConfigureAwait(false));

    /// <summary>Names of several registry entries, closed ones too, without field values. Permission <c>Registry.View</c>.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ids">Entries, at most 200. An entry that is not there is left out of the answer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="accessDocumentId">
    /// Document in which the names are shown: <c>Registry.View</c> also counts from a role on its project. A document that is not visible: 404.
    /// </param>
    [HttpGet("{code}/entries/names")]
    [ProducesResponseType<IReadOnlyList<RegistryEntryNameDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<RegistryEntryNameDto>>> EntryNames(
        string code, [FromQuery] long[] ids, CancellationToken ct, [FromQuery] long? accessDocumentId = null)
        => Ok(await getEntry.NamesAsync(code, ids ?? [], accessDocumentId, ct).ConfigureAwait(false));

    /// <summary>
    /// Змінює вікно дії запису. Право <c>Registry.EditData</c>.
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="id">Запис.</param>
    /// <param name="request">Нове вікно.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Запис не видаляється, а закривається датою: у комірці зберігається
    /// <c>Id</c>, і видалення зробило б історичні документи нечитабельними.
    /// </remarks>
    [HttpPost("{code}/entries/{id:long}/validity")]
    [ProducesResponseType<AffectedRowsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SetValidity(
        string code, long id, [FromBody] SetValidityRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // D01: a save of another person at the same moment is compared once more, in a fresh scope.
        var affected = await retry
            .RunAsync(setValidity, setValidity => setValidity.HandleAsync(code, id, request.From, request.To, ct, request.BaseVersion))
            .ConfigureAwait(false);

        // The number of affected rows is returned: whoever narrowed the window must
        // see the scale of the consequence, not just "ok".
        return Ok(new AffectedRowsResponse(affected));
    }

    /// <summary>
    /// Видаляє запис довідника. Право <c>Registry.EditData</c> (ФВ-8.6).
    /// </summary>
    /// <param name="code">Код довідника.</param>
    /// <param name="id">Запис.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Запис, на який посилаються дані, не видаляється — <c>409 ECR-REG-0409</c>
    /// з кількістю посилань у <c>details.references</c>. Клієнт у відповідь
    /// пропонує закрити запис датою (<c>POST …/validity</c>), а не повторює
    /// спробу: повтор дасть ту саму відмову, бо змінити треба не запит, а намір.
    /// <para>
    /// ⚠ <c>code</c> у шляху перевіряється обробником: запис чужого довідника —
    /// <c>404</c>, а не мовчазне видалення «бо id збігся».
    /// </para>
    /// </remarks>
    [HttpDelete("{code}/entries/{id:long}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteEntry(string code, long id, CancellationToken ct)
    {
        await deleteEntry.HandleAsync(code, id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Перемикає master-джерело <b>набору</b> довідників. Право <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Операція над НАБОРОМ, і сутності «група довідників» немає навмисно
    /// (<c>ФВ-13.10</c>): група — це факт одного перемикання, а не властивість
    /// довідника. Набір складає той, хто перемикає: він єдиний, хто знає, які
    /// довідники пов'язані <b>сьогодні</b>.
    ///
    /// ⚠ Усе або нічого: невідомий код у переліку відхиляє операцію цілком, а
    /// перевірка «немає відкритого періоду» робиться один раз на весь набір.
    /// Половина блоку в одному режимі, половина в іншому — гірше, ніж відмова.
    /// </remarks>
    [HttpPut("source-kind")]
    [ProducesResponseType<AffectedRowsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> SwitchSourceKind(
        [FromBody] SwitchSourceKindRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var changed = await switchSource
            .HandleAsync(request.RegistryCodes, request.SourceKind, request.Reason, ct)
            .ConfigureAwait(false);

        // ⚠ Returns how many REALLY changed, not the size of the set: the
        // set constantly contains registries that are already in the target mode,
        // and "switched 3" where one changed is untrue in the log.
        return Ok(new AffectedRowsResponse(changed));
    }
}

/// <summary>Запит на перемикання master-джерела набору довідників.</summary>
/// <param name="RegistryCodes">Коди довідників; порожній набір відхиляється.</param>
/// <param name="SourceKind">Нове джерело для всіх перелічених.</param>
/// <param name="Reason">
/// Причина. Обов'язкова: через рік питання «навіщо перемикали цей набір
/// разом» — єдине, на яке доведеться відповісти, і відповідь має бути в
/// журналі, а не в чиїйсь пам'яті.
/// </param>
public sealed record SwitchSourceKindRequest(
    IReadOnlyList<string> RegistryCodes,
    Ecr.Domain.Enums.RegistrySourceKind SourceKind,
    string Reason);

/// <summary>Запит на зміну вікна дії запису довідника.</summary>
/// <param name="From">Початок дії; <c>null</c> — без обмеження.</param>
/// <param name="To">Кінець дії; <c>null</c> — без обмеження.</param>
/// <param name="BaseVersion">
/// Version the dates were read with (<c>RegistryEntryDetailDto.Version</c>). A date of this save that was changed since is
/// <c>409 entryFieldsChanged</c>; <c>null</c> - not compared.
/// </param>
public sealed record SetValidityRequest(DateOnly? From, DateOnly? To, string? BaseVersion = null);

/// <summary>Нова версія опису довідника після збереження.</summary>
/// <param name="DefinitionVersion">Версія опису; росте від зміни складу полів і правил.</param>
public sealed record RegistryDefinitionVersionResponse(int DefinitionVersion);

/// <summary>Ідентифікатор запису довідника.</summary>
/// <param name="Id">Запис.</param>
public sealed record RegistryEntryIdResponse(long Id)
{
    /// <summary>
    /// Порушення правил довідника рівнів <c>Info</c>/<c>Warning</c> (RT-17a, §7.1): запис збережено, але
    /// правило не виконане. Порожньо — порушень немає. Рівень <c>Error</c> сюди не потрапляє — він
    /// відхиляє запис (<c>422 ECR-REG-4221</c>).
    /// </summary>
    public IReadOnlyList<Ecr.Application.Registries.Rules.RegistryRuleViolationDto> Warnings { get; init; } = [];
}

/// <summary>Скільки рядків зачепила операція.</summary>
/// <param name="AffectedRows">Кількість.</param>
public sealed record AffectedRowsResponse(int AffectedRows);
