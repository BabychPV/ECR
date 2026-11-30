// tests/Ecr.Infrastructure.Tests/Security/OwnerMode3cTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>
/// P-1129-ACCESS порція 3c на справжній базі: повернення власником поданого (п.3), втрачені дані й людські дані закритого
/// періоду (R1, AC-5), власна робота в черзі (п.5), рік ліміту (B4).
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ: M36 без винятку власника; M37 без перевірки «лише поданий»; M38 втрачені дані без архіву; M39 без
/// FormulaRestored/Migration (людські походження); M40 рахувати правки того, хто видаляє; M41 Legacy-freeze замість людського;
/// M42 черга без прострочених; M43 рік проєкту не рахується.
/// </remarks>
[Collection("SqlServer")]
public sealed class OwnerMode3cTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public async Task Власник_повертає_поданий_аркуш_без_Document_Reopen_затверджений_ні_Legacy_ні()
    {
        var w = await WorldAsync(DocumentAccessMode.OwnerScoped);

        await SetStateAsync(w, approved: false);
        await ReopenAsync(w);
        Assert.Equal(DocumentStatus.Draft, await StatusAsync(w));

        await SetStateAsync(w, approved: true);
        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => ReopenAsync(w));
        Assert.Equal("err.ECR-ACCS-0403.permission", denied.Details!["messageKey"]);
        Assert.Equal(DocumentStatus.Approved, await StatusAsync(w));

        // Legacy — право обов'язкове, як було: власник із рівнем Approve без Document.Reopen поданого не повертає.
        var legacy = await WorldAsync(DocumentAccessMode.Legacy, GrantLevel.Approve);
        await SetStateAsync(legacy, approved: false);
        denied = await Assert.ThrowsAsync<AccessDeniedException>(() => ReopenAsync(legacy));
        Assert.Equal("err.ECR-ACCS-0403.permission", denied.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Втрачені_дані_чужі_людські_правки_з_архівом_свої_й_машинні_ні()
    {
        var w = await WorldAsync(DocumentAccessMode.OwnerScoped);
        await using var db = sql.CreateContext();
        var store = new DocumentDeletionStore(db);

        await ChangeAsync("aud.CellChange", w, w.OwnerId, "UserEdit");
        await ChangeAsync("aud.CellChange", w, w.OtherId, "Recalculation");
        await ChangeAsync("aud.CellChange", w, w.OtherId, "Integration");
        Assert.Equal(0, (await store.FindLostDataAsync(w.Doc.DocumentId, w.OwnerId, default)).TotalEdits);

        await ChangeAsync("aud.CellChange", w, w.OtherId, "UserEdit");
        await ChangeAsync("aud.CellChange", w, w.OtherId, "FormulaRestored");
        await ChangeAsync("arc.CellChange", w, w.OtherId, "Import");
        await ChangeAsync("arc.AuditCellChange", w, w.OtherId, "Migration");

        var lost = await store.FindLostDataAsync(w.Doc.DocumentId, w.OwnerId, default);
        Assert.Equal(4, lost.TotalEdits);
        var row = Assert.Single(lost.Rows);
        Assert.Equal(
            (w.OtherId, w.Doc.SheetCode, w.Doc.PeriodKey.Value, 4L), (row.UserId, row.SheetCode, row.PeriodKey, row.Edits));
        Assert.False(lost.Truncated);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task AC5_дані_періоду_в_режимі_власника_лише_людські_Legacy_будь_яка_комірка()
    {
        var w = await WorldAsync(DocumentAccessMode.OwnerScoped);
        await using (var arrange = sql.CreateContext())
        {
            // Обчислене значення (перерахунок): у Legacy — «дані», у режимі власника — ні.
            await arrange.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES ({w.Doc.PeriodKey.Value}, {w.Doc.RowIds[0]}, {w.Doc.ColumnDefIds[1]}, {w.Doc.TableDefId}, 1, 1, 0)");
        }

        await using var db = sql.CreateContext();
        var store = new DocumentDeletionStore(db);

        Assert.Single((await store.LockFreezeFactsAsync(w.Doc.DocumentId, default)).PeriodsWithData);
        Assert.Empty((await store.LockHumanFreezeFactsAsync(w.Doc.DocumentId, default)).PeriodsWithData);

        await ChangeAsync("arc.AuditCellChange", w, w.OwnerId, "UserEdit");
        Assert.Single((await store.LockHumanFreezeFactsAsync(w.Doc.DocumentId, default)).PeriodsWithData);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public async Task Власна_робота_в_черзі_і_прострочена_передача_рахується()
    {
        var w = await WorldAsync(DocumentAccessMode.OwnerScoped);
        await using var db = sql.CreateContext();
        var assignment = new EditAssignment(
            w.Doc.DocumentId, EditAssignmentSlice.Create(null, null, (byte)w.Doc.PeriodKey.Sequence, null),
            isExclusive: false, delegatedByUserId: w.OwnerId, handoffId: Guid.NewGuid(), createdByUserId: w.OwnerId, utcNow: Now);
        assignment.AddRecipient(w.OtherId, w.OwnerId, Now);
        new EditAssignmentStore(db).Add(assignment);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.EditAssignment SET CreatedAt = '2020-01-01', ExpiresAt = '2020-01-05' WHERE Id = {assignment.Id}");

        var work = await new ApprovalQueueStore(db).ListOwnWorkAsync(w.OtherId, [w.Doc.DocumentId], default);

        Assert.True(Ecr.Application.Security.DocumentParticipation.WorksOnSheet(
            work[w.Doc.DocumentId], w.Doc.SheetCode, w.Doc.PeriodKey));
        Assert.Empty(await new ApprovalQueueStore(db).ListOwnWorkAsync(w.OwnerId, [w.Doc.DocumentId], default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public async Task B4_проєкт_двох_років_видно_і_шаблону_і_блокові_проєкту()
    {
        var w = await WorldAsync(DocumentAccessMode.Legacy);
        await using var db = sql.CreateContext();
        Assert.DoesNotContain(
            w.Doc.ProjectId, await new TemplateVersionStore(db).FindMultiYearProjectsAsync(w.Doc.TemplateId, default));

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET PeriodEnd = '2027-01-31' WHERE Id = {w.Doc.ProjectId}");

        Assert.Contains(
            w.Doc.ProjectId, await new TemplateVersionStore(db).FindMultiYearProjectsAsync(w.Doc.TemplateId, default));
        await using var transaction = await db.Database.BeginTransactionAsync();
        Assert.True((await new ProjectTemplateStore(db).LockProjectAsync(w.Doc.ProjectId, default))!.SpansMultipleYears);
    }

    private sealed record World(TestDocument Doc, int OwnerId, int OtherId);

    private async Task<World> WorldAsync(DocumentAccessMode mode, GrantLevel level = GrantLevel.Submit)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync();
        await builder.OpenPeriodAsync(doc);
        await using var db = sql.CreateContext();
        var owner = NewUser();
        var other = NewUser();
        db.Users.AddRange(owner, other);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Document SET CreatedByUserId = {owner.Id} WHERE Id = {doc.DocumentId}");
        var document = await db.Documents.SingleAsync(d => d.Id == doc.DocumentId);
        document.IncludeSheet(doc.SheetDefId);
        (await db.Projects.SingleAsync(p => p.Id == doc.ProjectId)).ChangeDocumentAccessMode(mode);
        await db.SaveChangesAsync();
        await builder.GrantProjectAsync(owner.Id, doc.ProjectId, level);
        return new World(doc, owner.Id, other.Id);
    }

    private async Task SetStateAsync(World w, bool approved)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM wf.ApprovalEvent WHERE DocumentId = {w.Doc.DocumentId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {w.Doc.DocumentId}");
        var state = new ApprovalState(w.Doc.DocumentId, w.Doc.SheetDefId, w.Doc.PeriodKey.Value);
        state.Submit(w.OwnerId, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        if (approved)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE wf.ApprovalState SET Status = 2, ApprovedByUserId = {w.OwnerId}, ApprovedAt = {Now} WHERE DocumentId = {w.Doc.DocumentId}");
        }
    }

    private async Task<DocumentStatus> StatusAsync(World w)
    {
        await using var db = sql.CreateContext();
        return await db.ApprovalStates.AsNoTracking().Where(s => s.DocumentId == w.Doc.DocumentId).Select(s => s.Status).SingleAsync();
    }

    private async Task ReopenAsync(World w)
    {
        await using var db = sql.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(w.OwnerId);
        user.GroupSids.Returns([]);
        var clock = new TestClock(Now);
        var workflow = new WorkflowStore(db);
        var access = new AccessDecisionService(
            db, new MetadataCache(memory, db), new AccessProfileCache(memory), clock, user, workflow);

        await new ReopenDocumentHandler(workflow, access, new UnitOfWork(db), user, clock, new DocumentStore(db))
            .HandleAsync(w.Doc.DocumentId, w.Doc.SheetDefId, w.Doc.PeriodKey.Value, "повернуто", CancellationToken.None);
    }

    private async Task ChangeAsync(string table, World w, int userId, string origin)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        var withId = table == "arc.CellChange" ? (Columns: "Id, ", Value: "@id, ") : (Columns: "", Value: "");
        command.CommandText =
            $"INSERT INTO {table} ({withId.Columns}ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, "
            + "ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow, IsOverwrite) "
            + $"VALUES ({withId.Value}@at, @period, @document, @row, N'R1', @column, N'1', N'2', @user, @origin, 0, 0, 0);";
        command.Parameters.AddWithValue("@id", Random.Shared.NextInt64(1_000_000_000, long.MaxValue));
        command.Parameters.AddWithValue("@at", Now);
        command.Parameters.AddWithValue("@period", w.Doc.PeriodKey.Value);
        command.Parameters.AddWithValue("@document", w.Doc.DocumentId);
        command.Parameters.AddWithValue("@row", w.Doc.RowIds[0]);
        command.Parameters.AddWithValue("@column", w.Doc.ColumnDefIds[0]);
        command.Parameters.AddWithValue("@user", userId);
        command.Parameters.AddWithValue("@origin", origin);
        await command.ExecuteNonQueryAsync();
    }

    private static User NewUser()
    {
        var user = new User($"own3c_{Guid.NewGuid():N}"[..20], "3c test user", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        return user;
    }
}
