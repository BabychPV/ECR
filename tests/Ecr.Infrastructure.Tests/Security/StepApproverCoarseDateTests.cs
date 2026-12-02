// tests/Ecr.Infrastructure.Tests/Security/StepApproverCoarseDateTests.cs
using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// ✎ b28 (огляд R3 0cdf21a9c, AC-2): «хто погоджує» (<see cref="StepApproverStore"/>) — грубий фільтр дат призначення
/// в SQL. Сотні носіїв ролі, чий строк давно сплив, не переносяться з бази, а точне правило поясу проєкту
/// (<c>RoleValidityCalendar</c>) лишається в пам'яті над рештою.
/// </summary>
/// <remarks>
/// ⛔ ДОКАЗ (локально): без фільтра дат у запиті носіїв — <c>SelectRows</c> ≈ 1 003 (усі носії ролі) → тест червоний;
/// з фільтром — лише чинні. Межі (доба в поясі проєкту, включні) і далі перевіряє <c>RoleDatesRecipientsTests</c>.
/// </remarks>
[Collection("SqlServer")]
public sealed class StepApproverCoarseDateTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly DateTime Now = new(2026, 1, 20, 10, 0, 0, DateTimeKind.Utc);

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static User NewUser(string displayName)
    {
        var user = new User($"sc_{Guid.NewGuid():N}"[..20], displayName, AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        return user;
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-split-lock-order-AC2")]
    public async Task Сотні_носіїв_зі_строком_що_сплив_не_переносяться_з_бази()
    {
        const int expired = 1_000;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1, ct: CancellationToken.None);
        await builder.OpenPeriodAsync(doc);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var userIds = new List<int>(expired + 3);

        await using var seed = builder.CreateContext();
        var role = new Role(EcrCode.Create($"SCD_{Guid.NewGuid():N}"[..20]), Text("Coarse dates"));
        seed.Roles.Add(role);
        var submitter = NewUser($"Submitter {tag}");
        seed.Users.Add(submitter);
        await seed.SaveChangesAsync();
        seed.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Approve));
        var route = new ApprovalRoute(EcrCode.Create($"SCDR_{Guid.NewGuid():N}"[..20]), Text("Coarse route"), doc.ProjectId);
        route.AddStep(role.Id);
        seed.ApprovalRoutes.Add(route);
        await seed.SaveChangesAsync();
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
        state.Submit(submitter.Id, Now, route.Steps[0].Id);
        seed.ApprovalStates.Add(state);
        await seed.SaveChangesAsync();

        try
        {
            // 1 000 носіїв, чий строк сплив 31.12.2025 (за три тижні до «зараз»), і троє чинних (без дат, з учора, до завтра).
            foreach (var part in Enumerable.Range(0, expired).Chunk(500))
            {
                var users = part.Select(i => NewUser(string.Create(CultureInfo.InvariantCulture, $"OLD{tag} {i:D4}"))).ToList();
                seed.Users.AddRange(users);
                await seed.SaveChangesAsync();
                seed.RoleAssignments.AddRange(users.Select(u =>
                {
                    var a = new RoleAssignment(role.Id, u.Id, null);
                    a.SetValidity(new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));
                    return a;
                }));
                await seed.SaveChangesAsync();
                userIds.AddRange(users.Select(u => u.Id));
                seed.ChangeTracker.Clear();
                await seed.Database.ExecuteSqlRawAsync("CHECKPOINT");
            }

            var live = new[] { NewUser($"LIVE{tag} a"), NewUser($"LIVE{tag} b"), NewUser($"LIVE{tag} c") };
            seed.Users.AddRange(live);
            await seed.SaveChangesAsync();
            var dates = new (DateOnly? From, DateOnly? To)[]
            {
                (null, null), (new DateOnly(2026, 1, 19), null), (null, new DateOnly(2026, 1, 21)),
            };
            for (var i = 0; i < live.Length; i++)
            {
                var a = new RoleAssignment(role.Id, live[i].Id, null);
                a.SetValidity(dates[i].From, dates[i].To);
                seed.RoleAssignments.Add(a);
            }

            await seed.SaveChangesAsync();
            userIds.AddRange(live.Select(u => u.Id));

            await using var connection = new SqlConnection(sql.ConnectionString) { StatisticsEnabled = true };
            await connection.OpenAsync();
            await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
                .UseSqlServer(connection, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo")).Options);
            var store = new StepApproverStore(db, new TestClock(Now), new WorkflowStore(db));

            // Розігрів (метадані, плани) — окремо від заміру; далі медіана п'яти прогонів.
            await store.LoadAsync(doc.DocumentId, doc.PeriodKey.Value, 100, CancellationToken.None);
            var times = new List<double>();
            long rows = 0;
            long bytes = 0;
            StepApproverFacts? facts = null;
            for (var run = 0; run < 5; run++)
            {
                connection.ResetStatistics();
                var clock = Stopwatch.StartNew();
                facts = await store.LoadAsync(doc.DocumentId, doc.PeriodKey.Value, 100, CancellationToken.None);
                times.Add(clock.Elapsed.TotalMilliseconds);
                var stats = connection.RetrieveStatistics();
                rows = Convert.ToInt64(stats["SelectRows"], CultureInfo.InvariantCulture);
                bytes = Convert.ToInt64(stats["BytesReceived"], CultureInfo.InvariantCulture);
            }

            times.Sort();
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture, $"AC-2 замір: SelectRows={rows}, BytesReceived={bytes}, медіана={times[2]:F1} мс"));

            Assert.NotNull(facts);
            Assert.False(facts.Capped);
            Assert.Equal(live.Select(u => u.Id).Order(), facts.Candidates.Select(c => c.UserId).Order());

            // Носії зі строком, що сплив, з бази не йдуть: рядків — одиниці, а не тисяча.
            Assert.True(rows < 50, string.Create(CultureInfo.InvariantCulture, $"SelectRows={rows}, BytesReceived={bytes}"));
        }
        finally
        {
            await using var cleanup = builder.CreateContext();
            foreach (var part in userIds.Chunk(500))
            {
                var ids = part.ToList();
                await cleanup.RoleAssignments.Where(a => a.UserId != null && ids.Contains(a.UserId.Value)).ExecuteDeleteAsync();
                await cleanup.Users.Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync();
                await cleanup.Database.ExecuteSqlRawAsync("CHECKPOINT");
            }
        }
    }
}
