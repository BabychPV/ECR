// src/Ecr.Application/Ports/IEffectiveAccessStore.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Один рядок «звідки береться доступ»: призначення ролі людині плюс те, що ця роль
/// каже про конкретний ресурс (ФВ-6.16, D-220).
/// </summary>
/// <param name="RoleId">Роль.</param>
/// <param name="RoleCode">Код ролі.</param>
/// <param name="PrincipalSid">SID групи; <c>null</c> — призначення особисте.</param>
/// <param name="ValidFrom">Початок дії призначення.</param>
/// <param name="ValidTo">Кінець дії призначення.</param>
/// <param name="IsEffective">Чи чинне призначення на дату запиту (рахує домен).</param>
/// <param name="ScopeJson">Область дії призначення; <c>null</c> — без області.</param>
/// <param name="PermissionCode">Код функціонального права; <c>null</c> — рядок про ресурсний грант.</param>
/// <param name="Level">Рівень гранта; <c>null</c> для рядка про функціональне право.</param>
/// <param name="IsDeny">Явна заборона.</param>
/// <param name="RoleIgnoresScope">
/// ✎ b48: the role is an administrator of everything (<c>AccessProfile.RoleIgnoresScope</c>): the stored scope <paramref name="ScopeJson"/>
/// does not apply, the assignment is shown as scope-less — the same way the profile counts it.
/// </param>
public sealed record AccessSourceRow(
    int RoleId,
    string RoleCode,
    string? PrincipalSid,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    bool IsEffective,
    string? ScopeJson,
    string? PermissionCode,
    GrantLevel? Level,
    bool IsDeny,
    bool RoleIgnoresScope = false);

/// <summary>Chain of ancestors of a sheet, table or column in the project template (FR-6.16).</summary>
/// <param name="SheetDefId">Sheet (for the sheet itself — itself).</param>
/// <param name="SheetCode">Sheet code: whether the layer of a role narrowed by sheets applies depends on it.</param>
/// <param name="TableDefId">Table; <c>null</c> for a sheet.</param>
/// <param name="ColumnDefId">Column; <c>null</c> for a sheet and a table.</param>
public sealed record ResourceChain(int SheetDefId, string SheetCode, int? TableDefId, int? ColumnDefId);

/// <summary>Reading access sources for the "resource → level → role grant" breakdown.</summary>
public interface IEffectiveAccessStore
{
    /// <summary>
    /// Ланцюжок предків ресурсу в шаблоні проєкту; <c>null</c> — проєкту немає або ресурс не з його
    /// версії шаблону. Ідентифікатори аркуша, таблиці й колонки — версії шаблону, спільної для проєктів,
    /// тому без проєкту предків (а отже й рівня) не визначити.
    /// </summary>
    /// <param name="kind">Аркуш, таблиця чи колонка.</param>
    /// <param name="resourceId">Ідентифікатор.</param>
    /// <param name="projectId">Проєкт, у якому питають.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<ResourceChain?> ResolveChainAsync(ResourceKind kind, int resourceId, int projectId, CancellationToken ct);

    /// <summary>Чи існує ресурс.</summary>
    /// <param name="kind">Вид ресурсу.</param>
    /// <param name="resourceId">Ідентифікатор.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> ResourceExistsAsync(ResourceKind kind, int resourceId, CancellationToken ct);

    /// <summary>
    /// A person's assignments (personal and addressed to <paramref name="groupSids"/>) and what their
    /// roles say about the resource.
    /// </summary>
    /// <param name="userId">Людина.</param>
    /// <param name="groupSids">Групи сесії; порожньо для чужого запису (`P-02`).</param>
    /// <param name="kind">Вид ресурсу.</param>
    /// <param name="resourceId">Ідентифікатор ресурсу.</param>
    /// <param name="permissionCodes">Функціональні права, які теж дають доступ до ресурсу.</param>
    /// <param name="utcNow">Момент (UTC), на який рахується чинність призначень (місцева доба).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ The selection of assignments is the same one that builds the profile (<c>AccessDecisionService.LoadAsync</c>):
    /// personal plus group, newest first, with the same ceiling. A different selection would show
    /// not what the system decides access by.
    /// </remarks>
    public Task<IReadOnlyList<AccessSourceRow>> ListSourcesAsync(
        int userId,
        IReadOnlyList<string> groupSids,
        ResourceKind kind,
        int resourceId,
        IReadOnlyCollection<string> permissionCodes,
        DateTime utcNow,
        CancellationToken ct);
}
