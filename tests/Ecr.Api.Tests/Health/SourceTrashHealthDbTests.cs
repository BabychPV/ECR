// tests/Ecr.Api.Tests/Health/SourceTrashHealthDbTests.cs
using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// ✎ fx-source-delete-followups AC-1 (огляд L #1300): запис кошика джерел, стирання якого зупинив блок (зокрема
/// напівстертий — архів, що не знімається), не висить мовчки: картка <c>sourcetrash</c> жовта з кількістю, моментом і
/// кодами; зняли блок — зелена.
/// Мутація: картка не читає <c>PurgeBlocked</c> (умова стану → інший стан) — тест червоний.
/// </summary>
[Collection("SqlServer")]
public sealed class SourceTrashHealthDbTests(SqlServerFixture sql)
{
    private static readonly DateTime BlockedAt = new(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-1")]
    public async Task Напівстертий_запис_під_блоком_робить_картку_жовтою_а_знятий_блок_зеленою()
    {
        var marker = Guid.NewGuid().ToString("N")[..8];
        var objectId = 900_000_000 + Random.Shared.Next(1_000_000);
        int id = 0, quiet = 0;
        try
        {
            // Видалений, ще не стертий (стан Deleted) — не жовтий.
            quiet = await AddAsync($"TRASH-QUIET-{marker}", objectId + 1, blocked: false, partial: false);
            var others = await OthersBlockedAsync(marker);
            var before = await CheckAsync();
            if (others == 0)
            {
                Assert.Equal(HealthStatus.Healthy, before.Status);
            }

            // Стирання почалося, потім з'явився архів — блок; запис напівстертий.
            id = await AddAsync($"TRASH-ARC-{marker}", objectId, blocked: true, partial: true);
            var stuck = await CheckAsync();
            Assert.Equal(HealthStatus.Degraded, stuck.Status);
            Assert.Equal(SourceTrashHealthCheck.PurgeBlocked, stuck.Data["reason"]);
            Assert.Equal(others + 1, stuck.Data["blocked"]);
            Assert.True((int)stuck.Data["partial"] >= 1);
            Assert.True((DateTime)stuck.Data["since"] <= BlockedAt);
            if (others == 0)
            {
                Assert.Contains($"TRASH-ARC-{marker} (partial)", stuck.Description, StringComparison.Ordinal);
                Assert.DoesNotContain($"TRASH-QUIET-{marker}", stuck.Description, StringComparison.Ordinal);
            }

            // Блок зник (наступний прохід продовжив стирання) — картка знову зелена.
            await using (var db = sql.CreateContext())
            {
                await db.SourceDeletions.Where(d => d.Id == id).ExecuteUpdateAsync(u => u
                    .SetProperty(d => d.State, SourceDeletionState.Purging)
                    .SetProperty(d => d.BlockedAt, (DateTime?)null)
                    .SetProperty(d => d.BlockedJson, (string?)null));
            }

            if (await OthersBlockedAsync(marker) == 0)
            {
                Assert.Equal(HealthStatus.Healthy, (await CheckAsync()).Status);
            }
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.SourceDeletions.Where(d => d.Id == id || d.Id == quiet).ExecuteDeleteAsync();
        }
    }

    private async Task<int> AddAsync(string code, int objectId, bool blocked, bool partial)
    {
        await using var db = sql.CreateContext();
        var row = new SourceDeletion(
            SourceDeletionKind.DataSource, objectId, code, code, BlockedAt.AddDays(-31), 1, "AC-1 test", new string('a', 64), "{}",
            "{}", BlockedAt.AddDays(-1));
        db.SourceDeletions.Add(row);
        await db.SaveChangesAsync();
        if (blocked)
        {
            await db.SourceDeletions.Where(d => d.Id == row.Id).ExecuteUpdateAsync(u => u
                .SetProperty(d => d.State, SourceDeletionState.PurgeBlocked)
                .SetProperty(d => d.BlockedAt, BlockedAt)
                .SetProperty(d => d.BlockedJson, "{\"key\":\"sources.delete.blocked.archived\",\"items\":[]}")
                .SetProperty(d => d.PurgeStartedAt, partial ? BlockedAt.AddHours(-1) : null)
                .SetProperty(d => d.RowsPurged, partial ? 1200L : 0L));
        }

        return row.Id;
    }

    private async Task<int> OthersBlockedAsync(string marker)
    {
        await using var db = sql.CreateContext();
        return await db.SourceDeletions.CountAsync(d => d.State == SourceDeletionState.PurgeBlocked && !d.Code.Contains(marker));
    }

    private async Task<HealthCheckResult> CheckAsync()
    {
        await using var db = sql.CreateContext();
        var check = new SourceTrashHealthCheck(
            db, Substitute.For<IUiStringCatalog>(), Substitute.For<ICurrentUser>(), NullLogger<SourceTrashHealthCheck>.Instance);
        return await check.CheckHealthAsync(
            new HealthCheckContext
            {
                Registration = new HealthCheckRegistration("sourcetrash", Substitute.For<IHealthCheck>(), null, null),
            },
            CancellationToken.None);
    }
}
