// tests/Ecr.Infrastructure.Tests/Notifications/RoleDatesRecipientsTests.cs
using Ecr.Application.Notifications;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Notifications;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Notifications;

/// <summary>
/// ✎ b27 (картка role-dates-mail, AC-0): адресати листів подання, канал SMTP за ролями й «хто погоджує» не беруть людей,
/// чия роль ще/вже не діє — ТЕ САМЕ правило, що в <c>RoleValidityCalendar</c> (доба в поясі проєкту області, межі включні).
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Момент — 20:00 UTC 10.03: у поясі проєкту (Asia/Atyrau, UTC+5) уже 11.03. Старе читання за добою UTC дало б
/// протилежне на обох межах: «до 10.03» ще діяло б, «з 11.03» ще не діяло б. Тож тест червоніє і на «взагалі без дат»,
/// і на «дати за UTC».
/// </para>
/// <para>
/// ⛔ МУТАЦІЇ (локально, кожна → червоний відповідний тест): у <c>SheetWorkflowMailStore</c> прибрати фільтр
/// <c>calendar.IsEffective</c> з <c>RoleHoldersAsync</c> / <c>ApproverRoleHoldersAsync</c> / <c>OwnerModeApproversAsync</c>;
/// у <c>SmtpChannelSender.RoleRecipientsAsync</c>; у <c>StepApproverStore</c> з гілки носіїв і з <c>OwnerModeAsync</c>;
/// замінити <c>calendar</c> на <c>RoleValidityCalendar.Utc(...)</c> — червоніють усі (межі за UTC).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class RoleDatesRecipientsTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 10, 20, 0, 0, DateTimeKind.Utc);

    private sealed record Who(int Expired, int Open, int NotYet, int Undated, int Role, TestDocument Doc, string Tag);

    private static LocalizedText Text(string v) => new(new Dictionary<string, string> { ["en"] = v });

    private async Task<int> HolderAsync(
        EcrDbContext db, int roleId, string tag, string name, int projectId, DateOnly? from, DateOnly? to)
    {
        var user = new User($"rd{name}_{tag}", name, AuthProvider.Local);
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

    private async Task<Who> ArrangeAsync(int? roleId = null, GrantLevel? grant = null)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var role = roleId ?? await CreateRoleAsync(db, tag, doc.ProjectId, grant);

        // Пояс проєкту — Asia/Atyrau (UTC+5): о 20:00 UTC 10.03 там уже 11.03.
        var expired = await HolderAsync(db, role, tag, "expired", doc.ProjectId, null, new DateOnly(2026, 3, 10));
        var open = await HolderAsync(db, role, tag, "open", doc.ProjectId, new DateOnly(2026, 3, 11), null);
        var notYet = await HolderAsync(db, role, tag, "notyet", doc.ProjectId, new DateOnly(2026, 3, 12), null);
        var undated = await HolderAsync(db, role, tag, "undated", doc.ProjectId, null, null);

        return new Who(expired, open, notYet, undated, role, doc, tag);
    }

    private static async Task<int> CreateRoleAsync(EcrDbContext db, string tag, int projectId, GrantLevel? grant)
    {
        var role = new Role(EcrCode.Create($"RD{tag}"), Text("role dates"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        if (grant is { } level)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, level));
            await db.SaveChangesAsync();
        }

        return role.Id;
    }

    private static SheetWorkflowMailStore Mail(EcrDbContext db)
        => new(db, new TestClock(Now), new ConfigurationBuilder().Build());

    private static void AssertOnlyEffective(Who w, IEnumerable<int> ids)
    {
        var list = ids.ToList();
        Assert.Contains(w.Open, list);
        Assert.Contains(w.Undated, list);
        Assert.DoesNotContain(w.Expired, list);
        Assert.DoesNotContain(w.NotYet, list);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-role-dates-mail")]
    public async Task RoleHolders_лише_ті_чия_роль_діє_за_поясом_проєкту()
    {
        var w = await ArrangeAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        AssertOnlyEffective(w, await Mail(db).RoleHoldersAsync(w.Role, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-role-dates-mail")]
    public async Task ApproverRoleHolders_лише_ті_чия_роль_діє_за_поясом_проєкту()
    {
        var w = await ArrangeAsync(grant: GrantLevel.Approve);
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        AssertOnlyEffective(w, await Mail(db).ApproverRoleHoldersAsync(CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-role-dates-mail")]
    public async Task OwnerModeApprovers_суперкористувач_із_роллю_що_не_діє_не_адресат()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var probe = builder.CreateContext();
        var supervisorRole = await probe.Roles.AsNoTracking().Where(r => r.Code == "DocumentSupervisor").Select(r => r.Id).SingleAsync();
        var w = await ArrangeAsync(supervisorRole);
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET DocumentAccessMode = 1 WHERE Id = {w.Doc.ProjectId}");

        AssertOnlyEffective(w, await Mail(db).OwnerModeApproversAsync(w.Doc.DocumentId, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-role-dates-mail")]
    public async Task SmtpChannel_адресати_за_ролями_лише_ті_чия_роль_діє()
    {
        var w = await ArrangeAsync();
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var channel = new NotificationChannel(NotificationChannelKind.Smtp, $"rd-{w.Tag}", "{}", DateTime.UtcNow, null);
        db.NotificationChannels.Add(channel);
        await db.SaveChangesAsync();
        db.NotificationChannelRoles.Add(new NotificationChannelRole(channel.Id, w.Role));
        await db.SaveChangesAsync();

        var sent = new List<string>();
        var transport = Substitute.For<INotificationSender>();
        transport.IsConfigured.Returns(true);
        transport.SendAsync(Arg.Do<IReadOnlyList<string>>(sent.AddRange), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await new SmtpChannelSender(transport, db, null, new TestClock(Now))
            .SendAsync(channel, new NotificationMessage("S", "B"), CancellationToken.None);

        Assert.Equal(
            [$"open-{w.Tag}@example.test", $"undated-{w.Tag}@example.test"],
            sent.OrderBy(e => e, StringComparer.Ordinal).ToList());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "b27-role-dates-mail")]
    public async Task StepApprovers_кандидати_лише_ті_чия_роль_діє_і_в_режимі_власника()
    {
        var w = await ArrangeAsync(grant: GrantLevel.Approve);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        var submitterId = w.Open;
        var state = new ApprovalState(w.Doc.DocumentId, w.Doc.SheetDefId, w.Doc.PeriodKey.Value);
        state.Submit(submitterId, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        var store = new StepApproverStore(db, new TestClock(Now), Substitute.For<IWorkflowStore>());

        // Без маршруту: носії будь-якої ролі з Approve-грантом проєкту.
        var legacy = await store.LoadAsync(w.Doc.DocumentId, w.Doc.PeriodKey.Value, 100, CancellationToken.None);
        AssertOnlyEffective(w, legacy!.Candidates.Select(c => c.UserId));

        // Режим власника: суперкористувачі (ApproveAny ∧ ViewAll) — теж лише ті, чия роль діє.
        var supervisorRole = await db.Roles.AsNoTracking().Where(r => r.Code == "DocumentSupervisor").Select(r => r.Id).SingleAsync();
        var s = await ArrangeAsync(supervisorRole);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET DocumentAccessMode = 1 WHERE Id = {s.Doc.ProjectId}");
        var sState = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, s.Doc.PeriodKey.Value);
        sState.Submit(s.Open, Now);
        db.ApprovalStates.Add(sState);
        await db.SaveChangesAsync();

        var owner = await store.LoadAsync(s.Doc.DocumentId, s.Doc.PeriodKey.Value, 100, CancellationToken.None);
        Assert.Contains(owner!.Candidates, c => c.UserId == s.Open);
        Assert.DoesNotContain(owner.Candidates, c => c.UserId == s.Expired);
        Assert.DoesNotContain(owner.Candidates, c => c.UserId == s.NotYet);
    }
}
