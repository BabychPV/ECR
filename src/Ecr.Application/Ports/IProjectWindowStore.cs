// src/Ecr.Application/Ports/IProjectWindowStore.cs
using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window (етап 2, §5.2 пп. 4, 5): дані дій над вікном проєкту — журнал зміни зміщення, проєкти, що успадковують
/// системне типове, і самі системні налаштування вікна (<c>sys_ecr.SystemSetting</c>, поза моделлю EF).
/// </summary>
public interface IProjectWindowStore
{
    /// <summary>Додає рядок журналу <c>doc.ProjectWindowChange</c> (зберігає <c>IUnitOfWork.SaveChangesAsync</c>).</summary>
    /// <param name="change">Запис.</param>
    public void AddChange(ProjectWindowChange change);

    /// <summary>
    /// Проєкти без власного зміщення (<c>WindowOffsetDays IS NULL</c>) — відстежувані, без періодів: зміна системного
    /// типового рухає їхні вікна, а для проєктів із завершеним роком фіксує число як власне.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<Project>> ListInheritingProjectsAsync(CancellationToken ct);

    /// <summary>
    /// Шаблони з ВЛАСНИМ зміщенням вікна в неархівованих проєктах без власного зміщення: зміна системного типового
    /// відмовляє, якщо такий шаблон став би ширшим за нове вікно свого проєкту.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<ProjectTemplateWindowRow>> ListInheritingTemplateOffsetsAsync(CancellationToken ct);

    /// <summary>Сире значення системного налаштування; <c>null</c> — рядка немає.</summary>
    /// <param name="key">Ключ.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<string?> ReadSettingAsync(string key, CancellationToken ct);

    /// <summary>Записує системне налаштування (UPDATE, за відсутності рядка — INSERT).</summary>
    /// <param name="key">Ключ.</param>
    /// <param name="value">Значення.</param>
    /// <param name="description">Опис для нового рядка.</param>
    /// <param name="byUserId">Хто змінює.</param>
    /// <param name="at">Коли.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task WriteSettingAsync(string key, string value, string description, int byUserId, DateTime at, CancellationToken ct);

    /// <summary>Поля вікна проєкту без завантаження періодів; <c>null</c> — проєкту немає.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ProjectWindowFacts?> FindFactsAsync(int projectId, CancellationToken ct);

    /// <summary>Ім'я користувача для показу власника; <c>null</c> — немає такого.</summary>
    /// <param name="userId">Користувач.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<string?> FindUserDisplayNameAsync(int userId, CancellationToken ct);
}

/// <summary>Шаблон у проєкті з власним зміщенням вікна.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="ProjectTemplateId">Рядок шаблону в проєкті.</param>
/// <param name="TemplateId">Шаблон.</param>
/// <param name="TemplateCode">Код шаблону.</param>
/// <param name="WindowOffsetDays">Власне зміщення шаблону, днів.</param>
public sealed record ProjectTemplateWindowRow(int ProjectId, int ProjectTemplateId, int TemplateId, string TemplateCode, int WindowOffsetDays);
