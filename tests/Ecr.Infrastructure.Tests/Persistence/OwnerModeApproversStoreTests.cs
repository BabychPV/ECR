// tests/Ecr.Infrastructure.Tests/Persistence/OwnerModeApproversStoreTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Notifications;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// P-1129-ACCESS порція 3a (AC-13 «сповіщення й листи»): кандидати листа «подано» в режимі власника — власник документа
/// і суперкористувач погодження (ApproveAny ∧ ViewAll); у Legacy — нікого (роль кроку, як доти).
/// </summary>
/// <remarks>⛔ Мутація M29: у <c>SheetWorkflowMailStore.OwnerModeApproversAsync</c> прибрати перевірку режиму — червоніє Legacy.</remarks>
[Collection("SqlServer")]
public sealed class OwnerModeApproversStoreTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-IMPACT")]
    public async Task OwnerModeApprovers_власник_і_суперкористувач_Legacy_нікого()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await using var db = builder.CreateContext();

        var tag = Guid.NewGuid().ToString("N")[..8];
        var owner = new User($"own-{tag}", "Owner", AuthProvider.Local);
        owner.SetEmail($"own-{tag}@example.test");
        owner.SetPassword("1.200000.unused.unused");
        var supervisor = new User($"sup-{tag}", "Supervisor", AuthProvider.Local);
        supervisor.SetEmail($"sup-{tag}@example.test");
        supervisor.SetPassword("1.200000.unused.unused");
        db.Users.AddRange(owner, supervisor);
        await db.SaveChangesAsync();

        var supervisorRole = await db.Roles.AsNoTracking().Where(r => r.Code == "DocumentSupervisor").Select(r => r.Id).SingleAsync();
        db.RoleAssignments.Add(new RoleAssignment(supervisorRole, supervisor));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Document SET CreatedByUserId = {owner.Id} WHERE Id = {doc.DocumentId}");

        var store = new SheetWorkflowMailStore(db, new TestClock(DateTime.UtcNow), new ConfigurationBuilder().Build());

        Assert.Empty(await store.OwnerModeApproversAsync(doc.DocumentId, CancellationToken.None));

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET DocumentAccessMode = 1 WHERE Id = {doc.ProjectId}");
        var candidates = await store.OwnerModeApproversAsync(doc.DocumentId, CancellationToken.None);

        Assert.Contains(owner.Id, candidates);
        Assert.Contains(supervisor.Id, candidates);

        // «Хто погоджує» (StepApproverStore): ті самі кандидати, крок без ролі маршруту; маршрут не читається.
        var state = new Domain.Entities.Workflow.ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
        state.Submit(owner.Id, new DateTime(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        var workflow = Substitute.For<IWorkflowStore>();
        var approvers = new Ecr.Infrastructure.Persistence.StepApproverStore(db, new TestClock(DateTime.UtcNow), workflow);

        var ownerMode = await approvers.LoadAsync(doc.DocumentId, doc.PeriodKey.Value, 100, CancellationToken.None);
        Assert.Contains(ownerMode!.Candidates, c => c.UserId == owner.Id);
        Assert.Contains(ownerMode.Candidates, c => c.UserId == supervisor.Id);
        Assert.All(ownerMode.Steps, s => Assert.Null(s.RoleId));
        await workflow.DidNotReceiveWithAnyArgs().FindRouteAsync(default, default, default);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET DocumentAccessMode = 0 WHERE Id = {doc.ProjectId}");
        var legacy = await approvers.LoadAsync(doc.DocumentId, doc.PeriodKey.Value, 100, CancellationToken.None);
        Assert.DoesNotContain(legacy!.Candidates, c => c.UserId == owner.Id || c.UserId == supervisor.Id);
        await workflow.ReceivedWithAnyArgs(1).FindRouteAsync(default, default, default);
    }
}
