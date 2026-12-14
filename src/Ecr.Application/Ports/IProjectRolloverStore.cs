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

    /// <summary>Активні проєкти без рядка переходу — кандидати завдання (§8.3).</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ProjectRolloverCandidate>> ListCandidatesAsync(CancellationToken ct);

    /// <summary>Рядки переходу, чий наступник не активований (нагадування й подія «дані PI без активного проєкту»).</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ProjectRolloverPending>> ListPendingAsync(CancellationToken ct);

    /// <summary>
    /// Рядки розрахункових потоків попередника за місяці року <paramref name="year"/>, у яких немає АКТИВНОГО
    /// проєкту-власника (чернетка власником не вважається, §7.5).
    /// </summary>
    /// <param name="predecessorProjectId">Попередник.</param>
    /// <param name="year">Рік наступника.</param>
    /// <param name="ct">Скасування.</param>
    public Task<int> CountUnownedStreamRowsAsync(int predecessorProjectId, int year, CancellationToken ct);

    /// <summary>Чи є межа партицій <c>pf_ByPeriodKey</c> не раніше ключа; <c>null</c> — функції партиціонування немає.</summary>
    /// <param name="periodKey">Ключ періоду (РРРРММ).</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool?> HasPartitionBoundaryAsync(int periodKey, CancellationToken ct);

    /// <summary>Факти для попереджень перед активацією чернетки (§8.4).</summary>
    /// <param name="project">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<ProjectActivationFacts> ActivationFactsAsync(Project project, CancellationToken ct);

    /// <summary>Активні потоки, прив'язані до проєкту (після активації їх синхронізація ставиться в чергу, §8.4).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> ListBoundStreamIdsAsync(int projectId, CancellationToken ct);

    /// <summary>Відкидає незбережені зміни контексту після збою одного проєкту (решта прогону — з чистого аркуша).</summary>
    public void DiscardChanges();
}

/// <summary>Кандидат завдання переходу року.</summary>
/// <param name="Id">Проєкт.</param>
/// <param name="Code">Код.</param>
/// <param name="PeriodStart">Початок.</param>
/// <param name="PeriodEnd">Кінець.</param>
/// <param name="TimeZoneId">Пояс майданчика.</param>
/// <param name="RolloverEnabled">Перемикач проєкту; <c>null</c> — як у системі.</param>
/// <param name="RolloverLeadDays">Випередження проєкту; <c>null</c> — як у системі.</param>
public sealed record ProjectRolloverCandidate(
    int Id, string Code, DateOnly PeriodStart, DateOnly PeriodEnd, string? TimeZoneId, bool? RolloverEnabled,
    short? RolloverLeadDays);

/// <summary>Рядок переходу з неактивованим наступником.</summary>
/// <param name="PredecessorProjectId">Попередник.</param>
/// <param name="PredecessorCode">Код попередника.</param>
/// <param name="TimeZoneId">Пояс майданчика попередника.</param>
/// <param name="TargetYear">Рік наступника.</param>
/// <param name="Status">Стан рядка.</param>
/// <param name="RemindedAt">Коли нагадано.</param>
/// <param name="Successor">Наступник (за зв'язком <c>PredecessorProjectId</c>); <c>null</c> — немає.</param>
public sealed record ProjectRolloverPending(
    int PredecessorProjectId, string PredecessorCode, string? TimeZoneId, int TargetYear, ProjectRolloverStatus Status,
    DateTime? RemindedAt, ProjectRolloverLink? Successor);

/// <summary>Факти для попереджень перед активацією.</summary>
/// <param name="Templates">Приєднаних шаблонів.</param>
/// <param name="Routes">Маршрутів погодження рівня проєкту.</param>
/// <param name="StreamBindings">Прив'язок потоків проєкту.</param>
/// <param name="PredecessorStreamBindings">Прив'язок потоків попередника (0 — попередника немає).</param>
/// <param name="YearSourcesMissing">
/// Суб'єктів, у яких проєкт-джерело на рік попередника — попередник, а запису на рік цього проєкту немає.
/// </param>
public sealed record ProjectActivationFacts(
    int Templates, int Routes, int StreamBindings, int PredecessorStreamBindings, int YearSourcesMissing);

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
    int SourceProjectsSkipped)
{
    /// <summary>Які саме призначення ролей дістали наступника й з якими межами періодів — для журналу безпеки.</summary>
    public IReadOnlyList<ProjectRolloverScopeChange> RoleScopeChanges { get; init; } = [];
}

/// <summary>Призначення ролі, в область якого перехід року додав наступника (варіант B: межі — власні, зсунуті на рік).</summary>
/// <param name="AssignmentId">Призначення (<c>sec.RoleAssignment.Id</c>).</param>
/// <param name="RoleId">Роль.</param>
/// <param name="UserId">Користувач; <c>null</c> — призначення групі.</param>
/// <param name="PrincipalSid">SID групи; <c>null</c> — призначення користувачу.</param>
/// <param name="PeriodFrom">Перший період наступника; <c>null</c> — без нижньої межі.</param>
/// <param name="PeriodTo">Останній період наступника; <c>null</c> — без верхньої межі.</param>
public sealed record ProjectRolloverScopeChange(
    int AssignmentId, int RoleId, int? UserId, string? PrincipalSid, int? PeriodFrom, int? PeriodTo);
