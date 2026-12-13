// src/Ecr.Application/Ports/IProjectRolloverStore.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window (план 12.12, етап 5, §8.2): сховище переходу проєкту на наступний рік — стан
/// (<c>doc.ProjectRollover</c>), пошук наступника й перенесення прив'язаних до проєкту налаштувань.
/// </summary>
public interface IProjectRolloverStore
{
    /// <summary>
    /// Блокує рядок проєкту-попередника до кінця транзакції: дві одночасні спроби створити наступника йдуть по черзі.
    /// </summary>
    /// <param name="projectId">Попередник.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>false</c> — проєкту немає.</returns>
    public Task<bool> LockPredecessorAsync(int projectId, CancellationToken ct);

    /// <summary>Рядок переходу попередника (відстежуваний); <c>null</c> — рішення ще не було.</summary>
    /// <param name="predecessorProjectId">Попередник.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ProjectRollover?> FindAsync(int predecessorProjectId, CancellationToken ct);

    /// <summary>Додає рядок переходу.</summary>
    /// <param name="rollover">Рядок.</param>
    public void Add(ProjectRollover rollover);

    /// <summary>Проєкт, у якого попередник — <paramref name="predecessorProjectId"/>; <c>null</c> — немає.</summary>
    /// <param name="predecessorProjectId">Попередник.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ProjectRolloverLink?> FindSuccessorAsync(int predecessorProjectId, CancellationToken ct);

    /// <summary>Коротка картка проєкту; <c>null</c> — немає.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ProjectRolloverLink?> FindLinkAsync(int projectId, CancellationToken ct);

    /// <summary>Чи зайнятий код проєкту.</summary>
    /// <param name="code">Код.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> CodeExistsAsync(string code, CancellationToken ct);

    /// <summary>
    /// Переносить на збереженого наступника те, що прив'язане до проєкту поза його агрегатом: маршрути погодження з
    /// кроками, доступи <c>Project</c> (надані й заборонені), області дії ролей, прив'язки потоків і проєкт-джерело
    /// документів на рік наступника (§8.2). Нічого не зберігає — це робить викликач у своїй транзакції.
    /// </summary>
    /// <param name="source">Попередник.</param>
    /// <param name="successor">Наступник (уже з Id).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ProjectRolloverCopy> CopyBoundSettingsAsync(Project source, Project successor, CancellationToken ct);
}

/// <summary>Коротка картка проєкту для зв'язку «попередній / наступний рік».</summary>
/// <param name="Id">Проєкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Status">Стан.</param>
public sealed record ProjectRolloverLink(int Id, string Code, ProjectStatus Status);

/// <summary>Що перенесено на наступника.</summary>
/// <param name="Routes">Маршрутів погодження.</param>
/// <param name="Grants">Доступів (наданих і заборонених).</param>
/// <param name="RoleScopes">Призначень ролей, в область дії яких додано наступника.</param>
/// <param name="StreamBindings">Прив'язок потоків.</param>
/// <param name="StreamBindingsSkipped">
/// Прив'язок потоків, НЕ перенесених: з наступником порушили б правило «один потік — один об'єкт».
/// </param>
/// <param name="SourceProjects">Записів «проєкт-джерело документів на рік» (§7.7).</param>
/// <param name="SourceProjectsSkipped">Суб'єктів, у яких запис на рік наступника вже є (не змінено).</param>
public sealed record ProjectRolloverCopy(
    int Routes, int Grants, int RoleScopes, int StreamBindings, int StreamBindingsSkipped, int SourceProjects,
    int SourceProjectsSkipped);
