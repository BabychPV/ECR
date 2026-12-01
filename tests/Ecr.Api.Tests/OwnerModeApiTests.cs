// tests/Ecr.Api.Tests/OwnerModeApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// P-1129-ACCESS порція 4 справжнім HTTP: перемикання режиму, чотири персони (власник, виконавець, сторонній, суперкористувач
/// без гранта), «надіслати власнику → відкликати → погодити», проєкт видимий власникові, проєкція <c>/me</c> і картка.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ (кожна — окремий прогін, «build OK», червоно): P1 <c>ChangeDocumentAccessModeHandler</c> без
/// <c>Security.ManageRoles</c>; P2 без перевірки <c>ListBusyAsync</c>; A1 <c>CreateProjectHandler</c>
/// типово Legacy; A2 без <c>Security.ManageRoles</c> для явного Legacy; A3 клон без режиму власника; P4 <c>RecallRecipient</c> без перевірки Validated і
/// обробник без неї; P5 <c>ListMyEditAssignmentsHandler</c> без проєктів суперкористувача; P6 <c>OwnsDocumentsIn</c> —
/// усі проєкти режиму; P7 <c>ListMine</c> без відсікання власної роботи.
/// </remarks>
[Collection("SqlServer")]
public sealed class OwnerModeApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Owner-Mode-2026!";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Режим_перемикає_лише_керівник_проєкту_з_правом_керувати_ролями()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var manager = await SignedInAsync(app, s.Manager).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var stranger = await SignedInAsync(app, s.Executor).ConfigureAwait(true);

        // Manager: Project.Manage і грант Manage, але без Security.ManageRoles.
        Assert.Equal(HttpStatusCode.Forbidden, (await SetModeAsync(manager, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SetModeAsync(owner, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        Assert.False((await SetModeAsync(stranger, s, "OwnerScoped").ConfigureAwait(true)).IsSuccessStatusCode);
        Assert.Equal(0, await ModeAsync(s).ConfigureAwait(true));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SetModeAsync(admin, s, 7).ConfigureAwait(true)).StatusCode);

        var on = await JsonAsync(await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("OwnerScoped", on.GetProperty("mode").GetString());
        Assert.Equal(1, await ModeAsync(s).ConfigureAwait(true));

        // Повтор — без змін і без другої події; назад — без перевірок.
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        Assert.Single(await EventsAsync("DocumentAccessModeChanged", s).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "Legacy").ConfigureAwait(true)).StatusCode);
        Assert.Equal(0, await ModeAsync(s).ConfigureAwait(true));
        Assert.Equal(2, (await EventsAsync("DocumentAccessModeChanged", s).ConfigureAwait(true)).Count);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Режим_не_вмикається_поки_є_подане_чи_передане_409_з_причинами()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var manager = await SignedInAsync(app, s.Manager).ConfigureAwait(true);
        using var executor = await SignedInAsync(app, s.Executor).ConfigureAwait(true);

        // Legacy: передачу видає менеджер (не власник) — B3; виконавець надсилає.
        var created = await JsonAsync(
            await manager.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = created.GetProperty("id").GetInt64();

        var busy = await JsonAsync(await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true), HttpStatusCode.Conflict, app).ConfigureAwait(true);
        Assert.Equal("ECR-PRJ-4091", busy.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-PRJ-4091.accessModeBusy", busy.GetProperty("messageKey").GetString());
        Assert.Equal("1", busy.GetProperty("foreignCount").GetString());
        Assert.Equal("0", busy.GetProperty("filledCount").GetString());
        var item = Assert.Single(busy.GetProperty("items").EnumerateArray());
        Assert.Equal(s.DocumentId, item.GetProperty("documentId").GetInt64());
        Assert.Equal(id, item.GetProperty("assignmentId").GetInt64());

        Assert.Equal(HttpStatusCode.OK, (await executor.PostAsync(Action(s, id, "fill"), null).ConfigureAwait(true)).StatusCode);
        busy = await JsonAsync(await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true), HttpStatusCode.Conflict, app).ConfigureAwait(true);
        Assert.Equal("1", busy.GetProperty("filledCount").GetString());

        // Подане на погодження.
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, SubmittedAt, SubmittedByUserId)
                VALUES ({s.DocumentId}, {s.SheetDefId}, {s.PeriodKey}, {(byte)DocumentStatus.Submitted}, SYSUTCDATETIME(), {s.Owner.Id})
                """).ConfigureAwait(true);
        }

        busy = await JsonAsync(await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true), HttpStatusCode.Conflict, app).ConfigureAwait(true);
        Assert.Equal("1", busy.GetProperty("submittedCount").GetString());
        Assert.Equal(0, await ModeAsync(s).ConfigureAwait(true));

        // Прибрано — вмикається.
        Assert.Equal(HttpStatusCode.NoContent, (await manager.DeleteAsync(new Uri(
            $"/api/v1/documents/{Num(s.DocumentId)}/edit-assignments/{Num(id)}", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE wf.ApprovalState SET Status = {(byte)DocumentStatus.Draft} WHERE DocumentId = {s.DocumentId}").ConfigureAwait(true);
        }

        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Персони_в_режимі_власника_бачать_своє_і_працює_весь_цикл_передачі()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var other = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        using var executor = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        using var supervisor = await SignedInAsync(app, s.Supervisor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        // Сторонній автор із тією самою роллю: документа немає, проєкт є (може створити свій).
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync(Project(s, "periods")).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync(Project(s, "templates")).ConfigureAwait(true)).StatusCode);

        // Власник: картка, календар, шаблони; рішення сервера на картці.
        var card = await JsonAsync(await owner.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("OwnerScoped", card.GetProperty("documentAccessMode").GetString());
        Assert.Equal("Owner", card.GetProperty("myAccess").GetString());
        Assert.True(card.GetProperty("canManageEditAccess").GetBoolean());
        Assert.True(card.GetProperty("canReviewEditAccess").GetBoolean());
        Assert.True(card.GetProperty("canApproveSheets").GetBoolean());
        Assert.True(card.GetProperty("canDelete").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(Project(s, "periods")).ConfigureAwait(true)).StatusCode);

        // /me: власник — «лише свої»; адмін (ViewAll) і виконавець без ролі — ні.
        Assert.Equal([s.ProjectId], await OwnsAsync(owner, app).ConfigureAwait(true));
        Assert.Empty(await OwnsAsync(admin, app).ConfigureAwait(true));
        Assert.Empty(await OwnsAsync(executor, app).ConfigureAwait(true));

        // Адмін бачить усе, але передач не видає (R5).
        var adminCard = await JsonAsync(await admin.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("ViewAll", adminCard.GetProperty("myAccess").GetString());
        Assert.False(adminCard.GetProperty("canManageEditAccess").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true)).StatusCode);

        // Виконавець до передачі — 404; після — лише учасник.
        // Без жодної ролі й передачі права перегляду немає зовсім — 403 ще до документа (як і доти).
        Assert.Equal(HttpStatusCode.Forbidden, (await executor.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
        var created = await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = created.GetProperty("id").GetInt64();
        var mine = await JsonAsync(await executor.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Participant", mine.GetProperty("myAccess").GetString());
        Assert.False(mine.GetProperty("canReviewEditAccess").GetBoolean());
        Assert.False(mine.GetProperty("canApproveSheets").GetBoolean());
        Assert.False(mine.GetProperty("canDelete").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await executor.GetAsync(Project(s, "periods")).ConfigureAwait(true)).StatusCode);

        // Надіслати → відкликати → надіслати.
        var filled = await JsonAsync(await executor.PostAsync(Action(s, id, "fill"), null).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Filled", filled.GetProperty("status").GetString());
        Assert.Equal(1, await AwaitingAsync(owner, s, app).ConfigureAwait(true));
        Assert.Equal(1, await AwaitingAsync(supervisor, s, app).ConfigureAwait(true));
        Assert.Equal(0, await AwaitingAsync(other, s, app).ConfigureAwait(true));
        Assert.Equal(0, await AwaitingAsync(executor, s, app).ConfigureAwait(true));

        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsync(Action(s, id, "recall"), null).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync(Action(s, id, "recall"), null).ConfigureAwait(true)).StatusCode);
        var recalled = await JsonAsync(await executor.PostAsync(Action(s, id, "recall"), null).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Assigned", recalled.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, (await executor.PostAsync(Action(s, id, "recall"), null).ConfigureAwait(true)).StatusCode);
        Assert.Single(await EventsAsync("EditAssignmentRecalled", s).ConfigureAwait(true));
        Assert.Equal(0, await AwaitingAsync(owner, s, app).ConfigureAwait(true));

        filled = await JsonAsync(await executor.PostAsync(Action(s, id, "fill"), null).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var version = filled.GetProperty("version").GetString();

        // Виконавець власну роботу не погоджує; сторонній — 404; суперкористувач без гранта — погоджує.
        Assert.Equal(HttpStatusCode.Forbidden, (await executor.PostAsJsonAsync(Action(s, id, "validate"), new { baseVersion = version }).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(Action(s, id, "validate"), new { baseVersion = version }).ConfigureAwait(true)).StatusCode);
        var list = await JsonAsync(await supervisor.GetAsync(Assignments(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.False(list.GetProperty("canManage").GetBoolean());
        Assert.True(list.GetProperty("canReview").GetBoolean());
        var validated = await JsonAsync(
            await supervisor.PostAsJsonAsync(Action(s, id, "validate"), new { baseVersion = version }).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Validated", validated.GetProperty("status").GetString());

        // Погоджене виконавець не відкликає.
        var late = await JsonAsync(await executor.PostAsync(Action(s, id, "recall"), null).ConfigureAwait(true), HttpStatusCode.Conflict, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-DOC-0409.editAssignmentState", late.GetProperty("messageKey").GetString());

        // Суперкористувач без гранта бачить проєкт у переліку; перегляд «чому такий доступ» називає режим.
        var projects = await JsonAsync(await supervisor.GetAsync(new Uri("/api/v1/projects?limit=200", UriKind.Relative)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var row = Assert.Single(projects.GetProperty("items").EnumerateArray(), p => p.GetProperty("id").GetInt32() == s.ProjectId);
        Assert.Equal("OwnerScoped", row.GetProperty("documentAccessMode").GetString());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Відкликати_можна_лише_передачу_на_запис_передача_на_читання_відмовляє_409()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var executor = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        var created = await JsonAsync(
            await owner.PostAsJsonAsync(
                Assignments(s),
                new { slice = new { sheetCode = s.SheetCode }, recipientUserIds = new[] { s.Executor.Id }, isExclusive = false, level = "Read" })
                .ConfigureAwait(true),
            HttpStatusCode.OK,
            app).ConfigureAwait(true);
        var id = created.GetProperty("id").GetInt64();

        var refusal = await JsonAsync(await executor.PostAsync(Action(s, id, "recall"), null).ConfigureAwait(true), HttpStatusCode.Conflict, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-DOC-0409.editAssignmentState", refusal.GetProperty("messageKey").GetString());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-SUPER")]
    public async Task Суперкористувач_виконавець_своєї_передачі_в_черзі_погодження_не_бачить()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var supervisor = await SignedInAsync(app, s.Supervisor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        var created = await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.Supervisor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var id = created.GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await supervisor.PostAsync(Action(s, id, "fill"), null).ConfigureAwait(true)).StatusCode);

        Assert.Equal(0, await AwaitingAsync(supervisor, s, app).ConfigureAwait(true));
        Assert.Equal(1, await AwaitingAsync(owner, s, app).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task Новий_проєкт_у_режимі_власника_Legacy_явно_лише_з_правом_керувати_ролями_AC35()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var manager = await SignedInAsync(app, s.Manager).ConfigureAwait(true);

        var byDefault = await CreateProjectAsync(manager, s, mode: null).ConfigureAwait(true);
        var id = (await JsonAsync(byDefault, HttpStatusCode.Created, app).ConfigureAwait(true)).GetProperty("projectId").GetInt32();
        Assert.Equal(1, await ModeAsync(id).ConfigureAwait(true));

        // Число поза переліком — 422, а не «якось збережеться».
        Assert.Equal(
            "err.ECR-REQ-0422.documentAccessModeInvalid",
            (await UndefinedModeAsync(admin, s, app).ConfigureAwait(true)).GetProperty("messageKey").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateProjectAsync(manager, s, "Legacy").ConfigureAwait(true)).StatusCode);

        var legacy = await CreateProjectAsync(admin, s, "Legacy").ConfigureAwait(true);
        id = (await JsonAsync(legacy, HttpStatusCode.Created, app).ConfigureAwait(true)).GetProperty("projectId").GetInt32();
        Assert.Equal(0, await ModeAsync(id).ConfigureAwait(true));

        var clone = await admin.PostAsJsonAsync(
            new Uri($"/api/v1/projects/{Num(id)}/clone", UriKind.Relative), new { code = $"OMC{Guid.NewGuid():N}"[..16].ToUpperInvariant() }).ConfigureAwait(true);
        id = (await JsonAsync(clone, HttpStatusCode.Created, app).ConfigureAwait(true)).GetProperty("projectId").GetInt32();
        Assert.Equal(1, await ModeAsync(id).ConfigureAwait(true));
    }

    /// <summary>
    /// P-1201-OWNER-REOPEN: власник (роль БЕЗ <c>Document.Reopen</c>) сам затверджує і сам повертає в роботу затверджений
    /// аркуш свого документа; виконавець, сторонній, суперкористувач без права — ні; закритий період і Legacy — ні.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-OWNER-REOPEN")]
    public async Task Власник_перевідкриває_власне_затвердження_решта_ні()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(s.DocumentId, s.SheetDefId));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await SetPeriodAsync(s, PeriodState.Open).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var other = await SignedInAsync(app, s.OtherAuthor).ConfigureAwait(true);
        using var executor = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        using var supervisor = await SignedInAsync(app, s.Supervisor).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), new
            {
                slice = new { sheetCode = s.SheetCode }, recipientUserIds = new[] { s.Executor.Id }, isExclusive = false,
            }).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);

        await StepAsync(owner, s, app, "submit", new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey }).ConfigureAwait(true);
        await StepAsync(
            owner, s, app, "approve",
            new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey, approved = true, reason = (string?)null }).ConfigureAwait(true);

        // Не власники: сторонній документа не бачить (404), виконавець і суперкористувач без права — 403.
        Assert.Equal(HttpStatusCode.NotFound, (await ReopenAsync(other, s).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReopenAsync(executor, s).ConfigureAwait(true)).StatusCode);
        var denied = await JsonAsync(await ReopenAsync(supervisor, s).ConfigureAwait(true), HttpStatusCode.Forbidden, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-ACCS-0403.permission", denied.GetProperty("messageKey").GetString());

        // Закритий період — спершу період, навіть власникові.
        await SetPeriodAsync(s, PeriodState.Closed).ConfigureAwait(true);
        var closed = await JsonAsync(await ReopenAsync(owner, s).ConfigureAwait(true), HttpStatusCode.UnprocessableEntity, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-PRD-4223.reopenPeriodFirst", closed.GetProperty("messageKey").GetString());
        await SetPeriodAsync(s, PeriodState.Open).ConfigureAwait(true);

        // Legacy — право обов'язкове, як було.
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "Legacy").ConfigureAwait(true)).StatusCode);
        denied = await JsonAsync(await ReopenAsync(owner, s).ConfigureAwait(true), HttpStatusCode.Forbidden, app).ConfigureAwait(true);
        Assert.Equal("err.ECR-ACCS-0403.permission", denied.GetProperty("messageKey").GetString());
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        Assert.Equal(DocumentStatus.Approved, await SheetStatusAsync(s).ConfigureAwait(true));

        // Власник: причина обов'язкова, далі 204 і подія з автором і причиною.
        Assert.False((await ReopenAsync(owner, s, "  ").ConfigureAwait(true)).IsSuccessStatusCode);
        Assert.Equal(DocumentStatus.Approved, await SheetStatusAsync(s).ConfigureAwait(true));
        var reopened = await ReopenAsync(owner, s).ConfigureAwait(true);
        Assert.True(
            reopened.StatusCode == HttpStatusCode.NoContent,
            $"{reopened.StatusCode}: {await reopened.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(DocumentStatus.Draft, await SheetStatusAsync(s).ConfigureAwait(true));
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var last = await db.ApprovalEvents.AsNoTracking()
                .Where(e => e.DocumentId == s.DocumentId).OrderByDescending(e => e.Id).FirstAsync().ConfigureAwait(true);
            Assert.Equal(
                (Ecr.Domain.Entities.Workflow.ApprovalAction.Reopen, DocumentStatus.Approved, (int?)s.Owner.Id, (string?)"помилка в даних"),
                (last.Action, last.FromStatus, last.ByUserId, last.Reason));
        }
    }

    /// <summary>
    /// P-1201-OWNER-REOPEN (AC-5): вбудована роль <c>DocumentSupervisor</c>, призначена людині на час хвороби власника
    /// (область — один проєкт, строк — до сьогодні включно): затверджує, повертає й перевідкриває в цьому проєкті, в іншому
    /// — стороння (404). Строк минув чи ще не настав — стороння з наступного запиту ТОГО САМОГО сеансу.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутації: <c>RoleAssignment.IsEffectiveOn</c> → <c>true</c> — червоні обидва строки; область не звужує
    /// (<c>ScopedProjectIds</c>/<c>AssembleProfileAsync</c>) — червоний «інший проєкт». Перехід доби без зміни рядка —
    /// <c>AccessProfileAssignmentRowsFingerprintTests</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-OWNER-REOPEN")]
    public async Task Супервізор_на_строк_в_одному_проєкті_перевідкриває_лише_там_і_лише_в_строк()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var foreign = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        foreach (var world in new[] { s, foreign })
        {
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(world.DocumentId, world.SheetDefId));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            await SetPeriodAsync(world, PeriodState.Open).ConfigureAwait(true);
            using var admin = await SignedInAsync(app, world.Admin).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, world, "OwnerScoped").ConfigureAwait(true)).StatusCode);
            using var author = await SignedInAsync(app, world.Owner).ConfigureAwait(true);
            await SubmitAsync(author, world, app).ConfigureAwait(true);
            await ApproveAsync(author, world, app).ConfigureAwait(true);
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        int assignmentId;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var role = await db.Roles.SingleAsync(r => r.Code == EcrCode.Create("DocumentSupervisor")).ConfigureAwait(true);
            var assignment = new RoleAssignment(role.Id, s.Executor.Id, null);
            assignment.SetScope(RoleAssignmentScope.Create([s.ProjectId]));
            assignment.SetValidity(null, today);
            db.RoleAssignments.Add(assignment);
            await db.SaveChangesAsync().ConfigureAwait(true);
            assignmentId = assignment.Id;
        }

        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var deputy = await SignedInAsync(app, s.Executor).ConfigureAwait(true);

        // Строк діє (останній день включно): перевідкрити, погодити, відхилити.
        Assert.Equal(HttpStatusCode.NoContent, (await ReopenAsync(deputy, s).ConfigureAwait(true)).StatusCode);
        await SubmitAsync(owner, s, app).ConfigureAwait(true);
        await ApproveAsync(deputy, s, app).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, (await ReopenAsync(deputy, s).ConfigureAwait(true)).StatusCode);
        await SubmitAsync(owner, s, app).ConfigureAwait(true);
        await StepAsync(deputy, s, app, "approve",
            new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey, approved = false, reason = "перевірте" }).ConfigureAwait(true);
        await SubmitAsync(owner, s, app).ConfigureAwait(true);
        await ApproveAsync(owner, s, app).ConfigureAwait(true);

        // Інший проєкт — стороння людина.
        Assert.Equal(HttpStatusCode.NotFound, (await ReopenAsync(deputy, foreign).ConfigureAwait(true)).StatusCode);
        Assert.Equal(DocumentStatus.Approved, await SheetStatusAsync(foreign).ConfigureAwait(true));

        // Строк минув / ще не настав: той самий сеанс, без повторного входу.
        foreach (var (from, to) in new (DateOnly?, DateOnly?)[] { (null, today.AddDays(-1)), (today.AddDays(1), today.AddDays(5)) })
        {
            await SetValidityAsync(assignmentId, from, to).ConfigureAwait(true);
            Assert.Contains(
                (await ReopenAsync(deputy, s).ConfigureAwait(true)).StatusCode,
                new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
            Assert.Contains(
                (await deputy.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode,
                new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
            Assert.Equal(DocumentStatus.Approved, await SheetStatusAsync(s).ConfigureAwait(true));
        }

        await SetValidityAsync(assignmentId, today, today).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, (await ReopenAsync(deputy, s).ConfigureAwait(true)).StatusCode);
    }

    private static Task SubmitAsync(HttpClient client, Scenario s, EcrApiFactory app)
        => StepAsync(client, s, app, "submit", new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey });

    private static Task ApproveAsync(HttpClient client, Scenario s, EcrApiFactory app)
        => StepAsync(client, s, app, "approve",
            new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey, approved = true, reason = (string?)null });

    private async Task SetValidityAsync(int assignmentId, DateOnly? from, DateOnly? to)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var assignment = await db.RoleAssignments.SingleAsync(a => a.Id == assignmentId).ConfigureAwait(false);
        assignment.SetValidity(from, to);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task StepAsync(HttpClient client, Scenario s, EcrApiFactory app, string step, object body)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(s.DocumentId)}/{step}", UriKind.Relative), body).ConfigureAwait(false);
        Assert.True(
            response.StatusCode == HttpStatusCode.NoContent,
            $"{step}: {response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    private static Task<HttpResponseMessage> ReopenAsync(HttpClient client, Scenario s, string reason = "помилка в даних")
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(s.DocumentId)}/reopen", UriKind.Relative),
            new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey, reason });

    private async Task SetPeriodAsync(Scenario s, PeriodState state)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Period SET State = {(byte)state} WHERE ProjectId = {s.ProjectId} AND PeriodKey = {s.PeriodKey}").ConfigureAwait(false);
    }

    private async Task<DocumentStatus> SheetStatusAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.DocumentId && a.SheetDefId == s.SheetDefId).Select(a => a.Status).SingleAsync().ConfigureAwait(false);
    }

    // ── спільне ─────────────────────────────────────────────────────────────────────

    private static async Task<JsonElement> UndefinedModeAsync(HttpClient client, Scenario s, EcrApiFactory app)
        => await JsonAsync(await CreateProjectAsync(client, s, 7).ConfigureAwait(false), HttpStatusCode.UnprocessableEntity, app).ConfigureAwait(false);

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static Uri Card(Scenario s) => new($"/api/v1/documents/{Num(s.DocumentId)}", UriKind.Relative);

    private static Uri Project(Scenario s, string tail) => new($"/api/v1/projects/{Num(s.ProjectId)}/{tail}", UriKind.Relative);

    private static Uri Assignments(Scenario s) => new($"/api/v1/documents/{Num(s.DocumentId)}/edit-assignments", UriKind.Relative);

    private static Uri Action(Scenario s, long id, string action)
        => new($"/api/v1/documents/{Num(s.DocumentId)}/edit-assignments/{Num(id)}/{action}", UriKind.Relative);

    private static object Body(Scenario s, int recipient)
        => new { slice = new { sheetCode = s.SheetCode }, recipientUserIds = new[] { recipient }, isExclusive = true };

    private static Task<HttpResponseMessage> SetModeAsync(HttpClient client, Scenario s, object mode)
        => client.PutAsJsonAsync(Project(s, "document-access-mode"), new { mode });

    private static Task<HttpResponseMessage> CreateProjectAsync(HttpClient client, Scenario s, object? mode)
    {
        var body = new Dictionary<string, object?>
        {
            ["code"] = $"OM{Guid.NewGuid():N}"[..16].ToUpperInvariant(),
            ["nameL10n"] = new Dictionary<string, string> { ["en"] = "Owner mode" },
            ["timeZoneId"] = "Asia/Atyrau",
            ["periodKind"] = "Monthly",
            ["year"] = 2026,
            ["templateVersionId"] = s.TemplateVersionId,
            ["periodPolicyId"] = s.PolicyId,
        };
        if (mode is not null)
        {
            body["documentAccessMode"] = mode;
        }

        return client.PostAsJsonAsync(new Uri("/api/v1/projects", UriKind.Relative), body);
    }

    private static async Task<List<int>> OwnsAsync(HttpClient client, EcrApiFactory app)
    {
        var me = await JsonAsync(
            await client.GetAsync(new Uri("/api/v1/me", UriKind.Relative)).ConfigureAwait(false), HttpStatusCode.OK, app).ConfigureAwait(false);
        return [.. me.GetProperty("ownsDocumentsIn").EnumerateArray().Select(x => x.GetInt32())];
    }

    private static async Task<int> AwaitingAsync(HttpClient client, Scenario s, EcrApiFactory app)
    {
        var mine = await JsonAsync(
            await client.GetAsync(new Uri("/api/v1/me/edit-assignments", UriKind.Relative)).ConfigureAwait(false), HttpStatusCode.OK, app)
            .ConfigureAwait(false);
        // База спільна для класу: суперкористувач без гранта бачить чергу ВСІХ проєктів режиму власника, тож рахуємо свій документ.
        return mine.GetProperty("awaitingMyValidation").EnumerateArray().Count(a => a.GetProperty("documentId").GetInt64() == s.DocumentId);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status, EcrApiFactory app)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private Task<int> ModeAsync(Scenario s) => ModeAsync(s.ProjectId);

    private async Task<int> ModeAsync(int projectId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.Database
            .SqlQuery<int>($"SELECT CAST(DocumentAccessMode AS int) AS Value FROM doc.Project WHERE Id = {projectId}")
            .SingleAsync().ConfigureAwait(false);
    }

    private async Task<List<string>> EventsAsync(string type, Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var marker = type.StartsWith("EditAssignment", StringComparison.Ordinal)
            ? $"%\"documentId\":{Num(s.DocumentId)},%"
            : $"%\"projectId\":{Num(s.ProjectId)},%";
        return await db.Database
            .SqlQuery<string>($"SELECT DetailsJson AS Value FROM aud.SecurityEvent WHERE EventType = {type} AND DetailsJson LIKE {marker}")
            .ToListAsync().ConfigureAwait(false);
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, Person person)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = person.UserName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {person.UserName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(columnCount: 2, rowCount: 1).ConfigureAwait(false);
        await using var db = builder.CreateContext();

        async Task<Person> NewUserAsync(string prefix, GrantLevel? level, params string[] permissions)
        {
            var userName = $"{prefix}_{Guid.NewGuid():N}"[..20];
            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            var role = new Role(
                EcrCode.Create($"OM_{Guid.NewGuid():N}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Owner mode test" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role.Id, p)));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
            if (level is { } l)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, l));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            return new Person(user.Id, userName);
        }

        var owner = await NewUserAsync("omo", GrantLevel.Submit, "Document.View", "Document.Create").ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Document SET CreatedByUserId = {owner.Id} WHERE Id = {document.DocumentId}").ConfigureAwait(false);

        return new Scenario(
            document.ProjectId, document.DocumentId, document.SheetDefId, document.SheetCode, document.PeriodKey.Value,
            document.TemplateVersionId, await db.PeriodPolicies.Select(p => p.Id).FirstAsync().ConfigureAwait(false),
            Owner: owner,
            OtherAuthor: await NewUserAsync("oma", GrantLevel.Submit, "Document.View", "Document.Create").ConfigureAwait(false),
            Executor: await NewUserAsync("ome", null).ConfigureAwait(false),
            Supervisor: await NewUserAsync("oms", null, "Document.View", "Document.ViewAll", "Document.ApproveAny").ConfigureAwait(false),
            Manager: await NewUserAsync("omm", GrantLevel.Manage, "Document.View", "Project.Manage").ConfigureAwait(false),
            Admin: await NewUserAsync(
                "omx", GrantLevel.Manage, "Document.View", "Project.Manage", "Security.ManageRoles", "Document.ViewAll",
                "Document.ApproveAny").ConfigureAwait(false));
    }

    private sealed record Person(int Id, string UserName);

    private sealed record Scenario(
        int ProjectId, long DocumentId, int SheetDefId, string SheetCode, int PeriodKey, int TemplateVersionId, int PolicyId,
        Person Owner, Person OtherAuthor, Person Executor, Person Supervisor, Person Manager, Person Admin);
}
