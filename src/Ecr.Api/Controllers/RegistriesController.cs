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
    /// <param name="id">Registry identifier (<c>lookupRegistryDefId</c> of the column or field).</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="dto">Code, name in the catalog languages and temporality.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="code">Registry code.</param>
    /// <param name="asOf">Period date.</param>
    /// <param name="parentEntryId">Selected parent entry for the cascade.</param>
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
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="code">Registry code.</param>
    /// <param name="dto">Full state of the definition after the edit.</param>
    /// <param name="ct">Cancellation token.</param>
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

    /// <summary>Registry definition draft, if any. Right <c>Registry.View</c> (`BE-24`).</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="code">Registry code.</param>
    /// <param name="request">Full state of fields and rules, reason, draft version.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="code">Registry code.</param>
    /// <param name="request">Version of the draft being published.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Історія ОПИСУ, а не записів: зміни записів живуть у журналі комірок і
    /// в самих вікнах чинності. Питання, на яке відповідає цей маршрут, —
    /// «чому тут з'явилося це поле».
    /// </remarks>
    [HttpGet("{code}/history")]
    [ProducesResponseType<IReadOnlyList<RegistryHistoryEntryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<RegistryHistoryEntryDto>>> History(
        string code, CancellationToken ct)
        => Ok(await getHistory.HandleAsync(code, ct).ConfigureAwait(false));

    /// <summary>
    /// Де використано довідник. Право <c>Registry.EditDefinition</c> (`BE-24`).
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="code">Registry code.</param>
    /// <param name="entryId">Entry of this registry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Один рядок на документ (вид <c>document</c>), перші <c>20</c>; <c>total</c> — усі видимі документи.
    /// Чужий або неіснуючий запис — <c>404 ECR-REG-0404</c>, а не «нуль документів».
    /// </remarks>
    [HttpGet("{code}/entries/{entryId:long}/usage")]
    [ProducesResponseType<UsageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<UsageResponse>> EntryUsage(string code, long entryId, CancellationToken ct)
        => Ok(await getEntryUsage.HandleAsync(code, entryId, ct).ConfigureAwait(false));

    /// <summary>Creates or updates an entry. Right <c>Registry.EditData</c>.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="dto">Entry description.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// <param name="code">Registry code.</param>
    /// <param name="dryRun">Check only.</param>
    /// <param name="file">CSV in UTF-8 encoding.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("{code}/entries/import")]
    [ProducesResponseType<RegistryEntryImportReport>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ImportEntries(
        string code, [FromQuery] bool dryRun, IFormFile file, CancellationToken ct)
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
            .RunAsync(importEntries, importEntries => importEntries.HandleAsync(code, content, file.Length, maxBytes, dryRun, ct, notUtf8))
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Один запис довідника цілком: назва всіма мовами й значення полів.
    /// Право <c>Registry.View</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="id">Entry.</param>
    /// <param name="ct">Cancellation token.</param>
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

    /// <summary>
    /// Змінює вікно дії запису. Право <c>Registry.EditData</c>.
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="id">Entry.</param>
    /// <param name="request">New window.</param>
    /// <param name="ct">Cancellation token.</param>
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

        var affected = await setValidity
            .HandleAsync(code, id, request.From, request.To, ct)
            .ConfigureAwait(false);

        // The number of affected rows is returned: whoever narrowed the window must
        // see the scale of the consequence, not just "ok".
        return Ok(new AffectedRowsResponse(affected));
    }

    /// <summary>
    /// Видаляє запис довідника. Право <c>Registry.EditData</c> (ФВ-8.6).
    /// </summary>
    /// <param name="code">Registry code.</param>
    /// <param name="id">Entry.</param>
    /// <param name="ct">Cancellation token.</param>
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
    /// Switches the master source of a registry <b>set</b>. Right <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ An operation on a SET, and there is deliberately no "registry group" entity
    /// (<c>FR-13.10</c>): a group is the fact of one switch, not a property of a
    /// registry. The set is composed by whoever switches: they are the only one who knows which
    /// registries are linked <b>today</b>.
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

/// <summary>Request to switch the master source of a registry set.</summary>
/// <param name="RegistryCodes">Registry codes; an empty set is rejected.</param>
/// <param name="SourceKind">New source for all listed.</param>
/// <param name="Reason">
/// Причина. Обов'язкова: через рік питання «навіщо перемикали цей набір
/// разом» — єдине, на яке доведеться відповісти, і відповідь має бути в
/// журналі, а не в чиїйсь пам'яті.
/// </param>
public sealed record SwitchSourceKindRequest(
    IReadOnlyList<string> RegistryCodes,
    Ecr.Domain.Enums.RegistrySourceKind SourceKind,
    string Reason);

/// <summary>Request to change the validity window of a registry entry.</summary>
/// <param name="From">Validity start; <c>null</c> means unbounded.</param>
/// <param name="To">Validity end; <c>null</c> means unbounded.</param>
public sealed record SetValidityRequest(DateOnly? From, DateOnly? To);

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
