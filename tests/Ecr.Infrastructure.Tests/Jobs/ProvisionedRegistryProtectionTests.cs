// tests/Ecr.Infrastructure.Tests/Jobs/ProvisionedRegistryProtectionTests.cs
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Deletion;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ no-hardcode-templates PR6b (L-огляд #1215, MED): системність довідника — з даних (роль/політика), тож довідник, який
/// провізор щойно СТВОРИВ (свіжа база чи перестворення), мусить бути захищений від видалення й архівування одразу. Провізори
/// FLERT (PR7) і факелів (PR8) створюють довідник <c>FlertRegistryProvisioner.CreateAsync</c> і ставлять роль
/// <c>MarkRoleAsync</c>; тут — цей самий шлях до фактів видалення (<c>RegistryDeletionStore</c> → <c>IsProtected</c>).
/// </summary>
/// <remarks>Мутація: <c>MarkRoleAsync</c> не ставить роль — червоне.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "no-hardcode-templates")]
public sealed class ProvisionedRegistryProtectionTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    public async Task Щойно_створений_провізором_довідник_із_роллю_захищений_а_без_ролі_ні()
    {
        var ct = CancellationToken.None;
        await using var provider = BuildProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            using var author = await services.GetRequiredService<IntegrationActor>().EnterAsync(ct);
            var userId = services.GetRequiredService<ICurrentUser>().UserId!.Value;
            var provisioner = services.GetRequiredService<FlertRegistryProvisioner>();
            await services.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
                async tx =>
                {
                    var system = await provisioner.CreateAsync(
                        $"PRV_SYS_{_tag}", "System", "Системный", isTemporal: false, RegistrySourceKind.Local, [], _ => null, userId, tx);
                    await provisioner.MarkRoleAsync(system, $"test.{_tag}", tx);
                    await provisioner.CreateAsync(
                        $"PRV_PLAIN_{_tag}", "Plain", "Обычный", isTemporal: false, RegistrySourceKind.Local, [], _ => null, userId, tx);
                },
                ct);
        }

        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var store = new RegistryDeletionStore(db);
        var system = await store.ReadFactsAsync($"PRV_SYS_{_tag}", lockForChange: false, ct);
        var plain = await store.ReadFactsAsync($"PRV_PLAIN_{_tag}", lockForChange: false, ct);

        Assert.True(RegistryDeletionHandler.IsProtected(system!));
        Assert.False(RegistryDeletionHandler.IsProtected(plain!));
    }

    private ServiceProvider BuildProvider()
    {
        var configuration = Substitute.For<IConfiguration>();
        configuration[Arg.Any<string>()].Returns((string?)null);
        var connectionStrings = Substitute.For<IConfigurationSection>();
        connectionStrings["Ecr"].Returns(sql.ConnectionString);
        configuration.GetSection("ConnectionStrings").Returns(connectionStrings);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrApplication();
        services.AddEcrInfrastructure(configuration);
        services.AddScoped<JobActorScope>();
        services.AddScoped<ICurrentUser>(sp => new JobAwareCurrentUser(new NoRequestUser(), sp.GetRequiredService<JobActorScope>()));
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        return services.BuildServiceProvider();
    }

    private sealed class NoRequestUser : ICurrentUser
    {
        public int? UserId => null;

        public string? UserName => null;

        public string CorrelationId => throw new InvalidOperationException("ICurrentUser поза запитом.");

        public string Language => "en";

        public IReadOnlyList<string> GroupSids => [];
    }
}
