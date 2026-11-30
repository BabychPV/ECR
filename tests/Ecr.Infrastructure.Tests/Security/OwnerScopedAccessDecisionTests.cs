// tests/Ecr.Infrastructure.Tests/Security/OwnerScopedAccessDecisionTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// P-1129-ACCESS (дизайн §10-v2.1, -v2.3): служба доступу приносить у рішення ВЛАСНИКА документа з бази — у режимі
/// власника ролі відкривають лише власний документ, а погоджує власник (без порога Approve і без маршруту).
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЙНІ ДОКАЗИ: (1) у <c>BuildContextAsync</c> не задати <c>DocumentOwnerUserId</c> — червоніють «власник подає /
/// затверджує / повертає»; (2) у <c>CanReadDocumentAsync</c> передати <c>ownerUserId: null</c> — червоніє «власник бачить».
/// Документ <see cref="TestDocumentBuilder"/> створює користувач 1 — він і власник.
/// </remarks>
[Collection("SqlServer")]
public sealed class OwnerScopedAccessDecisionTests(SqlServerFixture sql)
{
    private const int Owner = 1;
    private const int Stranger = 7_777;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Власник_бачить_документ_чужий_з_тим_самим_грантом_ні()
    {
        var document = await ArrangeAsync(submitted: false);
        var service = Service(sql.CreateContext(), Owner);

        Assert.True((await service.CanReadDocumentAsync(Profile(Owner, document), document.DocumentId, default)).IsAllowed);
        Assert.Equal(
            EditDenyReason.NoGrant,
            (await service.CanReadDocumentAsync(Profile(Stranger, document), document.DocumentId, default)).Reason);

        // Контроль: той самий чужий у Legacy-проєкті — бачить (поведінка без змін).
        Assert.True((await service.CanReadDocumentAsync(
            Profile(Stranger, document, ownerScoped: false), document.DocumentId, default)).IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public async Task Власник_із_Submit_подає_затверджує_і_повертає_власний_аркуш()
    {
        var draft = await ArrangeAsync(submitted: false);
        var service = Service(sql.CreateContext(), Owner);
        // Право подати — грант ролі у ВЛАСНОМУ документі (стан періоду тестового документа подання не дає — поза предметом).
        Assert.True(await service.HasSubmitGrantAsync(
            Profile(Owner, draft), draft.DocumentId, draft.SheetDefId, draft.PeriodKey, null, default));
        Assert.False(await Service(sql.CreateContext(), Stranger).HasSubmitGrantAsync(
            Profile(Stranger, draft), draft.DocumentId, draft.SheetDefId, draft.PeriodKey, null, default));

        var submitted = await ArrangeAsync(submitted: true);
        service = Service(sql.CreateContext(), Owner);
        Allowed(await service.CanApproveAsync(
            Profile(Owner, submitted), submitted.DocumentId, submitted.SheetDefId, submitted.PeriodKey, default));
        Allowed(await service.CanReopenAsync(
            Profile(Owner, submitted), submitted.DocumentId, submitted.SheetDefId, submitted.PeriodKey, default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public async Task Погоджувач_з_Approve_не_затверджує_чужий_документ_AC4()
    {
        var submitted = await ArrangeAsync(submitted: true);
        var service = Service(sql.CreateContext(), Stranger);
        var approver = Profile(Stranger, submitted, level: GrantLevel.Approve);

        Assert.Equal(EditDenyReason.NoGrant, (await service.CanApproveAsync(
            approver, submitted.DocumentId, submitted.SheetDefId, submitted.PeriodKey, default)).Reason);
        Assert.Equal(EditDenyReason.NoGrant, (await service.CanReopenAsync(
            approver, submitted.DocumentId, submitted.SheetDefId, submitted.PeriodKey, default)).Reason);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-SUPER")]
    public async Task Суперкористувач_без_гранта_бачить_і_затверджує_чужий_документ()
    {
        var submitted = await ArrangeAsync(submitted: true);
        var service = Service(sql.CreateContext(), Stranger);
        var supervisor = new AccessBuilder { UserId = Stranger, OwnerScopedProjects = new HashSet<int> { submitted.ProjectId } }
            .Permission(AccessProfile.ViewAllPermission)
            .Permission(AccessProfile.ApproveAnyPermission)
            .Build();

        Assert.True((await service.CanReadDocumentAsync(supervisor, submitted.DocumentId, default)).IsAllowed);
        Assert.True((await service.CanApproveAsync(
            supervisor, submitted.DocumentId, submitted.SheetDefId, submitted.PeriodKey, default)).IsAllowed);
    }

    /// <summary>
    /// AC-17 наскрізь у службі: суперкористувач, якому власник передав аркуш на заповнення, цей аркуш не затверджує й не
    /// повертає; до передачі — так.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутації: M31 — <c>CanApproveManyCoreAsync</c> без <c>WithOwnWorkAsync</c>; M32 — <c>CanReopenCoreAsync</c> без нього;
    /// M33 — рахувати лише передачі з активним делегатором. Усі червоні.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public async Task Суперкористувач_виконавець_аркуша_не_погоджує_AC17()
    {
        var document = await ArrangeAsync(submitted: true);
        int ownerId, executorId;
        await using (var db = sql.CreateContext())
        {
            var owner = NewUser();
            var executor = NewUser();
            db.Users.AddRange(owner, executor);
            await db.SaveChangesAsync();
            (ownerId, executorId) = (owner.Id, executor.Id);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Document SET CreatedByUserId = {ownerId} WHERE Id = {document.DocumentId}");
        }

        await new TestDocumentBuilder(sql.ConnectionString).GrantProjectAsync(ownerId, document.ProjectId, GrantLevel.Manage);
        var supervisor = new AccessBuilder
            {
                UserId = executorId, Participant = true, OwnerScopedProjects = new HashSet<int> { document.ProjectId },
            }
            .Permission(AccessProfile.ViewAllPermission)
            .Permission(AccessProfile.ApproveAnyPermission)
            .Build();

        Allowed(await RealService(executorId).CanApproveAsync(
            supervisor, document.DocumentId, document.SheetDefId, document.PeriodKey, default));

        await using (var db = sql.CreateContext())
        {
            var now = DateTime.UtcNow;
            var assignment = new Ecr.Domain.Entities.Documents.EditAssignment(
                document.DocumentId,
                Ecr.Domain.Entities.Documents.EditAssignmentSlice.Create(null, null, (byte)document.PeriodKey.Sequence, null),
                isExclusive: false, delegatedByUserId: ownerId, handoffId: Guid.NewGuid(), createdByUserId: ownerId, utcNow: now);
            assignment.AddRecipient(executorId, ownerId, now);
            new Ecr.Infrastructure.Persistence.EditAssignmentStore(db).Add(assignment);
            await db.SaveChangesAsync();
        }

        Assert.False((await RealService(executorId).CanApproveAsync(
            supervisor, document.DocumentId, document.SheetDefId, document.PeriodKey, default)).IsAllowed);
        Assert.False((await RealService(executorId).CanReopenAsync(
            supervisor, document.DocumentId, document.SheetDefId, document.PeriodKey, default)).IsAllowed);

        // Делегатора вимкнено (передача НЕ діє) і ознаки учасника в профілі немає — робота однаково його: погодити не можна.
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE sec.[User] SET IsActive = 0 WHERE Id = {ownerId}");
        }

        var expired = new AccessBuilder { UserId = executorId, OwnerScopedProjects = new HashSet<int> { document.ProjectId } }
            .Permission(AccessProfile.ViewAllPermission)
            .Permission(AccessProfile.ApproveAnyPermission)
            .Build();
        Assert.False((await RealService(executorId).CanApproveAsync(
            expired, document.DocumentId, document.SheetDefId, document.PeriodKey, default)).IsAllowed);

        // Інший суперкористувач (не виконавець) — погоджує.
        var other = new AccessBuilder { UserId = Stranger, OwnerScopedProjects = new HashSet<int> { document.ProjectId } }
            .Permission(AccessProfile.ViewAllPermission)
            .Permission(AccessProfile.ApproveAnyPermission)
            .Build();
        Allowed(await RealService(Stranger).CanApproveAsync(
            other, document.DocumentId, document.SheetDefId, document.PeriodKey, default));
    }

    private static Ecr.Domain.Entities.Security.User NewUser()
    {
        var user = new Ecr.Domain.Entities.Security.User($"ac17_{Guid.NewGuid():N}"[..20], "AC-17 test user", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        return user;
    }

    private AccessDecisionService RealService(int userId)
    {
        var db = sql.CreateContext();
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(userId);
        currentUser.GroupSids.Returns([]);
        var memory = new MemoryCache(new MemoryCacheOptions());
        return new AccessDecisionService(
            db, new MetadataCache(memory, db), new AccessProfileCache(memory), new TestClock(DateTime.UtcNow), currentUser,
            Substitute.For<IWorkflowStore>());
    }

    /// <summary>
    /// Режим проєкту читається з бази разом зі штампом і входить у ключ кешу профілю: перемикання діє з наступного запиту
    /// тим самим кешем (мутація: прибрати набір із ключа кешу — другий профіль лишається старим, червоне).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Перемикання_режиму_проєкту_діє_з_наступного_профілю()
    {
        var document = await ArrangeAsync(submitted: false);
        await using var db = sql.CreateContext();
        var service = Service(db, Owner);

        var before = await service.BuildProfileAsync(Owner, default);
        Assert.DoesNotContain(document.ProjectId, before.OwnerScopedProjectIds);

        await SetModeAsync(document.ProjectId, Domain.Enums.DocumentAccessMode.OwnerScoped);
        try
        {
            var after = await service.BuildProfileAsync(Owner, default);
            Assert.Contains(document.ProjectId, after.OwnerScopedProjectIds);
            Assert.NotEqual(before.CacheKey, after.CacheKey);
        }
        finally
        {
            await SetModeAsync(document.ProjectId, Domain.Enums.DocumentAccessMode.Legacy);
        }
    }

    private async Task SetModeAsync(int projectId, Domain.Enums.DocumentAccessMode mode)
    {
        await using var db = sql.CreateContext();
        var project = await db.Projects.FindAsync(projectId);
        project!.ChangeDocumentAccessMode(mode);
        await db.SaveChangesAsync();
    }

    private static void Allowed(EditDecision decision)
        => Assert.True(decision.IsAllowed, $"{decision.Reason}: {decision.Detail}");

    private static AccessProfile Profile(
        int userId, TestDocument document, bool ownerScoped = true, GrantLevel level = GrantLevel.Submit)
        => new AccessBuilder
            {
                UserId = userId,
                OwnerScopedProjects = ownerScoped ? new HashSet<int> { document.ProjectId } : new HashSet<int>(),
            }
            .Grant(ResourceKind.Project, document.ProjectId, level)
            .Permission("Document.View")
            .Build();

    private static AccessDecisionService Service(Ecr.Infrastructure.Persistence.EcrDbContext db, int userId)
    {
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(userId);
        currentUser.GroupSids.Returns([]);

        return new AccessDecisionService(
            db,
            Substitute.For<IMetadataCache>(),
            new AccessProfileCache(new MemoryCache(new MemoryCacheOptions())),
            new TestClock(DateTime.UtcNow),
            currentUser,
            Substitute.For<IWorkflowStore>());
    }

    private async Task<TestDocument> ArrangeAsync(bool submitted)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();

        if (submitted)
        {
            await using var db = sql.CreateContext();
            var state = new ApprovalState(document.DocumentId, document.SheetDefId, document.PeriodKey.Value);
            state.Submit(Owner, new DateTime(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        return document;
    }
}
