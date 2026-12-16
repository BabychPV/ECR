using Ecr.Application.Permits.AirLimits;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Nae;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Persistence.Migrations;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ no-hardcode-templates PR8 (людина 14.12): дерево НАЕ, регіони, райони, речовини й довідники факелів знаходяться за
/// системною роллю; код із налаштувань — запасний шлях і ім'я при створенні.
/// </summary>
/// <remarks>
/// Мутації (локально, не в коміті): <c>NaeTreeSchema.Role = "nae.tree2"</c> → перший тест червоний (роль із даних NH01 не
/// знаходиться, береться код із налаштувань); прибрати <c>AssignSystemRole</c> у <c>AdoptAsync</c> → третій червоний.
/// Усе — у транзакції з відкатом: роль унікальна, а спільна тестова база тримає довідники інших тестів.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Acceptance", "AC-1")]
public sealed class SystemRegistryRolesTests(SqlServerFixture sql)
{
    private static readonly string[] Codes =
        ["NAE_TREE", "LAND_REGION", "AIR_AREA", "LAND_AIR_SUBSTANCE", "FLARE_LOCATION", "LP_SOUR_SPLIT", "TOX_GAS_STREAM"];

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>Налаштування Api (appsettings: SystemRegistries) — те, що знаходив колишній пошук за кодом.</summary>
    private static IConfiguration Production => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["SystemRegistries:nae.tree"] = "NAE_TREE",
        ["SystemRegistries:air.region"] = "LAND_REGION",
        ["SystemRegistries:air.area"] = "AIR_AREA",
        ["SystemRegistries:air.substance"] = "LAND_AIR_SUBSTANCE",
    }).Build();

    [Fact]
    public async Task Пошук_за_роллю_дає_ті_самі_довідники_що_колишній_пошук_за_кодом_на_даних_NH01()
    {
        await using var db = Context();
        await using var tx = await db.Database.BeginTransactionAsync();
        await ClearRolesAsync(db);
        await AddAsync(db, Codes.Select(Tagged));

        // Дані NH01 (ролі за кодами) — на довідниках цього тесту.
        var fill = NH01ExportNamesData.Registries;
        foreach (var code in Codes)
        {
            fill = fill.Replace($"N'{code}'", $"N'{Tagged(code)}'", StringComparison.Ordinal);
        }

        await db.Database.ExecuteSqlRawAsync(fill);

        // Оракул — колишній пошук за кодом: той самий довідник, лише з кодом цього тесту.
        Assert.Equal(
            new AirLimitsSettings(Tagged("NAE_TREE"), Tagged("LAND_AIR_SUBSTANCE"), Tagged("LAND_REGION"), Tagged("AIR_AREA"), "AIR_AREA"),
            SystemRegistryRoles.Air(db, Production));
        Assert.Equal(new NaeTreeSettings(Tagged("NAE_TREE"), Tagged("LAND_REGION")), SystemRegistryRoles.Nae(db, Production));
        var flare = await db.RegistryDefs.AsNoTracking()
            .Where(d => d.SystemRole != null && FlaringRegistryLock.Roles.Contains(d.SystemRole))
            .ToListAsync();
        Assert.Equal(
            [Tagged("FLARE_LOCATION"), Tagged("LP_SOUR_SPLIT"), Tagged("TOX_GAS_STREAM")],
            flare.Select(d => d.Code).Order(StringComparer.Ordinal));
        Assert.All(flare, d => Assert.True(FlaringRegistryLock.Applies(d)));

        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Без_ролі_береться_код_із_налаштувань()
    {
        await using var db = Context();
        await using var tx = await db.Database.BeginTransactionAsync();
        await ClearRolesAsync(db);

        Assert.Equal(
            new AirLimitsSettings("NAE_TREE", "LAND_AIR_SUBSTANCE", "LAND_REGION", "AIR_AREA", "AIR_AREA"),
            SystemRegistryRoles.Air(db, Production));

        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Прийняття_ролей_дає_роль_довіднику_з_кодом_із_налаштувань_і_повтор_нічого_не_змінює()
    {
        await using var db = Context();
        await using var tx = await db.Database.BeginTransactionAsync();
        await ClearRolesAsync(db);
        await AddAsync(db, [Tagged("NAE_TREE")]);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SystemRegistries:nae.tree"] = Tagged("NAE_TREE"),
            ["SystemRegistries:air.area"] = "NO_SUCH_" + _tag,
        }).Build();

        Assert.Equal(1, await SystemRegistryRoles.AdoptAsync(db, config, CancellationToken.None));
        Assert.Equal(0, await SystemRegistryRoles.AdoptAsync(db, config, CancellationToken.None));
        Assert.Equal(Tagged("NAE_TREE"), SystemRegistryRoles.Nae(db, Production).RegistryCode);

        await tx.RollbackAsync();
    }

    private string Tagged(string code) => $"{code}_{_tag}";

    private static async Task ClearRolesAsync(EcrDbContext db)
        => await db.Database.ExecuteSqlRawAsync(
            "UPDATE cfg.RegistryDef SET SystemRole = NULL WHERE SystemRole LIKE N'nae.%' OR SystemRole LIKE N'air.%' OR SystemRole LIKE N'flare.%';");

    private static async Task AddAsync(EcrDbContext db, IEnumerable<string> codes)
    {
        foreach (var code in codes)
        {
            db.RegistryDefs.Add(new RegistryDef(EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), false));
        }

        await db.SaveChangesAsync();
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
