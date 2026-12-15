// src/Ecr.Application/Security/SearchUsersHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Security;

/// <summary>Користувач у результатах пошуку.</summary>
/// <param name="Id">Користувач.</param>
/// <param name="UserName">Логін.</param>
/// <param name="DisplayName">Ім'я.</param>
/// <param name="Email">
/// Адреса пошти; <c>null</c> — не задано АБО викликач без <c>Security.ManageUsers</c> (менеджерові проєкту адреси не
/// показуються).
/// </param>
/// <param name="IsActive">Активний.</param>
public sealed record UserLookupView(int Id, string UserName, string DisplayName, string? Email, bool IsActive);

/// <summary>
/// ✎ project-window (етап 6, §9 п.7): пошук користувачів для вибору отримувача (перелік отримувачів переходу року).
/// Право — <c>Security.ManageUsers</c> АБО <c>Project.Manage</c> (рішення власника 15.12): глобальне, або в проєкті з
/// грантом Manage хоча б на один такий проєкт — тобто кожен, хто може відкрити якийсь редактор отримувачів.
/// </summary>
/// <remarks>
/// ⛔ Без <c>Security.ManageUsers</c> — лише Id, логін, ім'я (і ознака активності): адреса пошти <c>null</c>, і пошук
/// за адресою не ведеться (інакше збіг за текстом підбирав би чужу адресу посимвольно).
///
/// ⚠ Окремий від <c>GET /users</c>: той віддає сторінки курсором без фільтра, а для вибору потрібен короткий перелік за
/// текстом. Повертає не більше <see cref="MaxLimit"/> рядків; хеша пароля й секретів у проєкції немає за побудовою.
/// </remarks>
public sealed class SearchUsersHandler(
    IProjectRolloverRecipientStore store, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Право повного пошуку (з адресами пошти).</summary>
    public const string Permission = "Security.ManageUsers";

    /// <summary>Право менеджера проєкту: пошук без адрес пошти.</summary>
    public const string ProjectManagePermission = "Project.Manage";

    /// <summary>Скільки рядків за замовчуванням.</summary>
    public const int DefaultLimit = 20;

    /// <summary>Стеля рядків.</summary>
    public const int MaxLimit = 50;

    /// <summary>Найдовший текст пошуку.</summary>
    public const int MaxTextLength = 100;

    /// <summary>Шукає користувачів.</summary>
    /// <param name="text">Текст (логін, ім'я, адреса); порожньо — перші за іменем.</param>
    /// <param name="limit">Скільки рядків; 0 — <see cref="DefaultLimit"/>.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<UserLookupView>> HandleAsync(string? text, int limit, CancellationToken ct)
    {
        var full = await AuthorizeAsync(ct).ConfigureAwait(false);

        var take = limit == 0 ? DefaultLimit : limit;
        if (take is < 1 or > MaxLimit)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"limit — від 1 до {MaxLimit}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.userSearchLimit",
                    ["max"] = MaxLimit.ToString(CultureInfo.InvariantCulture),
                });
        }

        var query = text?.Trim();
        if (query is { Length: > MaxTextLength })
        {
            query = query[..MaxTextLength];
        }

        return [.. (await store.SearchUsersAsync(query, take, full, ct).ConfigureAwait(false))
            .Select(u => new UserLookupView(u.Id, u.UserName, u.DisplayName, full ? u.Email : null, u.IsActive))];
    }

    /// <summary>
    /// <c>true</c> — <c>Security.ManageUsers</c> (з адресами); <c>false</c> — <c>Project.Manage</c> без нього; інакше 403
    /// з кодом основного права.
    /// </summary>
    private async Task<bool> AuthorizeAsync(CancellationToken ct)
    {
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Потрібна автентифікація.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        if (PermissionCheck.IsGranted(profile, Permission))
        {
            return true;
        }

        // ⚠ Як у редакторах отримувачів: системні — глобальне Project.Manage; проєкту — право В ПРОЄКТІ (роль з областю)
        // і грант Manage на нього (RequireProjectManageAsync). Досить одного такого проєкту.
        var managesSomeProject = PermissionCheck.IsGranted(profile, ProjectManagePermission)
                                 || profile.Scoped.Keys.Any(projectId =>
                                     PermissionCheck.IsGrantedIn(profile, ProjectManagePermission, projectId)
                                     && profile.LevelFor(ResourceKind.Project, projectId) >= GrantLevel.Manage);

        return managesSomeProject ? false : throw PermissionCheck.Denied(Permission);
    }
}
