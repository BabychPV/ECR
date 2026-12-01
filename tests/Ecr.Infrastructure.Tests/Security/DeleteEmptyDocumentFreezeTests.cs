// tests/Ecr.Infrastructure.Tests/Security/DeleteEmptyDocumentFreezeTests.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// ✎ AC-5 (access-delete-empty): що з даних документа рахується «введеним» для замороження видалення (Legacy і режим власника).
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ: M1 <c>IsAutomaticOnlyAsync</c> завжди <c>false</c> (позитив червоніє); M2 прибрати перевірку «інше походження»
/// (Integration/людина не рахуються — негатив червоніє); M3 не рахувати коментарі/передачі.
/// </remarks>
[Collection("SqlServer")]
public sealed class DeleteEmptyDocumentFreezeTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "AC-5")]
    public async Task Лише_обчислені_значення_зі_слідом_перерахунку_не_дані()
    {
        var w = await WorldAsync(calculatedOnly: true);
        await JournalAsync(w, "Recalculation");
        await JournalAsync(w, "Permit");

        await using var db = sql.CreateContext();
        Assert.Empty((await new DocumentDeletionStore(db).LockFreezeFactsAsync(w.Doc.DocumentId, default)).PeriodsWithData);
    }

    [Theory]
    [InlineData("UserEdit")]
    [InlineData("Integration")]
    [InlineData("Migration")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "AC-5")]
    public async Task Слід_людини_інтеграції_чи_невідомого_походження_робить_період_даними(string origin)
    {
        var w = await WorldAsync(calculatedOnly: true);
        await JournalAsync(w, "Recalculation");
        await JournalAsync(w, origin);

        await using var db = sql.CreateContext();
        Assert.Single((await new DocumentDeletionStore(db).LockFreezeFactsAsync(w.Doc.DocumentId, default)).PeriodsWithData);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "AC-5")]
    public async Task Обчислені_значення_без_журналу_і_введена_комірка_лишаються_даними()
    {
        var noJournal = await WorldAsync(calculatedOnly: true);
        var manual = await WorldAsync(calculatedOnly: false);
        await JournalAsync(manual, "Recalculation");

        await using var db = sql.CreateContext();
        var store = new DocumentDeletionStore(db);
        Assert.Single((await store.LockFreezeFactsAsync(noJournal.Doc.DocumentId, default)).PeriodsWithData);
        Assert.Single((await store.LockFreezeFactsAsync(manual.Doc.DocumentId, default)).PeriodsWithData);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "AC-5")]
    public async Task Передача_іншій_людині_робить_періоди_даними_а_самому_власнику_ні_в_обох_режимах()
    {
        var w = await WorldAsync(calculatedOnly: true);
        await JournalAsync(w, "Recalculation");
        await using var db = sql.CreateContext();
        var store = new DocumentDeletionStore(db);

        var self = NewAssignment(w, w.OwnerId);
        new EditAssignmentStore(db).Add(self);
        await db.SaveChangesAsync();
        Assert.Empty((await store.LockFreezeFactsAsync(w.Doc.DocumentId, default)).PeriodsWithData);
        Assert.Empty((await store.LockHumanFreezeFactsAsync(w.Doc.DocumentId, default)).PeriodsWithData);

        var foreign = NewAssignment(w, w.OtherId, month: 2);
        new EditAssignmentStore(db).Add(foreign);
        await db.SaveChangesAsync();
        Assert.Single((await store.LockFreezeFactsAsync(w.Doc.DocumentId, default)).PeriodsWithData);
        Assert.Single((await store.LockHumanFreezeFactsAsync(w.Doc.DocumentId, default)).PeriodsWithData);
    }

    private static EditAssignment NewAssignment(World w, int recipient, byte? month = null)
    {
        var assignment = new EditAssignment(
            w.Doc.DocumentId, EditAssignmentSlice.Create(null, null, month ?? (byte)w.Doc.PeriodKey.Sequence, null),
            isExclusive: false, delegatedByUserId: w.OwnerId, handoffId: Guid.NewGuid(), createdByUserId: w.OwnerId,
            utcNow: DateTime.UtcNow);
        assignment.AddRecipient(recipient, w.OwnerId, DateTime.UtcNow);
        return assignment;
    }

    private sealed record World(TestDocument Doc, int OwnerId, int OtherId);

    private async Task<World> WorldAsync(bool calculatedOnly)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await using var db = sql.CreateContext();
        var owner = NewUser();
        var other = NewUser();
        db.Users.AddRange(owner, other);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Document SET CreatedByUserId = {owner.Id} WHERE Id = {doc.DocumentId}");

        var calculated = calculatedOnly ? 1 : 0;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} AND TableRowId IN (SELECT Id FROM doc.TableRow WHERE PeriodKey = {doc.PeriodKey.Value} AND TableInstanceId = {doc.TableInstanceId})");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES ({doc.PeriodKey.Value}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 1, {calculated}, 0)");

        return new World(doc, owner.Id, other.Id);
    }

    private async Task JournalAsync(World w, string origin)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow, IsOverwrite)
            VALUES (SYSUTCDATETIME(), {w.Doc.PeriodKey.Value}, {w.Doc.DocumentId}, {w.Doc.RowIds[0]}, N'R1', {w.Doc.ColumnDefIds[0]}, N'1', N'2',
                    {w.OtherId}, {origin}, 0, 0, 0)
            """);
    }

    private static User NewUser()
    {
        var user = new User($"ac5_{Guid.NewGuid():N}"[..20], "ac5 test user", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        return user;
    }
}
