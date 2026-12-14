// src/Ecr.Application/Projects/ProjectRoleScopeCleanup.cs
using System.Text.Json;
using Ecr.Application.Ports;

namespace Ecr.Application.Projects;

/// <summary>
/// Видалення проєкту прибирає його з областей дії ролей (<c>sec.RoleAssignment.ScopeJson</c>): і зі списку проєктів, і
/// з власних меж періодів (<c>projectPeriods</c>). Рішення власника 14.12.
/// </summary>
/// <remarks>
/// ⚠ Навіщо. Ідентифікатор видаленого проєкту в області нічого не дає (проєкту немає), але форма доступів користувача
/// з такою областю не зберігається: перевірка області відмовляє «проєкту в області дії не існує». Особливо це зачіпає
/// чернетку наступного року — перехід року сам додає її в області ролей попередника.
/// <para>
/// ⛔ Область, у якій це був ЄДИНИЙ проєкт: порожньої області не буває (<c>RoleAssignmentScope.Create</c>), а знята
/// область (<c>ScopeJson = NULL</c>) означала б «роль діє в усіх проєктах» — мовчазне розширення прав. Тому таке
/// призначення ВИДАЛЯЄТЬСЯ цілком: воно діяло лише в проєкті, якого більше немає, тож ефективні права людини не
/// змінюються. Усе — в журналі безпеки (<see cref="EventType"/>).
/// </para>
/// </remarks>
public static class ProjectRoleScopeCleanup
{
    /// <summary>Подія журналу безпеки.</summary>
    public const string EventType = "ProjectRemovedFromRoleScopes";

    /// <summary>Прибирає проєкт з областей ролей і пише подію; зміни зберігає викликач (та сама транзакція, що й видалення).</summary>
    /// <param name="projects">Сховище проєктів.</param>
    /// <param name="audit">Журнал.</param>
    /// <param name="projectId">Проєкт, що видаляється.</param>
    /// <param name="at">Час події (UTC).</param>
    /// <param name="userId">Хто видаляє.</param>
    /// <param name="correlationId">Кореляція запиту.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки призначень зачеплено.</returns>
    public static async Task<int> RunAsync(
        IProjectStore projects, IAuditWriter audit, int projectId, DateTime at, int userId, string? correlationId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(audit);

        var changes = await projects.RemoveFromRoleScopesAsync(projectId, ct).ConfigureAwait(false);
        if (changes.Count == 0)
        {
            return 0;
        }

        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                at, EventType, TargetUserId: null, TargetRoleId: null,
                JsonSerializer.Serialize(new
                {
                    projectId,
                    assignments = changes.Select(c => new
                    {
                        assignmentId = c.AssignmentId,
                        roleId = c.RoleId,
                        userId = c.UserId,
                        principalSid = c.PrincipalSid,

                        // true — область складалася лише з цього проєкту: призначення видалено, а не розширено.
                        assignmentRemoved = c.AssignmentRemoved,
                        scopeBefore = c.ScopeBefore,
                    }),
                }),
                userId, correlationId),
            ct).ConfigureAwait(false);

        return changes.Count;
    }
}
