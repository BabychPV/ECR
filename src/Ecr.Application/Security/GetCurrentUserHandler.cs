using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Domain.Enums;

namespace Ecr.Application.Security;

/// <summary>Поточний користувач і його права для UI (<c>GET /api/v1/me</c>).</summary>
/// <param name="UserId">Ідентифікатор у нашій базі.</param>
/// <param name="UserName">Ім'я входу.</param>
/// <param name="Language">Мова інтерфейсу.</param>
/// <param name="Permissions">Функціональні права.</param>
/// <param name="Grants">Ресурсні гранти: <c>"{ResourceKind}:{Id}"</c> → рівень.</param>
/// <param name="Denies">Явні заборони.</param>
/// <param name="IsSimulation">
/// Сеанс симуляції «очима користувача» (ФВ-6.16a).
/// </param>
/// <param name="SimulatedForUserId">Кого симулюють; <c>null</c> — не симуляція.</param>
/// <param name="SimulatedForUserName">Ім'я того, кого симулюють (V-06): банер «Viewing as …» з номером не читається.</param>
/// <param name="SimulationSessionId">Сеанс симуляції цього входу; <c>null</c> — не симуляція.</param>
/// <param name="OwnsDocumentsIn">
/// ✎ P-1129-ACCESS (10-v2.8): проєкти режиму власника, де користувач бачить лише ВЛАСНІ документи (роль на проєкт є,
/// <c>Document.ViewAll</c> немає): рівень <c>Project:{id}</c> з <paramref name="Grants"/> діє там на проєктні дії й на
/// власні документи, але не на чужі. Порожньо — жодного.
/// </param>
public sealed record CurrentUserView(
    int UserId,
    string? UserName,
    string Language,
    IReadOnlyList<string> Permissions,
    IReadOnlyDictionary<string, string> Grants,
    IReadOnlyList<string> Denies,
    bool IsSimulation,
    int? SimulatedForUserId,
    string? SimulatedForUserName = null,
    long? SimulationSessionId = null,
    IReadOnlyList<int>? OwnsDocumentsIn = null);

/// <summary>
/// Компактна проєкція профілю доступу для клієнта.
/// </summary>
/// <remarks>
/// Клієнт має знати права **наперед**, щоб не показувати кнопки, які все одно
/// дадуть 403. Це не заміна перевіркам на сервері: UI ховає, сервер забороняє.
/// </remarks>
/// <remarks>
/// ⚠ <paramref name="users"/> — лише для імені суб'єкта симуляції; сеанс
/// рідкісний, тож і звернення до бази за іменем буває лише під ним.
/// </remarks>
public sealed class GetCurrentUserHandler(
    IAccessDecisionService access, ICurrentUser currentUser, Ports.IUserStore? users = null)
{
    /// <summary>Повертає профіль поточного користувача.</summary>
    /// <param name="ct">Токен скасування.</param>
    public async Task<CurrentUserView> HandleAsync(CancellationToken ct)
    {
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Сесія не містить користувача.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        // ⛔ V-06: під сеансом симуляції `access` (обгортка
        // `SimulationAwareAccessDecisionService`) повертає профіль СУБ'ЄКТА з
        // `IsSimulation` — тобто `/me` каже клієнтові чужі права, а не свої.
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        string? subjectName = null;
        if (profile.IsSimulation && profile.SimulatedForUserId is { } subjectId && users is not null)
        {
            var subject = await users.FindByIdAsync(subjectId, ct).ConfigureAwait(false);
            subjectName = subject is null
                ? null
                : string.IsNullOrWhiteSpace(subject.DisplayName) ? subject.UserName : subject.DisplayName;
        }

        return new CurrentUserView(
            userId,
            currentUser.UserName,
            currentUser.Language,
            [.. profile.Permissions.OrderBy(p => p, StringComparer.Ordinal)],
            // ✎ AC-45: адміністратор усього — Manage у кожному проєкті й без гранта; клієнт читає рівень звідси.
            profile.Grants
                .Where(g => !profile.AdministeredProjectIds.Any(id => g.Key == $"{ResourceKind.Project}:{id}"))
                .Select(g => (g.Key, Level: g.Value))
                .Concat(profile.AdministeredProjectIds.Select(id =>
                    (Key: $"{ResourceKind.Project}:{id}", Level: profile.LevelFor(ResourceKind.Project, id))))
                .ToDictionary(g => g.Key, g => g.Level.ToString(), StringComparer.Ordinal),
            [.. profile.Denies.OrderBy(d => d, StringComparer.Ordinal)],

            // ⚠ Ознака симуляції йде клієнтові ОБОВ'ЯЗКОВО. Адміністратор,
            // який забув, що дивиться чужими правами, ухвалює рішення про
            // чужий доступ, бачачи не свої можливості (ФВ-6.16a).
            profile.IsSimulation,
            profile.SimulatedForUserId,
            subjectName,
            profile.IsSimulation ? currentUser.SimulationSessionId : null,

            // ⚠ Рівень проєкту з `Grants` НЕ ховається: з нього клієнт бере проєктні дії (періоди, налаштування) і власні
            // документи; чужий документ відсікає ця ознака, а рішення — картка документа (`myAccess`) і сервер.
            [.. profile.OwnerScopedProjectIds.Where(profile.SeesOnlyOwnDocumentsIn).Order()]);
    }

    /// <summary>Рівень гранта на проєкт — для швидкої перевірки на клієнті.</summary>
    /// <param name="view">Проєкція профілю.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <remarks>
    /// Саме правило («заборона виграє, інакше грант, інакше None») тут не
    /// реалізується — воно живе рівно в одному місці,
    /// <see cref="AccessProfile.Resolve"/> (<c>Q-188</c>). Тут лише
    /// адаптація: <c>CurrentUserView</c> — серіалізована у рядки форма
    /// (потрібна для JSON-відповіді клієнту), тож грант доводиться
    /// розпарсити назад в <see cref="GrantLevel"/> перед передачею в
    /// спільне рішення.
    /// </remarks>
    public static GrantLevel LevelForProject(CurrentUserView view, int projectId)
    {
        ArgumentNullException.ThrowIfNull(view);

        var key = $"{ResourceKind.Project}:{projectId}";

        var grant = view.Grants.TryGetValue(key, out var raw) && Enum.TryParse<GrantLevel>(raw, out var parsed)
            ? (GrantLevel?)parsed
            : null;

        return AccessProfile.Resolve(view.Denies.Contains(key), grant);
    }
}
