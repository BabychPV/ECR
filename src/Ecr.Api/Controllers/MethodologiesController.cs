using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>
/// Calculation methodologies: list, versions, formulas, publication, simulation.
/// </summary>
/// <remarks>
/// ⛔ The two halves of this controller answer different questions. Reading for
/// CALCULATION sees only the published (<c>GET /methodologies</c>), because calculating
/// with a draft is never allowed. Reading for EDITING sees drafts
/// (<c>GET /methodologies/{id}/versions</c>), because only they can be edited
/// (FR-9.15). Merging them into one route with a flag would mean that one
/// careless filter change lets an unfinished version into the report numbers.
/// </remarks>
[ApiController]
[Route("api/v1/methodologies")]
[Authorize]
public sealed class MethodologiesController(
    ListMethodologiesHandler listMethodologies,
    PublishMethodologyHandler publish,
    SimulateMethodologyHandler simulate,
    ListMethodologyVersionsHandler listVersions,
    CreateMethodologyVersionHandler createVersion,
    ListMethodologyFormulasHandler listFormulas,
    CreateMethodologyHandler createMethodology,
    ListMethodologyRulesHandler listRules,
    SaveMethodologyRuleHandler saveRule,
    ListMethodologyRequiredInputsHandler listRequiredInputs,
    ListDerivedRequiredInputsHandler listDerivedInputs,
    SaveMethodologyRequiredInputHandler saveRequiredInput,
    DeleteMethodologyRequiredInputHandler deleteRequiredInput,
    ListMethodologyTestCasesHandler listTests,
    SaveMethodologyTestCaseHandler saveTest,
    SetMethodologyModesHandler setModes,
    SetMethodologyRowActivityFilterHandler setRowActivityFilter,
    GetMethodologyTraceStepsHandler getTraceSteps,
    SetMethodologyTraceStepsHandler setTraceSteps,
    RenameMethodologyHandler rename,
    ListCalculationBindingsHandler listBindings,
    GetBindingSummaryHandler bindingSummary,
    GetBindingPageHandler bindingPage,
    SaveCalculationBindingHandler saveBinding,
    ListMethodologySubstancesHandler listSubstances,
    SaveMethodologySubstancesHandler saveSubstances,
    MethodologyVersionScope scope) : ControllerBase
{
    // ⛔ B-07 (UX pass, fourth round): every action with `{vid}` first
    // verifies that the version belongs to methodology `{id}` (`MethodologyVersionScope`,
    // right -> ownership). Handlers accept only `vid`, and without this
    // `{id}` in the route was decorative: formulas, publication, deletion and
    // constants of another methodology worked through any address.

    /// <summary>
    /// Заводить методологію-контейнер. Право <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="request">Код, назва, природа й група.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Дії не існувало, і це був корінь, а не незручність: <c>POST
    /// …/{id}/versions</c> вимагає ідентифікатора методології, брати який не
    /// було звідки. Увесь конфігуратор версій працював лише над тим, що завіз
    /// офлайновий генератор тестових даних.
    ///
    /// ⚠ Створюється саме КОНТЕЙНЕР, без жодної версії. Перша версія — окрема
    /// дія (<c>POST …/{id}/versions</c> з <c>copyFromVersionId = null</c>): у
    /// неї свій рівень драбини виразності і свої режими, і склеїти обидві дії
    /// означало б ухвалити ці рішення за методолога в момент, коли він ще навіть
    /// не назвав методологію.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<MethodologySummaryDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologySummaryDto>> Create(
        [FromBody] CreateMethodologyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await createMethodology
            .HandleAsync(request.Code, request.NameL10n, request.Kind, request.Group, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/methodologies/{created.Id}/versions", created);
    }

    /// <summary>Перелік методологій. Право <c>Calculation.View</c>.</summary>
    /// <param name="ids">Методології, які цікавлять.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Три осі версійності не змішуються (ФВ-13.2): версія визначення, вікно
    /// дії і версія даних. Остання тут не з'являється взагалі — вона живе в
    /// довідниках.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<MethodologyDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<MethodologyDto>>> List(
        [FromQuery] int[] ids, CancellationToken ct)
        => Ok(await listMethodologies.HandleAsync(ids ?? [], ct).ConfigureAwait(false));

    /// <summary>
    /// Усі версії методології, включно з чернетками. Право <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Саме тут видно те, чого не показує <c>GET /methodologies</c>: версію,
    /// яку ще не опублікували. Доти кнопка «Опублікувати» стояла в переліку
    /// для версій, яких той перелік не містив за побудовою.
    /// </remarks>
    [HttpGet("{id:int}/versions")]
    [ProducesResponseType<IReadOnlyList<MethodologyDraftVersionDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyDraftVersionDto>>> Versions(
        int id, CancellationToken ct)
        => Ok(await listVersions.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Створює версію-чернетку. Право <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="request">Номер версії і, за потреби, версія-джерело.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ **Єдиний спосіб змінити опубліковану версію** (ФВ-9.1): вона
    /// незмінна, бо на її числа посилаються вже подані форми. «Зміна» — це
    /// клон із власним вікном дії, і саме тому клонування є частиною
    /// редагування, а не зручністю.
    /// </remarks>
    [HttpPost("{id:int}/versions")]
    [ProducesResponseType<MethodologyDraftVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MethodologyDraftVersionDto>> CreateVersion(
        int id, [FromBody] CreateMethodologyVersionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await createVersion
            .HandleAsync(id, request.VersionNumber, request.CopyFromVersionId, request.Level, request.Engine, ct)
            .ConfigureAwait(false));
    }

    /// <summary>Формули версії. Право <c>Calculation.View</c>.</summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:int}/versions/{vid:int}/formulas")]
    [ProducesResponseType<IReadOnlyList<MethodologyFormulaDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyFormulaDto>>> Formulas(
        int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyFormulasHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listFormulas.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>Правила відбору рядків версії. Право <c>Calculation.View</c>.</summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Віддаються і ВИМКНЕНІ правила, на відміну від того, що бачить прогін:
    /// вимкнене правило, невидиме в редакторі, неможливо ні ввімкнути назад, ні
    /// назвати причиною порожнього розрахунку.
    /// </remarks>
    [HttpGet("{id:int}/versions/{vid:int}/rules")]
    [ProducesResponseType<IReadOnlyList<MethodologyRuleDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyRuleDto>>> Rules(
        int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyRulesHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listRules.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Записує правило відбору рядків. Право <c>Calculation.EditRule</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія-чернетка.</param>
    /// <param name="code">Код правила.</param>
    /// <param name="request">Предикат, пріоритет, активність.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Правило і прив'язка — РІЗНІ речі й обидві обов'язкові. Прив'язка
    /// (<c>PUT …/bindings/…</c>) каже, ЯКА таблиця і в яку колонку лягає число;
    /// правило — ЯКІ рядки цієї таблиці рахувати. Без правил
    /// <c>MethodologyResolver</c> не зіставляє жодного рядка, і перерахунок
    /// завершується успіхом, не порахувавши нічого.
    ///
    /// ⚠ Предикат СТРУКТУРОВАНИЙ, а не вираз (<c>Q-026</c>): діалект методологій
    /// посилань на комірки документів не має за побудовою, а третій діалект не
    /// створюється (<c>D-92</c>). «Уся таблиця» пишеться як <c>{}</c>.
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/rules/{code}")]
    [ProducesResponseType<MethodologyRuleDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyRuleDto>> SaveRule(
        int id, int vid, string code, [FromBody] SaveMethodologyRuleRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SaveMethodologyRuleHandler.Permission, ct).ConfigureAwait(false);

        // ✎ c11-10: the ban on manual editing of a script version is held by the handler - which also lets through the one exception (disabling
        // an existing rule with the same predicate), which the controller could not distinguish without reading the rule.
        return Ok(await saveRule
            .HandleAsync(vid, code, request.MatchJson, request.Priority, request.IsActive, ct)
            .ConfigureAwait(false));
    }

    /// <summary>Склад речовин версії. Право <c>Calculation.View</c>.</summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Порожній склад — законний стан (<c>200</c> з порожнім <c>items</c>); <c>404</c> — версії немає.
    /// </remarks>
    [HttpGet("{id:int}/versions/{vid:int}/substances")]
    [ProducesResponseType<MethodologySubstancesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologySubstancesDto>> Substances(int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologySubstancesHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listSubstances.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Замінює склад речовин версії-чернетки. Право <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія-чернетка.</param>
    /// <param name="request">Записи довідника речовин у порядку переліку.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Це набір, а не дельта: те, чого немає в запиті, зі складу прибирається (ідемпотентно). Речовини
    /// потрібні формі B (ключ константи <c>{ключ}_{код речовини}</c>) — без складу ітерація по речовинах
    /// порожня. Прибрати речовину, на яку звужена константа версії, не можна (<c>409 ECR-CALC-0409</c>).
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/substances")]
    [ProducesResponseType<MethodologySubstancesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologySubstancesDto>> SaveSubstances(
        int id, int vid, [FromBody] SaveMethodologySubstancesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SaveMethodologySubstancesHandler.Permission, ct).ConfigureAwait(false);
        await scope.RequireHandEditableAsync(vid, ct).ConfigureAwait(false);

        return Ok(await saveSubstances.HandleAsync(vid, request.SubstanceEntryIds, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Обов'язкові вхідні колонки версії. Право <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:int}/versions/{vid:int}/required-inputs")]
    [ProducesResponseType<IReadOnlyList<MethodologyRequiredInputDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyRequiredInputDto>>> RequiredInputs(
        int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyRequiredInputsHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listRequiredInputs.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// ✎ D-578: ВИВЕДЕНІ обов'язкові входи версії — поля, які читає її скрипт, з винятком методолога (Block/Warn/Optional), якщо
    /// він заведений у <c>required-inputs</c>. Лише читання; право <c>Calculation.View</c>. <c>status</c> ≠ <c>available</c> —
    /// автоматичного переліку немає (діє лише перелік методолога).
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:int}/versions/{vid:int}/derived-inputs")]
    [ProducesResponseType<DerivedRequiredInputsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DerivedRequiredInputsDto>> DerivedInputs(int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyRequiredInputsHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listDerivedInputs.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Заводить або змінює обов'язкову вхідну колонку. Право
    /// <c>Calculation.ManageRequiredInputs</c> (директива «обов'язкові вхідні
    /// колонки методології»).
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія-чернетка.</param>
    /// <param name="columnDefId">Колонка документа, обов'язкова як вхід.</param>
    /// <param name="request">Критичність і підказка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Окреме право від <c>Calculation.EditRule</c>/<c>EditFormula</c>
    /// навмисно: gate перед збереженням клітинки (<c>PatchCellsHandler</c>)
    /// застосовується до ВСІХ, хто вводить дані, а хто вирішує, ЯКІ колонки
    /// обов'язкові, — окрема, вужча відповідальність.
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/required-inputs/{columnDefId:int}")]
    [ProducesResponseType<MethodologyRequiredInputDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MethodologyRequiredInputDto>> SaveRequiredInput(
        int id, int vid, int columnDefId, [FromBody] SaveMethodologyRequiredInputRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SaveMethodologyRequiredInputHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await saveRequiredInput
            .HandleAsync(vid, columnDefId, request.Severity, request.HintL10n, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Прибирає обов'язкову вхідну колонку чернетки (✎ P-1124-1). Право <c>Calculation.ManageRequiredInputs</c> —
    /// те саме, що й запис.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія-чернетка.</param>
    /// <param name="columnDefId">Колонка вимоги.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpDelete("{id:int}/versions/{vid:int}/required-inputs/{columnDefId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRequiredInput(int id, int vid, int columnDefId, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, DeleteMethodologyRequiredInputHandler.Permission, ct).ConfigureAwait(false);
        await deleteRequiredInput.HandleAsync(vid, columnDefId, ct).ConfigureAwait(false);

        return NoContent();
    }
    /// <summary>Золотий набір версії. Право <c>Calculation.View</c>.</summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    [HttpGet("{id:int}/versions/{vid:int}/tests")]
    [ProducesResponseType<IReadOnlyList<MethodologyTestCaseDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<MethodologyTestCaseDto>>> Tests(
        int id, int vid, CancellationToken ct)
    {
        await scope.RequireAsync(id, vid, ListMethodologyTestCasesHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await listTests.HandleAsync(vid, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Записує тест золотого набору. Право <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія-чернетка.</param>
    /// <param name="code">Код тесту.</param>
    /// <param name="request">Вхід, очікувані виходи, допуск.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Не «тести заради тестів», а умова публікації (ФВ-9.12): порожній набір
    /// НЕ зелений, і версія без нього не публікується взагалі. Доки набір не було
    /// чим заповнити, опублікувати заведену з нуля методологію було неможливо в
    /// принципі — правило працювало, користі з нього не було.
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/tests/{code}")]
    [ProducesResponseType<MethodologyTestCaseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyTestCaseDto>> SaveTest(
        int id, int vid, string code, [FromBody] SaveMethodologyTestCaseRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SaveMethodologyTestCaseHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await saveTest
            .HandleAsync(vid, code, request.InputJson, request.ExpectedJson, request.Tolerance, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Задає режими обчислення версії-чернетки. Право <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія-чернетка.</param>
    /// <param name="request">Арифметика, календарна конвенція, обсяг журналу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Доти <c>SetModes</c> кликав лише <c>CloneAsDraft</c>, який ПЕРЕНОСИТЬ
    /// режими джерела: конструктор ставить <c>Legacy</c>/<c>Actual</c>, клон
    /// переносить, третього шляху не було. Тобто <c>NumericMode.Strict</c>
    /// увімкнути було неможливо в принципі — при тому, що саме він відрізняє
    /// <c>null</c> від тихого нуля при діленні на нуль (ФВ-9.14).
    ///
    /// ⚠ Обидва перші режими тихо змінюють УСІ числа версії, не змінивши жодної
    /// формули. Тому вони обов'язкові в diff публікації (<c>D-78</c>), а сама
    /// зміна — окрема дія, а не поле у створенні версії.
    /// </remarks>
    [HttpPut("{id:int}/versions/{vid:int}/modes")]
    [ProducesResponseType<MethodologyDraftVersionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MethodologyDraftVersionDto>> SaveModes(
        int id, int vid, [FromBody] SetMethodologyModesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, SetMethodologyModesHandler.Permission, ct).ConfigureAwait(false);

        return Ok(await setModes
            .HandleAsync(vid, request.NumericMode, request.CalendarMode, request.TraceLevel, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Ставить або знімає фільтр активності рядків методології («лише Running» для Land, D-425).
    /// Право <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="request">Фільтр <c>КОД_ДОВІДНИКА:КОД_ЗАПИСУ</c> або <c>null</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Змінює числа опублікованих версій без нової версії (фільтр живе на контейнері й не входить у
    /// <c>ContentHash</c>), тому право — <c>Calculation.Publish</c>. Перерахунок не запускається.
    /// </remarks>
    [HttpPut("{id:int}/row-activity-filter")]
    [ProducesResponseType<MethodologyRowActivityFilterDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyRowActivityFilterDto>> SetRowActivityFilter(
        int id, [FromBody] SetRowActivityFilterRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await setRowActivityFilter.HandleAsync(id, request.Filter, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Перейменовує методологію: одна назва для кожної мови (ms-rename). Право <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="request">Нова назва; порожня чи <c>null</c> — назвою стає код; до 200 символів після обрізки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Код не змінюється, нова версія не заводиться, перерахунок не запускається. Зміна — у журнал структурних змін.
    /// </remarks>
    [HttpPut("{id:int}/name")]
    [ProducesResponseType<MethodologyNameDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyNameDto>> Rename(
        int id, [FromBody] RenameMethodologyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await rename.HandleAsync(id, request.Name, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Прапор «трасувати проміжні кроки» методології (D-565). Право <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Саме за ним екран пояснення числа відрізняє «кроків не записано, бо трасування вимкнено» від «кроків немає».
    /// </remarks>
    [HttpGet("{id:int}/trace-steps")]
    [ProducesResponseType<MethodologyTraceStepsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologyTraceStepsDto>> TraceSteps(int id, CancellationToken ct)
        => Ok(await getTraceSteps.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Вмикає чи вимикає запис проміжних кроків трейсу методології (D-565, PERF-03). Право <c>Calculation.EditFormula</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="request">Нове значення прапора.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Прапор живе на контейнері й чисел не змінює (результати й входи пишуться однаково), тому без нової версії й
    /// публікації. Перерахунок не запускається: кроки з'являться в наступному прогоні. Зміна — у журнал структурних змін.
    /// </remarks>
    [HttpPut("{id:int}/trace-steps")]
    [ProducesResponseType<MethodologyTraceStepsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MethodologyTraceStepsDto>> SetTraceSteps(
        int id, [FromBody] SetTraceStepsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await setTraceSteps.HandleAsync(id, request.Enabled, ct).ConfigureAwait(false));
    }

    /// <summary>Bindings in short: the automatic part in numbers, exceptions and problems as lines. Permission <c>Calculation.View</c>.</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/bindings/summary")]
    [ProducesResponseType<BindingSummaryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BindingSummaryDto>> BindingSummary(int id, CancellationToken ct)
        => Ok(await bindingSummary.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>Bindings in pages, for the screen: search, kind and template version. Permission <c>Calculation.View</c>.</summary>
    /// <param name="id">Methodology.</param>
    /// <param name="search">Part of a table, column, output or condition.</param>
    /// <param name="state">Kind, as in the summary; an unknown one is a 422.</param>
    /// <param name="templateVersionId">Only this template version.</param>
    /// <param name="limit">Page size 1..500; 100 by default.</param>
    /// <param name="cursor">Cursor of the previous page.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{id:int}/bindings/page")]
    [ProducesResponseType<PagedResult<BindingRowDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PagedResult<BindingRowDto>>> BindingPage(
        int id, [FromQuery] string? search, [FromQuery] string? state, [FromQuery] int? templateVersionId,
        [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct)
        => Ok(await bindingPage
            .HandleAsync(
                id, new BindingListFilter(search, state, templateVersionId), new CursorRequest(limit == 0 ? 100 : limit, cursor), ct)
            .ConfigureAwait(false));

    /// <summary>Прив'язки методології до колонок. Право <c>Calculation.View</c>.</summary>
    /// <param name="id">Методологія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Прив'язка живе на МЕТОДОЛОГІЇ, а не на версії: вона переживає всі її
    /// версії одразу і клонуванням не копіюється. Тому маршрут без <c>vid</c>.
    /// </remarks>
    [HttpGet("{id:int}/bindings")]
    [ProducesResponseType<IReadOnlyList<CalculationBindingDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<CalculationBindingDto>>> Bindings(
        int id, CancellationToken ct)
        => Ok(await listBindings.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Прив'язує вихід методології до колонки документа. Право <c>Calculation.EditRule</c>.
    /// </summary>
    /// <param name="id">Методологія-джерело.</param>
    /// <param name="columnDefId">Колонка-приймач.</param>
    /// <param name="outputCode">Який вихід методології лягає в колонку.</param>
    /// <param name="request">Предикат звуження рядків і активність.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ <b>Головний блокер розрахунку.</b> <c>cfg.CalculationBinding</c> не
    /// створювало НІЩО — ні обробник, ні тест, — і наслідок був повністю
    /// мовчазний: <c>RecalculationJob</c> віддавав порожній перелік прив'язок,
    /// оркестратор одразу повертав порожній профіль, задача завершувалася
    /// <c>Succeeded</c> і не рахувала нічого. Порожній набір прив'язок помилкою
    /// не є, тож ані стан задачі, ані журнал про це не казали.
    ///
    /// ⛔ Адреса — трійка <c>(колонка, методологія, код виходу)</c>
    /// (<c>UQ_CalculationBinding</c>), тому дія одна: <c>PUT</c> створює і
    /// змінює. <c>TableDefId</c> у запиті НЕМАЄ — він виводиться з колонки: два
    /// поля про те саме розходяться мовчки, а прив'язка з чужою таблицею просто
    /// не спрацьовує.
    /// </remarks>
    [HttpPut("{id:int}/bindings/{columnDefId:int}/{outputCode}")]
    [ProducesResponseType<CalculationBindingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<CalculationBindingDto>> SaveBinding(
        int id, int columnDefId, string outputCode,
        [FromBody] SaveCalculationBindingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await saveBinding
            .HandleAsync(id, columnDefId, outputCode, request.MatchJson, request.IsActive, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Публікує версію методології. Право <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="vid">Версія.</param>
    /// <param name="request">Причина зміни і дата набуття чинності.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ <b>Найнебезпечніша операція в системі</b> (ФВ-9.6): вона тихо змінює
    /// числа у вже поданих формах. Тому обов'язкові: причина зміни (ФВ-14.7)
    /// і зелений тест (ФВ-9.12, інакше <c>ECR-CALC-0422</c>). Хто публікує,
    /// вирішує лише право <c>Calculation.Publish</c>: автор версії публікує її
    /// сам (<c>D-440</c>, чотири очі скасовано).
    /// </remarks>
    [HttpPost("{id:int}/versions/{vid:int}/publish")]
    [ProducesResponseType<MethodologyPublicationDiff>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<MethodologyPublicationDiff>> Publish(
        int id, int vid, [FromBody] PublishMethodologyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, PublishMethodologyHandler.Permission, ct).ConfigureAwait(false);

        // The RESULTS diff is returned to the client, not only written to the journal:
        // whoever has just published must see what exactly changed in the numbers.
        var diff = await publish
            .HandleAsync(vid, request.ChangeReason, request.EffectiveFrom, ct)
            .ConfigureAwait(false);

        return Ok(diff);
    }

    /// <summary>
    /// Прогін методології <b>без запису</b>. Право <c>Calculation.View</c>.
    /// </summary>
    /// <param name="id">Методологія.</param>
    /// <param name="request">Версія і період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Показує, що вийде, якщо опублікувати (ФВ-13.5). Нічого не зберігає:
    /// саме тому доступний із правом на перегляд, а не на публікацію.
    /// </remarks>
    [HttpPost("{id:int}/simulate")]
    [ProducesResponseType<SimulationResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SimulationResultDto>> Simulate(
        int id, [FromBody] SimulateMethodologyRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⚠ The same class as the routes with `{vid}` (B-07): the version is in the body here.
        await scope.RequireAsync(id, request.MethodologyVersionId, SimulateMethodologyHandler.Permission, ct)
            .ConfigureAwait(false);

        return Ok(await simulate
            .HandleAsync(request.MethodologyVersionId, request.PeriodKey, ct)
            .ConfigureAwait(false));
    }
}

/// <summary>Запит на публікацію версії методології.</summary>
/// <param name="ChangeReason">Причина зміни; обов'язкова і непорожня (ФВ-14.7).</param>
/// <param name="EffectiveFrom">
/// Дата набуття чинності. Обов'язкова: без неї невідомо, які періоди рахувати
/// цією версією, а які — попередньою.
/// </param>
public sealed record PublishMethodologyRequest(string ChangeReason, DateOnly? EffectiveFrom);

/// <summary>Запит на створення версії-чернетки.</summary>
/// <param name="VersionNumber">
/// Номер нової версії; унікальний у межах методології (<c>UQ_MethodologyVersion</c>).
/// </param>
/// <param name="CopyFromVersionId">
/// Версія-джерело. <c>null</c> — порожня чернетка; це законно лише для
/// методології, у якій ще нічого немає.
/// </param>
/// <param name="Level">
/// Рівень драбини виразності для ПОРОЖНЬОЇ чернетки. Клон бере рівень із
/// джерела: версія, що змінила рівень, — уже інша методологія, а не її нова
/// редакція (ФВ-9.2).
/// </param>
/// <param name="Engine">
/// Рушій ПОРОЖНЬОЇ чернетки (MS): <c>Script</c> — текст методології із заготовкою. Не вказано — <c>Script</c>.
/// <c>Formulas</c> відхиляється (<c>err.ECR-CALC-0422.formulaEngineRetired</c>): формульний авторинг виведено (P-1124-1,
/// 17.12). Клон рушія не змінює: бере його разом зі скриптом із джерела; клон формульної версії відхиляється.
/// </param>
public sealed record CreateMethodologyVersionRequest(
    string VersionNumber, int? CopyFromVersionId, CalculationLevel Level, MethodologyEngine? Engine = null);

/// <summary>Запит на заведення методології-контейнера.</summary>
/// <param name="Code">
/// Код, унікальний у системі: те, чим на методологію посилаються імпорти
/// (<c>!Name</c> через <c>calc.MethodologyImport</c>) і прив'язки.
/// </param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
/// <param name="Kind">
/// Природа методології. ⛔ Не описове поле: <c>Bespoke</c>-модулі правила
/// прив'язки не мають у принципі, а <c>Library</c> не рахує ні для кого — і саме
/// на цьому тримається перевірка публікації, яка доти була недосяжна.
/// </param>
/// <param name="Group">Група в переліку; <c>null</c> — поза групами.</param>
public sealed record CreateMethodologyRequest(
    string Code,
    Dictionary<string, string> NameL10n,
    MethodologyKind Kind,
    string? Group);

/// <summary>Запит на запис правила відбору рядків.</summary>
/// <param name="MatchJson">
/// Структурований предикат «колонка → очікуване значення»; <c>{}</c> — уся
/// таблиця. ⚠ Не вираз: діалект методологій посилань на комірки не має
/// (<c>Q-026</c>).
/// </param>
/// <param name="Priority">Менше значення — вищий пріоритет; перший збіг виграє (ФВ-13.4).</param>
/// <param name="IsActive">Вимкнене правило не бере участі ні в зіставленні, ні в матриці покриття.</param>
public sealed record SaveMethodologyRuleRequest(string MatchJson, int Priority, bool IsActive);

/// <summary>Запит на заміну складу речовин версії-чернетки.</summary>
/// <param name="SubstanceEntryIds">
/// Записи довідника речовин у порядку переліку; порожній перелік очищує склад, відсутній — 422.
/// </param>
public sealed record SaveMethodologySubstancesRequest(IReadOnlyList<long>? SubstanceEntryIds);

/// <summary>Запит на запис обов'язкової вхідної колонки.</summary>
/// <param name="Severity">Блокує чи лише попереджає збереження.</param>
/// <param name="HintL10n">
/// Текст поверх типового шаблону «Колонка «X» обов'язкова для методології «Y»»;
/// <c>null</c> — типового шаблону достатньо (ASK директиви «обов'язкові вхідні
/// колонки методології»).
/// </param>
public sealed record SaveMethodologyRequiredInputRequest(
    RequiredInputSeverity Severity, Dictionary<string, string>? HintL10n);

/// <summary>Запит на запис тесту золотого набору.</summary>
/// <param name="InputJson">Вхід прогону у формі <c>CalculationInput</c>.</param>
/// <param name="ExpectedJson">Очікувані виходи: <c>{"tons":12.5}</c>.</param>
/// <param name="Tolerance">
/// Допуск порівняння; нуль — точна рівність. ⚠ Потрібен саме тому, що числа
/// рахуються з округленням: очікувати побітової рівності означало б червоний
/// тест від зміни порядку доданків.
/// </param>
public sealed record SaveMethodologyTestCaseRequest(
    string InputJson, string ExpectedJson, decimal Tolerance);

/// <summary>Запит на зміну режимів обчислення версії-чернетки.</summary>
/// <param name="NumericMode">
/// Арифметика: <c>Legacy</c> відтворює числа чинної системи, <c>Strict</c>
/// віддає <c>null</c> там, де та мовчки давала нуль (ФВ-9.9, ФВ-9.14).
/// </param>
/// <param name="CalendarMode">Джерело тривалості періоду (ФВ-16.11).</param>
/// <param name="TraceLevel">Обсяг журналу обчислення (ФВ-9.13).</param>
public sealed record SetMethodologyModesRequest(
    NumericMode NumericMode, CalendarMode CalendarMode, TraceLevel TraceLevel);

/// <summary>Запит на фільтр активності рядків методології (D-425).</summary>
/// <param name="Filter"><c>КОД_ДОВІДНИКА:КОД_ЗАПИСУ</c>, наприклад <c>LAND_GENERIC_EQUIPSTATUS:Running</c>; <c>null</c> — зняти.</param>
public sealed record SetRowActivityFilterRequest(string? Filter);

/// <summary>Тіло <c>PUT /api/v1/methodologies/{id}/name</c> (ms-rename).</summary>
/// <param name="Name">Нова назва; порожня чи <c>null</c> — назвою стає код.</param>
public sealed record RenameMethodologyRequest(string? Name);

/// <summary>Тіло <c>PUT /api/v1/methodologies/{id}/trace-steps</c> (D-565).</summary>
/// <param name="Enabled"><c>true</c> — прогони методології пишуть проміжні кроки трейсу.</param>
public sealed record SetTraceStepsRequest(bool Enabled);

/// <summary>Запит на прив'язку виходу методології до колонки документа.</summary>
/// <param name="MatchJson">
/// Як звузити рядки таблиці; <c>{}</c> — усі. ⚠ Порожній рядок відхиляється: він
/// не збігається з жодним рядком, і прив'язка мовчки не спрацьовувала б.
/// </param>
/// <param name="IsActive">
/// Вимкнена прив'язка не бере участі в прогоні. Законна одразу: її заводять
/// наперед, поки методологію ще правлять.
/// </param>
public sealed record SaveCalculationBindingRequest(string MatchJson, bool IsActive);

/// <summary>Запит на симуляцію.</summary>
/// <param name="MethodologyVersionId">Версія, яку проганяємо.</param>
/// <param name="PeriodKey">Період, на даних якого проганяємо.</param>
public sealed record SimulateMethodologyRequest(int MethodologyVersionId, int PeriodKey);
