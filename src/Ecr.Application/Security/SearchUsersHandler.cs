// src/Ecr.Application/Security/SearchUsersHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;

namespace Ecr.Application.Security;

/// <summary>Користувач у результатах пошуку.</summary>
/// <param name="Id">Користувач.</param>
/// <param name="UserName">Логін.</param>
/// <param name="DisplayName">Ім'я.</param>
/// <param name="Email">Адреса пошти; <c>null</c> — не задано.</param>
/// <param name="IsActive">Активний.</param>
public sealed record UserLookupView(int Id, string UserName, string DisplayName, string? Email, bool IsActive);

/// <summary>
/// ✎ project-window (етап 6, §9 п.7): пошук користувачів для вибору отримувача (перелік отримувачів переходу року).
/// Право — <c>Security.ManageUsers</c>, як у переліку користувачів (рішення плану: «право як у керування користувачами»).
/// </summary>
/// <remarks>
/// ⚠ Окремий від <c>GET /users</c>: той віддає сторінки курсором без фільтра, а для вибору потрібен короткий перелік за
/// текстом. Повертає не більше <see cref="MaxLimit"/> рядків; хеша пароля й секретів у проєкції немає за побудовою.
/// </remarks>
public sealed class SearchUsersHandler(
    IProjectRolloverRecipientStore store, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Право.</summary>
    public const string Permission = "Security.ManageUsers";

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
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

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

        return [.. (await store.SearchUsersAsync(query, take, ct).ConfigureAwait(false))
            .Select(u => new UserLookupView(u.Id, u.UserName, u.DisplayName, u.Email, u.IsActive))];
    }
}
