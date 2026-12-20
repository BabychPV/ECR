using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Ecr.Api.Security;
using Ecr.Domain.Entities.External;

namespace Ecr.Api.Controllers;

/// <summary>
/// Data sources: connection configuration (<c>BE-21</c>, FR-14.3).
/// </summary>
/// <remarks>
/// ⚠ Not to be confused with <c>/api/v1/sources</c>: that holds collection ENTITIES inside a source
/// (AF elements and attributes, FLERT tables) and collection runs. Here — the
/// connections themselves, from which those entities are taken.
///
/// ⛔ There is no secret field in any request body or any response. A direct
/// human decision on <c>Q15-06</c>: sources run under the Windows authentication of
/// the service account, there is no secret store in the application. The response
/// keeps <c>hasSecret</c> — a sign that the environment nevertheless
/// supplies a secret for this source.
/// </remarks>
[ApiController]
[Route("api/v1/data-sources")]
[Authorize]
[RejectTrashedSource(SourceDeletionKind.DataSource)] // ✎ L-review #1300 MED-4: in the trash — neither changed nor run
public sealed class DataSourcesController(
    ListDataSourcesHandler list,
    SaveDataSourceHandler save,
    TestDataSourceConnectionHandler test,
    TestDataSourceFormHandler testForm,
    BrowseSourceCatalogHandler catalog,
    ProbeSourcePathHandler probe,
    Ecr.Application.Sources.ReclassifySourceEntitiesHandler reclassify,
    Ecr.Application.Sources.ResolveSourceElementIdsHandler elementIds) : ControllerBase
{
    /// <summary>
    /// Перекласифікація наявних сутностей збору з'єднання на види <c>D-597</c> (DESIGN-PI-FLOW §1, AC-R).
    /// Право <c>Integration.Manage</c>.
    /// </summary>
    /// <param name="id">Connection (<c>ext.DataSource</c>).</param>
    /// <param name="apply"><c>false</c> (default) — report only; <c>true</c> — write in one transaction with a log.</param>
    /// <param name="revert">
    /// <c>true</c> — зворотний хід: кожен рядок не-<c>Element</c> повертається в <c>Element</c> без власника (причина
    /// <c>revert</c>); зайнята пара (<c>Element</c>, код) — <c>conflict</c>. Так само пробний, доки не <c>apply</c>.
    /// </param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ Чіпає лише рядки виду <c>Element</c>; уже класифіковані не змінює, нових рядків не створює. Каталог PI не
    /// прочитався — рядки <c>x|y</c> лишаються з причиною <c>catalogUnavailable</c>; зайнята цільова пара —
    /// <c>conflict</c>.
    /// </remarks>
    [HttpPost("{id:int}/entities/reclassify")]
    [ProducesResponseType<Ecr.Application.Sources.SourceEntityReclassifyReport>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Reclassify(
        int id, [FromQuery] bool? apply, [FromQuery] bool? revert, CancellationToken ct)
        => Ok(await reclassify.HandleAsync(id, apply ?? false, revert ?? false, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ all1217-pi-data-flow: звірка ID елементів AF сутностей збору з'єднання (імена AF не унікальні — збір читає за ID).
    /// Право <c>Integration.Manage</c>. Неоднозначні імена — стан <c>Ambiguous</c> з кандидатами (ID + шляхи) для вибору.
    /// </summary>
    /// <param name="id">Connection.</param>
    /// <param name="apply"><c>false</c> (default) — report only; <c>true</c> — write with a log.</param>
    /// <param name="ct">Cancellation.</param>
    [HttpPost("{id:int}/entities/element-ids")]
    [ProducesResponseType<Ecr.Application.Sources.SourceElementIdReport>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResolveElementIds(int id, [FromQuery] bool? apply, CancellationToken ct)
        => Ok(await elementIds.HandleAsync(id, apply ?? false, ct).ConfigureAwait(false));

    /// <summary>
    /// Каталог імен джерела для мапінгу (ФВ-13.13). Право <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// Без <c>path</c> — кореневі елементи; зі шляхом — дочірні елементи й
    /// атрибути елемента. Джерело не відповіло в межу
    /// <c>Integration:CatalogTimeoutSeconds</c> або лежить — <c>503 ECR-INT-0503</c>;
    /// відмовило в автентифікації — <c>502 ECR-INT-0502</c>.
    /// </remarks>
    [HttpGet("{id:int}/catalog")]
    [ProducesResponseType<SourceCatalogPage>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Catalog(
        int id,
        [FromQuery] string? path,
        [FromQuery] string? search,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken ct)
        => Ok(await catalog.HandleAsync(id, path, search, cursor, limit, ct).ConfigureAwait(false));

    /// <summary>
    /// «Перевірити конфігурацію» до першого збору (ФВ-13.17). Право <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Читає ОДНЕ значення тим самим адаптером, яким потім збиратимуть, і
    /// нічого не зберігає — на відміну від <c>POST …/collect</c>. Шляху немає
    /// в каталозі джерела — <c>404 ECR-INT-0404</c> з переліком найближчих
    /// імен (<c>suggestions</c>, до 5) серед елементів каталогу того самого
    /// рівня; джерело не відповіло в межу <c>Integration:CatalogTimeoutSeconds</c>
    /// або лежить — <c>503 ECR-INT-0503</c>; відмова в автентифікації —
    /// <c>502 ECR-INT-0502</c>.
    /// </remarks>
    [HttpPost("{id:int}/probe")]
    [ProducesResponseType<SourcePathProbeResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Probe(int id, [FromBody] ProbeDataSourceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await probe.HandleAsync(id, request.Path, ct).ConfigureAwait(false));
    }

    /// <summary>Перелік джерел. Право <c>Integration.View</c> або <c>Integration.Manage</c>.</summary>
    /// <remarks>
    /// ⚠ Віддаються і вимкнені джерела: екран, з якого джерело вмикають назад,
    /// без них показував би порожнє місце замість причини.
    /// </remarks>
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<DataSourceView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok(await list.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Заводить джерело. Право <c>Integration.Manage</c>.</summary>
    /// <remarks>
    /// Код зайнятий, назви немає, адреса задовга або несе облікові дані —
    /// <c>422 ECR-REQ-0422</c> ДО запису.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType<DataSourceView>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create([FromBody] SaveDataSourceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var created = await save
            .CreateAsync(
                request.Code ?? string.Empty, request.NameL10n, request.Transport, request.Endpoint,
                request.SecondaryEndpoint, request.Catalog, request.MaxParallel, request.SecretConfirmation?.Reveal(),
                Credentials(request), ct)
            .ConfigureAwait(false);

        return Created(new Uri("/api/v1/data-sources", UriKind.Relative), created);
    }

    /// <summary>Змінює джерело. Право <c>Integration.Manage</c>.</summary>
    /// <remarks>
    /// ⚠ Код не змінюється: на нього спираються сутності збору, і
    /// перейменування ключа виглядало б як правка підпису, а було б переїздом
    /// усієї конфігурації збору.
    ///
    /// ⛔ Нова адреса (транспорт, основна чи запасна адреса — правило в
    /// <c>DataSourceAddress</c>) джерела, під яке середовище дає секрет, без
    /// правильного <c>secretConfirmation</c> — <c>422
    /// err.ECR-REQ-0422.dataSourceSecretReentryRequired</c> ДО запису (S3). У
    /// журнал безпеки йдуть стара й нова адреса; секрет — ніколи.
    /// </remarks>
    [HttpPut("{id:int}")]
    [ProducesResponseType<DataSourceView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Update(
        int id, [FromBody] SaveDataSourceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⚠ `If-Match` with `rowVersion` is mandatory: missing — 422, someone else's version —
        // 409 ECR-JOB-0409. Read from the request, not `[FromHeader]` — the same
        // reason as in `CollectionSchedulesController`.
        var ifMatch = Request.Headers[HeaderNames.IfMatch].ToString();

        return Ok(await save
            .UpdateAsync(
                id, request.NameL10n, request.Transport, request.Endpoint, request.SecondaryEndpoint,
                request.Catalog, request.MaxParallel, request.IsActive, ifMatch, request.SecretConfirmation?.Reveal(),
                request.ConfirmEndpointChange, Credentials(request), ct)
            .ConfigureAwait(false));
    }

    /// <summary>Credentials from the body: missing fields — "do not change" (R-08).</summary>
    private static SourceCredentialsInput Credentials(SaveDataSourceRequest request)
        => new(request.AuthMode, request.UserName, request.Password, request.ClearPassword);

    /// <summary>
    /// Перевіряє з'єднання з джерелом. Право <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>200</c>, а не <c>202</c>: проба читає ОДИН рівень каталогу джерела
    /// і вкладається у відповідь — на відміну від збору, який іде по діапазону
    /// і тому віддає <c>jobId</c>.
    ///
    /// ⚠ Перевірка йде в журнал безпеки (без причини — source-test-hang); відмова джерела — це
    /// <c>{ ok: false, error, messageKey }</c>, а не помилка запиту. Проба цього ж
    /// джерела, яка вже виконується, — <c>409 ECR-JOB-0409</c>. Дедлайн перевірки —
    /// <c>Sources:TestTimeoutSeconds</c> (типово 90 с): за ним <c>{ ok: false, error: timeout,
    /// messageKey: integration.test.timeout, timeoutSeconds }</c>, навіть якщо драйвер джерела ще висить.
    ///
    /// ⛔ <c>error</c> — лише категорія (<c>auth</c>, <c>unreachable</c>,
    /// <c>tls</c>, <c>timeout</c>, <c>notConfigured</c>, <c>query</c>, <c>other</c>,
    /// <c>adapterNotRegistered</c>), <c>messageKey</c> — <c>integration.test.failed.{категорія}</c>.
    /// Сирий текст винятку — лише в серверному журналі (S3: інакше кнопка — сканер мережі).
    /// Джерело без запиту каталогу (FLERT, склад газу) перевіряється самим з'єднанням:
    /// <c>{ ok: true, entities: 0, messageKey: integration.test.connectedNoCatalog }</c>.
    /// </remarks>
    [HttpPost("{id:int}/test")]
    [ProducesResponseType<DataSourceTestResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Test(
        int id, [FromBody] TestDataSourceRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await test.HandleAsync(id, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Перевіряє з'єднання з НЕЗБЕРЕЖЕНИХ значень форми (P-1126-SRCCRED §13.1). Право <c>Integration.Manage</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Нічого не зберігає. Лише <c>PiSqlClient</c> і <c>Sql</c> (інакше <c>422 dataSourceTestTransport</c>); та сама
    /// валідація адреси, що при збереженні. Пароль — з тіла; збережений підставляється лише за <c>sourceId</c> при тій
    /// самій цілі й логіні, інакше <c>422 dataSourcePasswordReentryRequired</c>. Не більше 5 на хвилину на користувача
    /// (<c>429 tooManySourceTests</c>); після 3 відмов входу поспіль ціль на паузі 15 хв (<c>429 sourceTestTargetPaused</c>).
    /// Відповідь — як у <c>POST …/{id}/test</c>: лише категорія; у журналі безпеки — без адреси й пароля.
    /// </remarks>
    [RejectTrashedSource(SourceDeletionKind.DataSource, Body = "SourceId")]
    [HttpPost("test-connection")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting(Ecr.Api.Security.SourceTestRateLimitPolicy.PolicyName)]
    [ProducesResponseType<DataSourceTestResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> TestConnection(
        [FromBody] TestDataSourceConnectionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await testForm.HandleAsync(
            new DataSourceFormTest(
                request.SourceId, request.Transport, request.Endpoint, request.SecondaryEndpoint, request.Catalog,
                request.AuthMode, request.UserName, request.Password),
            ct).ConfigureAwait(false));
    }
}

/// <summary>Тіло створення і зміни джерела.</summary>
/// <remarks>
/// ⛔ There is deliberately no "set secret" field here (<c>Q15-06</c>).
/// <c>SecretConfirmation</c> is different: proof of knowing the secret set in
/// the environment, when it would go to a new address (S3). It is only compared.
/// </remarks>
/// <param name="Code">Source code; ignored on change.</param>
/// <param name="NameL10n">Name in the catalog languages; at least one language.</param>
/// <param name="Transport">Transport: <c>PiWebApi</c>, <c>PiSqlClient</c>, <c>Sql</c>.</param>
/// <param name="Endpoint">Address or connection string — without credentials.</param>
/// <param name="SecondaryEndpoint">Secondary address; <c>null</c> — none.</param>
/// <param name="Catalog">Source catalog or database.</param>
/// <param name="MaxParallel">Ceiling on parallel calls; <c>null</c> — default.</param>
/// <param name="IsActive">Whether to collect from the source; ignored on create.</param>
/// <param name="SecretConfirmation">
/// Повторно введений секрет джерела. Обов'язковий, лише коли в середовищі
/// заданий секрет під це джерело і адреса нова (створення або зміна
/// транспорту, основної чи запасної адреси); інакше ігнорується. Не
/// зберігається й не повертається.
/// </param>
/// <param name="ConfirmEndpointChange">
/// Явне підтвердження зміни адреси джерела з Windows-автентифікацією (секрету
/// немає або він <c>Negotiate</c>): без нього — <c>422
/// err.ECR-REQ-0422.dataSourceEndpointChangeUnconfirmed</c>. Для джерел із
/// секретом ігнорується; при створенні не потрібне.
/// </param>
/// <param name="AuthMode">
/// Як джерело входить у систему (P-1126-SRCCRED): <c>Windows</c> — обліковий запис служби ECR, <c>UserPassword</c> —
/// логін і пароль нижче (лише <c>PiSqlClient</c> і <c>Sql</c>). <c>null</c> — не змінювати (клієнт, що не знає поля).
/// </param>
/// <param name="UserName">Логін джерела, 1..256 символів; <c>null</c> — не змінювати.</param>
/// <param name="Password">
/// ⛔ Лише запис: пароль джерела. <c>null</c> або порожній — не змінювати. Шифрується перед записом і НЕ повертається
/// ніколи — у відповіді лише <c>hasPassword</c>.
/// </param>
/// <param name="ClearPassword">Стерти збережений пароль (як <c>clearPassword</c> у SMTP).</param>
public sealed record SaveDataSourceRequest(
    string? Code,
    IReadOnlyDictionary<string, string>? NameL10n,
    ExternalTransport Transport,
    string? Endpoint,
    string? SecondaryEndpoint = null,
    string? Catalog = null,
    int? MaxParallel = null,
    bool IsActive = true,
    SecretString? SecretConfirmation = null,
    bool ConfirmEndpointChange = false,
    SourceAuthMode? AuthMode = null,
    string? UserName = null,
    SecretString? Password = null,
    bool ClearPassword = false);

/// <summary>Тіло перевірки з'єднання.</summary>
/// <param name="Reason">
/// ⚠ Застаріле (source-test-hang, 2026-12-09): причина більше не вводиться і не пишеться в журнал безпеки. Поле
/// лишається необов'язковим, щоб старий клієнт не отримав 400; значення ігнорується. Буде прибране з контракту.
/// </param>
public sealed record TestDataSourceRequest(string? Reason = null);

/// <summary>Тіло проби конфігурації мапінгу (ФВ-13.17).</summary>
/// <param name="Path">Шлях мапінгу в джерелі, від 1 до 500 символів.</param>
public sealed record ProbeDataSourceRequest(string? Path);

/// <summary>
/// Тіло перевірки з'єднання з НЕЗБЕРЕЖЕНИХ значень форми (<c>POST /api/v1/data-sources/test-connection</c>,
/// P-1126-SRCCRED §13.1). Нічого не зберігає.
/// </summary>
/// <param name="SourceId">
/// Джерело, чий збережений пароль можна підставити, — лише коли ціль (транспорт, адреси, логін) не змінилася;
/// <c>null</c> — нове з'єднання.
/// </param>
/// <param name="Transport">Transport: only <c>PiSqlClient</c> and <c>Sql</c> are checked from the body.</param>
/// <param name="Endpoint">Connection string — without credentials (the same validation as on save).</param>
/// <param name="SecondaryEndpoint">Secondary address; <c>null</c> — none.</param>
/// <param name="Catalog">Source catalog or database.</param>
/// <param name="AuthMode">How to sign in: <c>Windows</c> or <c>UserPassword</c>.</param>
/// <param name="UserName">Login for <c>UserPassword</c>.</param>
/// <param name="Password">⛔ Write-only: the password from the form; not stored, not returned, not written to the log.</param>
/// <param name="Reason">⚠ Deprecated (source-test-hang): optional and ignored — see <see cref="TestDataSourceRequest"/>.</param>
public sealed record TestDataSourceConnectionRequest(
    int? SourceId,
    ExternalTransport Transport,
    string? Endpoint,
    string? SecondaryEndpoint = null,
    string? Catalog = null,
    SourceAuthMode AuthMode = SourceAuthMode.Windows,
    string? UserName = null,
    SecretString? Password = null,
    string? Reason = null);
