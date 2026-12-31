using Ecr.Application.Common;
using Ecr.Application.Projects;

namespace Ecr.Application.Ports;

/// <summary>Читання проєктів для переліків.</summary>
/// <remarks>
/// Окремо від <see cref="IPeriodStore"/>: той віддає ПРОЄКТ ІЗ ПЕРІОДАМИ для
/// операцій над календарем, а тут потрібен плоский зріз для списку. Спільний
/// метод означав би, що кожен перелік тягне повний граф періодів — на сотні
/// проєктів це сотні тисяч рядків заради двох колонок на екрані.
/// </remarks>
public interface IProjectStore
{
    /// <summary>Сторінка проєктів серед <paramref name="visibleIds"/>.</summary>
    /// <remarks>
    /// ⛔ Фільтр доступу — ЧАСТИНА запиту, а не пост-обробка сторінки: інакше
    /// сторінка з N перших проєктів бази, відфільтрована після `Take`, лишає
    /// користувача з грантом на (N+1)-й проєкт із порожнім переліком.
    /// </remarks>
    public Task<PagedResult<ProjectSummary>> ListAsync(
        CursorRequest page, IReadOnlyCollection<int> visibleIds, CancellationToken ct);

    /// <summary>✎ P-1129-ACCESS: те саме; у проєктах <paramref name="ownOnlyIds"/> рахуються лише документи власника.</summary>
    /// <param name="page">Сторінка.</param>
    /// <param name="visibleIds">Видимі проєкти.</param>
    /// <param name="ownOnlyIds">Проєкти режиму власника, де читач бачить лише власні документи.</param>
    /// <param name="userId">Читач.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PagedResult<ProjectSummary>> ListAsync(
        CursorRequest page, IReadOnlyCollection<int> visibleIds, IReadOnlyCollection<int> ownOnlyIds, int userId, CancellationToken ct)
        => ListAsync(page, visibleIds, ct);

    /// <summary>The same; single documents of other owners that the reader works in are counted too.</summary>
    /// <param name="page">Page.</param>
    /// <param name="visibleIds">Projects the reader sees.</param>
    /// <param name="ownOnlyIds">Of them, those where the reader sees only their own documents.</param>
    /// <param name="userId">The reader.</param>
    /// <param name="alsoDocumentIds">Documents that the reader works in today in place of their owners.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PagedResult<ProjectSummary>> ListAsync(
        CursorRequest page, IReadOnlyCollection<int> visibleIds, IReadOnlyCollection<int> ownOnlyIds, int userId,
        IReadOnlyCollection<long> alsoDocumentIds, CancellationToken ct);

    /// <summary>
    /// Факти для рішення «чи можна видалити проєкт» (UAT 08.11, сценарій c); <c>null</c> — проєкту немає.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<ProjectDeletionFacts?> GetDeletionFactsAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// Видаляє проєкт разом із його налаштуваннями (періоди, прив'язка версії шаблону, маршрут погодження, гранти).
    /// Викликати лише після перевірки <see cref="ProjectDeletionFacts"/>; документів і історії видалення не чіпає —
    /// з ними база відмовить зовнішнім ключем.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task DeleteAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// Прибирає проєкт з областей дії ролей (перелік проєктів і власні межі періодів); призначення, чия область
    /// складалася лише з цього проєкту, видаляється (порожня область не стає «всі проєкти»). Зіпсована область не
    /// чіпається. Зміни зберігає викликач. Див. <see cref="Projects.ProjectRoleScopeCleanup"/>.
    /// </summary>
    /// <param name="projectId">Проєкт, що видаляється.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Зачеплені призначення.</returns>
    public Task<IReadOnlyList<ProjectRoleScopeRemoval>> RemoveFromRoleScopesAsync(int projectId, CancellationToken ct);
}

/// <summary>Призначення ролі, з області якого прибрано видалений проєкт.</summary>
/// <param name="AssignmentId">Призначення (<c>sec.RoleAssignment.Id</c>).</param>
/// <param name="RoleId">Роль.</param>
/// <param name="UserId">Користувач; <c>null</c> — призначення групі.</param>
/// <param name="PrincipalSid">SID групи; <c>null</c> — призначення користувачу.</param>
/// <param name="AssignmentRemoved">Область складалася лише з цього проєкту — призначення видалено.</param>
/// <param name="ScopeBefore">Область до зміни (для журналу безпеки).</param>
public sealed record ProjectRoleScopeRemoval(
    int AssignmentId, int RoleId, int? UserId, string? PrincipalSid, bool AssignmentRemoved, string ScopeBefore);

/// <summary>Факти проєкту для видалення.</summary>
/// <param name="Code">Код проєкту (для журналу).</param>
/// <param name="Status">Стан проєкту.</param>
/// <param name="TemplateVersionId">Версія шаблону (для журналу).</param>
/// <param name="DocumentCount">Скільки документів.</param>
/// <param name="HistoryCount">
/// Скільки записів історії, які видалення знищило б: прогони розрахунків, зрізи звітів, архівації, погодження
/// перерахунку. Будь-який — відмова: це вже не «порожня чернетка».
/// </param>
public sealed record ProjectDeletionFacts(
    string Code, Domain.Enums.ProjectStatus Status, int TemplateVersionId, int DocumentCount, int HistoryCount);
