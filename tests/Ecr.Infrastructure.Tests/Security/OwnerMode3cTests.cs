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
/// ⛔ МУТАЦІЇ: M36 без винятку власника; ~~M37 «лише поданий»~~ (✎ P-1201-OWNER-REOPEN: власник повертає й затверджений) —
/// натомість R1 власник = будь-хто, R2 без перевірки режиму проєкту, R3 без <c>ClosedPeriodGuard</c>, R4 без заборони; M38 втрачені дані без архіву; M39 без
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
    public async Task Власник_повертає_поданий_і_затверджений_аркуш_без_Document_Reopen_Legacy_ні()
    {
        var w = await WorldAsync(DocumentAccessMode.OwnerScoped);

        await SetStateAsync(w, approved: false);
        await ReopenAsync(w);
        Assert.Equal(DocumentStatus.Draft, await StatusAsync(w));

        await SetStateAsync(w, approved: true);
        await ReopenAsync(w);
        Assert.Equal(DocumentStatus.Draft, await StatusAsync(w));
        await using (var db = sql.CreateContext())
        {
            // Той самий слід, що й решта повернень: подія процесу з автором і причиною.
            var @event = await db.ApprovalEvents.AsNoTracking().SingleAsync(e => e.DocumentId == w.Doc.DocumentId);
            Assert.Equal(
                (ApprovalAction.Reopen, DocumentStatus.Approved, DocumentStatus.Draft, (int?)w.OwnerId, (string?)"повернуто"),
                (@event.Action, @event.FromStatus, @event.ToStatus, @event.ByUserId, @event.Reason));
        }

        // Legacy — право обов'язкове, як було: власник із рівнем Approve без Document.Reopen поданого не повертає.
        var legacy = await WorldAsync(DocumentAccessMode.Legacy, GrantLevel.Approve);
        await SetStateAsync(legacy, approved: false);
        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => ReopenAsync(legacy));
        Assert.Equal("err.ECR-ACCS-0403.permission", denied.Details!["messageKey"]);

        // ✎ P-1201-OWNER-REOPEN: і затвердженого — теж ні.
        await SetStateAsync(legacy, approved: true);
        denied = await Assert.ThrowsAsync<AccessDeniedException>(() => ReopenAsync(legacy));
        Assert.Equal("err.ECR-ACCS-0403.permission", denied.Details!["messageKey"]);
        Assert.Equal(DocumentStatus.Approved, await StatusAsync(legacy));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-OWNER-REOPEN")]
    public async Task Затверджений_не_повертає_супервізор_без_права_і_колишній_власник()
    {
        var w = await WorldAsync(DocumentAccessMode.OwnerScoped);
        await SetStateAsync(w, approved: true);

        // Погоджує будь-що (ApproveAny), але не власник і без Document.Reopen.
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await builder.GrantProjectAsync(w.OtherId, w.Doc.ProjectId, GrantLevel.Approve);
        await AllowAsync(w.OtherId, "Document.View", "Document.ViewAll", "Document.ApproveAny");
        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => ReopenAsync(w, w.OtherId));
        Assert.Equal("err.ECR-ACCS-0403.permission", denied.Details!["messageKey"]);

        // Власність передано: колишній власник (він і створив документ) — ні, новий — так.
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Document SET CreatedByUserId = {w.OtherId} WHERE Id = {w.Doc.DocumentId}");
        }

        await AllowAsync(w.OwnerId, "Document.View", "Document.ViewAll");
        denied = await Assert.ThrowsAsync<AccessDeniedException>(() => ReopenAsync(w, w.OwnerId));
        Assert.Equal("err.ECR-ACCS-0403.permission", denied.Details!["messageKey"]);
        Assert.Equal(DocumentStatus.Approved, await StatusAsync(w));

        await ReopenAsync(w, w.OtherId);
        Assert.Equal(DocumentStatus.Draft, await StatusAsync(w));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-OWNER-REOPEN")]
    public async Task Затверджений_у_закритому_періоді_власник_не_повертає()
    {
        var w = await WorldAsync(DocumentAccessMode.OwnerScoped);
        await SetStateAsync(w, approved: true);
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {w.Doc.ProjectId} AND PeriodKey = {w.Doc.PeriodKey.Value}");
        }

        var denied = await Assert.ThrowsAsync<BusinessRuleException>(() => ReopenAsync(w));
        Assert.Equal("ECR-PRD-4223", denied.ErrorCode);
        Assert.Equal(DocumentStatus.Approved, await StatusAsync(w));
    }

    /// <summary>Явна заборона сильніша за власність: на аркуш і на проєкт.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-OWNER-REOPEN")]
    [InlineData(ResourceKind.Project)]
    [InlineData(ResourceKind.Sheet)]
    public async Task Затверджений_за_явної_заборони_власник_не_повертає(ResourceKind kind)
    {
        var w = await WorldAsync(DocumentAccessMode.OwnerScoped);
        await SetStateAsync(w, approved: true);
        await using (var db = sql.CreateContext())
        {
            var roleId = await db.RoleAssignments.Where(a => a.UserId == w.OwnerId).Select(a => a.RoleId).SingleAsync();
            if (kind == ResourceKind.Project)
            {
                await db.ResourceGrants.Where(g => g.RoleId == roleId).ExecuteDeleteAsync();
            }

            db.ResourceGrants.Add(new ResourceGrant(
                roleId, kind, kind == ResourceKind.Project ? w.Doc.ProjectId : w.Doc.SheetDefId, GrantLevel.Read, isDeny: true));
            await db.SaveChangesAsync();
        }

        // Заборонене читачеві невидиме — та сама 404, що й на кожному маршруті (не підтверджує існування).
        await Assert.ThrowsAsync<NotFoundException>(() => ReopenAsync(w));
        Assert.Equal(DocumentStatus.Approved, await StatusAsync(w));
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

    /// <summary>Дає користувачеві нову роль із функціональними правами (без гранта).</summary>
    private async Task AllowAsync(int userId, params string[] permissions)
    {
        await using var db = sql.CreateContext();
        var role = new Role(
            Ecr.Domain.ValueObjects.EcrCode.Create($"O3C_{Guid.NewGuid():N}"[..20]),
            new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "3c permissions" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role.Id, p)));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, userId, null));
        await db.SaveChangesAsync();
    }

    private Task ReopenAsync(World w) => ReopenAsync(w, w.OwnerId);

    private async Task ReopenAsync(World w, int userId)
    {
        await using var db = sql.CreateContext();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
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
