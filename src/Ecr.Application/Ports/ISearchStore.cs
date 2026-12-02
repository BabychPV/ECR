// src/Ecr.Application/Ports/ISearchStore.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>Що саме дозволено шукати поточному користувачу (BE-19).</summary>
/// <param name="DocumentProjects">Проєкти, документи яких видно; <c>null</c> — документи не шукати.</param>
/// <param name="Templates">Чи шукати шаблони.</param>
/// <param name="Registries">Чи шукати довідники.</param>
/// <param name="DeniedRegistries">Довідники з явною забороною (S18): їх не шукати; <c>null</c> — заборон немає.</param>
/// <param name="ParticipatedDocuments">
/// D-444 (AN-131): документи, відкриті наданням учасника, — шукаються ДОДАТКОВО до <paramref name="DocumentProjects"/>
/// (поза проєктами з <paramref name="ParticipationDeniedProjects"/>); <c>null</c> — немає.
/// </param>
/// <param name="ParticipationDeniedProjects">Проєкти з забороною ролі: їхніх документів жодне надання не відкриває.</param>
/// <param name="OwnedProjects">
/// ✎ P-1129-ACCESS (3a): проєкти режиму власника, де видно лише ВЛАСНІ документи <paramref name="OwnerUserId"/> — додатково
/// до <paramref name="DocumentProjects"/> (та сама множина, що в переліку); <c>null</c> — немає (Legacy).
/// </param>
/// <param name="OwnerUserId">Читач — власник документів <paramref name="OwnedProjects"/>.</param>
/// <param name="RoleScope">✎ P-1201-LIMITS (R3): межа звуженої ролі заступника чи супервізора (як у переліку); <c>null</c> — немає.</param>
public sealed record SearchScope(
    IReadOnlyCollection<int>? DocumentProjects,
    bool Templates,
    bool Registries,
    IReadOnlyCollection<int>? DeniedRegistries = null,
    IReadOnlyCollection<long>? ParticipatedDocuments = null,
    IReadOnlyCollection<int>? ParticipationDeniedProjects = null,
    IReadOnlyCollection<int>? OwnedProjects = null,
    int OwnerUserId = 0,
    DocumentRoleScope? RoleScope = null);

/// <summary>Сирий збіг пошуку до локалізації назви.</summary>
/// <param name="Kind">Тип сутності: <c>document</c>, <c>template</c>, <c>registry</c>.</param>
/// <param name="Id">Ідентифікатор сутності.</param>
/// <param name="Code">Код (для документа — <c>BusinessKey</c>).</param>
/// <param name="Name">Назва мовами каталогу; <c>null</c> — не задано.</param>
public sealed record SearchRow(string Kind, long Id, string Code, LocalizedText? Name);

/// <summary>Пошук даних для командної палітри за підрядком коду чи назви.</summary>
public interface ISearchStore
{
    /// <summary>Шукає в межах <paramref name="scope"/>; кожен тип — не більше <paramref name="perKind"/>.</summary>
    /// <param name="term">Підрядок, уже обрізаний і не коротший за мінімум.</param>
    /// <param name="scope">Межа видимості.</param>
    /// <param name="perKind">Стеля збігів на один тип сутності.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<SearchRow>> SearchAsync(
        string term, SearchScope scope, int perKind, CancellationToken ct);
}
