// tests/Ecr.Infrastructure.Tests/Notifications/MailWithoutEmailTests.cs
using Ecr.Application.Notifications;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Notifications;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Notifications;

/// <summary>
/// ✎ fx-workflow-mail-silent / integ-ad-email (16.12) на живій базі: носій ролі без пошти — кандидат (щоб журнал міг
/// назвати «без пошти M»), але не скринька; канал за ролями називає таких числом; екран правил рахує їх; джерело
/// адреси (AD / вручну) зберігається.
/// </summary>
[Collection("SqlServer")]
public sealed class MailWithoutEmailTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

    /// <remarks>
    /// ⛔ ДОКАЗ (мутація): повернути фільтр <c>u.Email != null</c> у <c>RoleHoldersAsync</c> — червоніє
    /// <c>Assert.Contains(silent…)</c>; прибрати рядок журналу в <c>SmtpChannelSender</c> — червоніє останній Assert.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-451")]
    public async Task Носій_ролі_без_пошти_кандидат_але_не_скринька_а_канал_називає_його_числом()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var role = new Role(EcrCode.Create($"NM{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "nm" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        var withMail = await HolderAsync(db, role.Id, $"nmA{tag}", $"a-{tag}@example.test");
        var silent = await HolderAsync(db, role.Id, $"nmB{tag}", email: null);

        var store = new SheetWorkflowMailStore(db, new TestClock(Now), new ConfigurationBuilder().Build());
        var holders = await store.RoleHoldersAsync(role.Id, CancellationToken.None);
        Assert.Contains(withMail, holders);
        Assert.Contains(silent, holders);

        var boxes = await store.MailboxesAsync([withMail, silent], CancellationToken.None);
        Assert.Equal(withMail, Assert.Single(boxes).UserId);

        var channel = new NotificationChannel(NotificationChannelKind.Smtp, $"nm-{tag}", "{}", Now, null);
        db.NotificationChannels.Add(channel);
        await db.SaveChangesAsync();
        db.NotificationChannelRoles.Add(new NotificationChannelRole(channel.Id, role.Id));
        await db.SaveChangesAsync();

        var sent = new List<string>();
        var transport = Substitute.For<INotificationSender>();
        transport.IsConfigured.Returns(true);
        transport.SendAsync(Arg.Do<IReadOnlyList<string>>(sent.AddRange), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var log = new RecordingLogger<SmtpChannelSender>();

        await new SmtpChannelSender(transport, db, null, new TestClock(Now), log)
            .SendAsync(channel, new NotificationMessage("S", "B"), CancellationToken.None);

        Assert.Equal([$"a-{tag}@example.test"], sent);
        var line = Assert.Single(log.Records);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("без пошти 1", line.Message, StringComparison.Ordinal);
    }

    /// <summary>Екран правил: активні без службового запису, без пошти — порожня чи з пробілів адреса.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-451")]
    public async Task Аудиторія_листів_рахує_активних_без_пошти()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var store = new NotificationStore(db);
        var before = await store.MailAudienceAsync(CancellationToken.None);

        var tag = Guid.NewGuid().ToString("N")[..8];
        await HolderAsync(db, roleId: null, $"auA{tag}", $"a-{tag}@example.test");
        await HolderAsync(db, roleId: null, $"auB{tag}", email: null);
        var inactive = await HolderAsync(db, roleId: null, $"auC{tag}", email: null);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE sec.[User] SET IsActive = 0 WHERE Id = {inactive}");

        var after = await store.MailAudienceAsync(CancellationToken.None);

        Assert.Equal(before.ActiveUsers + 2, after.ActiveUsers);
        Assert.Equal(before.WithoutEmail + 1, after.WithoutEmail);
    }

    /// <summary>Джерело адреси переживає збереження: AD-адреса лишається «з AD», ручна — «вручну».</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-ad-email")]
    public async Task Джерело_адреси_зберігається_в_базі()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        int id;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var user = User.CreateDomain($"adU{tag}", "ad", $"S-1-5-21-9-{Random.Shared.Next(1, int.MaxValue)}", Now);
            Assert.True(user.ApplyDirectoryEmail($"ad-{tag}@corp.example"));
            db.Users.Add(user);
            await db.SaveChangesAsync();
            id = user.Id;
        }

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var user = await db.Users.SingleAsync(u => u.Id == id);
            Assert.True(user.EmailFromDirectory);
            Assert.Equal($"ad-{tag}@corp.example", user.Email);
        }
    }

    private static async Task<int> HolderAsync(EcrDbContext db, int? roleId, string userName, string? email)
    {
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetEmail(email);
        user.SetPassword("1.200000.unused.unused");
        db.Users.Add(user);
        await db.SaveChangesAsync();

        if (roleId is { } r)
        {
            db.RoleAssignments.Add(new RoleAssignment(r, user));
            await db.SaveChangesAsync();
        }

        return user.Id;
    }
}
