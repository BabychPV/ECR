using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Flert;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ no-hardcode-templates PR7 (людина 14.12, «надалі ми не маємо мати хардкоду»): довідники складу газу знаходяться за
/// системною роллю (дані), група компонента — поле <c>GROUP</c> довідника.
/// </summary>
/// <remarks>
/// Мутації (локально, не в коміті): <c>FlertCompositionSchema.CaseRole = "gas.case2"</c> → перший тест червоний (пошук за
/// роллю не знаходить довідник кейсів, який дані NH01 позначили <c>gas.case</c>); прибрати заповнення значень у
/// <c>EnsureGroupsAsync</c> → другий червоний; прибрати <c>MarkRoleAsync</c> у <c>FindAsync(code, role)</c> → третій червоний.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Acceptance", "AC-1")]
public sealed class GasRegistryRoleTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    private FlertRegistryCodes Codes => new($"STREAM_{_tag}", $"STREAM_CASE_{_tag}", $"GAS_COMPOSITION_{_tag}", $"COMPONENT_{_tag}");

    [Fact]
    public async Task Пошук_за_роллю_дає_ті_самі_довідники_що_колишній_пошук_за_кодом_на_даних_NH01()
    {
        await using var provider = BuildProvider();
        var set = await EnsureAsync(provider);

        await using var db = Context();
        await using var tx = await db.Database.BeginTransactionAsync();

        // Дані NH01 (ролі за кодами) — на довідниках цього тесту; чужі ролі складу на час транзакції знято (роль унікальна).
        await db.Database.ExecuteSqlRawAsync("UPDATE cfg.RegistryDef SET SystemRole = NULL WHERE SystemRole LIKE N'gas.%';");
        var fill = NH01ExportNamesData.Registries;
        foreach (var code in new[] { "STREAM", "STREAM_CASE", "GAS_COMPOSITION", "COMPONENT" })
        {
            Assert.Contains($"N'{code}'", fill, StringComparison.Ordinal);
            fill = fill.Replace($"N'{code}'", $"N'{code}_{_tag}'", StringComparison.Ordinal);
        }

        await db.Database.ExecuteSqlRawAsync(fill);

        // Оракул — колишній пошук за кодом (GasCompositionStore до PR7).
        var byCode = await db.RegistryDefs.AsNoTracking()
            .Where(d => d.Code.EndsWith(_tag))
            .ToDictionaryAsync(d => d.Code, d => d.Id);
        var byRole = await new GasCompositionStore(db).FindRegistriesAsync(CancellationToken.None);

        Assert.NotNull(byRole);
        Assert.Equal(
            new GasRegistryIds(byCode[Codes.Stream], byCode[Codes.Case], byCode[Codes.Composition], byCode[Codes.Component]),
            byRole);
        Assert.Equal(new GasRegistryIds(set.Stream!.Id, set.Case!.Id, set.Composition!.Id, set.Component!.Id), byRole);

        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Провізія_заводить_поле_групи_з_початковими_групами_і_не_перетирає_правку()
    {
        await using var provider = BuildProvider();
        var set = await EnsureAsync(provider);
        var ids = new GasRegistryIds(set.Stream!.Id, set.Case!.Id, set.Composition!.Id, set.Component!.Id);

        await using (var db = Context())
        {
            var components = await new GasCompositionStore(db).ListComponentsAsync(ids, CancellationToken.None);
            Assert.Equal("hydrocarbon", components.Single(c => c.Code == "Methane").Group);
            Assert.Equal("sulphur", components.Single(c => c.Code == "H2S").Group);
            Assert.Equal(
                FlertCompositionSchema.Components.Count(c => FlertCompositionSchema.InitialGroups.ContainsKey(c)),
                components.Count(c => c.Group is not null));

            var field = await db.RegistryFieldDefs.SingleAsync(f => f.RegistryDefId == ids.Component && f.Code == FlertCompositionSchema.ComponentGroup);
            var methane = await db.RegistryEntries.SingleAsync(e => e.RegistryDefId == ids.Component && e.Code == "Methane");
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE dic.RegistryValue SET ValueString = N'custom' WHERE RegistryEntryId = {methane.Id} AND RegistryFieldDefId = {field.Id}");
        }

        await EnsureAsync(provider);

        await using (var db = Context())
        {
            var components = await new GasCompositionStore(db).ListComponentsAsync(ids, CancellationToken.None);
            Assert.Equal("custom", components.Single(c => c.Code == "Methane").Group);
        }
    }

    [Fact]
    public async Task Довідник_без_ролі_отримує_роль_за_кодом_створення_а_далі_знаходиться_за_роллю()
    {
        await using var provider = BuildProvider();
        var set = await EnsureAsync(provider);
        var role = $"test.{_tag}";

        await using var scope = provider.CreateAsyncScope();
        var provisioner = scope.ServiceProvider.GetRequiredService<FlertRegistryProvisioner>();

        var adopted = await provisioner.FindAsync(Codes.Stream, role, CancellationToken.None);
        var again = await provisioner.FindAsync("NO_SUCH_" + _tag, role, CancellationToken.None);

        Assert.Equal(set.Stream!.Id, adopted!.Id);
        Assert.Equal(set.Stream.Id, again!.Id);
        await using var db = Context();
        Assert.Equal(role, await db.RegistryDefs.Where(d => d.Id == set.Stream.Id).Select(d => d.SystemRole).SingleAsync());
    }

    private async Task<FlertRegistrySet> EnsureAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var author = await services.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
        FlertRegistrySet? set = null;
        await services.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(
            async tx => set = await services.GetRequiredService<FlertRegistryProvisioner>().EnsureAsync(Codes, tx),
            CancellationToken.None);
        Assert.Empty(set!.Problems);
        return set;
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

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private sealed class NoRequestUser : ICurrentUser
    {
        public int? UserId => null;

        public string? UserName => null;

        public string CorrelationId => throw new InvalidOperationException("ICurrentUser поза запитом.");

        public string Language => "en";

        public IReadOnlyList<string> GroupSids => [];
    }
}
