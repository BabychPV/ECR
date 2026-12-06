// tests/Ecr.Infrastructure.Tests/Security/AdministratorScopeIgnoredStoresTests.cs
using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// ✎ b48 (огляд admin-unscoped): уже збережена область на ролі адміністратора всього (право
/// <see cref="AccessProfile.AdministerAllPermission"/>) не діє в профілі — і так само не діє в лічильнику адміністраторів,
/// у вимкненні bootstrap (<see cref="UserStore"/>) і в джерелах екрана «чому такий доступ» (<see cref="EffectiveAccessStore"/>).
/// Одне правило — <see cref="AccessProfile.RoleIgnoresScope"/>.
/// </summary>
[Collection("SqlServer")]
public sealed class AdministratorScopeIgnoredStoresTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 9, 21, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    private int _sidCounter;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-12")]
    [Trait("Finding", "b48")]
    public async Task Адміністратор_усього_з_областю_рахується_носієм_а_звичайна_роль_з_областю_ні()
    {
        const string permission = "Security.ManageUsers";
        await using var db = Context();

        var admin = Role(db, "HA", permission, AccessProfile.AdministerAllPermission);
        var plain = Role(db, "HP", permission);
        await db.SaveChangesAsync();
        AddPermissions(db, admin, plain);

        var scopedAdmin = Local(db, "sad");
        var scopedPlain = Local(db, "spl");
        await db.SaveChangesAsync();
        Scoped(db, admin.Role, scopedAdmin);
        Scoped(db, plain.Role, scopedPlain);
        await db.SaveChangesAsync();

        var store = new UserStore(db);
        var all = await store.CountActivePermissionHoldersAsync(permission, null, Now, CancellationToken.None);

        async Task<int> Contribution(User user)
            => all - await store.CountActivePermissionHoldersAsync(permission, user.Id, Now, CancellationToken.None);

        // ⚠ МУТАЦІЙНИЙ ДОКАЗ: `ActsGloballyAsync` → лише `ScopeJson == null` — адміністратор усього з областю
        // переставав рахуватися, і «останнього адміністратора» можна було б зняти, хоча профіль його адміном лишає.
        Assert.Equal(1, await Contribution(scopedAdmin));
        Assert.Equal(0, await Contribution(scopedPlain));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.18")]
    [Trait("Finding", "b48")]
    public async Task Доменний_адміністратор_усього_з_областю_вимикає_bootstrap()
    {
        await using var db = Context();
        await using var tx = await db.Database.BeginTransactionAsync();

        // Власне право-зонд у транзакції без коміту: відповідь глобальна, чужі записи його не мають.
        var probe = $"Probe.B48Admin{_tag}";
        db.Permissions.Add(new Permission(probe, "Security", Text("Probe"), isDangerous: true));
        var admin = Role(db, "BA", probe, AccessProfile.AdministerAllPermission);
        var plain = Role(db, "BP", probe);
        await db.SaveChangesAsync();
        AddPermissions(db, admin, plain);
        await db.SaveChangesAsync();

        var store = new UserStore(db);

        Scoped(db, plain.Role, await Domain(db, "spl"));
        await db.SaveChangesAsync();
        Assert.False(
            await store.HasActiveDomainAdminAsync(probe, Now, CancellationToken.None),
            "звичайна роль з областю не дає глобального Security.*");

        // ⚠ МУТАЦІЙНИЙ ДОКАЗ: умова області без `RoleIgnoresScope` — адміністратор усього з областю не вимикав би bootstrap.
        Scoped(db, admin.Role, await Domain(db, "sad"));
        await db.SaveChangesAsync();
        Assert.True(await store.HasActiveDomainAdminAsync(probe, Now, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-6.16")]
    [Trait("Finding", "b48")]
    public async Task Джерела_доступу_позначають_область_адміністратора_всього_як_недіючу()
    {
        await using var db = Context();

        var admin = Role(db, "SA", "Document.View", AccessProfile.AdministerAllPermission);
        var plain = Role(db, "SP", "Document.View");
        await db.SaveChangesAsync();
        AddPermissions(db, admin, plain);

        var user = Local(db, "src");
        await db.SaveChangesAsync();
        Scoped(db, admin.Role, user);
        Scoped(db, plain.Role, user);
        await db.SaveChangesAsync();

        var rows = await new EffectiveAccessStore(db).ListSourcesAsync(
            user.Id, [], ResourceKind.Project, 1, ["Document.View"], Now, CancellationToken.None);

        // ⚠ МУТАЦІЙНИЙ ДОКАЗ: `ignoresScope = false` у сховищі — екран показував би адміністратора «поза областю».
        var by = rows.ToDictionary(r => r.RoleId);
        Assert.Equal(2, by.Count);
        Assert.True(by[admin.Role.Id].RoleIgnoresScope);
        Assert.NotNull(by[admin.Role.Id].ScopeJson);
        Assert.False(by[plain.Role.Id].RoleIgnoresScope);

        // Відбір прав для показу не змінився: лише запитані коди, не всі права ролі.
        Assert.All(rows, r => Assert.Equal("Document.View", r.PermissionCode));
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static void AddPermissions(EcrDbContext db, params (Role Role, string[] Codes)[] roles)
    {
        foreach (var (role, codes) in roles)
        {
            foreach (var code in codes)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, code));
            }
        }
    }

    private static void Scoped(EcrDbContext db, Role role, User user)
    {
        var assignment = new RoleAssignment(role.Id, user.Id, principalSid: null);
        assignment.SetScope(RoleAssignmentScope.Create([1]));
        db.RoleAssignments.Add(assignment);
    }

    private (Role Role, string[] Codes) Role(EcrDbContext db, string prefix, params string[] codes)
    {
        var role = new Role(EcrCode.Create($"{prefix}_{_tag}"), Text("Role"));
        db.Roles.Add(role);
        return (role, codes);
    }

    private User Local(EcrDbContext db, string prefix)
    {
        var user = new User($"{prefix}_{_tag}", prefix, AuthProvider.Local);
        user.SetPassword("hash");
        db.Users.Add(user);
        return user;
    }

    private async Task<User> Domain(EcrDbContext db, string prefix)
    {
        var user = User.CreateDomain(
            $"CORP\\{prefix}_{_tag}",
            prefix,
            $"S-1-5-21-{Convert.ToUInt32(_tag, 16)}-{++_sidCounter}",
            Now.AddDays(-2));
        user.RegisterSuccessfulLogin(Now.AddDays(-1));
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
