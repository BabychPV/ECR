// tests/Ecr.Infrastructure.Tests/Security/OwnerScopedAccessDecisionTests.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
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
