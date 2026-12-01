// tests/Ecr.Infrastructure.Tests/Security/AccessProfileAssignmentRowsFingerprintTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// AN-138: ключ кешу профілю доступу мусить бачити ПРЯМУ SQL-правку рядків призначень (ScopeJson, межі дії,
/// вставка/видалення), а не лише лічильники/Id. Без виклику інвалідації з застосунку.
/// </summary>
[Collection("SqlServer")]
public sealed class AccessProfileAssignmentRowsFingerprintTests(SqlServerFixture sql) : IDisposable
{
    private const string Permission = "Template.View";

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    /// <inheritdoc />
    public void Dispose() => _memory.Dispose();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "AN-138")]
    public async Task Без_змін_рядків_профіль_береться_з_кешу()
    {
        var (userId, _, _) = await SeedAsync(groupSid: null);
        var session = Session(userId, []);

        var first = await BuildAsync(session, userId);
        var second = await BuildAsync(session, userId);

        Assert.Same(first, second);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "AN-138")]
    public async Task Пряма_SQL_правка_ScopeJson_діє_на_наступному_запиті_без_інвалідації()
    {
        var (userId, assignmentId, _) = await SeedAsync(groupSid: null);
        var session = Session(userId, []);

        var before = await BuildAsync(session, userId);
        Assert.Contains(Permission, before.Permissions);

        var scope = RoleAssignmentScope.Create([987654]).ToJson();
        await SqlAsync($"UPDATE sec.RoleAssignment SET ScopeJson = {scope} WHERE Id = {assignmentId}");

        var after = await BuildAsync(session, userId);
        Assert.NotSame(before, after);
        Assert.DoesNotContain(Permission, after.Permissions); // роль звужена до проєкту: глобального права немає
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "AN-138")]
    public async Task Пряма_SQL_правка_ValidTo_діє_на_наступному_запиті()
    {
        var (userId, assignmentId, _) = await SeedAsync(groupSid: null);
        var session = Session(userId, []);

        var before = await BuildAsync(session, userId);
        Assert.Contains(Permission, before.Permissions);

        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2).ToDateTime(TimeOnly.MinValue);
        await SqlAsync($"UPDATE sec.RoleAssignment SET ValidTo = {yesterday} WHERE Id = {assignmentId}");

        var after = await BuildAsync(session, userId);
        Assert.DoesNotContain(Permission, after.Permissions);
    }

    /// <summary>
    /// P-1201-OWNER-REOPEN (AC-5) + P-1201-LIMITS: строкова роль з областю (особиста й групи AD) починає й перестає діяти
    /// опівночі в поясі ПРОЄКТУ області (Asia/Atyrau, +05:00 → 19:00 UTC), з першого запиту нової доби — рядок не змінювався,
    /// сеанс той самий, профіль у кеші побудовано, поки роль діяла (чи ще не діяла).
    /// </summary>
    /// <remarks>
    /// ⛔ До P-1201-LIMITS межа була північчю UTC: роль «до 12.05» діяла до 05:00 13.05 місцевого. Мутації: не відсівати проєкти
    /// області (<c>EffectiveScope</c>) — червоний кінець; прибрати чинність із ключа кешу — червоні обидва переходи.
    /// </remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-OWNER-REOPEN")]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Строкова_роль_з_областю_діє_за_північчю_проєкту_попри_кеш_профілю(bool byGroup)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        var sid = byGroup ? $"S-1-5-21-{Guid.NewGuid():N}"[..40] : null;
        var (userId, own, group) = await SeedAsync(sid, userAssignment: !byGroup);
        var assignmentId = byGroup ? group : own;
        var session = Session(userId, sid is null ? [] : [sid]);
        var first = new DateTime(2026, 5, 10, 0, 0, 0, DateTimeKind.Utc);
        var last = new DateTime(2026, 5, 12, 0, 0, 0, DateTimeKind.Utc);
        var scope = RoleAssignmentScope.Create([doc.ProjectId]).ToJson();
        await SqlAsync(
            $"INSERT INTO sec.RolePermission (RoleId, PermissionCode) SELECT RoleId, {"Document.View"} FROM sec.RoleAssignment WHERE Id = {assignmentId}");
        await SqlAsync($"UPDATE sec.RoleAssignment SET ScopeJson = {scope}, ValidFrom = {first}, ValidTo = {last} WHERE Id = {assignmentId}");

        async Task<bool> ActsAsync(DateTime at)
            => (await BuildAsync(session, userId, at)).Has("Document.View", doc.ProjectId);

        var midnight = TimeSpan.FromHours(-5);
        Assert.False(await ActsAsync(first.Add(midnight).AddSeconds(-1)));
        Assert.True(await ActsAsync(first.Add(midnight)));
        Assert.True(await ActsAsync(last.AddDays(1).Add(midnight).AddSeconds(-1)));
        Assert.False(await ActsAsync(last.AddDays(1).Add(midnight)));

        // У межах строку — той самий запис кешу.
        Assert.Same(await BuildAsync(session, userId, last), await BuildAsync(session, userId, last.AddHours(5)));
    }

    /// <summary>
    /// P-1201-LIMITS: роль без області — доба майданчика (<see cref="RoleValidityCalendar"/> над проєктами цієї бази: пояс, спільний
    /// для всіх, інакше UTC) — і переходи видно попри кеш.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "P-1201-LIMITS")]
    public async Task Строкова_роль_без_області_діє_за_добою_майданчика()
    {
        var (userId, assignmentId, _) = await SeedAsync(groupSid: null);
        var session = Session(userId, []);
        var last = new DateTime(2026, 5, 12, 0, 0, 0, DateTimeKind.Utc);
        await SqlAsync($"UPDATE sec.RoleAssignment SET ValidTo = {last} WHERE Id = {assignmentId}");

        List<RoleValidityProject> projects;
        RoleAssignment role;
        await using (var db = sql.CreateContext())
        {
            projects = (await db.Projects.AsNoTracking().Select(p => new { p.Id, p.TimeZoneId, p.Status }).ToListAsync())
                .ConvertAll(p => new RoleValidityProject(p.Id, p.TimeZoneId, p.Status));
            role = await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == assignmentId);
        }

        foreach (var hour in new[] { 0, 12, 18, 19, 22, 24, 30, 48 })
        {
            var at = last.AddHours(hour);
            var profile = await BuildAsync(session, userId, at);
            Assert.True(
                new RoleValidityCalendar(at, projects).IsEffective(role) == profile.Permissions.Contains(Permission), $"+{hour} год");
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "AN-138")]
    public async Task Пряма_SQL_вставка_і_видалення_рядка_міняють_профіль()
    {
        var (userId, assignmentId, _) = await SeedAsync(groupSid: null);
        var session = Session(userId, []);
        var before = await BuildAsync(session, userId);

        int secondRole;
        await using (var db = sql.CreateContext())
        {
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), Text("AN-138 second"));
            db.Roles.Add(role);
            await db.SaveChangesAsync(CancellationToken.None);
            secondRole = role.Id;
        }

        await SqlAsync($"INSERT INTO sec.RoleAssignment (RoleId, UserId) VALUES ({secondRole}, {userId})");
        var inserted = await BuildAsync(session, userId);
        Assert.NotSame(before, inserted);
        Assert.Contains(secondRole, inserted.RoleIds);

        await SqlAsync($"DELETE FROM sec.RoleAssignment WHERE Id = {assignmentId}");
        var deleted = await BuildAsync(session, userId);
        Assert.NotSame(inserted, deleted);
        Assert.DoesNotContain(Permission, deleted.Permissions);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "AN-138")]
    public async Task Групове_призначення_пряма_SQL_правка_ScopeJson_діє_на_наступному_запиті()
    {
        var groupSid = $"S-1-5-21-{Random.Shared.Next(1, int.MaxValue)}-138-9003";
        var (userId, _, groupAssignmentId) = await SeedAsync(groupSid, userAssignment: false);
        var session = Session(userId, [groupSid]);

        var before = await BuildAsync(session, userId);
        Assert.Contains(Permission, before.Permissions);

        var scope = RoleAssignmentScope.Create([987654]).ToJson();
        await SqlAsync($"UPDATE sec.RoleAssignment SET ScopeJson = {scope} WHERE Id = {groupAssignmentId}");

        var after = await BuildAsync(session, userId);
        Assert.NotSame(before, after);
        Assert.DoesNotContain(Permission, after.Permissions);
    }

    private async Task<(int UserId, int UserAssignmentId, int GroupAssignmentId)> SeedAsync(
        string? groupSid, bool userAssignment = true)
    {
        await using var db = sql.CreateContext();
        var user = User.CreateDomain(
            $"an138.{Guid.NewGuid():N}"[..20], "AN-138", $"S-1-5-21-{Guid.NewGuid():N}"[..40], DateTime.UtcNow);
        var role = new Role(EcrCode.Create($"A{Guid.NewGuid():N}"[..12]), Text("AN-138 role"));
        db.Users.Add(user);
        db.Roles.Add(role);
        await db.SaveChangesAsync(CancellationToken.None);

        db.RolePermissions.Add(new RolePermission(role.Id, Permission));
        var own = new RoleAssignment(role.Id, user.Id, null);
        var group = groupSid is null ? null : new RoleAssignment(role.Id, null, groupSid);
        if (userAssignment)
        {
            db.RoleAssignments.Add(own);
        }

        if (group is not null)
        {
            db.RoleAssignments.Add(group);
        }

        await db.SaveChangesAsync(CancellationToken.None);
        return (user.Id, userAssignment ? own.Id : 0, group?.Id ?? 0);
    }

    private static ICurrentUser Session(int userId, string[] groups)
    {
        var session = Substitute.For<ICurrentUser>();
        session.UserId.Returns(userId);
        session.GroupSids.Returns(groups);
        return session;
    }

    private async Task<Ecr.Application.Security.AccessProfile> BuildAsync(
        ICurrentUser session, int userId, DateTime? at = null)
    {
        await using var db = sql.CreateContext();
        return await new AccessDecisionService(
                db,
                Substitute.For<IMetadataCache>(),
                new AccessProfileCache(_memory),
                new TestClock(at ?? DateTime.UtcNow),
                session,
                Substitute.For<IWorkflowStore>())
            .BuildProfileAsync(userId, CancellationToken.None);
    }

    private async Task SqlAsync(FormattableString statement)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(statement, CancellationToken.None);
    }

    private static LocalizedText Text(string value)
        => new(new Dictionary<string, string> { ["en"] = value });
}
