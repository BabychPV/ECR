using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Ecr.Application.Common;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// P-1129-ACCESS порції 4/6 на справжній базі: причини <c>accessModeBusy</c>, черга суперкористувача, зведення
/// неоднозначного чату.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ («build OK», червоно): S5 <c>foreign</c> без строку; S6 <c>filled</c> без <c>NotValidated</c>; S7 черга
/// суперкористувача без <c>All(Filled)</c>; S9 <c>LockStateAsync</c> без <c>StartFrom</c>.
/// </remarks>
[Collection("SqlServer")]
public sealed class OwnerModeContractStoresTests(SqlServerFixture sql)
{
    private const int Owner = 1;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Лічильник_документів_проєкту_читачеві_лише_свого_рахує_власні()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        db.Documents.Add(new Document(doc.ProjectId, $"CNT{Guid.NewGuid():N}"[..14], 2, DateTime.UtcNow));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Document SET CreatedByUserId = {Owner} WHERE Id = {doc.DocumentId}");
        var store = new ProjectStore(db);

        var page = new CursorRequest(Limit: 10);
        Assert.Equal(2, Assert.Single((await store.ListAsync(page, [doc.ProjectId], CancellationToken.None)).Items).DocumentCount);
        Assert.Equal(1, Assert.Single((await store.ListAsync(
            page, [doc.ProjectId], [doc.ProjectId], Owner, CancellationToken.None)).Items).DocumentCount);

        // Те саме в шаблонах проєкту (майстер нового документа) — і ліміт шаблону.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.Template SET MaxDocumentsPerProject = 3 WHERE Id = {doc.TemplateId}");
        // Основний шаблон проєкту — рядок doc.ProjectTemplate (B74 P3): без нього перелік шаблонів проєкту порожній.
        db.ProjectTemplates.Add(new Ecr.Domain.Entities.Documents.ProjectTemplate(doc.ProjectId, doc.TemplateId, doc.TemplateVersionId));
        await db.SaveChangesAsync();
        var templates = new ProjectTemplateStore(db);
        var mine = Assert.Single(await templates.ListAsync(doc.ProjectId, Owner, CancellationToken.None));
        Assert.Equal(1, mine.DocumentCount);
        Assert.Equal(3, mine.MaxDocumentsPerProject);
        Assert.Equal(2, Assert.Single(await templates.ListAsync(doc.ProjectId, CancellationToken.None)).DocumentCount);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Причини_accessModeBusy_подане_надіслане_і_чужа_передача_прострочена_й_погоджена_ні()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        var performer = await UserAsync(db);
        var delegator = await UserAsync(db);
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Document SET CreatedByUserId = {Owner} WHERE Id = {doc.DocumentId}");

        Task<IReadOnlyList<AccessModeBusyItem>> Busy()
            => new DocumentAccessModeStore(db).ListBusyAsync(doc.ProjectId, now, CancellationToken.None);

        Assert.Empty(await Busy());

        // Подане (на погодженні) — причина; після відкликання/повернення (стан зник) — знову ні.
        var submitted = new Ecr.Domain.Entities.Workflow.ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
        submitted.Submit(userId: 1, now);
        db.ApprovalStates.Add(submitted);
        await db.SaveChangesAsync();
        var sheet = Assert.Single(await Busy());
        Assert.Equal((AccessModeBusyItem.Submitted, doc.DocumentId), (sheet.Kind, sheet.DocumentId));
        db.ApprovalStates.Remove(submitted);
        await db.SaveChangesAsync();
        Assert.Empty(await Busy());

        // Передача власника, не надіслана, — не причина; надіслана — причина; погоджена — знову ні.
        var own = await AssignAsync(db, doc, 1, Owner, performer, now);
        Assert.Empty(await Busy());
        own.FillRecipient(performer, now);
        await db.SaveChangesAsync();
        var filled = Assert.Single(await Busy());
        Assert.Equal((AccessModeBusyItem.Filled, own.Id), (filled.Kind, filled.AssignmentId));
        own.Validate(Owner, now);
        await db.SaveChangesAsync();
        Assert.Empty(await Busy());

