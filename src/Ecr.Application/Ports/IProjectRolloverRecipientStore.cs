// src/Ecr.Application/Ports/IProjectRolloverRecipientStore.cs
namespace Ecr.Application.Ports;

/// <summary>Рядок переліку отримувачів сповіщень переходу року.</summary>
/// <param name="UserId">Користувач; <c>null</c> — рядок ролі.</param>
/// <param name="RoleId">Роль; <c>null</c> — рядок користувача.</param>
/// <param name="Email">Канал «пошта».</param>
/// <param name="MyTasks">Канал «Мої завдання».</param>
public sealed record ProjectRolloverRecipientEntry(int? UserId, int? RoleId, bool Email, bool MyTasks);

/// <summary>Коротка картка користувача (вибір отримувача, чинний перелік).</summary>
/// <param name="Id">Користувач.</param>
/// <param name="UserName">Логін.</param>
/// <param name="DisplayName">Ім'я.</param>
/// <param name="Email">Адреса пошти; <c>null</c> — не задано.</param>
/// <param name="IsActive">Активний.</param>
public sealed record ProjectRolloverUserCard(int Id, string UserName, string DisplayName, string? Email, bool IsActive);

/// <summary>Коротка картка ролі.</summary>
/// <param name="Id">Роль.</param>
/// <param name="Code">Код.</param>
/// <param name="IsActive">Активна.</param>
public sealed record ProjectRolloverRoleCard(int Id, string Code, bool IsActive);

/// <summary>
/// ✎ project-window (етап 6, §9 п.1–2): перелік отримувачів сповіщень переходу року (<c>sys_ecr.ProjectRolloverRecipient</c>,
/// таблиця поза моделлю EF) і факти для розв'язувача й листів.
/// </summary>
/// <remarks>
/// ⚠ Власного <c>SaveChanges</c>/транзакції НЕМАЄ: запис іде в транзакції викликача (збереження переліку, копія переліку
/// на наступника в транзакції фабрики переходу року).
/// </remarks>
public interface IProjectRolloverRecipientStore
{
    /// <summary>Перелік проєкту; <paramref name="projectId"/> = <c>null</c> — системні типові.</summary>
    /// <param name="projectId">Проєкт або <c>null</c>.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>Рядки зниклих користувачів і ролей не повертаються (FK на них немає).</remarks>
    public Task<IReadOnlyList<ProjectRolloverRecipientEntry>> ListAsync(int? projectId, CancellationToken ct);

    /// <summary>Замінює перелік цілком (порожній — «як у системі» для проєкту; «немає типових» для системи).</summary>
    /// <param name="projectId">Проєкт або <c>null</c>.</param>
    /// <param name="entries">Новий перелік (без повторів).</param>
    /// <param name="ct">Скасування.</param>
    public Task ReplaceAsync(int? projectId, IReadOnlyList<ProjectRolloverRecipientEntry> entries, CancellationToken ct);

    /// <summary>Копіює ВЛАСНИЙ перелік проєкту на інший проєкт (перехід року); наявний перелік цілі не змінюється.</summary>
    /// <param name="fromProjectId">Попередник.</param>
    /// <param name="toProjectId">Наступник.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки рядків скопійовано.</returns>
    public Task<int> CopyAsync(int fromProjectId, int toProjectId, CancellationToken ct);

    /// <summary>Власник проєкту (<c>doc.Project.OwnerUserId</c>); <c>null</c> — немає або проєкту немає.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<int?> OwnerAsync(int projectId, CancellationToken ct);

    /// <summary>Картки користувачів (будь-якого стану) за Id.</summary>
    /// <param name="userIds">Користувачі.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ProjectRolloverUserCard>> UsersAsync(IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>Картки ролей (будь-якого стану) за Id.</summary>
    /// <param name="roleIds">Ролі.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ProjectRolloverRoleCard>> RolesAsync(IReadOnlyCollection<int> roleIds, CancellationToken ct);

    /// <summary>
    /// АКТИВНІ користувачі, яким АКТИВНУ роль призначено напряму і чиє призначення діє зараз у проєкті (строки й область
    /// дії ролі). Адреса пошти не потрібна: канал «Мої завдання» її не вимагає.
    /// </summary>
    /// <param name="roleIds">Ролі.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> RoleHoldersAsync(IReadOnlyCollection<int> roleIds, int projectId, CancellationToken ct);

    /// <summary>Активні ролі з правом <paramref name="permissionCode"/>.</summary>
    /// <param name="permissionCode">Код права.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> RolesWithPermissionAsync(string permissionCode, CancellationToken ct);

    /// <summary>Коди шаблонів проєкту, для яких опубліковано новішу версію, ніж приєднана.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<string>> TemplatesWithNewerVersionAsync(int projectId, CancellationToken ct);

    /// <summary>Посилання на вкладку життєвого циклу проєкту (з зовнішньою адресою застосунку, якщо задана).</summary>
    /// <param name="projectId">Проєкт.</param>
    public string ProjectLink(int projectId);

    /// <summary>Пошук користувачів для вибору отримувача: логін, ім'я або адреса містить текст; активні першими.</summary>
    /// <param name="text">Текст; порожньо — перші за іменем.</param>
    /// <param name="limit">Скільки повернути.</param>
    /// <param name="matchEmail">Шукати й за адресою пошти (лише для <c>Security.ManageUsers</c>).</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ProjectRolloverUserCard>> SearchUsersAsync(
        string? text, int limit, bool matchEmail, CancellationToken ct);
}
