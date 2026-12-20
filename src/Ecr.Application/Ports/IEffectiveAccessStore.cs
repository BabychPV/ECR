// src/Ecr.Application/Ports/IEffectiveAccessStore.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// One "where access comes from" row: a role assignment to a person plus what that role
/// says about a specific resource (FR-6.16, D-220).
/// </summary>
/// <param name="RoleId">Role.</param>
/// <param name="RoleCode">Role code.</param>
/// <param name="PrincipalSid">Group SID; <c>null</c> — a personal assignment.</param>
/// <param name="ValidFrom">Start of the assignment's validity.</param>
/// <param name="ValidTo">End of the assignment's validity.</param>
/// <param name="IsEffective">Whether the assignment is in effect on the query date (computed by the domain).</param>
/// <param name="ScopeJson">Scope of the assignment; <c>null</c> — no scope.</param>
/// <param name="PermissionCode">Functional permission code; <c>null</c> — a row about a resource grant.</param>
/// <param name="Level">Grant level; <c>null</c> for a functional permission row.</param>
/// <param name="IsDeny">Explicit prohibition.</param>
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
    /// Chain of ancestors of a resource in the project template; <c>null</c> — no such project or the resource is not from its
    /// template version. Sheet, table and column identifiers belong to a template version shared by projects,
    /// so without a project the ancestors (and hence the level) cannot be determined.
    /// </summary>
    /// <param name="kind">Sheet, table or column.</param>
    /// <param name="resourceId">Identifier.</param>
    /// <param name="projectId">Project in which the question is asked.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ResourceChain?> ResolveChainAsync(ResourceKind kind, int resourceId, int projectId, CancellationToken ct);

    /// <summary>Whether the resource exists.</summary>
    /// <param name="kind">Resource kind.</param>
    /// <param name="resourceId">Identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> ResourceExistsAsync(ResourceKind kind, int resourceId, CancellationToken ct);

    /// <summary>
    /// A person's assignments (personal and addressed to <paramref name="groupSids"/>) and what their
    /// roles say about the resource.
    /// </summary>
    /// <param name="userId">Person.</param>
    /// <param name="groupSids">Session groups; empty for someone else's record (`P-02`).</param>
    /// <param name="kind">Resource kind.</param>
    /// <param name="resourceId">Resource identifier.</param>
    /// <param name="permissionCodes">Functional permissions that also give access to the resource.</param>
    /// <param name="utcNow">Moment (UTC) at which assignment validity is computed (local day).</param>
    /// <param name="ct">Cancellation token.</param>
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