        // Передача не власника: діюча — причина (B3), прострочена — ні.
        var foreign = await AssignAsync(db, doc, 2, delegator, performer, now);
        Assert.Equal(AccessModeBusyItem.Foreign, Assert.Single(await Busy()).Kind);
        foreign.SetExpiry(now.AddDays(1), delegator, now);
        await db.SaveChangesAsync();
        Assert.Single(await Busy());
        Assert.Empty(await new DocumentAccessModeStore(db).ListBusyAsync(doc.ProjectId, now.AddDays(2), CancellationToken.None));
        // ✎ access-med AC-6: повні кількості за видами (діюча чужа передача — одна; прострочена — жодної).
        var counts = (await new DocumentAccessModeStore(db).CountBusyAsync(doc.ProjectId, now, CancellationToken.None))!;
        Assert.Equal((0, 0, 1), (counts[AccessModeBusyItem.Submitted], counts[AccessModeBusyItem.Filled], counts[AccessModeBusyItem.Foreign]));
        counts = (await new DocumentAccessModeStore(db).CountBusyAsync(doc.ProjectId, now.AddDays(2), CancellationToken.None))!;
        Assert.Equal(0, counts[AccessModeBusyItem.Foreign]);

        // Черга суперкористувача: лише надіслане й не погоджене, лише в його проєктах.
        var store = new EditAssignmentManagementStore(db);
        Assert.Empty(await store.ListMineAsync(888_001, null, [doc.ProjectId], CancellationToken.None));
        foreign.FillRecipient(performer, now);
        await db.SaveChangesAsync();
        var row = Assert.Single(await store.ListMineAsync(888_001, null, [doc.ProjectId], CancellationToken.None));
        Assert.Equal(foreign.Id, row.AssignmentId);
        Assert.False(row.IsOwnerOf);
        // Строк передачі доходить до «Моїх задач» виконавця (AC-12, прострочено).
        Assert.Equal(
            now.AddDays(1), Assert.Single(await store.ListMineAsync(performer, null, CancellationToken.None), r => r.AssignmentId == foreign.Id).ExpiresAt);
        Assert.Empty(await store.ListMineAsync(888_001, null, [doc.ProjectId + 100_000], CancellationToken.None));
        Assert.Empty(await store.ListMineAsync(888_001, null, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "AC-2")]
    public async Task Код_став_неоднозначним_зведення_пари_починається_з_наявних_повідомлень()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await using var db = builder.CreateContext();
        var at = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        db.TableDiscussionMessages.AddRange(
            new TableDiscussionMessage(doc.DocumentId, "T7_00", doc.PeriodKey.Value, Owner, "A1", at, sheetCode: "SHA"),
            new TableDiscussionMessage(doc.DocumentId, "T7_00", doc.PeriodKey.Value, Owner, "B1", at, sheetCode: "SHB"));
        await db.SaveChangesAsync();
        var store = new TableDiscussionStore(db);
        var key = new TableChatKey("T7_00", "SHA");

        var state = await store.GetStateAsync(doc.DocumentId, key, 0, CancellationToken.None);
        Assert.Equal(0, state.Revision);
        Assert.True(state.LastMessageId > 0);

        var locked = await store.LockStateAsync(doc.DocumentId, key, 0, CancellationToken.None);
        Assert.Equal((1, "T7_00@SHA"), (locked.MessageCount, locked.TableDefCode));
        Assert.Equal(state.LastMessageId, locked.LastMessageId);

        var one = Assert.Single(await store.ListAsync(doc.DocumentId, key, 0, null, null, null, null, 10, CancellationToken.None));
        Assert.Equal("A1", one.Body);
        Assert.Equal(2, (await store.ListAsync(doc.DocumentId, "T7_00", 0, null, null, null, null, 10, CancellationToken.None)).Count);

        // Код пари довший за колонку ключа — скорочено з хешем, без збігів.
        var longKey = new TableChatKey(new string('T', 60), new string('S', 60));
        Assert.True(longKey.StateCode.Length <= 64);
        Assert.NotEqual(longKey.StateCode, new TableChatKey(new string('T', 60), new string('S', 59)).StateCode);
    }

    private static async Task<int> UserAsync(EcrDbContext db)
    {
        var name = $"omc_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword("hash-for-test");
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private static async Task<EditAssignment> AssignAsync(
        EcrDbContext db, TestDocument doc, byte month, int delegator, int performer, DateTime now)
    {
        var assignment = new EditAssignment(
            doc.DocumentId, EditAssignmentSlice.Create(null, null, month, null), isExclusive: false, delegatedByUserId: delegator,
            handoffId: Guid.NewGuid(), createdByUserId: delegator, utcNow: now);
        assignment.AddRecipient(performer, delegator, now);
        new EditAssignmentStore(db).Add(assignment);
        await db.SaveChangesAsync();
        return assignment;
    }
}
