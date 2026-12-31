// tests/Ecr.Infrastructure.Tests/Security/OwnerStandInDecisionTests.OwnRoles.cs
using Ecr.Application.Common;
using Ecr.Domain.Entities.Security;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>F384: a role by a Windows group is known only while its owner is signed in, so it does not count for a person set in their place.</summary>
public sealed partial class OwnerStandInDecisionTests
{
    [Fact]
    public async Task A_role_by_a_group_is_not_a_role_of_their_own()
    {
        var world = await ArrangeAsync();
        var group = $"S-1-5-21-{Guid.NewGuid():N}"[..40];
        try
        {
            await using var db = sql.CreateContext();
            await db.RoleAssignments.Where(a => a.UserId == world.Owner).ExecuteDeleteAsync();
            db.RoleAssignments.Add(new RoleAssignment(world.Role, null, group));
            await db.SaveChangesAsync();
            var signedIn = Substitute.For<ICurrentUser>();
            signedIn.UserId.Returns(world.Owner);
            signedIn.GroupSids.Returns([group]);
            var service = new AccessDecisionService(
                db, new MetadataCache(memory, db), new AccessProfileCache(memory), new TestClock(Evening), signedIn, new WorkflowStore(db));

            Assert.True((await service.BuildProfileAsync(world.Owner, CancellationToken.None)).MayOwnDocumentsIn(world.Document.ProjectId));
            Assert.False((await service.BuildProfileByOwnRolesAsync(world.Owner, CancellationToken.None))!.MayOwnDocumentsIn(world.Document.ProjectId));

            await GiveRoleAsync(db, world);
            Assert.True((await service.BuildProfileByOwnRolesAsync(world.Owner, CancellationToken.None))!.MayOwnDocumentsIn(world.Document.ProjectId));

            await db.Users.Where(u => u.Id == world.Owner).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false));
            Assert.Null(await service.BuildProfileByOwnRolesAsync(world.Owner, CancellationToken.None));
        }
        finally
        {
            await using (var db = sql.CreateContext())
            {
                await db.RoleAssignments.Where(a => a.PrincipalSid == group).ExecuteDeleteAsync();
            }

            await CleanAsync(world);
        }
    }
}
