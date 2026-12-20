using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>Що тримається на ролі — відповідь на «чому її не можна видалити».</summary>
/// <param name="Assignments">Призначення особам і групам, включно з простроченими.</param>
/// <param name="Grants">Ресурсні гранти.</param>
/// <param name="ApprovalSteps">
/// Кроки маршрутів погодження (<c>wf.ApprovalStep.RoleId</c>). ⛔ Зовнішнього
/// ключа на роль там немає, тож без цього лічильника роль видалялася, а
/// маршрут лишався з кроком на неіснуючу роль (V-09).
/// </param>
/// <param name="PeriodAccessRules">
/// Правила доступу до періоду, прив'язані до ролі (<c>PeriodAccessRuleDef.RoleId</c>)
/// — той самий клас: посилання без зовнішнього ключа.
/// </param>
public sealed record RoleUsage(int Assignments, int Grants, int ApprovalSteps = 0, int PeriodAccessRules = 0)
{
    /// <summary>Чи тримається на ролі хоч щось.</summary>
    public bool IsInUse => Assignments > 0 || Grants > 0 || ApprovalSteps > 0 || PeriodAccessRules > 0;
}

/// <summary>Спільні кроки трьох дій над роллю (директива №15, BE-14).</summary>
internal static class RoleLifecycle
{
    /// <summary>Знаходить роль або відповідає <c>ECR-SEC-0404</c>.</summary>
    public static async Task<RoleView> FindAsync(IUserStore users, int roleId, CancellationToken ct)
    {
        return await users.FindRoleAsync(roleId, ct).ConfigureAwait(false) ?? throw NotFound(roleId);
    }

    /// <summary>Відмова <c>404 ECR-SEC-0404 roleNotFound</c> — одна на всі шляхи «ролі немає».</summary>
    public static NotFoundException NotFound(int roleId)
        => new(
            ErrorCodes.SecurityPrincipalNotFound, $"Role {roleId} does not exist.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-SEC-0404.roleNotFound",
                ["roleId"] = roleId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Вбудована роль із сіду не перейменовується й не видаляється.</summary>
    /// <remarks>
    /// ⚠ <c>409</c>, а не <c>422</c>: запит складено правильно, відмовляє СТАН
    /// ролі, і виправити його повторним введенням нема чим. Статус дає
    /// чинний арм <c>ECR-SEC-0409</c> у <c>ExceptionHandlingMiddleware</c>.
    /// </remarks>
    public static void EnsureNotBuiltIn(RoleView role)
    {
        if (role.IsBuiltIn)
        {
            throw new BusinessRuleException(
                ErrorCodes.SecurityConflict, $"Role '{role.Code}' is built in: it cannot be renamed or deleted.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-SEC-0409.roleBuiltIn",
                    ["code"] = role.Code,
                });
        }
    }

    /// <summary>Зайнятий код — той самий <c>roleCodeTaken</c>, що й при створенні.</summary>
    /// <remarks>
    /// ⚠ Перевірка наперед, бо зміна коду зберігається спільним комітом
    /// обробника, а не власним збереженням сховища, де <c>UQ_Role</c> ловить
    /// дублікат при створенні. Гонка двох перейменувань лишається за базою.
    /// </remarks>
    public static async Task EnsureCodeFreeAsync(IUserStore users, string code, int exceptRoleId, CancellationToken ct)
    {
        // ⛔ Прямий запит: ListRolesAsync обрізає Take(500), дубль за межею давав 500 від UQ.
        if (await users.RoleCodeExistsAsync(code, exceptRoleId, ct).ConfigureAwait(false))
        {
            throw new BusinessRuleException(
                ErrorCodes.SecurityConflict, $"A role with code '{code}' already exists.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-SEC-0409.roleCodeTaken", ["code"] = code });
        }
    }
}

/// <summary>Перейменування ролі. Право <c>Security.ManageRoles</c>.</summary>
public sealed class RenameRoleHandler(
    IUserStore users,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Змінює код ролі та, за потреби, назву.</summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="code">Новий код.</param>
    /// <param name="name">Нова назва; <c>null</c> — лишити чинну.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task HandleAsync(
        int roleId, string code, IReadOnlyDictionary<string, string>? name, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, ListRolesHandler.Permission, ct).ConfigureAwait(false);

        var role = await RoleLifecycle.FindAsync(users, roleId, ct).ConfigureAwait(false);
        RoleLifecycle.EnsureNotBuiltIn(role);

        var newCode = EcrCode.Create(code).Value;
        await RoleLifecycle.EnsureCodeFreeAsync(users, newCode, roleId, ct).ConfigureAwait(false);

        await users.RenameRoleAsync(roleId, newCode, name, ct).ConfigureAwait(false);

        // ⛔ C4: подія й перейменування — одним комітом. Інакше друге з двох
        // паралельних перейменувань в один код падало на `UQ_Role`, а
        // `RoleRenamed` уже лежав у журналі.
        await uow.ExecuteInTransactionAsync(
            async token =>
            {
                await audit.WriteSecurityEventAsync(
                    new SecurityEventRecord(
                        clock.UtcNow,
                        "RoleRenamed",
                        TargetUserId: null,
                        TargetRoleId: roleId,
                        DetailsJson: JsonSerializer.Serialize(new { from = role.Code, to = newCode }),
                        ChangedByUserId: profile.UserId,
                        CorrelationId: currentUser.CorrelationId),
                    token).ConfigureAwait(false);

                await uow.SaveChangesAsync(token).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }
}

