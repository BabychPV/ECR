// tests/Ecr.Infrastructure.Tests/Security/AdministratorScopeIgnoredProfileTests.cs
using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// b48 AC-1 (слово людини 06.12: «Адміністратор може все в системі без обмежень»): уже збережена область на ролі
/// адміністратора всього (право <see cref="AccessProfile.AdministerAllPermission"/>) його не обмежує — профіль РЕАЛЬНОГО
/// <see cref="AccessDecisionService.BuildProfileAsync"/> такий самий, як для безобласної ролі. AC-2: інші ролі з тією
/// самою областю звужуються, як і доти.
/// </summary>
/// <remarks>
/// Мутація: прибрати блок <c>administratorRoleIds</c> в <c>AccessDecisionService.AssembleProfileAsync</c> — червоніє
/// <c>Звужена_область_ролі_адміністратора_ігнорується</c> (AdministersAll = false, шар області є).
/// </remarks>
[Collection("SqlServer")]
public sealed class AdministratorScopeIgnoredProfileTests(SqlServerFixture sql) : IDisposable
{
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    public void Dispose() => _memory.Dispose();

    private static LocalizedText Text(string v) => new(new Dictionary<string, string> { ["en"] = v });

    private async Task<int> UserAsync(int projectId, bool narrowed, params string[] permissions)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();

        var user = new User($"b48_{Guid.NewGuid():N}"[..20], "b48 admin scope", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"B48_{Guid.NewGuid():N}"[..20]), Text("b48 role"));
        db.Roles.Add(role);
        await db.SaveChangesAsync(CancellationToken.None);

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        // Як на live (f13-b47-m7): область — один проєкт і один місяць 2026-11.
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(narrowed
            ? RoleAssignmentScope.Create([projectId], null, new PeriodKey(202611), new PeriodKey(202611))
            : RoleAssignmentScope.Create([projectId]));
        db.RoleAssignments.Add(assignment);
        await db.SaveChangesAsync(CancellationToken.None);

        return user.Id;
    }

    private async Task<AccessProfile> ProfileAsync(int userId)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(userId);
        currentUser.GroupSids.Returns([]);
        var service = new AccessDecisionService(
            db, new MetadataCache(_memory, db), new AccessProfileCache(_memory), new TestClock(DateTime.UtcNow),
            currentUser, new WorkflowStore(db));

        return await service.BuildProfileAsync(userId, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "b48")]
    public async Task Звужена_область_ролі_адміністратора_ігнорується(bool narrowed)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(columnCount: 1, rowCount: 1, ct: CancellationToken.None);
        var admin = await UserAsync(
            doc.ProjectId, narrowed, "Document.View", AccessProfile.AdministerAllPermission, "Security.ManageUsers");

        var profile = await ProfileAsync(admin);

        Assert.True(profile.AdministersAll);
        Assert.Contains("Security.ManageUsers", profile.Permissions);
        Assert.Empty(profile.Scoped);
        Assert.Null(profile.UnscopedRoleIds);

        // Будь-який проєкт, не лише той, що в області.
        Assert.Equal(GrantLevel.Manage, profile.LevelFor(ResourceKind.Project, doc.ProjectId));
        Assert.Equal(GrantLevel.Manage, profile.LevelFor(ResourceKind.Project, doc.ProjectId + 1_000_000));
    }

    /// <summary>AC-2: та сама область на звичайній ролі звужує, як і доти.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "b48")]
    public async Task Область_звичайної_ролі_звужує_як_доти(bool narrowed)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(columnCount: 1, rowCount: 1, ct: CancellationToken.None);
        var user = await UserAsync(doc.ProjectId, narrowed, "Document.View", "Document.ViewAll", "Security.ManageUsers");

        var profile = await ProfileAsync(user);

        Assert.False(profile.AdministersAll);
        Assert.DoesNotContain("Document.View", profile.Permissions);
        Assert.DoesNotContain("Security.ManageUsers", profile.Permissions);
        Assert.NotNull(profile.UnscopedRoleIds);
        // Звужена роль без грантів шару може й не дати (D-214) — але ніколи не діє як безобласна.
        var present = profile.Scoped.TryGetValue(doc.ProjectId, out var here);
        Assert.True(narrowed ? !present || here!.Narrowed.Count > 0 : present && here!.Narrowed.Count == 0);
        Assert.False(profile.Scoped.ContainsKey(doc.ProjectId + 1_000_000));
    }
}
