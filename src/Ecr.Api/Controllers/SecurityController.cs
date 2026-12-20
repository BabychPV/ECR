using System.Globalization;
using System.Security.Claims;
using Ecr.Api.Auth;
using Ecr.Application.Common;
using Ecr.Application.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Controllers;

/// <summary>Roles, users, simulation, password change.</summary>
[ApiController]
[Route("api/v1")]
[Authorize]
public sealed class SecurityController(
    ListRolesHandler listRoles,
    ListPermissionsHandler listPermissions,
    CreateRoleHandler createRole,
    RenameRoleHandler renameRole,
    DeleteRoleHandler deleteRole,
    CloneRoleHandler cloneRole,
    ListUsersHandler listUsers,
    CreateUserHandler createUser,
    StartSimulationHandler startSimulation,
    EndSimulationHandler endSimulation,
    ChangePasswordHandler changePassword,
    Ecr.Application.Security.ListResourceGrantsHandler listGrants,
    Ecr.Application.Security.ReplaceResourceGrantsHandler replaceGrants,
    Ecr.Application.Security.SetReceivesAlertsHandler setAlerts,
    Ecr.Application.Security.ListUserRolesHandler listUserRoles,
    Ecr.Application.Security.ReplaceUserRolesHandler replaceRoles,
    Ecr.Application.Security.SetUserEmailHandler setEmail,
    Ecr.Application.Security.GetAccessDiagnosticsHandler accessDiagnostics,
    Ecr.Application.Security.GetEffectiveAccessHandler effectiveAccess,
    Ecr.Application.Security.ResetUserPasswordHandler resetPassword,
    Ecr.Application.Security.SetUserLockHandler setLock,
    Ecr.Application.Security.CorrectWindowsSidHandler correctSid,
    Ecr.Application.Security.PreviewRolePermissionsHandler previewRolePermissions,
    Ecr.Application.Security.ReplaceRolePermissionsHandler replaceRolePermissions,
    Ecr.Domain.Abstractions.IClock clock,
    ICurrentUser currentUser) : ControllerBase
{
    /// <summary>
    /// Звідки взялися (або не взялися) ролі ВЛАСНОГО запису. Права не потребує.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ The endpoint exists because a role model failure on a live domain
    /// <b>is indistinguishable from a healthy system</b>: a person signs in, sees
    /// empty lists and concludes there is no data. Here they see their SID,
    /// all group SIDs from their ticket, which of them gave roles and which did not.
    ///
    /// ⚠ Права не потребує НАВМИСНО: вимагати <c>Security.ManageUsers</c> на
    /// власні групи означало б лишити без відповіді саме тих, заради кого
    /// маршрут заведений, — рядових співробітників без жодного права. Чужі
    /// SID цим шляхом не віддаються: суб'єкт завжди сам викликач.
    /// </remarks>
    [HttpGet("security/my-groups")]
    [ProducesResponseType<Ecr.Application.Security.AccessDiagnosticsView>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MyGroups(CancellationToken ct)
        => Ok(await accessDiagnostics.HandleAsync(subjectUserId: null, ct).ConfigureAwait(false));

    /// <summary>
    /// Те саме про ЧУЖИЙ запис. Право <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="id">Account whose access we explain.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Needed so an administrator can answer "why do I have no
    /// access" <b>without signing in as the person</b>: simulation (`FR-6.16a`) is
    /// too heavy for that — it writes the session to the audit and shows other people's data, while
    /// the question concerns assignments alone.
    ///
    /// ⛔ Членство в групах приходить із квитка (`ФВ-6.15a`), а квитка чужої
    /// сесії в нас немає (`P-02`) — відповідь каже про це прямо
    /// (<c>groupsFromTicket: false</c>) і натомість перелічує, які групи
    /// взагалі щось дають. Мовчазний порожній перелік читався б як «людина ні
    /// в яких групах не перебуває», і це була б неправда.
    /// </remarks>
    [HttpGet("security/users/{id:int}/groups")]
    [ProducesResponseType<Ecr.Application.Security.AccessDiagnosticsView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UserGroups(int id, CancellationToken ct)
        => Ok(await accessDiagnostics.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Розріз «ресурс → підсумковий рівень → який грант якої ролі його дав» (ФВ-6.16, D-220).
    /// Право <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="id">Обліковий запис, доступ якого пояснюємо.</param>
    /// <param name="resource">
    /// Ресурс: <c>Registry:{id}</c>, <c>Project:{id}</c>, <c>Sheet:{id}</c>, <c>Table:{id}</c> або <c>Column:{id}</c>.
    /// </param>
    /// <param name="projectId">Project whose template contains the sheet, table or column (mandatory for them).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Нічого не вирішує: підсумковий рівень дає той самий профіль доступу, що й усі рішення,
    /// а внески (роль, призначення, область, заборона) лише пояснюють його. Для аркуша, таблиці й колонки
    /// відповідь несе <c>caveat</c>: стан документа й звуження періодами не враховано.
    /// </remarks>
    [HttpGet("security/users/{id:int}/effective-access")]
    [ProducesResponseType<Ecr.Application.Security.EffectiveAccessView>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UserEffectiveAccess(
        int id, [FromQuery] string? resource, [FromQuery] int? projectId, CancellationToken ct)
        => Ok(await effectiveAccess.HandleAsync(id, resource, projectId, ct).ConfigureAwait(false));

    /// <summary>Перелік ролей. Право <c>Security.ManageRoles</c>.</summary>
    [HttpGet("roles")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.RoleView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListRoles(CancellationToken ct)
        // Dangerous rights are returned as a SEPARATE list: they are deliberately not
        // part of composite roles, and the administrator must see the difference (FR-6.12, D-40).
        => Ok(await listRoles.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Повний каталог системних прав, включно з тими, яких не має жодна роль.
    /// Право <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ До появи цього маршруту клієнт складав перелік прав перетином того,
    /// що вже оголошено в наявних ролях: право без жодного носія не можна було
    /// призначити НІКОМУ — форма створення ролі його просто не показувала
    /// (директива №11, трек T2, `#19`).
    /// </remarks>
    [HttpGet("permissions")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.PermissionCatalogItem>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListPermissions(CancellationToken ct)
        => Ok(await listPermissions.HandleAsync(ct).ConfigureAwait(false));

    /// <summary>Створює роль. Право <c>Security.ManageRoles</c>.</summary>
    [HttpPost("roles")]
    [ProducesResponseType<Contracts.RoleIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateRole([FromBody] CreateRoleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var roleId = await createRole
            .HandleAsync(request.Code, request.NameL10n, request.PermissionCodes, ct)
            .ConfigureAwait(false);

        return Created($"/api/v1/roles/{roleId}", new Contracts.RoleIdResponse(roleId));
    }

    /// <summary>
    /// Клонує роль: новий код і копія набору прав. Право <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>⚠ Гранти й призначення не копіюються — лише права.</remarks>
    [HttpPost("roles/{id:int}/clone")]
    [ProducesResponseType<Contracts.RoleIdResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CloneRole(int id, [FromBody] RenameRoleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var roleId = await cloneRole.HandleAsync(id, request.Code, request.NameL10n, ct).ConfigureAwait(false);

        return Created($"/api/v1/roles/{roleId}", new Contracts.RoleIdResponse(roleId));
    }

    /// <summary>Перейменовує роль. Право <c>Security.ManageRoles</c>.</summary>
    /// <remarks>
    /// ⛔ Вбудована роль із сіду і зайнятий код — <c>409 ECR-SEC-0409</c>.
    /// </remarks>
    [HttpPut("roles/{id:int}/code")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RenameRole(int id, [FromBody] RenameRoleRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await renameRole.HandleAsync(id, request.Code, request.NameL10n, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Видаляє роль. Право <c>Security.ManageRoles</c>.</summary>
    /// <remarks>
    /// ⛔ Роль із призначеннями чи грантами — <c>409 ECR-SEC-0409</c> з
    /// кількостями в <c>details</c> (<c>assignments</c>, <c>grants</c>);
    /// вбудована роль — той самий код з іншим <c>messageKey</c>.
    /// </remarks>
    [HttpDelete("roles/{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRole(int id, CancellationToken ct)
    {
        await deleteRole.HandleAsync(id, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Ресурсні гранти ролі. Право <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Без цих двох маршрутів система не показує даних НІКОМУ (`A7-22`):
    /// доступ до проєкту, аркуша чи таблиці вимагає гранта, а створити грант
    /// не було чим. Права відповідають на питання «що людина вміє», гранти —
    /// «до чого саме»; без другої відповіді перша нічого не відкриває.
    ///
    /// ⚠ Версія набору — у заголовку <c>ETag</c> (тіло лишається масивом, щоб
    /// не ламати наявних споживачів); її повертають у <c>If-Match</c> на
    /// <c>PUT</c>.
    /// </remarks>
    [HttpGet("roles/{id:int}/grants")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.ResourceGrantDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListGrants(int id, CancellationToken ct)
    {
        var grants = await listGrants.HandleAsync(id, ct).ConfigureAwait(false);

        Response.Headers[Microsoft.Net.Http.Headers.HeaderNames.ETag] =
            $"\"{Ecr.Application.Security.ResourceGrantsVersion.Of(grants)}\"";

        return Ok(grants);
    }

    /// <summary>
    /// Код і назва всіх проєктів — для видачі грантів і області призначення
    /// ролі (ФВ-6.14). Право <c>Security.ManageRoles</c> або <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ D-207 п.2 (рішення людини 2026-09-29, варіант B): адміністратор
    /// безпеки без грантів на проєкти не бачив жодного проєкту і не міг видати
    /// на нього грант. Тут — лише <c>id</c>, <c>code</c>, <c>nameL10n</c>:
    /// жодних станів, періодів чи документів; дані проєкту лишаються за грантами.
    /// Право глобальне — роль з областю дії (ФВ-6.14) його не дає.
    /// ✎ 2026-09-29: досить і <c>Security.ManageUsers</c> — форма ролей
    /// користувача вибирає з цього довідника область дії.
    /// </remarks>
    [HttpGet("security/projects")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.GrantableProject>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GrantableProjects(CancellationToken ct)
        => Ok(await listGrants.ListProjectsAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Проєкт, код і назва аркушів чинної версії шаблону кожного проєкту — для
    /// області призначення ролі за аркушами (D-214). Право
    /// <c>Security.ManageRoles</c> або <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Лише ідентичність аркуша — ні таблиць, ні колонок, ні даних; та сама
    /// межа, що й у <c>GET /security/projects</c>. Видалені аркуші — ні.
    /// </remarks>
    [HttpGet("security/project-sheets")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.GrantableSheet>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GrantableSheets(CancellationToken ct)
        => Ok(await listGrants.ListProjectSheetsAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Замінює набір грантів ролі цілком. Право <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Саме заміна набору, а не правка по одному: гранти — це відповідь на
    /// питання «що покриває роль», і вона має бути видима одним поглядом.
    /// Часткові правки лишають стан, у якому джерело доступу не відновлюється.
    ///
    /// ⛔ <c>If-Match</c> із <c>ETag</c> відповіді <c>GET</c>: набір змінили
    /// після читання — <c>409 ECR-SEC-0409</c> (актуальна версія в
    /// <c>details.version</c>), а не мовчазне затирання чужої правки. Без
    /// заголовка — <c>422 ECR-REQ-0422</c> (<c>err.ECR-REQ-0422.roleGrantsIfMatch</c>).
    /// Нова версія — у <c>ETag</c> відповіді <c>204</c>.
    /// </remarks>
    [HttpPut("roles/{id:int}/grants")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceGrants(
        int id, [FromBody] ReplaceGrantsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();

        var version = await replaceGrants.HandleAsync(id, request.Grants, ifMatch, ct).ConfigureAwait(false);

        Response.Headers[Microsoft.Net.Http.Headers.HeaderNames.ETag] = $"\"{version}\"";

        return NoContent();
    }

    /// <summary>
    /// Попередній перегляд зміни набору прав ВЛАСНОЇ ролі: додані й прибрані права, небезпечні серед доданих,
    /// носії (користувачі з підсумковим доступом до → після, групи) і версія чинного набору. Нічого не змінює.
    /// Право <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Рішення людини 08.11 ((v)). Вбудована роль — <c>409 ECR-SEC-0409</c>
    /// (<c>err.ECR-SEC-0409.roleBuiltInPermissions</c>); невідоме право — <c>404 ECR-SEC-0404</c>.
    /// </remarks>
    [HttpPost("roles/{id:int}/permissions/preview")]
    [ProducesResponseType<Ecr.Application.Security.RolePermissionsPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> PreviewRolePermissions(
        int id, [FromBody] RolePermissionsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Ok(await previewRolePermissions.HandleAsync(id, request.PermissionCodes, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Замінює набір прав ВЛАСНОЇ ролі цілком. Право <c>Security.ManageRoles</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>If-Match</c> з <c>version</c> попереднього перегляду: набір змінили після читання — <c>409
    /// ECR-SEC-0409</c> (<c>err.ECR-SEC-0409.permissionsStale</c>, актуальна версія в <c>details.version</c>); без
    /// заголовка — <c>422 ECR-REQ-0422</c> (<c>err.ECR-REQ-0422.rolePermissionsIfMatch</c>). Додане небезпечне право без
    /// <c>confirmDangerous: true</c> — <c>409</c> (<c>err.ECR-SEC-0409.dangerousPermissionsNeedConfirmation</c>).
    /// Вбудована роль — <c>409</c> (<c>roleBuiltInPermissions</c>); зняття <c>Security.ManageUsers</c> в останнього
    /// носія — <c>409</c> (<c>roleKeepsLastAdministrator</c>). Нова версія — у <c>ETag</c> відповіді <c>204</c>.
    /// </remarks>
    [HttpPut("roles/{id:int}/permissions")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceRolePermissions(
        int id, [FromBody] ReplaceRolePermissionsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var ifMatch = Request.Headers[Microsoft.Net.Http.Headers.HeaderNames.IfMatch].ToString();

        var version = await replaceRolePermissions
            .HandleAsync(id, request.PermissionCodes, request.ConfirmDangerous, ifMatch, ct)
            .ConfigureAwait(false);

        Response.Headers[Microsoft.Net.Http.Headers.HeaderNames.ETag] = $"\"{version}\"";

        return NoContent();
    }

    /// <summary>Перелік користувачів. Право <c>Security.ManageUsers</c>.</summary>
    [HttpGet("users")]
    [ProducesResponseType<Ecr.Application.Common.PagedResult<Ecr.Application.Security.UserView>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListUsers(
        [FromQuery] int limit, [FromQuery] string? cursor, CancellationToken ct)
    {
        // ⛔ The `page.IsValid` check moved to `ListUsersHandler`: here stood
        // `BadRequest(new { error = "limit out of range 1..N" })` — plain
        // JSON bypassing `ExceptionHandlingMiddleware`, a Ukrainian sentence and no
        // error code. The handler throws `ECR-REQ-0422` with a sentence from the catalog,
        // and the controller stays what it should be — delegation.
        var page = new CursorRequest(limit == 0 ? 50 : limit, cursor);

        // ⛔ The password hash and salt do not leave the store: the UserView projection
        // does not have them by construction, not because "they were not added" (FR-6.11).
        return Ok(await listUsers.HandleAsync(page, clock.UtcNow, ct).ConfigureAwait(false));
    }

    /// <summary>Створює користувача. Право <c>Security.ManageUsers</c>.</summary>
    [HttpPost("users")]
    [ProducesResponseType<Contracts.UserIdResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var provider = string.Equals(request.Provider, "Windows", StringComparison.OrdinalIgnoreCase)
            ? Ecr.Domain.Enums.AuthProvider.Windows
            : Ecr.Domain.Enums.AuthProvider.Local;

        var userId = await createUser
            .HandleAsync(
                request.UserName, request.DisplayName ?? request.UserName, provider,
                request.Sid, request.InitialPassword, request.RoleCodes ?? [], request.Email, ct)
            .ConfigureAwait(false);

        // ⛔ The response contains neither the password nor its hash — only the identifier.
        return Created($"/api/v1/users/{userId}", new Contracts.UserIdResponse(userId));
    }

    /// <summary>Ролі користувача. Право <c>Security.ManageUsers</c>.</summary>
    [HttpGet("users/{id:int}/roles")]
    [ProducesResponseType<IReadOnlyList<string>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<string>>> UserRoles(int id, CancellationToken ct)
        => Ok(await listUserRoles.HandleAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Особисті призначення ролей користувача з межами й областю дії (ФВ-6.14).
    /// Право <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="id">User.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ <c>scope: null</c> — роль діє в усіх проєктах; порожній
    /// <c>scope.projects</c> — збережена область не розбирається, роль не діє
    /// ніде. Групові призначення — <c>GET /security/group-assignments</c>.
    /// </remarks>
    [HttpGet("users/{id:int}/role-assignments")]
    [ProducesResponseType<IReadOnlyList<Ecr.Application.Security.UserRoleAssignmentView>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UserRoleAssignments(int id, CancellationToken ct)
        => Ok(await listUserRoles.ListAssignmentsAsync(id, ct).ConfigureAwait(false));

    /// <summary>
    /// Замінює набір ролей користувача. Право <c>Security.ManageUsers</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Способу призначити роль наявному користувачеві не існувало взагалі:
    /// ролі видавалися лише при створенні, а форма створення надсилала
    /// порожній перелік. Обліковий запис виходив працездатним на вигляд і
    /// безправним насправді.
    ///
    /// ⚠ Заміна НАБОРОМ, а не «додати/прибрати»: набір ролей і є
    /// повноваженнями людини, і бачити його треба цілком.
    /// </remarks>
    [HttpPut("users/{id:int}/roles")]
    [ProducesResponseType<Contracts.AffectedRolesResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ReplaceUserRoles(
        int id, [FromBody] ReplaceUserRolesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var count = await replaceRoles
            .HandleAsync(id, request.RoleCodes, request.Validity, request.Scopes, ct)
            .ConfigureAwait(false);

        return Ok(new Contracts.AffectedRolesResponse(count));
    }

    /// <summary>
    /// Задає адресу користувача для сповіщень. Право <c>Security.ManageUsers</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Поле існувало від Етапу 3 і не присвоювалося ніде, тож
    /// <c>NotificationJob</c> завжди отримував порожній перелік адресатів —
    /// сповіщення (<c>ФВ-12</c>) не надходили нікому.
    ///
    /// ⚠ Порожня адреса ЗНІМАЄ і прапорець алертів: прапорець без пошти
    /// виглядав би як налаштований адресат, якому нічого не надсилається.
    /// </remarks>
    [HttpPut("users/{id:int}/email")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetUserEmail(
        int id, [FromBody] SetUserEmailRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setEmail.HandleAsync(id, request.Email, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Вмикає або вимикає отримання алертів. Право <c>Security.ManageUsers</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Адресати алертів — дані, а не конфігурація (`D-125`): перелік у
    /// змінних оточення довелося б міняти розгортанням щоразу, коли хтось іде
    /// у відпустку.
    /// </remarks>
    [HttpPut("users/{id:int}/alerts")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SetAlerts(
        int id, [FromBody] SetAlertsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setAlerts.HandleAsync(id, request.ReceivesAlerts, ct).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>Скидає пароль локального запису на разовий. Право <c>Security.ManageUsers</c> (BE-12).</summary>
    /// <remarks>
    /// Пароль задає адміністратор; у відповіді його немає. Далі — <c>MustChangePassword</c>,
    /// сесії цілі обриваються. Власний запис і останній адміністратор — <c>409 ECR-SEC-0409</c>,
    /// доменний запис — <c>422 ECR-USR-0422</c>, коротший за політику — <c>422 ECR-PWD-0422</c>.
    /// </remarks>
    [HttpPost("users/{id:int}/reset-password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> ResetPassword(
        int id, [FromBody] ResetPasswordRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await resetPassword.HandleAsync(id, request.NewPassword, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Blocks an account indefinitely and terminates its sessions. Right <c>Security.ManageUsers</c> (BE-12).</summary>
    /// <remarks>Oneself and the last administrator — <c>409 ECR-SEC-0409</c>; without a reason — <c>422 ECR-USR-0422</c>.</remarks>
    [HttpPost("users/{id:int}/lock")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> LockUser(int id, [FromBody] UserLockRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setLock.HandleAsync(id, locked: true, request.Reason, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Знімає блокування — адміністративне чи після невдалих спроб. Право <c>Security.ManageUsers</c> (BE-12).
    /// </summary>
    [HttpPost("users/{id:int}/unlock")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> UnlockUser(int id, [FromBody] UserLockRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await setLock.HandleAsync(id, locked: false, request.Reason, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Виправляє SID доменного запису, який ще не входив. Право <c>Security.ManageUsers</c> (X5-01).
    /// </summary>
    /// <remarks>
    /// Не SID — <c>422 ECR-USR-0422</c>; SID має інший запис — <c>409 ECR-USR-0409</c>; запис уже входив — <c>409 ECR-SEC-0409</c>.
    /// </remarks>
    [HttpPut("users/{id:int}/windows-sid")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> CorrectWindowsSid(
        int id, [FromBody] CorrectWindowsSidRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        await correctSid.HandleAsync(id, request.Sid, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Починає сеанс симуляції. Право <c>Security.Simulate</c>.
    /// </summary>
    /// <remarks>
    /// The session is written to <c>aud.SimulationSession</c> <b>immediately</b> and is not
    /// batched: without the record "view through someone's eyes" would become a way to
    /// view other people's data without a trace. Any write under simulation is rejected with
    /// <c>EditDenyReason.SimulationReadOnly</c> — even with the
    /// <c>Manage</c> right (FR-6.16a).
    ///
    /// ⛔ D-210: ціль — bootstrap-адміністратор або власник небезпечного права —
    /// <c>403 ECR-SIM-4031</c>; сеанс не відкривається, спроба — у журналі.
    /// </remarks>
    [HttpPost("security/simulation")]
    [ProducesResponseType<Contracts.SimulationSessionResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> StartSimulation(
        [FromBody] StartSimulationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The right, self-simulation and an empty reason are checked in the handler:
        // the rule must apply regardless of where it was called from.
        var sessionId = await startSimulation
            .HandleAsync(request.SubjectUserId, request.Reason, ct)
            .ConfigureAwait(false);

        // ⛔ V-06: the session is bound to THIS sign-in — a claim in the cookie. Without
        // it the session was only written to the log, and the very next request (and `/me`)
        // built an administrator profile with all rights.
        await ReissueCookieAsync(sessionId).ConfigureAwait(false);

        // ⚠ The client must show the banner for the whole session — that is why
        // the response carries both the subject and the flag, not just the identifier.
        return Created(
            $"/api/v1/security/simulation/{sessionId}",
            new Contracts.SimulationSessionResponse(sessionId, request.SubjectUserId, ReadOnly: true));
    }

    /// <summary>Ends one's own simulation session.</summary>
    /// <param name="sessionId">Session; not set — the session of this sign-in.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("security/simulation")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> EndSimulation([FromQuery] long? sessionId, CancellationToken ct)
    {
        var own = currentUser.SimulationSessionId;
        var target = sessionId ?? own
            ?? throw new Ecr.Application.Errors.NotFoundException(
                "ECR-SIM-0422", "Активного сеансу симуляції не знайдено.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-SIM-0422.noSession" });

        try
        {
            // Someone else's session — 403 from the handler: terminating someone else's session spoils someone else's audit.
            await endSimulation.HandleAsync(target, ct).ConfigureAwait(false);
        }
        catch (Ecr.Application.Errors.NotFoundException) when (target == own)
        {
            // ⚠ The session of this sign-in is already closed (for example, in another tab before
            // this one received the new cookie): it should be removed from the cookie — and
            // that is the termination, not an error.
        }

        if (target == own)
        {
            await ReissueCookieAsync(sessionId: null).ConfigureAwait(false);
        }

        return NoContent();
    }

    /// <summary>
    /// Reissues the cookie of this sign-in with or without a simulation session (V-06).
    /// </summary>
    /// <remarks>
    /// ⚠ The rest of the claims are the same: stamp, groups, one-time password. The same technique
    /// as in <c>SecurityStampMiddleware</c>, which, seeing an already written
    /// cookie, does not reissue it itself.
    /// </remarks>
    private Task ReissueCookieAsync(long? sessionId)
    {
        var claims = User.Claims
            .Where(c => c.Type != AuthenticationSetup.SimulationSessionClaim)
            .Select(c => new Claim(c.Type, c.Value))
            .ToList();

        if (sessionId is { } id)
        {
            claims.Add(new Claim(
                AuthenticationSetup.SimulationSessionClaim, id.ToString(CultureInfo.InvariantCulture)));
        }

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        return HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }

    /// <summary>Change of one's own password.</summary>
    /// <param name="request">Current and new password.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Доступна навіть під <c>MustChangePassword</c>, коли решта запитів
    /// відхиляється <c>ECR-PWD-0428</c> — інакше користувач не мав би способу
    /// вийти з цього стану.
    /// </remarks>
    [HttpPost("auth/change-password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    // S9: the account is blocked by failed attempts (a counter shared with sign-in) —
    // `ECR-AUTH-0423`; the per-user rate limit — `ECR-REQ-0429`.
    [ProducesResponseType(StatusCodes.Status423Locked)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ⛔ Neither the old nor the new password gets into a log, trace or
        // response (FR-6.11): they exist only as arguments of this call.
        await changePassword
            .HandleAsync(request.CurrentPassword, request.NewPassword, ct)
            .ConfigureAwait(false);

        // ⚠ The SecurityStamp in the cookie became stale together with the password, and the next request
        // would get 401 from SecurityStampMiddleware. An explicit sign-out is clearer
        // than a sudden refusal on a random screen.
        await HttpContext
            .SignOutAsync(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme)
            .ConfigureAwait(false);

        return NoContent();
    }
}

/// <summary>Request to create a role.</summary>
/// <param name="Code">Role code.</param>
/// <param name="NameL10n">Name in the catalog languages.</param>
/// <param name="PermissionCodes">Rights that belong to the role.</param>
public sealed record CreateRoleRequest(
    string Code, IReadOnlyDictionary<string, string> NameL10n, IReadOnlyList<string> PermissionCodes);

/// <summary>New role code — for renaming and for cloning.</summary>
/// <param name="Code">Code.</param>
/// <param name="NameL10n">Name in the catalog languages; without it renaming keeps the current one.</param>
public sealed record RenameRoleRequest(string Code, IReadOnlyDictionary<string, string>? NameL10n = null);

/// <summary>Запит на заміну набору ресурсних грантів ролі.</summary>
/// <param name="Grants">Новий набір; порожній прибирає доступ ролі повністю.</param>
public sealed record ReplaceGrantsRequest(
    IReadOnlyList<Ecr.Application.Security.ResourceGrantDto> Grants);

/// <summary>Новий повний набір прав ролі — для попереднього перегляду впливу.</summary>
/// <param name="PermissionCodes">Коди прав; порожній — роль без жодного права.</param>
public sealed record RolePermissionsRequest(IReadOnlyList<string> PermissionCodes);

/// <summary>Request to replace the set of an own role's rights.</summary>
/// <param name="PermissionCodes">New full set of right codes.</param>
/// <param name="ConfirmDangerous">Separate confirmation of added dangerous rights; without it adding them is 409.</param>
public sealed record ReplaceRolePermissionsRequest(IReadOnlyList<string> PermissionCodes, bool ConfirmDangerous = false);

/// <summary>Request to create a user.</summary>
/// <param name="UserName">Sign-in name.</param>
/// <param name="Provider"><c>Windows</c> or <c>Local</c>.</param>
/// <param name="Sid">SID of a domain user; <c>null</c> for a local one.</param>
/// <param name="DisplayName">Display name; by default equals the sign-in name.</param>
/// <param name="InitialPassword">One-time password of a local account.</param>
/// <param name="RoleCodes">Roles to assign immediately.</param>
/// <param name="Email">Address for notifications; without it no emails arrive (`FR-12`).</param>
/// <remarks>
/// ⚠ The last three fields were added beyond the <c>05h</c> form: without a password a local
/// account cannot be created, and without roles a new user has no
/// right at all — and "created but does not work" would look like a system defect.
/// The positional prefix of the contract is not changed (<c>D3-18</c>).
/// </remarks>
public sealed record CreateUserRequest(
    string UserName,
    string Provider,
    string? Sid,
    string? DisplayName = null,
    string? InitialPassword = null,
    IReadOnlyList<string>? RoleCodes = null,
    string? Email = null);

/// <summary>Request to start a simulation.</summary>
/// <param name="SubjectUserId">Whose eyes we look through.</param>
/// <param name="Reason">Reason; goes to <c>aud.SimulationSession</c>.</param>
public sealed record StartSimulationRequest(int SubjectUserId, string Reason);

/// <summary>Request to change the password.</summary>
/// <param name="CurrentPassword">Current password.</param>
/// <param name="NewPassword">New password.</param>
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

/// <summary>Адміністративне скидання пароля (BE-12).</summary>
/// <param name="NewPassword">Разовий пароль; власник змінить його при першому вході.</param>
public sealed record ResetPasswordRequest(string NewPassword);

/// <summary>Блокування або розблокування запису (BE-12).</summary>
/// <param name="Reason">Причина; обов'язкова, до 400 символів, іде в журнал безпеки.</param>
public sealed record UserLockRequest(string Reason);

/// <summary>Виправлення SID доменного запису, який ще не входив (X5-01).</summary>
/// <param name="Sid">Правильний SID облікового запису в домені (<c>S-1-…</c>).</param>
public sealed record CorrectWindowsSidRequest(string Sid);

/// <summary>Запит на заміну набору ролей користувача.</summary>
/// <param name="RoleCodes">Коди ролей; порожній набір прибирає всі.</param>
/// <param name="Validity">
/// Межі чинності за кодом ролі (ФВ-6.16) — підміна на час відпустки; код
/// без запису тут або відсутній словник узагалі — роль безстрокова, як і
/// раніше (сумісно з клієнтами, які про це поле не знають).
/// </param>
/// <param name="Scopes">
/// Області дії за кодом ролі (ФВ-6.14): роль діє лише в перелічених
/// проєктах. Поле відсутнє — області наявних призначень ЗБЕРІГАЮТЬСЯ (клієнт,
/// що про нього не знає, не розширює роль до всіх проєктів); передано —
/// роль без запису в ньому діє в усіх проєктах.
/// </param>
public sealed record ReplaceUserRolesRequest(
    IReadOnlyList<string> RoleCodes,
    IReadOnlyDictionary<string, Ecr.Application.Security.RoleValidityWindow>? Validity = null,
    IReadOnlyDictionary<string, Ecr.Application.Security.RoleScopeDto>? Scopes = null);

/// <summary>Запит на зміну адреси користувача.</summary>
/// <param name="Email">Адреса; порожньо — прибрати разом із прапорцем алертів.</param>
public sealed record SetUserEmailRequest(string? Email);

/// <summary>Запит на зміну отримання алертів.</summary>
/// <param name="ReceivesAlerts">Чи отримує людина алерти про збої.</param>
public sealed record SetAlertsRequest(bool ReceivesAlerts);
