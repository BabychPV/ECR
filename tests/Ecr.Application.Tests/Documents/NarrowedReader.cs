using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;

namespace Ecr.Application.Tests.Documents;

/// <summary>A reader of the project whose only role is limited to months (D-214).</summary>
internal static class NarrowedReader
{
    /// <summary>The profile: a grant for the project in the given months, nothing outside them.</summary>
    /// <param name="from">First month.</param>
    /// <param name="to">Last month.</param>
    /// <param name="permission">Right of the reader.</param>
    public static AccessProfile Of(int from, int to, string permission = "Document.View")
    {
        var basis = new AccessBuilder { UserId = 9 }.Permission(permission).Build();
        var layer = new NarrowedAccess(
            null, new PeriodKey(from), new PeriodKey(to),
            new Dictionary<string, GrantLevel> { [$"{ResourceKind.Project}:{AccessBuilder.ProjectId}"] = GrantLevel.Read },
            new HashSet<string>(), new HashSet<int> { 5 }, new HashSet<string>());

        return new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = basis.CacheKey,
            UserId = 9,
            SecurityStamp = basis.SecurityStamp,
            Permissions = basis.Permissions,
            Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(),
            RoleIds = new HashSet<int> { 5 },
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [AccessBuilder.ProjectId] = new(
                    new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
                {
                    Narrowed = [layer],
                },
            },
        };
    }
}
