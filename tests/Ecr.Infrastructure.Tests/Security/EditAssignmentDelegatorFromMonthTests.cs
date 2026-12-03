// tests/Ecr.Infrastructure.Tests/Security/EditAssignmentDelegatorFromMonthTests.cs
using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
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
/// ✎ B2 L4 (знахідка 10): чинність надання учаснику (права делегатора) після переносу версії «з місяця X».
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Дефект, підтверджений читанням <c>AccessDecisionService.WithDelegatorRightsAsync</c>: права делегатора звірялись зі
/// знімком ЧИННОЇ версії документа, а «область, якої немає у знімку» — недійсна. Передача на аркуш, який є лише у версії
/// періоду до X (прибраний у новій версії), вважалась недійсною: виконавець губив доступ до аркуша, який період ще показує.
/// Це не витік (рішення закрите, а не відкрите), а втрата доступу. Тепер зріз з періодом перевіряється за версією цього
/// періоду, зріз без періоду, чий аркуш зник із чинної версії, — за знімками інших версій шкали.
/// </para>
/// <para>
/// Світ: шаблон T — v1 (аркуш S, таблиця), v2 (інший аркуш, S немає); шкала: v1 з 209901, v2 з 209903; чинна версія проєкту
/// — v2. Документ на періоді 209902 (v1). Делегатор — менеджер проєкту; виконавець без ролей; передача на аркуш S.
/// </para>
/// <para>
/// Мутаційні докази: у <c>WithDelegatorRightsAsync</c> повернути перевірку лише за чинним знімком — червоніють перші два
/// тести; прибрати перевірку прав делегатора (<c>valid = true</c>) — червоніє третій (доступ лишається після зняття ролей).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class EditAssignmentDelegatorFromMonthTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 1, 20, 10, 0, 0, DateTimeKind.Utc);

    private const int OldPeriod = 209902;
    private const int FromPeriod = 209903;

    private sealed record World(TestDocumentBuilder Builder, TestDocument Doc, int DelegatorId, int ManagerRoleId, int ExecutorId);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B2-L4-10")]
    public async Task Передача_без_періоду_на_аркуш_якого_немає_у_чинній_версії_діє_у_періоді_до_переносу()
    {
        var w = await ArrangeAsync(period: null, GrantLevel.Read);

        Assert.True(await ParticipatesAsync(w));
        Assert.True(await CanReadTableAsync(w));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B2-L4-10")]
    public async Task Передача_на_період_до_переносу_перевіряється_за_версією_цього_періоду()
    {
        var w = await ArrangeAsync(period: OldPeriod, GrantLevel.Write);

        Assert.True(await CanReadTableAsync(w));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B2-L4-10")]
    public async Task Права_делегатора_перевіряються_і_у_старій_версії_зняття_ролей_гасить_передачу()
    {
        var w = await ArrangeAsync(period: null, GrantLevel.Read);
        Assert.True(await CanReadTableAsync(w));

        await using (var db = w.Builder.CreateContext())
        {
            await db.RoleAssignments.Where(a => a.UserId == w.DelegatorId).ExecuteDeleteAsync(CancellationToken.None);
        }

        Assert.False(await CanReadTableAsync(w));
        Assert.False(await ParticipatesAsync(w));
    }

    private async Task<World> ArrangeAsync(int? period, GrantLevel level)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(OldPeriod, columnCount: 2, rowCount: 1, ct: CancellationToken.None);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = builder.CreateContext();

        // v2 того самого шаблону: аркуша S немає (є інший), чинна версія проєкту — v2, шкала v1 → v2 з 209903.
        var v2 = new TemplateVersion(doc.TemplateId, $"2.0.0.{tag}", 1, Now, doc.TemplateVersionId);
        db.TemplateVersions.Add(v2);
        await db.SaveChangesAsync(CancellationToken.None);
        db.SheetDefs.Add(new SheetDef(v2.Id, EcrCode.Create("OTHER" + tag), Text("Other " + tag), 1));
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, 209901, doc.TemplateVersionId),
            new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, FromPeriod, v2.Id));
        await db.SaveChangesAsync(CancellationToken.None);
        var projectId = doc.ProjectId;
        var v2Id = v2.Id;
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET TemplateVersionId = {v2Id} WHERE Id = {projectId}");

        var delegator = NewUser("fm_d");
        var executor = NewUser("fm_e");
        db.Users.AddRange(delegator, executor);
        var managerRole = new Role(EcrCode.Create($"FMM_{Guid.NewGuid():N}"[..20]), Text("From month manager"));
        db.Roles.Add(managerRole);
        await db.SaveChangesAsync(CancellationToken.None);

        db.RoleAssignments.Add(new RoleAssignment(managerRole.Id, delegator.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(managerRole.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Manage));

        var assignment = new EditAssignment(
            doc.DocumentId,
            EditAssignmentSlice.Create(doc.SheetCode, tableCode: null, monthNumber: null, periodKey: period),
            isExclusive: false,
            delegatedByUserId: delegator.Id,
            handoffId: Guid.NewGuid(),
            createdByUserId: delegator.Id,
            utcNow: Now,
            level: level);
        assignment.AddRecipient(executor.Id, delegator.Id, Now);
        new EditAssignmentStore(db).Add(assignment);
        await db.SaveChangesAsync(CancellationToken.None);

        return new World(builder, doc, delegator.Id, managerRole.Id, executor.Id);
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static User NewUser(string prefix)
    {
        var user = new User($"{prefix}_{Guid.NewGuid():N}"[..20], "From month test", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        return user;
    }

    private static AccessProfile Participant(World w)
        => new AccessBuilder { UserId = w.ExecutorId, Participant = true }.Build();

    private static async Task<T> WithServiceAsync<T>(World w, Func<AccessDecisionService, Task<T>> action)
    {
        // Кеш профілів — свіжий на кожне рішення: тест міняє ролі делегатора прямо в базі (без штампа).
        using var memory = new MemoryCache(new MemoryCacheOptions());
        await using var db = w.Builder.CreateContext();
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(w.ExecutorId);
        currentUser.GroupSids.Returns([]);

        return await action(new AccessDecisionService(
            db,
            new MetadataCache(memory, db),
            new AccessProfileCache(memory),
            new TestClock(Now),
            currentUser,
            new WorkflowStore(db)));
    }

    /// <summary>Чи бачить виконавець таблицю ВЕРСІЇ ПЕРІОДУ (v1) у періоді до переносу.</summary>
    private static Task<bool> CanReadTableAsync(World w)
        => WithServiceAsync(w, async s =>
        {
            var scope = await s.ReadScopeAsync(Participant(w), w.Doc.DocumentId, CancellationToken.None);
            return scope.InPeriod(new PeriodKey(OldPeriod)).CanReadTable(w.Doc.TableDefId);
        });

    private static Task<bool> ParticipatesAsync(World w)
        => WithServiceAsync(w, s => s.ParticipatesAsync(Participant(w), w.Doc.DocumentId, CancellationToken.None));
}
