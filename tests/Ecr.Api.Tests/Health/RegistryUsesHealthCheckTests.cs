using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>fx-registry-use-retries: the health page says how many published versions have no complete record, without their names.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-registry-use-retries")]
public sealed class RegistryUsesHealthCheckTests(SqlServerFixture sql)
{
    private const string Key = "Registry.UseCompletion";

    /// <summary>Versions to be tried again and versions given up both count; nothing left is green.</summary>
    /// <param name="methodologies">What the state holds for methodologies.</param>
    /// <param name="unread">The number shown; <c>null</c> - green.</param>
    [Theory]
    [InlineData("""{"LastId":9,"Failed":[],"Tries":{},"GivenUp":{}}""", null)]
    [InlineData("""{"LastId":9,"Failed":[4]}""", "1")]
    [InlineData("""{"LastId":9,"Failed":[4],"Tries":{"4":1,"7":3},"GivenUp":{"7":"methodology SECRET 1.0 (id 7) - reason"}}""", "2")]
    public async Task Versions_that_could_not_be_read_are_counted(string methodologies, string? unread)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();

        // The state belongs to the whole database: it is written in a transaction that is never committed.
        await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(true);
        var state = $$"""{"Revision":1,"Done":true,"Methodologies":{{methodologies}}}""";
        await db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.SystemSetting WHERE [Key] = {Key}").ConfigureAwait(true);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO sys_ecr.SystemSetting ([Key], Value, ModifiedAt) VALUES ({Key}, {state}, SYSUTCDATETIME())").ConfigureAwait(true);

        var result = await new RegistryUsesHealthCheck(db, Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>())
            .CheckHealthAsync(new HealthCheckContext(), CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(unread is null ? HealthStatus.Healthy : HealthStatus.Degraded, result.Status);
        Assert.Equal(unread, result.Data.TryGetValue("unread", out var count) ? count : null);
        Assert.DoesNotContain("SECRET", result.Description, StringComparison.Ordinal);
    }
}
