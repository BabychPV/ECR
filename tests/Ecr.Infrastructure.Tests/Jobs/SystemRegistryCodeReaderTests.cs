using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ no-hardcode-templates PR9: клієнт бере коди системних довідників у сервера (<c>GET /registries/system-codes</c>) — довідник
/// із роллю в базі перекриває налаштування, без довідника — код, з яким його створить провізія.
/// </summary>
/// <remarks>
/// Мутація (локально, не в коміті): прибрати перекриття ролями з бази в <see cref="SystemRegistryCodeReader"/> — червоний.
/// Усе — у транзакції з відкатом: роль унікальна, а спільна тестова база тримає довідники інших тестів.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "no-hardcode-templates")]
public sealed class SystemRegistryCodeReaderTests(SqlServerFixture sql)
{
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    public async Task Роль_у_базі_перекриває_налаштування_без_довідника_код_із_налаштувань()
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE cfg.RegistryDef SET SystemRole = NULL WHERE SystemRole LIKE N'gas.%' OR SystemRole LIKE N'air.%';");
        var stream = new RegistryDef(
            EcrCode.Create($"STREAMS_{_tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "streams" }), false);
        stream.AssignSystemRole("gas.stream");
        db.RegistryDefs.Add(stream);
        await db.SaveChangesAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SystemRegistries:gas.stream"] = "CONFIGURED_STREAM",
            ["SystemRegistries:air.area"] = "CONFIGURED_AREA",
            ["SystemRegistries:air.region"] = string.Empty,
        }).Build();

        var codes = (await new SystemRegistryCodeReader(db, configuration).ListAsync(CancellationToken.None))
            .Where(c => c.Role.StartsWith("gas.", StringComparison.Ordinal) || c.Role.StartsWith("air.", StringComparison.Ordinal))
            .ToDictionary(c => c.Role, c => c.Code, StringComparer.Ordinal);

        Assert.Equal($"STREAMS_{_tag}", codes["gas.stream"]);
        Assert.Equal("CONFIGURED_AREA", codes["air.area"]);
        Assert.False(codes.ContainsKey("air.region"));

        await tx.RollbackAsync();
    }
}
