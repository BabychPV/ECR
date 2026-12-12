using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;

namespace Ecr.Application.Workflow;

/// <summary>
/// Маршрут погодження проєкту (<c>ФВ-5.17</c>).
/// </summary>
/// <remarks>
/// ⛔ До цього сутність <c>ApprovalRoute</c> і таблиця <c>wf.ApprovalStep</c>
/// існували, були покриті конфігурацією EF — і не мали ЖОДНОГО способу
/// наповнення: список кроків приватний, ендпоінта немає, seed нічого не
/// створює. Дві таблиці, якими ніхто не користується, — це рівно той клас,
/// що дав `A7-25`: стан у переліку, до якого не веде жоден перехід.
///
/// ⚠ Порожній набір кроків — законна операція: він ПРИБИРАЄ маршрут, і
/// затвердження повертається до одноетапного. Без цього маршрут, заведений
/// помилково, лишався б назавжди.
/// </remarks>
public sealed class GetApprovalRouteHandler(
    IWorkflowStore workflow, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Право керування проєктами: маршрут — налаштування проєкту.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>Повертає ВЛАСНИЙ маршрут проєкту; порожній — його немає.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ApprovalRouteDto> HandleAsync(int projectId, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct)
                                            .ConfigureAwait(false);

        // ⛔ S17: невидимий проєкт — `404 ECR-PRJ-0404`, як неіснуючий, і ДО
        // перевірок права/рівня: інакше відмова розповідала б про чужий проєкт.
        Projects.ProjectVisibility.RequireKnownByRole(profile, projectId);

        // ⛔ ФВ-6.14: право — у ЦЬОМУ проєкті.
        PermissionCheck.RequireIn(profile, Permission, projectId);

        // ⛔ Q-179 (аудит фази 2, авторизація): грант на КОНКРЕТНИЙ проєкт,
        // не лише глобальне `Project.Manage` — рішення людини.
        if (profile.LevelFor(ResourceKind.Project, projectId) < GrantLevel.Manage)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Немає гранта Manage на проєкт {projectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectManageGrant",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ✎ BL-2: власний маршрут ОБЛАСТІ (проєкт, –) — той самий, що змінює PUT; виняток (проєкт, шаблон) сюди не потрапляє.
        var route = await workflow.FindScopedRouteAsync(projectId, templateId: null, ct).ConfigureAwait(false);

        // ⚠ Відповідь є завжди, навіть без маршруту: «маршруту немає» — це
        // стан налаштування, а не помилка. `404` тут змусив би клієнт
        // розрізняти «проєкту немає» і «маршруту немає» за тим самим кодом.
        return route is null
            ? new ApprovalRouteDto(projectId, false, [])
            : new ApprovalRouteDto(
                projectId,
                true,
                [.. route.Steps.OrderBy(s => s.Ordinal)
                    .Select(s => new ApprovalStepDto(s.Ordinal, s.RoleId, s.IsOptional))]);
    }
}

/// <summary>Заміна маршруту погодження проєкту цілим набором кроків.</summary>
/// <remarks>
/// ⛔ Заміна НАБОРОМ, а не поштучна правка кроків. Маршрут — це
/// послідовність, і «змінити третій крок» у ній означає змінити те, після чого
/// він іде; часткова правка лишала б в аудиті сліди, з яких не відновити, який
/// маршрут діяв учора.
///
/// ⛔ Аудит BL-2: маршрут проєкту — область (проєкт, –) і йде ТИМ САМИМ шляхом, що й будь-яка область
/// (<see cref="ReplaceScopedApprovalRouteHandler"/>): транзакція, перезапуск поданих аркушів з першого кроку нового
/// маршруту, fail-closed режиму власника (b25a M2) і запис <c>aud.StructureChange</c>. Доти тут був окремий шлях без
/// жодного з них: менеджер звужував маршрут до кроку, який тримає сам, затверджував подані аркуші й відновлював маршрут —
/// без сліду зміни в аудиті, а аркуші лишалися з посиланням на видалений крок.
/// </remarks>
public sealed class ReplaceApprovalRouteHandler(ReplaceScopedApprovalRouteHandler scoped)
{
    /// <summary>Право керування проєктами.</summary>
    public const string Permission = "Project.Manage";

    /// <summary>
    /// Найбільша довжина маршруту (A1-06). Технічна межа від зловживання (кожен крок — рядок `wf.ApprovalStep` і рівень
    /// погодження людиною), а не бізнес-правило: реальний маршрут — кілька рівнів.
    /// </summary>
    public const int MaxSteps = ApprovalRouteSteps.MaxSteps;

    /// <summary>Замінює маршрут проєкту.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="roleIds">Ролі кроків у порядку проходження; порожньо — прибрати маршрут.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки кроків тепер у маршруті.</returns>
    /// <remarks>
    /// Права й порядок відмов — ті самі, що доти (право → S17 видимість → право в проєкті → грант Manage, Q-179 →
    /// вміст, A1-06): <see cref="ApprovalRouteScopeAccess.RequireProjectManageAsync"/> і <see cref="ApprovalRouteSteps"/>.
    /// Контракт відповіді для клієнта не змінюється — лише кількість кроків.
    /// </remarks>
    public async Task<int> HandleAsync(int projectId, IReadOnlyList<int> roleIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(roleIds);

        var change = await scoped
            .HandleAsync(new ApprovalRouteScope(projectId, TemplateId: null), roleIds, ct)
            .ConfigureAwait(false);

        return change.Steps;
    }
}

/// <summary>Маршрут погодження проєкту.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="HasRoute">
/// Чи налаштований власний маршрут. <c>false</c> — затвердження одноетапне:
/// достатньо одного носія рівня <c>Approve</c>.
/// </param>
/// <param name="Steps">Кроки в порядку проходження.</param>
public sealed record ApprovalRouteDto(int ProjectId, bool HasRoute, IReadOnlyList<ApprovalStepDto> Steps);

/// <summary>Крок маршруту.</summary>
/// <param name="Ordinal">Порядковий номер, від 1.</param>
/// <param name="RoleId">Роль, яка затверджує на цьому кроці.</param>
/// <param name="IsOptional">Крок можна пропустити.</param>
public sealed record ApprovalStepDto(int Ordinal, int RoleId, bool IsOptional);
