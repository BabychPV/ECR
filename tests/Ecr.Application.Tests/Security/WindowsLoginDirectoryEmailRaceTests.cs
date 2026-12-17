// tests/Ecr.Application.Tests/Security/WindowsLoginDirectoryEmailRaceTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Security;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// ✎ integ-ad-email (огляд #1289, MED): адміністратор вписав пошту, ПОКИ Windows-вхід чекав відповіді AD (до 2 с), —
/// вхід не перезаписує ручну адресу адресою з AD.
/// </summary>
/// <remarks>
/// ⛔ Вхід читав запис, чекав каталог і писав пошту тим самим <c>SaveChanges</c>, що й момент входу: у <c>sec.User</c>
/// немає токена паралельності, тож ручна адреса, збережена між читанням і записом, мовчки ставала «з AD». Справжня СУБД,
/// справжні <c>UserStore</c> і <c>UnitOfWork</c>; гонку вносить каталог — він «відповідає» вже після правки адміна іншим
/// з'єднанням.
/// </remarks>
[Collection("SqlServer")]
public sealed class WindowsLoginDirectoryEmailRaceTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-ad-email")]
    public async Task Ручна_адреса_збережена_під_час_запиту_до_AD_лишається()
    {
        var sid = $"S-1-5-21-{Random.Shared.Next(100000, 999999)}-1101";
        var adminEmail = $"admin.{_tag}@corp.example";
        var userId = await ArrangeAsync(sid).ConfigureAwait(true);

        var directory = Substitute.For<IDirectoryEmailLookup>();
        directory.FindEmailAsync(sid, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await AdminSetsEmailAsync(userId, adminEmail).ConfigureAwait(false);
            return new DirectoryEmailResult(DirectoryEmailOutcome.Found, $"ad.{_tag}@corp.example");
        });

        await using (var db = Context())
        {
            var clock = Substitute.For<IClock>();
            clock.UtcNow.Returns(Now);
            await new LoginHandler(
                    new UserStore(db), Substitute.For<IPasswordHasher>(), new UnitOfWork(db), clock,
                    new RecordingLogger<LoginHandler>(), directory: directory)
                .HandleWindowsAsync(sid, $"CORP-race_{_tag}", "Race", [], "10.0.0.1", CancellationToken.None)
                .ConfigureAwait(true);
        }

        await using var check = Context();
        var row = await check.Users.AsNoTracking().SingleAsync(u => u.Id == userId).ConfigureAwait(true);
        Assert.Equal(adminEmail, row.Email);
        Assert.False(row.EmailFromDirectory == true);
        Assert.NotNull(row.LastSignInAt);
    }

    private async Task AdminSetsEmailAsync(int userId, string email)
    {
        await using var db = Context();
        var user = await db.Users.SingleAsync(u => u.Id == userId).ConfigureAwait(false);
        user.SetEmail(email);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<int> ArrangeAsync(string sid)
    {
        await using var db = Context();
        var user = User.CreateDomain($"CORP-race_{_tag}", "Race", sid, Now);
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return user.Id;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
