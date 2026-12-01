using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// ✎ b25a (L1): учасник документа X, який читає документ Y за РОЛЛЮ, бачить у Y рівно те, що звичайний читач із тими самими
/// ролями: надання в X не додає й не забирає нічого в Y.
/// </summary>
/// <remarks>
/// Мутація (локально): у <c>ReadScopeAsync</c> брати надання не за <c>documentId</c>, а будь-яке надання профілю (або повертати
/// межі X для Y) — межі учасника розходяться зі звичайним читачем, тест червоніє.
/// </remarks>
[Collection("SqlServer")]
public sealed class ParticipantReadsOtherDocumentByRoleTests(SqlServerFixture sql) : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    public void Dispose() => _memory.Dispose();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "access-med")]
    public async Task Учасник_X_читає_Y_за_роллю_як_звичайний_читач()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var x = await builder.BuildAsync(202610, columnCount: 3, rowCount: 1, ct: CancellationToken.None);
        var y = await builder.BuildAsync(202610, columnCount: 3, rowCount: 1, ct: CancellationToken.None);

        await using var db = builder.CreateContext();
        var delegator = NewUser();
        var executor = NewUser();
        db.Users.AddRange(delegator, executor);
        await db.SaveChangesAsync(CancellationToken.None);
        await builder.GrantProjectAsync(delegator.Id, x.ProjectId, GrantLevel.Manage);

        var assignment = new EditAssignment(
            x.DocumentId,
            EditAssignmentSlice.Create(sheetCode: null, tableCode: null, monthNumber: null, periodKey: null),
            isExclusive: false,
            delegatedByUserId: delegator.Id,
            handoffId: Guid.NewGuid(),
            createdByUserId: delegator.Id,
            utcNow: Now,
            expiresAt: null);
        assignment.AddRecipient(executor.Id, delegator.Id, Now);
        new EditAssignmentStore(db).Add(assignment);
        await db.SaveChangesAsync(CancellationToken.None);

        // Ролі в Y однакові; одна колонка Y заборонена, решта читається.
        AccessProfile Profile(bool participant) => new AccessBuilder { UserId = executor.Id, Participant = participant }
            .Grant(ResourceKind.Project, y.ProjectId, GrantLevel.Read)
            .Deny(ResourceKind.Column, y.ColumnDefIds[1])
            .Build();

        var service = new AccessDecisionService(
            db, new MetadataCache(_memory, db), new AccessProfileCache(_memory), new TestClock(Now),
            Substitute.For<ICurrentUser>(), new WorkflowStore(db));

        var ordinary = (await service.ReadScopeAsync(Profile(participant: false), y.DocumentId, CancellationToken.None))
            .InPeriod(y.PeriodKey);
        var participant = (await service.ReadScopeAsync(Profile(participant: true), y.DocumentId, CancellationToken.None))
            .InPeriod(y.PeriodKey);

        Assert.False(ordinary.CanReadColumn(y.ColumnDefIds[1]));
        Assert.True(ordinary.CanReadColumn(y.ColumnDefIds[0]));
        foreach (var column in y.ColumnDefIds)
        {
            Assert.Equal(ordinary.CanReadColumn(column), participant.CanReadColumn(column));
        }

        Assert.Equal(ordinary.CanReadTable(y.TableDefId), participant.CanReadTable(y.TableDefId));
        Assert.Equal(ordinary.CanReadSheet(y.SheetDefId), participant.CanReadSheet(y.SheetDefId));
        Assert.Equal(ordinary.HiddenColumnIds(), participant.HiddenColumnIds());
        Assert.Equal(ordinary.HiddenTableIds(), participant.HiddenTableIds());
        Assert.Equal(ordinary.HiddenSheetIds(), participant.HiddenSheetIds());
    }

    private static User NewUser()
    {
        var user = new User($"b25a_{Guid.NewGuid():N}"[..20], "b25a test user", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        return user;
    }
}