/// <summary>Видалення ролі. Право <c>Security.ManageRoles</c>.</summary>
public sealed class DeleteRoleHandler(
    IUserStore users,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>Видаляє роль, на якій нічого не тримається.</summary>
    /// <param name="roleId">Роль.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-SEC-0409</c>: роль вбудована або має призначення чи гранти —
    /// кількості їдуть у <c>details</c>.
    /// </exception>
    public async Task HandleAsync(int roleId, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, ListRolesHandler.Permission, ct).ConfigureAwait(false);

        var role = await RoleLifecycle.FindAsync(users, roleId, ct).ConfigureAwait(false);
        RoleLifecycle.EnsureNotBuiltIn(role);

        // ⛔ Роль із носіями не видаляється мовчки: це відібрало б доступ у
        // людей, яких адміністратор у цю мить не бачить. Спершу зняти
        // призначення й гранти — свідомо, по одному екрану на кожне.
        var usage = await users.CountRoleUsageAsync(roleId, ct).ConfigureAwait(false);
        if (usage.IsInUse)
        {
            throw new BusinessRuleException(
                ErrorCodes.SecurityConflict,
                $"Роль «{role.Code}» використовується: призначень {usage.Assignments}, грантів {usage.Grants}, "
                + $"кроків маршрутів погодження {usage.ApprovalSteps}, правил доступу до періоду {usage.PeriodAccessRules}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-SEC-0409.roleInUse",
                    ["code"] = role.Code,
                    ["assignments"] = usage.Assignments.ToString(CultureInfo.InvariantCulture),
                    ["grants"] = usage.Grants.ToString(CultureInfo.InvariantCulture),
                    ["approvalSteps"] = usage.ApprovalSteps.ToString(CultureInfo.InvariantCulture),
                    ["periodAccessRules"] = usage.PeriodAccessRules.ToString(CultureInfo.InvariantCulture),
                });
        }

        // ⛔ C4: подія й видалення — одним комітом.
        await uow.ExecuteInTransactionAsync(
            async token =>
            {
                // ⛔ B150: два одночасні DELETE тієї самої ролі (подвійний клік, дві вкладки) обидва проходять
                // `FindAsync` вище. Той, хто прочитав роль ПІСЛЯ коміту переможця, отримує `false`; той, хто прочитав
                // ДО, — 0 видалених рядків на збереженні (`ConcurrencyConflictException`). В обох випадках роль
                // перевіряється в ЦІЙ транзакції, і відповідь — той самий 404, що й послідовний повтор, а не 500/409.
                if (!await users.RemoveRoleAsync(roleId, token).ConfigureAwait(false))
                {
                    throw RoleLifecycle.NotFound(roleId);
                }

                await audit.WriteSecurityEventAsync(
                    new SecurityEventRecord(
                        clock.UtcNow,
                        "RoleDeleted",
                        TargetUserId: null,
                        TargetRoleId: roleId,
                        DetailsJson: JsonSerializer.Serialize(new { code = role.Code, permissions = role.Permissions }),
                        ChangedByUserId: profile.UserId,
                        CorrelationId: currentUser.CorrelationId),
                    token).ConfigureAwait(false);

                try
                {
                    await uow.SaveChangesAsync(token).ConfigureAwait(false);
                }
                catch (ConcurrencyConflictException)
                {
                    // ⚠ Лише якщо ролі справді вже немає; інший конфлікт лишається 409, як був.
                    if (await users.FindRoleAsync(roleId, token).ConfigureAwait(false) is null)
                    {
                        throw RoleLifecycle.NotFound(roleId);
                    }

                    throw;
                }
            },
            ct).ConfigureAwait(false);
    }
}

/// <summary>Клонування ролі. Право <c>Security.ManageRoles</c>.</summary>
/// <remarks>
/// ⚠ Копіюється набір ПРАВ, а не гранти й не призначення: клон — заготовка
/// нового обов'язку, і «до чого саме» він має доступ, адміністратор вирішує
/// окремо. Створення йде через <see cref="CreateRoleHandler"/>, тож слід про
/// небезпечні права й подія <c>RoleCreated</c> пишуться тим самим шляхом.
/// </remarks>
public sealed class CloneRoleHandler(
    IUserStore users,
    IAccessDecisionService access,
    CreateRoleHandler createRole,
    ICurrentUser currentUser)
{
    /// <summary>Створює роль із новим кодом і правами ролі-джерела.</summary>
    /// <param name="sourceRoleId">Роль-джерело.</param>
    /// <param name="code">Код нової ролі.</param>
    /// <param name="name">Назва; <c>null</c> — код як назва <c>en</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор нової ролі.</returns>
    public async Task<int> HandleAsync(
        int sourceRoleId, string code, IReadOnlyDictionary<string, string>? name, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAsync(access, currentUser, ListRolesHandler.Permission, ct).ConfigureAwait(false);

        var source = await RoleLifecycle.FindAsync(users, sourceRoleId, ct).ConfigureAwait(false);

        return await createRole
            .HandleAsync(
                code,
                name ?? new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = code },
                source.Permissions,
                ct)
            .ConfigureAwait(false);
    }
}
