// tests/Ecr.Infrastructure.Tests/Security/RoleLifecycleStoreTests.cs
using Ecr.Domain.Entities.Security;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// Сховище ролей на справжній базі: лічильник залежних, перейменування й
/// видалення разом із набором прав (директива №15, BE-14).
/// </summary>
/// <remarks>
/// ⚠ Обробники перевірені на фікстурі в пам'яті, а вона не знає про
/// <c>FK_RolePerm_Role</c>: видалення ролі, що лишає рядки прав, у пам'яті
/// зелене, а в базі падає. Тому цей шлях пройдено тут.
/// </remarks>
[Collection("SqlServer")]
public sealed class RoleLifecycleStoreTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Роль_рахує_залежних_перейменовується_і_видаляється_разом_із_правами()
    {
        int roleId;

        await using (var db = Context())
        {
            // Права беруться з того, що є в базі: сід тут не гарантований, а
            // вигаданий код упав би на `FK_RolePerm_Perm`.
            var permissions = await db.Permissions.OrderBy(p => p.Id).Select(p => p.Id).Take(2).ToListAsync();

            roleId = await new UserStore(db).AddRoleAsync(
                new Role(EcrCode.Create($"LIFE_{_tag}"), Text("Life")), permissions, CancellationToken.None);

            db.RoleAssignments.Add(new RoleAssignment(roleId, userId: null, principalSid: $"S-1-5-21-{_tag}"));
            await db.SaveChangesAsync();
        }

        await using (var db = Context())
        {
            var store = new UserStore(db);

            var usage = await store.CountRoleUsageAsync(roleId, CancellationToken.None);
            Assert.Equal(1, usage.Assignments);
            Assert.Equal(0, usage.Grants);

            await store.RenameRoleAsync(roleId, $"LIFE2_{_tag}", name: null, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await using (var db = Context())
        {
            var role = await db.Roles.SingleAsync(r => r.Id == roleId);
            Assert.Equal($"LIFE2_{_tag}", role.Code);
            Assert.Equal("Life", role.NameL10n.Get("en"));

            db.RoleAssignments.RemoveRange(db.RoleAssignments.Where(a => a.RoleId == roleId));
            await db.SaveChangesAsync();

            Assert.True(await new UserStore(db).RemoveRoleAsync(roleId, CancellationToken.None));
            await db.SaveChangesAsync();
        }

        await using var check = Context();
        Assert.False(await check.Roles.AnyAsync(r => r.Id == roleId));
        Assert.False(await check.RolePermissions.AnyAsync(p => p.RoleId == roleId));
    }

    /// <summary>
    /// B150: роль, яку щойно видалив паралельний запит, — <c>false</c> і нічого не позначено, а не
    /// <c>InvalidOperationException</c> «Sequence contains no elements» (голий 500 на подвійний клік).
    /// </summary>
    /// <remarks>Мутація: повернути <c>FirstAsync</c> / прибрати повернення <c>false</c> — тест червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Видалення_вже_видаленої_ролі_дає_false_без_винятку()
    {
        int roleId;
        await using (var db = Context())
        {
            roleId = await new UserStore(db).AddRoleAsync(
                new Role(EcrCode.Create($"GONE_{_tag}"), Text("Gone")), [], CancellationToken.None);
        }

        await using (var winner = Context())
        {
            Assert.True(await new UserStore(winner).RemoveRoleAsync(roleId, CancellationToken.None));
            await winner.SaveChangesAsync();
        }

        await using var loser = Context();
        Assert.False(await new UserStore(loser).RemoveRoleAsync(roleId, CancellationToken.None));
        Assert.DoesNotContain(loser.ChangeTracker.Entries(), e => e.State == EntityState.Deleted);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Роль_після_шестисот_інших_за_кодом_є_в_переліку_й_знаходиться_за_Id()
    {
        // ⛔ Roles have no limit when they are created, and the list used to stop at the first 500 by code: a role with a late
        // code was missing on the screen, and for a deletion or a grant it "did not exist" (404).
        var early = Enumerable.Range(0, 600)
            .Select(i => new Role(EcrCode.Create($"AAA{_tag}_{i:D3}"), Text("bulk")))
            .ToList();
        int lateId;

        await using (var db = Context())
        {
            db.Roles.AddRange(early);
            await db.SaveChangesAsync();
            lateId = await new UserStore(db).AddRoleAsync(
                new Role(EcrCode.Create($"ZZZ{_tag}"), Text("late")), [], CancellationToken.None);
        }

        try
        {
            await using var db = Context();
            var store = new UserStore(db);

            Assert.Contains(await store.ListRolesAsync(CancellationToken.None), r => r.Id == lateId);

            var found = await store.FindRoleAsync(lateId, CancellationToken.None);
            Assert.NotNull(found);
            Assert.Equal($"ZZZ{_tag}".ToUpperInvariant(), found.Code.ToUpperInvariant());
            Assert.Null(await store.FindRoleAsync(int.MaxValue, CancellationToken.None));

            // A duplicate code is found by a direct query, wherever the role stands in the list.
            Assert.True(await store.RoleCodeExistsAsync($"ZZZ{_tag}", 0, CancellationToken.None));
            Assert.True(await store.RoleCodeExistsAsync($"zzz{_tag}", 0, CancellationToken.None));
            Assert.False(await store.RoleCodeExistsAsync($"ZZZ{_tag}", lateId, CancellationToken.None));
            Assert.False(await store.RoleCodeExistsAsync($"NOPE{_tag}", 0, CancellationToken.None));
        }
        finally
        {
            await using var db = Context();
            db.Roles.RemoveRange(db.Roles.Where(r => r.Code.StartsWith("AAA" + _tag) || r.Id == lateId));
            await db.SaveChangesAsync();
        }
    }

    private static LocalizedText Text(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
