// tests/Ecr.Infrastructure.Tests/Security/AdminBypassServiceTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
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
/// AC-45 (P-1130-ADMIN-LITERAL) на справжній базі: профіль носія <c>Document.AdministerAll</c> зі служби, закритий період без
/// перевідкриття, явна заборона, одна подія <c>AdminBypass</c> з комітом дії, відкат і читання — без події; технічний запис збору
/// й симуляція чужими очима обходів не мають.
/// </summary>
/// <remarks>⛔ МУТАЦІЇ M90–M99 (опис коміту): усі червоні.</remarks>
[Collection("SqlServer")]
public sealed class AdminBypassServiceTests(SqlServerFixture sql) : IDisposable
{
    private static readonly DateTime T0 = new(2026, 2, 10, 6, 0, 0, DateTimeKind.Utc);

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    /// <inheritdoc />
    public void Dispose() => _memory.Dispose();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Служба_дає_адміністратору_закритий_місяць_без_гранта_й_попри_заборону_решті_ні()
    {
        var doc = await ClosedMonthAsync();
        var admin = await UserAsync(doc, administrator: true, deny: true);
        var plain = await UserAsync(doc, administrator: false, deny: false);
        var denied = await UserAsync(doc, administrator: false, deny: true);
        var cell = new CellAddress(doc.PeriodKey, doc.RowIds[0], doc.ColumnDefIds[1]);

        await using var db = sql.CreateContext();
        var request = Request(db, admin);
        var profile = await request.Access.BuildProfileAsync(admin, default);
        Assert.Contains(doc.ProjectId, profile.AdministeredProjectIds);
        Assert.Contains(doc.ProjectId, profile.ProjectsSeenWithoutGrant());
        Assert.True((await request.Access.CanReadDocumentAsync(profile, doc.DocumentId, default)).IsAllowed);
        Allowed(await request.Access.CanEditCellAsync(profile, doc.DocumentId, cell, default));
        Allowed(await request.Access.CanSubmitAsync(profile, doc.DocumentId, doc.SheetDefId, doc.PeriodKey, default));
        Assert.Contains(request.Journal.Pending, n => n.Kind == AdminBypassKind.ClosedPeriod && n.PeriodKey == doc.PeriodKey.Value);
        Assert.Contains(request.Journal.Pending, n => n.Kind == AdminBypassKind.Deny && n.ProjectId == doc.ProjectId);

        // Пакетний шлях профілів — те саме; чужий профіль (не автор дії) сліду не лишає.
        var other = Request(db, plain);
        var batch = (await other.Access.BuildProfilesAsync([admin, plain], default));
        Assert.Contains(doc.ProjectId, batch[admin].AdministeredProjectIds);
        Assert.Null(batch[admin].BypassJournal);
        Assert.Empty(batch[plain].AdministeredProjectIds);

        Assert.Equal(EditDenyReason.PeriodClosed, (await other.Access.CanEditCellAsync(batch[plain], doc.DocumentId, cell, default)).Reason);
        Assert.Equal(
            EditDenyReason.PeriodClosed,
            (await other.Access.CanSubmitAsync(batch[plain], doc.DocumentId, doc.SheetDefId, doc.PeriodKey, default)).Reason);
        var deniedProfile = await Request(db, denied).Access.BuildProfileAsync(denied, default);
        Assert.False((await other.Access.CanReadDocumentAsync(deniedProfile, doc.DocumentId, default)).IsAllowed);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Вікно_доступу_адміністратора_не_зупиняє_решту_зупиняє()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(209903, rowCount: 1);
        await builder.OpenPeriodAsync(doc);
        var cell = new CellAddress(doc.PeriodKey, doc.RowIds[0], doc.ColumnDefIds[1]);
        var admin = await UserAsync(doc, administrator: true, deny: false);
        var plain = await UserAsync(doc, administrator: false, deny: false);
        try
        {
            await using (var arrange = sql.CreateContext())
            {
                arrange.PeriodAccessRules.Add(Domain.Entities.Configuration.PeriodAccessRuleDef.EditablePeriodOnly(
                    doc.TemplateVersionId, OutOfWindowBehavior.ReadOnly, fromSequence: 7, toSequence: 8).ForSheet(doc.SheetDefId));
                await arrange.SaveChangesAsync();
            }

            await using var db = sql.CreateContext();
            var request = Request(db, admin);
            Allowed(await request.Access.CanEditCellAsync(
                await request.Access.BuildProfileAsync(admin, default), doc.DocumentId, cell, default));
            Assert.Equal(AdminBypassKind.AccessWindow, Assert.Single(request.Journal.Pending).Kind);

            var other = Request(db, plain);
            Assert.Equal(
                EditDenyReason.OutOfAccessWindow,
                (await other.Access.CanEditCellAsync(
                    await other.Access.BuildProfileAsync(plain, default), doc.DocumentId, cell, default)).Reason);
        }
        finally
        {
            await using var db = sql.CreateContext();
            await db.PeriodAccessRules.Where(r => r.TemplateVersionId == doc.TemplateVersionId).ExecuteDeleteAsync();
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Повернення_затвердженого_в_закритому_місяці_одна_подія_решті_відмова_без_події()
    {
        var doc = await ClosedMonthAsync();
        var admin = await UserAsync(doc, administrator: true, deny: false);
        var plain = await UserAsync(doc, administrator: false, deny: false);
        await ApprovedAsync(doc);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => ReopenAsync(doc, plain));
        Assert.Equal("err.ECR-PRD-4223.reopenPeriodFirst", refused.Details!["messageKey"]);
        Assert.Equal(0, await EventsAsync(plain));

        await ReopenAsync(doc, admin);

        Assert.Equal(DocumentStatus.Draft, await StatusAsync(doc));
        Assert.Equal(1, await EventsAsync(admin));
        Assert.Equal(1, await EventsAsync(admin, "\"bypass\":[\"ClosedPeriod\"]"));
        Assert.Equal(1, await EventsAsync(admin, $"\"periodKey\":{doc.PeriodKey.Value}"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Подія_живе_з_дією_відкат_і_читання_її_не_лишають_збереження_поза_транзакцією_лишає()
    {
        var doc = await ClosedMonthAsync();
        var admin = await UserAsync(doc, administrator: true, deny: false);

        await using var db = sql.CreateContext();
        var request = Request(db, admin);
        var profile = await request.Access.BuildProfileAsync(admin, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => request.Uow.ExecuteInTransactionAsync(
            _ =>
            {
                profile.Bypasses(AdminBypassKind.ClosedPeriod, doc.ProjectId);
                throw new InvalidOperationException("відкат");
            },
            default));
        Assert.Equal(0, await EventsAsync(admin));
        request.Journal.Clear();

        // Без обходу — жодної події.
        await request.Uow.ExecuteInTransactionAsync(_ => Task.CompletedTask, default);
        Assert.Equal(0, await EventsAsync(admin));

        // Явна транзакція (BeginTransaction).
        await using (var scope = await request.Uow.BeginTransactionAsync(default))
        {
            profile.Bypasses(AdminBypassKind.OwnWork, doc.ProjectId);
            await ((IEcrTransaction)scope).CommitAsync(default);
        }

        Assert.Equal(1, await EventsAsync(admin, "OwnWork"));

        // Збереження поза транзакцією: нічого зберігати — нічого й писати; зі зміною — подія в тій самій транзакції.
        profile.Bypasses(AdminBypassKind.ClosedPeriod, doc.ProjectId);
        await request.Uow.SaveChangesAsync(default);
        Assert.Equal(0, await EventsAsync(admin, "ClosedPeriod"));
        db.Users.Add(NewUser());
        await request.Uow.SaveChangesAsync(default);
        Assert.Equal(1, await EventsAsync(admin, "ClosedPeriod"));
        await request.Uow.ExecuteInTransactionAsync(_ => Task.CompletedTask, default);
        Assert.Equal(1, await EventsAsync(admin, "ClosedPeriod"));

        // Читання (GET): журнал знято з обліку.
        request.Journal.Disarm();
        profile.Bypasses(AdminBypassKind.Deny, doc.ProjectId);
        await request.Uow.ExecuteInTransactionAsync(_ => Task.CompletedTask, default);
        Assert.Equal(0, await EventsAsync(admin, "Deny"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Технічний_запис_збору_з_правом_адміністратора_тримають_заборона_й_закритий_період()
    {
        var doc = await ClosedMonthAsync();
        var admin = await UserAsync(doc, administrator: true, deny: true);

        await using var db = sql.CreateContext();
        var request = Request(db, admin, integration: true);
        var profile = await request.Access.BuildProfileAsync(admin, default);

        Assert.True(profile.IsIntegrationWriter);
        Assert.True(profile.DeniesProject(doc.ProjectId));
        Assert.False((await request.Access.CanReadDocumentAsync(profile, doc.DocumentId, default)).IsAllowed);
        Assert.False(profile.Bypasses(AdminBypassKind.ClosedPeriod, doc.ProjectId));
    }

    /// <summary>«Очима користувача»: адміністратор бачить права СУБ'ЄКТА (його заборони й межі), а не свої.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1130-ADMIN-LITERAL")]
    public async Task Симуляція_показує_права_суб_єкта()
    {
        var doc = await ClosedMonthAsync();
        var admin = await UserAsync(doc, administrator: true, deny: false);
        var denied = await UserAsync(doc, administrator: false, deny: true);

        await using var db = sql.CreateContext();
        var request = Request(db, admin);
        var simulation = new SimulationService(db, request.Access);
        var session = await simulation.StartAsync(admin, denied, "AC-45", default);
        var profile = await simulation.BuildProfileAsync(session, default);

        Assert.True(profile.IsSimulation);
        Assert.False(profile.AdministersAll);
        Assert.True(profile.DeniesProject(doc.ProjectId));
        Assert.Empty(profile.AdministeredProjectIds);
        Assert.False((await request.Access.CanReadDocumentAsync(profile, doc.DocumentId, default)).IsAllowed);
        Assert.Empty(request.Journal.Pending);
    }

    private sealed record RequestScope(
        AccessDecisionService Access, AdminBypassJournal Journal, UnitOfWork Uow, ICurrentUser User, TestClock Clock);

    private RequestScope Request(EcrDbContext db, int userId, bool integration = false)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
        user.GroupSids.Returns([]);
        user.IsIntegrationJob.Returns(integration);
        var clock = new TestClock(T0);
        var journal = new AdminBypassJournal();
        var access = new AccessDecisionService(
            db, new MetadataCache(_memory, db), new AccessProfileCache(_memory), clock, user, new WorkflowStore(db), null, journal);
        var uow = new UnitOfWork(db, clock, user, new AdminBypassRecorder(journal, new AuditWriter(db), clock, user));
        return new RequestScope(access, journal, uow, user, clock);
    }

    private async Task ReopenAsync(TestDocument doc, int userId)
    {
        await using var db = sql.CreateContext();
        var request = Request(db, userId);
        await new ReopenDocumentHandler(
                new WorkflowStore(db), request.Access, request.Uow, request.User, request.Clock, new DocumentStore(db))
            .HandleAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, "повернуто", CancellationToken.None);
    }

    private async Task<TestDocument> ClosedMonthAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(202601, rowCount: 1);
        await using var db = sql.CreateContext();
        var period = await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == doc.PeriodKey.Value);
        period.AdvanceTo(PeriodState.Closed, T0.AddDays(-5));
        (await db.Documents.SingleAsync(d => d.Id == doc.DocumentId)).IncludeSheet(doc.SheetDefId);
        await db.SaveChangesAsync();
        return doc;
    }

    private async Task ApprovedAsync(TestDocument doc)
    {
        await using var db = sql.CreateContext();
        var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
        state.Submit(1, T0);
        state.Approve(1, T0);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private async Task<DocumentStatus> StatusAsync(TestDocument doc)
    {
        await using var db = sql.CreateContext();
        return await db.ApprovalStates.AsNoTracking().Where(s => s.DocumentId == doc.DocumentId).Select(s => s.Status).SingleAsync();
    }

    /// <summary>Роль із Document.Reopen/View: адміністратор — право без гранта; решта — грант Approve; за потреби — заборона.</summary>
    private async Task<int> UserAsync(TestDocument doc, bool administrator, bool deny)
    {
        await using var db = sql.CreateContext();
        var user = NewUser();
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"AB_{Guid.NewGuid():N}"[..16].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Admin bypass test" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, ReopenDocumentHandler.Permission));
        if (administrator)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, AccessProfile.AdministerAllPermission));
        }
        else
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Approve));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        if (deny)
        {
            var denyRole = new Role(
                EcrCode.Create($"AD_{Guid.NewGuid():N}"[..16].ToUpperInvariant()),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Deny test" }));
            db.Roles.Add(denyRole);
            await db.SaveChangesAsync();
            db.ResourceGrants.Add(new ResourceGrant(denyRole.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Read, isDeny: true));
            db.RoleAssignments.Add(new RoleAssignment(denyRole.Id, user.Id, null));
        }

        await db.SaveChangesAsync();
        return user.Id;
    }

    private async Task<int> EventsAsync(int userId, string contains = "")
    {
        await using var db = sql.CreateContext();
        var like = "%" + contains.Replace("[", "[[]", StringComparison.Ordinal) + "%";
        return (await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.SecurityEvent WHERE EventType = N'AdminBypass' AND ChangedByUserId = {userId} AND DetailsJson LIKE {like}")
            .ToListAsync())[0];
    }

    private static void Allowed(EditDecision decision)
        => Assert.True(decision.IsAllowed, $"{decision.Reason} {decision.Detail}");

    private static User NewUser()
    {
        var user = new User($"adm45_{Guid.NewGuid():N}"[..20], "AC-45 test user", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        return user;
    }
}
