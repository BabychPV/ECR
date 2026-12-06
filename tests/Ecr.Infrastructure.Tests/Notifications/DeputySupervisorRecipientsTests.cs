// tests/Ecr.Infrastructure.Tests/Notifications/DeputySupervisorRecipientsTests.cs
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Notifications;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Notifications;

/// <summary>
/// ✎ b50 (вимога людини 05.12, AC-0/AC-1): адресати листів «подано» (власник → чинний заступник) і «затверджено»
/// (супервізор) — лише ЧИННІ призначення вбудованих ролей <c>DocumentDeputy</c> / <c>DocumentSupervisor</c> у проєкті
/// режиму власника (ValidFrom/ValidTo, пояс проєкту Asia/Atyrau: о 20:00 UTC 10.03 там уже 11.03).
/// </summary>
/// <remarks>
/// ⛔ Мутації (локально, кожна → червоний відповідний тест): у <c>OwnerModeRoleHoldersAsync</c> прибрати перевірку
/// <c>OwnerScoped</c> — червоніє Legacy; замінити <c>EffectiveAsync</c> на повернення всіх носіїв — червоніють межі дат;
/// у <c>CurrentSupervisorsAsync</c> передати код <c>DocumentDeputy</c> (і навпаки) — червоніє розрізнення ролей.
/// </remarks>
[Collection("SqlServer")]
public sealed class DeputySupervisorRecipientsTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 10, 20, 0, 0, DateTimeKind.Utc);

    private sealed record Holders(int Expired, int Open, int NotYet, int Undated, int Other);

    private static async Task<int> HolderAsync(
        EcrDbContext db, int roleId, string tag, string name, int projectId, DateOnly? from, DateOnly? to)
    {
        var user = new User($"ds{name}_{tag}", name, AuthProvider.Local);
        user.SetEmail($"{name}-{tag}@example.test");
        user.SetPassword("1.200000.unused.unused");
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var assignment = new RoleAssignment(roleId, user);
        assignment.SetScope(RoleAssignmentScope.Create([projectId]));
        assignment.SetValidity(from, to);
        db.RoleAssignments.Add(assignment);
        await db.SaveChangesAsync();

        return user.Id;
    }

    private async Task<(TestDocument Doc, Holders Who, int Role)> ArrangeAsync(string roleCode, string otherCode, bool ownerMode)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var role = await db.Roles.AsNoTracking().Where(r => r.Code == roleCode).Select(r => r.Id).SingleAsync();
        var otherRole = await db.Roles.AsNoTracking().Where(r => r.Code == otherCode).Select(r => r.Id).SingleAsync();

        var who = new Holders(
            await HolderAsync(db, role, tag, "expired", doc.ProjectId, null, new DateOnly(2026, 3, 10)),
            await HolderAsync(db, role, tag, "open", doc.ProjectId, new DateOnly(2026, 3, 11), null),
            await HolderAsync(db, role, tag, "notyet", doc.ProjectId, new DateOnly(2026, 3, 12), null),
            await HolderAsync(db, role, tag, "undated", doc.ProjectId, null, null),
            await HolderAsync(db, otherRole, tag, "other", doc.ProjectId, null, null));

        var mode = ownerMode ? 1 : 0;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET DocumentAccessMode = {mode} WHERE Id = {doc.ProjectId}");

        return (doc, who, role);
    }

    private static SheetWorkflowMailStore Mail(EcrDbContext db)
        => new(db, new TestClock(Now), new ConfigurationBuilder().Build());

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b50-workflow-email")]
    public async Task CurrentDeputies_лише_чинні_заступники_за_поясом_проєкту_і_не_супервізори()
    {
        var (doc, who, _) = await ArrangeAsync("DocumentDeputy", "DocumentSupervisor", ownerMode: true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        var ids = await Mail(db).CurrentDeputiesAsync(doc.DocumentId, CancellationToken.None);

        Assert.Contains(who.Open, ids);
        Assert.Contains(who.Undated, ids);
        Assert.DoesNotContain(who.Expired, ids);
        Assert.DoesNotContain(who.NotYet, ids);
        Assert.DoesNotContain(who.Other, ids);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b50-workflow-email")]
    public async Task CurrentSupervisors_лише_чинні_супервізори_і_не_заступники()
    {
        var (doc, who, _) = await ArrangeAsync("DocumentSupervisor", "DocumentDeputy", ownerMode: true);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        var ids = await Mail(db).CurrentSupervisorsAsync(doc.DocumentId, CancellationToken.None);

        Assert.Contains(who.Open, ids);
        Assert.Contains(who.Undated, ids);
        Assert.DoesNotContain(who.Expired, ids);
        Assert.DoesNotContain(who.NotYet, ids);
        Assert.DoesNotContain(who.Other, ids);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b50-workflow-email")]
    public async Task У_проєкті_Legacy_заступників_і_супервізорів_немає()
    {
        var (doc, _, _) = await ArrangeAsync("DocumentDeputy", "DocumentSupervisor", ownerMode: false);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        Assert.Empty(await Mail(db).CurrentDeputiesAsync(doc.DocumentId, CancellationToken.None));
        Assert.Empty(await Mail(db).CurrentSupervisorsAsync(doc.DocumentId, CancellationToken.None));
    }
}
