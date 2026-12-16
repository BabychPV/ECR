// src/Ecr.Application/Projects/ProjectVisibility.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects;

/// <summary>
/// Проєкт, якого користувач не бачить, для нього НЕ ІСНУЄ: відповідь та сама,
/// що й на неіснуючий, — <c>404 ECR-PRJ-0404</c> (S17, аудит безпеки).
/// </summary>
/// <remarks>
/// ⛔ S17. Обробники проєкту й періоду перевіряли ІСНУВАННЯ до гранта:
/// неіснуючий <c>projectId</c> давав <c>404</c>, а існуючий чужий — <c>403</c>
/// «немає гранта». Різниця між відповідями сама є відомістю: перебором
/// ідентифікаторів видно, які проєкти (і періоди) є в системі. Для документів
/// те саме вже закрито (<c>DocumentVisibility</c>, B-08) — тут рівно той
/// самий підхід для проєкту.
///
/// ⚠ Видимість — <see cref="AccessProfile.SeesDocumentsOf"/>: грант
/// <c>Read</c> і вище на проєкт або роль, звужена аркушами чи періодами
/// (D-214). Хто бачить документи проєкту, той знає, що проєкт існує, —
/// приховувати від нього нічого. Глобального права «бачити всі проєкти» в
/// профілі немає: навіть системний адміністратор без гранта проєкту не бачить
/// (bootstrap навмисно мінімальний).
///
/// ⚠ Лише ВИДИМІСТЬ. Видимий проєкт без потрібного рівня (<c>Read</c> замість
/// <c>Manage</c>) чи без права в ньому і далі отримує <c>403</c> із причиною:
/// приховувати там нічого, людина проєкт бачить.
/// </remarks>
public static class ProjectVisibility
{
    /// <summary>Чи бачить користувач проєкт.</summary>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="projectId">Проєкт.</param>
    public static bool IsVisible(AccessProfile profile, int projectId)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return profile.SeesDocumentsOf(projectId);
    }

    /// <summary>Вимагає, щоб проєкт був видимий користувачеві.</summary>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <exception cref="NotFoundException"><c>ECR-PRJ-0404</c> — проєкт невидимий.</exception>
    public static void RequireVisible(AccessProfile profile, int projectId)
    {
        if (!IsVisible(profile, projectId))
        {
            throw NotFound(projectId);
        }
    }

    /// <summary>
    /// ✎ b25: проєкт ВІДОМИЙ за роллю — для керування САМИМ проєктом (активація, архів, пояс, поточний період, маршрути,
    /// шаблони, режим доступу, клон налаштувань, видалення порожньої чернетки): видимий або, у режимі власника, роль на
    /// проєкт без заборони. Далі обробник питає право й грант <c>Manage</c>, тож рівень — <c>403</c>, а не <c>404</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Новий проєкт — одразу в режимі власника (AC-35): через <see cref="RequireVisible"/> його творець із грантом
    /// <c>Manage</c> діставав <c>404</c> на власну активацію. Документів ці дії не відкривають: клон їх не копіює,
    /// видаляється лише проєкт без документів. Очищення й відкриття періоду — і далі <see cref="IsVisible"/>.
    /// </remarks>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <exception cref="NotFoundException"><c>ECR-PRJ-0404</c> — проєкт невідомий.</exception>
    public static void RequireKnownByRole(AccessProfile profile, int projectId)
    {
        if (!IsKnownByRole(profile, projectId))
        {
            throw NotFound(projectId);
        }
    }

    /// <summary>Чи відомий проєкт за роллю (<see cref="RequireKnownByRole"/>) — без винятку.</summary>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="projectId">Проєкт.</param>
    public static bool IsKnownByRole(AccessProfile profile, int projectId)
        => IsVisible(profile, projectId)
           || (profile.IsOwnerScoped(projectId) && !profile.DeniesProject(projectId) && profile.MayOwnDocumentsIn(projectId));

    /// <summary>
    /// ✎ P-1129-ACCESS (3c): проєкт ВІДОМИЙ користувачеві — для ЧИТАНЬ без чужих документів (календар, шкала версій, поточний
    /// період, шаблони проєкту, винятки з фільтром по документу): видимий (<see cref="IsVisible"/>) або, у режимі власника, роль
    /// на проєкт (<see cref="AccessProfile.MayOwnDocumentsIn"/>) чи діюче надання учасника в документі проєкту.
    /// </summary>
    /// <remarks>
    /// ⛔ <see cref="IsVisible"/> НЕ розширено: його питають очищення проєкту й документа та відкриття періоду — дії
    /// над документами ВСІХ власників (у режимі власника — лише <c>Document.ViewAll</c>). ✎ b25: дії над самим ПРОЄКТОМ —
    /// <see cref="RequireKnownByRole"/>. Legacy: рівно
    /// <see cref="RequireVisible"/> (роль на проєкт ⇔ видимий; надання тут не питається, без запиту).
    /// </remarks>
    /// <param name="access">Служба доступу (надання учасника).</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>true</c> — лише наданням учасника (права ролі в проєкті не вимагати); <c>false</c> — за ролями.</returns>
    /// <exception cref="NotFoundException"><c>ECR-PRJ-0404</c> — проєкт невідомий.</exception>
    public static async Task<bool> RequireKnownAsync(
        IAccessDecisionService access, AccessProfile profile, int projectId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        if (IsVisible(profile, projectId))
        {
            return false;
        }

        // ⚠ Учасник — ПЕРЕД роллю: роль на проєкт без Document.View у ньому інакше забрала б у виконавця його надання (403).
        if (profile.IsOwnerScoped(projectId)
            && profile.HasDocumentParticipations
            && await access.ParticipatesInProjectAsync(profile, projectId, ct).ConfigureAwait(false))
        {
            return true;
        }

        // ✎ P-1201-LIMITS: звужена роль заступника чи супервізора знає проєкт (календар, шкала версій, шаблони) — лише читання.
        return IsKnownByRole(profile, projectId) || profile.HasDocumentRoleScopeIn(projectId)
            ? false
            : throw NotFound(projectId);
    }

    /// <summary>Відповідь «проєкту немає» — однакова для відсутнього й невидимого.</summary>
    /// <param name="projectId">Проєкт.</param>
    public static NotFoundException NotFound(int projectId)
        => new(
            ErrorCodes.ProjectNotFound,
            $"Проєкт {projectId} не знайдено.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-PRJ-0404.project",
                ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Відповідь «періоду немає» — однакова для відсутнього й періоду невидимого проєкту.</summary>
    /// <param name="periodId">Період.</param>
    public static NotFoundException PeriodNotFound(int periodId)
        => new(
            ErrorCodes.PeriodNotFound,
            $"Період {periodId} не знайдено.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-PRD-0404.period",
                ["periodId"] = periodId.ToString(CultureInfo.InvariantCulture),
            });
}
