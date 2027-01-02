// src/Ecr.Application/Registries/RegistrySight.cs
using Ecr.Application.Security;
using Ecr.Domain.Enums;

namespace Ecr.Application.Registries;

/// <summary>
/// Which registries the text of a refusal may name to a person. Ask only when there is something to refuse: a profile is read.
/// </summary>
public static class RegistrySight
{
    /// <summary>Answers by the id of a registry; without a known person no registry is named.</summary>
    /// <param name="access">Access decisions; <c>null</c> - no registry is named.</param>
    /// <param name="userId">The person; <c>null</c> - no registry is named.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<Func<int, bool>> OfAsync(IAccessDecisionService? access, int? userId, CancellationToken ct)
        => access is not null && userId is { } id
            ? Of(await access.BuildProfileAsync(id, ct).ConfigureAwait(false))
            : _ => false;

    /// <summary>The same for a profile that is already read.</summary>
    /// <param name="profile">Profile of the person.</param>
    internal static Func<int, bool> Of(AccessProfile profile)
        => registryDefId => RegistryAccess.CanAccess(profile, "Registry.View", GrantLevel.Read, registryDefId);
}
