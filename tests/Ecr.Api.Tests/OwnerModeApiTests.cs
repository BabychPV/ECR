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
public sealed partial class OwnerModeApiTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Password = "Api-Owner-Mode-2026!";

    private int maxProjectIdBefore;

    /// <summary>✎ b31: режим власника — ознака всієї спільної бази; знімок, щоб прибрати за собою (<see cref="OwnerModeTestCleanup"/>).</summary>
    public async Task InitializeAsync()
        => maxProjectIdBefore = await OwnerModeTestCleanup.CaptureAsync(sql.ConnectionString).ConfigureAwait(false);

    /// <summary>Повертає в <c>Legacy</c> усі проєкти, які цей тест перевів у режим власника.</summary>
    public async Task DisposeAsync()
        => await OwnerModeTestCleanup.ResetSinceAsync(sql.ConnectionString, maxProjectIdBefore).ConfigureAwait(false);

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

        var today = SiteToday();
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

    /// <summary>
    /// P-1201-DEPUTY (AC-0..AC-4): вбудована роль <c>DocumentDeputy</c>, призначена справжнім <c>PUT /users/{id}/roles</c> з
    /// датами й областю «один проєкт», людині БЕЗ гранта: заповнює комірку, подає, погоджує подане собою, повертає й
    /// перевідкриває; журнал називає заступника. Інший проєкт — 404; передачі, власність, видалення, режим — ні; ексклюзивна
    /// передача, закритий період і заборона діють; Legacy і минулий чи майбутній строк — стороння людина в тому самому сеансі.
    /// </summary>
    /// <remarks>
    /// ⛔ Мутації: <c>IsOwnerScoped</c> з <c>ActsAsDeputyIn</c> — червоний Legacy-крок правил; гілка <c>deputy</c> в
    /// <c>EditRules.Effective</c> — червоне заповнення; <c>ActsAsDeputy</c> картки → <c>false</c> — червона картка.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-DEPUTY")]
    public async Task Заступник_заповнює_подає_погоджує_й_перевідкриває_лише_у_своєму_проєкті_й_строку()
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
            using var worldAdmin = await SignedInAsync(app, world.Admin).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(worldAdmin, world, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        }

        var person = s.Executor;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var adminRole = await db.RoleAssignments.Where(a => a.UserId == s.Admin.Id).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.RolePermissions.Add(new RolePermission(adminRole, "Security.ManageUsers"));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        var today = SiteToday();
        var assigned = await admin.PutAsJsonAsync(
            new Uri($"/api/v1/users/{Num(person.Id)}/roles", UriKind.Relative),
            new
            {
                roleCodes = new List<string> { "DocumentDeputy" },
                validity = new Dictionary<string, object> { ["DocumentDeputy"] = new { validFrom = today, validTo = today } },
                scopes = new Dictionary<string, object> { ["DocumentDeputy"] = new { projects = new[] { s.ProjectId } } },
            }).ConfigureAwait(true);
        await JsonAsync(assigned, HttpStatusCode.OK, app).ConfigureAwait(true);
        int assignmentId;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            assignmentId = await db.RoleAssignments
                .Where(a => a.UserId == person.Id && a.ValidTo == today).Select(a => a.Id).SingleAsync().ConfigureAwait(true);
        }

        using var deputy = await SignedInAsync(app, person).ConfigureAwait(true);

        // Картка: рішення сервера — заступник; журнал не підміняє власника. Керування — ні.
        var card = await JsonAsync(await deputy.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.True(card.GetProperty("actsAsDeputy").GetBoolean());
        Assert.True(card.GetProperty("canApproveSheets").GetBoolean());
        Assert.True(card.GetProperty("canReopenSheets").GetBoolean());
        Assert.False(card.GetProperty("canManageEditAccess").GetBoolean());
        Assert.False(card.GetProperty("canDelete").GetBoolean());
        Assert.Equal("ViewAll", card.GetProperty("myAccess").GetString());
        Assert.False((await JsonAsync(await owner.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true))
            .GetProperty("actsAsDeputy").GetBoolean());

        // Заповнити → подати → погодити подане собою → перевідкрити → подати → відхилити.
        Assert.Equal(HttpStatusCode.OK, await FillAsync(deputy, s, "12").ConfigureAwait(true));
        await SubmitAsync(deputy, s, app).ConfigureAwait(true);
        await ApproveAsync(deputy, s, app).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, (await ReopenAsync(deputy, s).ConfigureAwait(true)).StatusCode);
        Assert.Equal(DocumentStatus.Draft, await SheetStatusAsync(s).ConfigureAwait(true));
        await SubmitAsync(deputy, s, app).ConfigureAwait(true);
        await StepAsync(deputy, s, app, "approve",
            new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey, approved = false, reason = "перевірте" }).ConfigureAwait(true);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var actors = await db.ApprovalEvents.AsNoTracking()
                .Where(e => e.DocumentId == s.DocumentId).Select(e => e.ByUserId).Distinct().ToListAsync().ConfigureAwait(true);
            Assert.Equal([(int?)person.Id], actors);
            Assert.Equal(
                s.Owner.Id,
                await db.Documents.Where(d => d.Id == s.DocumentId).Select(d => d.CreatedByUserId).SingleAsync().ConfigureAwait(true));
        }

        // Не дає: передачі, власність, видалення, режим проєкту; чужий проєкт — 404 (і в переліку його немає).
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await deputy.PostAsJsonAsync(Assignments(s), Body(s, s.OtherAuthor.Id)).ConfigureAwait(true)).StatusCode);
        Assert.Contains(
            (await deputy.DeleteAsync(Card(s)).ConfigureAwait(true)).StatusCode,
            new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.Equal(HttpStatusCode.Forbidden, (await SetModeAsync(deputy, s, "Legacy").ConfigureAwait(true)).StatusCode);
        Assert.Equal(1, await ModeAsync(s).ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.NotFound, (await deputy.GetAsync(Card(foreign)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await FillAsync(deputy, foreign, "1", slice: admin).ConfigureAwait(true));

        // Ексклюзивна передача виконавцеві не замикає ні власника, ні заступника (AC-3), а решту з роллю — так.
        await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.OtherAuthor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, await FillAsync(owner, s, "13").ConfigureAwait(true));
        Assert.Equal(HttpStatusCode.OK, await FillAsync(deputy, s, "14").ConfigureAwait(true));

        // Закритий період.
        await SetPeriodAsync(s, PeriodState.Closed).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, await FillAsync(deputy, s, "13").ConfigureAwait(true));
        await SetPeriodAsync(s, PeriodState.Open).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, await FillAsync(deputy, s, "15").ConfigureAwait(true));

        // Строк минув / ще не настав; Legacy; заборона — стороння людина в тому самому сеансі.
        foreach (var (from, to) in new (DateOnly?, DateOnly?)[] { (null, today.AddDays(-1)), (today.AddDays(1), null) })
        {
            await SetValidityAsync(assignmentId, from, to).ConfigureAwait(true);
            Assert.Contains(
                await FillAsync(deputy, s, "15", slice: owner).ConfigureAwait(true), new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
            Assert.Contains(
                (await deputy.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode,
                new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        }

        await SetValidityAsync(assignmentId, today, today).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, await FillAsync(deputy, s, "16").ConfigureAwait(true));

        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "Legacy").ConfigureAwait(true)).StatusCode);
        Assert.Contains(
            await FillAsync(deputy, s, "17", slice: owner).ConfigureAwait(true), new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var executorRole = await NewDenyRoleAsync(db, s).ConfigureAwait(true);
            db.RoleAssignments.Add(new RoleAssignment(executorRole, person.Id, null));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        Assert.Contains(
            await FillAsync(deputy, s, "18", slice: owner).ConfigureAwait(true), new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.Equal(HttpStatusCode.NotFound, (await deputy.GetAsync(Card(s)).ConfigureAwait(true)).StatusCode);
    }

    /// <summary>
    /// P-1201-LIMITS (AC-0, AC-2, AC-3): <c>DocumentDeputy</c> на аркуш і місяць, виданий справжнім <c>PUT /users/{id}/roles</c>: в
    /// області — перегляд, заповнення, подання, погодження, перевідкриття; інший аркуш чи місяць у тому самому сеансі — нічого.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЇ («build OK»): у <c>NarrowedLayersAsync</c> не ставити <c>ActsAsDeputy</c> / <c>ApprovesAny</c> / прибрати <c>viewsAll</c>;
    /// <c>SeesDocument</c> без області; <c>ListedProjects</c> → <c>ReadableProjects</c>; черга без проєктів області.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task Заступник_на_аркуш_і_місяць_діє_лише_там()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(s.DocumentId, s.SheetDefId));
            var adminRole = await db.RoleAssignments.Where(a => a.UserId == s.Admin.Id).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.RolePermissions.Add(new RolePermission(adminRole, "Security.ManageUsers"));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await SetPeriodAsync(s, PeriodState.Open).ConfigureAwait(true);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);

        var person = s.Executor;
        await JsonAsync(
            await admin.PutAsJsonAsync(
                new Uri($"/api/v1/users/{Num(person.Id)}/roles", UriKind.Relative),
                new
                {
                    roleCodes = new List<string> { "DocumentDeputy" },
                    scopes = new Dictionary<string, object>
                    {
                        ["DocumentDeputy"] = new
                        {
                            projects = new[] { s.ProjectId },
                            sheets = new[] { s.SheetCode },
                            periods = new { from = s.PeriodKey, to = s.PeriodKey },
                        },
                    },
                }).ConfigureAwait(true),
            HttpStatusCode.OK, app).ConfigureAwait(true);

        // AC-3: журнал називає область.
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var details = string.Join('\n', await db.Database
                .SqlQuery<string>($"SELECT DetailsJson AS Value FROM aud.SecurityEvent WHERE TargetUserId = {person.Id} AND DetailsJson LIKE '%DocumentDeputy%'")
                .ToListAsync().ConfigureAwait(true));
            Assert.Contains(s.SheetCode, details, StringComparison.Ordinal);
            Assert.Contains(Num(s.PeriodKey), details, StringComparison.Ordinal);
        }

        using var deputy = await SignedInAsync(app, person).ConfigureAwait(true);
        var cardUri = new Uri($"/api/v1/documents/{Num(s.DocumentId)}?periodKey={Num(s.PeriodKey)}", UriKind.Relative);
        var listUri = new Uri($"/api/v1/documents?projectId={Num(s.ProjectId)}&periodKey={Num(s.PeriodKey)}", UriKind.Relative);
        var card = await JsonAsync(await deputy.GetAsync(cardUri).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.True(card.GetProperty("actsAsDeputy").GetBoolean());
        Assert.True(card.GetProperty("canApproveSheets").GetBoolean());
        Assert.True(card.GetProperty("canReopenSheets").GetBoolean());
        Assert.False(card.GetProperty("canManageEditAccess").GetBoolean());
        Assert.False(card.GetProperty("canDelete").GetBoolean());
        Assert.Equal(1, card.GetProperty("sheetCount").GetInt32());
        Assert.Equal(1, (await JsonAsync(await deputy.GetAsync(listUri).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true))
            .GetProperty("items").GetArrayLength());

        Assert.Equal(HttpStatusCode.OK, await FillAsync(deputy, s, "12").ConfigureAwait(true));
        await SubmitAsync(deputy, s, app).ConfigureAwait(true);
        Assert.Equal(1, await QueueAsync(deputy, s, app).ConfigureAwait(true));
        await ApproveAsync(deputy, s, app).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NoContent, (await ReopenAsync(deputy, s).ConfigureAwait(true)).StatusCode);
        Assert.Equal(DocumentStatus.Draft, await SheetStatusAsync(s).ConfigureAwait(true));

        // Ексклюзивна передача виконавцеві заступника в його області не замикає.
        await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.OtherAuthor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, await FillAsync(deputy, s, "14").ConfigureAwait(true));

        // Інший аркуш; інший місяць; обидва — у тому самому сеансі, наступний же запит (відбиток призначень).
        var elsewhere = s.PeriodKey + 1;
        foreach (var (sheet, period) in new (string?, int?)[] { ("ZZ99", null), (null, elsewhere), ("ZZ99", s.PeriodKey), (s.SheetCode, elsewhere) })
        {
            await SetScopeAsync(person.Id, s, sheet, period).ConfigureAwait(true);
            Assert.Contains(
                await FillAsync(deputy, s, "15", slice: owner).ConfigureAwait(true), new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
            using var submit = await deputy.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{Num(s.DocumentId)}/submit", UriKind.Relative),
                new { sheetDefId = s.SheetDefId, periodKey = s.PeriodKey }).ConfigureAwait(true);
            Assert.Contains(submit.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
            // R3: чужий документ без аркуша області в складі (або поза місяцем області) — не існує: 404, і в переліку його немає.
            // Місяць поза періодами проєкту — шару немає зовсім, тож і права перегляду ніде: 403 на вході (без відомостей про документ).
            using var outside = await deputy.GetAsync(cardUri).ConfigureAwait(true);
            Assert.Contains(outside.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden });
            if (period is null)
            {
                Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
            }

            using var listed = await deputy.GetAsync(listUri).ConfigureAwait(true);
            Assert.Equal(outside.StatusCode == HttpStatusCode.NotFound ? HttpStatusCode.OK : HttpStatusCode.Forbidden, listed.StatusCode);
            if (listed.IsSuccessStatusCode)
            {
                Assert.Equal(0, (await JsonAsync(listed, HttpStatusCode.OK, app).ConfigureAwait(true)).GetProperty("items").GetArrayLength());
            }
        }

        // Подане власником поза областю: черги, погодження й перевідкриття немає; в області — знову є.
        await SubmitAsync(owner, s, app).ConfigureAwait(true);
        await SetScopeAsync(person.Id, s, "ZZ99", null).ConfigureAwait(true);
        Assert.Equal(0, await QueueAsync(deputy, s, app).ConfigureAwait(true));
        Assert.NotEqual(HttpStatusCode.NoContent, (await ReopenAsync(deputy, s).ConfigureAwait(true)).StatusCode);
        Assert.Equal(DocumentStatus.Submitted, await SheetStatusAsync(s).ConfigureAwait(true));
        await SetScopeAsync(person.Id, s, s.SheetCode, s.PeriodKey).ConfigureAwait(true);
        Assert.Equal(1, await QueueAsync(deputy, s, app).ConfigureAwait(true));

        // Після строку — нічого.
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            (await db.RoleAssignments.SingleAsync(a => a.UserId == person.Id && a.ScopeJson != null).ConfigureAwait(true))
                .SetValidity(null, SiteToday().AddDays(-2));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var expired = await deputy.GetAsync(cardUri).ConfigureAwait(true);
        Assert.Contains(expired.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden });
    }

    /// <summary>
    /// P-1201-LIMITS (R3): заступник на аркуш і місяць, який сам ВЛАСНИК документів проєкту. Чужий документ без аркуша області
    /// в складі — 404 (картка, шапка) і поза переліком, зведенням і пошуком; чужий з аркушем області — є; власні — усі, і без
    /// аркуша області (власний доступ роль не звужує, AC-2). Перелік, зведення й пошук — одна множина.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЇ («build OK»): <c>SeesDocument</c> знову з <c>HasDocumentRoleScopeIn</c>; <c>DocumentRoleScopeQuery.Apply</c> без
    /// умови складу; <c>RoleScopeOf</c> → <c>null</c>; власний документ не за <c>OwnedProjects</c>; рядок SQL зведення без межі.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task Заступник_власник_бачить_чужі_лише_з_аркушем_області_а_власні_всі()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var person = s.Executor;
        var token = $"RS{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        long foreignOutside, ownOutside;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            // A — чужий документ з аркушем області в складі.
            db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(s.DocumentId, s.SheetDefId));
            var templateId = await db.Documents.Where(d => d.Id == s.DocumentId).Select(d => d.TemplateId).SingleAsync().ConfigureAwait(true);

            // B — чужий, D — власний: аркуш області є, але НЕ в складі (виключений).
            var foreign = new Ecr.Domain.Entities.Documents.Document(s.ProjectId, $"{token}_B", s.OtherAuthor.Id, DateTime.UtcNow, templateId);
            var own = new Ecr.Domain.Entities.Documents.Document(s.ProjectId, $"{token}_D", person.Id, DateTime.UtcNow, templateId);
            db.Documents.AddRange(foreign, own);
            await db.SaveChangesAsync().ConfigureAwait(true);
            db.DocumentSheets.AddRange(
                new Ecr.Domain.Entities.Documents.DocumentSheet(foreign.Id, s.SheetDefId),
                new Ecr.Domain.Entities.Documents.DocumentSheet(own.Id, s.SheetDefId));
            await db.SaveChangesAsync().ConfigureAwait(true);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.DocumentSheet SET IsIncluded = 0 WHERE DocumentId IN ({foreign.Id}, {own.Id})").ConfigureAwait(true);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Document SET BusinessKey = {token + "_A"} WHERE Id = {s.DocumentId}").ConfigureAwait(true);
            (foreignOutside, ownOutside) = (foreign.Id, own.Id);

            // Власний доступ: роль без області з грантом на проєкт (власні документи); заступник — на аркуш і місяць.
            var ownRole = new Role(
                EcrCode.Create($"OM_{Guid.NewGuid():N}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Own" }));
            db.Roles.Add(ownRole);
            await db.SaveChangesAsync().ConfigureAwait(true);
            db.RolePermissions.AddRange(new RolePermission(ownRole.Id, "Document.View"), new RolePermission(ownRole.Id, "Document.Create"));
            db.ResourceGrants.Add(new ResourceGrant(ownRole.Id, ResourceKind.Project, s.ProjectId, GrantLevel.Submit));
            db.RoleAssignments.Add(new RoleAssignment(ownRole.Id, person.Id, null));
            var deputyRole = await db.Roles.Where(r => r.Code == EcrCode.Create("DocumentDeputy")).Select(r => r.Id).SingleAsync().ConfigureAwait(true);
            var deputy = new RoleAssignment(deputyRole, person.Id, null);
            deputy.SetScope(RoleAssignmentScope.Create([s.ProjectId], [s.SheetCode], new PeriodKey(s.PeriodKey), new PeriodKey(s.PeriodKey)));
            db.RoleAssignments.Add(deputy);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using (var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        }

        using var client = await SignedInAsync(app, person).ConfigureAwait(true);
        string Period(long id) => $"/api/v1/documents/{Num(id)}?periodKey={Num(s.PeriodKey)}";

        // Картка й шапка: чужий без аркуша області — 404; чужий з аркушем і власний — є.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri(Period(foreignOutside), UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync(new Uri($"/api/v1/documents/{Num(foreignOutside)}/header", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        await JsonAsync(await client.GetAsync(new Uri(Period(s.DocumentId), UriKind.Relative)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/documents/{Num(s.DocumentId)}/header", UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.OK, app).ConfigureAwait(true);

        // Той самий чужий документ у місяці поза областю — 404 (власний доступ не діє, роль — лише в своєму місяці).
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync(new Uri($"/api/v1/documents/{Num(s.DocumentId)}?periodKey={Num(s.PeriodKey % 100 == 12 ? s.PeriodKey - 1 : s.PeriodKey + 1)}", UriKind.Relative))
                .ConfigureAwait(true)).StatusCode);
        await JsonAsync(await client.GetAsync(new Uri(Period(ownOutside), UriKind.Relative)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);

        // Перелік, зведення, пошук — та сама множина {A, D}.
        long[] expected = [s.DocumentId, ownOutside];
        var list = await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/documents?projectId={Num(s.ProjectId)}&periodKey={Num(s.PeriodKey)}", UriKind.Relative))
                .ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal(expected.Order(), list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).Order());

        var summary = await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/documents/summary?projectId={Num(s.ProjectId)}&periodKey={Num(s.PeriodKey)}", UriKind.Relative))
                .ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal(expected.Length, SummaryStates.Sum(k => summary.GetProperty(k).GetInt32()));

        var hits = await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/search?q={token}&limit=20", UriKind.Relative)).ConfigureAwait(true), HttpStatusCode.OK, app)
            .ConfigureAwait(true);
        Assert.Equal(
            expected.Order(),
            hits.EnumerateArray().Where(h => h.GetProperty("kind").GetString() == "document").Select(h => h.GetProperty("id").GetInt64()).Order());
    }

    private static readonly string[] SummaryStates = ["draft", "partlySubmitted", "submitted", "approved", "rejected", "noApproval"];

    private async Task SetScopeAsync(int userId, Scenario s, string? sheet, int? period)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var assignment = await db.RoleAssignments.SingleAsync(a => a.UserId == userId && a.ScopeJson != null).ConfigureAwait(false);
        PeriodKey? key = period is { } p ? new PeriodKey(p) : null;
        assignment.SetScope(RoleAssignmentScope.Create([s.ProjectId], sheet is null ? null : [sheet], key, key));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<int> QueueAsync(HttpClient client, Scenario s, EcrApiFactory app)
        => (await JsonAsync(
                await client.GetAsync(new Uri("/api/v1/me/approval-queue", UriKind.Relative)).ConfigureAwait(false), HttpStatusCode.OK, app)
            .ConfigureAwait(false))
            .GetProperty("items").EnumerateArray().Count(i => i.GetProperty("documentId").GetInt64() == s.DocumentId);

    private static async Task<int> NewDenyRoleAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, Scenario s)
    {
        var role = new Role(
            EcrCode.Create($"OM_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Owner mode deny" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.ProjectId, GrantLevel.None, isDeny: true));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return role.Id;
    }

    /// <summary>Правка першої комірки першого рядка; версію рядка читає <paramref name="slice"/> (умовчання — сам викликач).</summary>
    private async Task<HttpStatusCode> FillAsync(HttpClient client, Scenario s, string value, HttpClient? slice = null)
    {
        long instance;
        string column;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            instance = await db.TableInstances.Where(t => t.DocumentId == s.DocumentId).Select(t => t.Id).FirstAsync().ConfigureAwait(false);
            column = (await db.ColumnDefs
                .Where(c => db.TableDefs.Any(t => t.Id == c.TableDefId && t.SheetDefId == s.SheetDefId))
                .OrderBy(c => c.Ordinal).Select(c => c.Code).FirstAsync().ConfigureAwait(false)).ToString();
        }

        var baseVersion = "AAAAAAAAAAA=";
        var rowKey = "R1";
        using (var table = await (slice ?? client).GetAsync(
                   new Uri($"/api/v1/documents/{Num(s.DocumentId)}/tables/{Num(instance)}", UriKind.Relative)).ConfigureAwait(false))
        {
            if (table.IsSuccessStatusCode)
            {
                var row = JsonDocument.Parse(await table.Content.ReadAsStringAsync().ConfigureAwait(false))
                    .RootElement.GetProperty("rows").EnumerateArray().First();
                (rowKey, baseVersion) = (row.GetProperty("rowKey").GetString()!, row.GetProperty("rowVersion").GetString()!);
            }
        }

        using var response = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(s.DocumentId)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = instance,
                periodKey = s.PeriodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new { rowKey, baseVersion, cells = new object[] { new { columnCode = column, value = (object)value } } },
                },
            }).ConfigureAwait(false);
        return response.StatusCode;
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

    /// <remarks>
    /// ✎ Подання/затвердження — лише коли власний перерахунок документа після попередньої правки завершився
    /// (<see cref="DocumentRecalculationWait"/>): інакше гонитва з воротами <c>ownRecalculationPending</c> (422, CI 09.12).
    /// </remarks>
    private static async Task StepAsync(HttpClient client, Scenario s, EcrApiFactory app, string step, object body)
    {
        await DocumentRecalculationWait.UntilSettledAsync(app, s.DocumentId, s.PeriodKey).ConfigureAwait(false);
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

    /// <summary>P-1201-LIMITS: доба строку ролі — місцева доба проєкту сценарію (Asia/Atyrau), а не UTC.</summary>
    private static DateOnly SiteToday()
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Atyrau")));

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
                "Document.ApproveAny").ConfigureAwait(false))
        {
            Built = document,
        };
    }

    private sealed record Person(int Id, string UserName);

    private sealed record Scenario(
        int ProjectId, long DocumentId, int SheetDefId, string SheetCode, int PeriodKey, int TemplateVersionId, int PolicyId,
        Person Owner, Person OtherAuthor, Person Executor, Person Supervisor, Person Manager, Person Admin)
    {
        /// <summary>AC-0: ланцюг будівника (друга таблиця й другий місяць).</summary>
        public TestDocument? Built { get; init; }
    }
}
