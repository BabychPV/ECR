// tests/Ecr.Api.Tests/StreamRulesAndPeriodReopenApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window (етап 4): суворі правила потоків на проєкті (перегляд порушень, перемикання з причиною) і повернення
/// погодженого місяця потоку в роботу (§7.6) — наскрізно: справжній SQL, вхід, HTTP.
/// </summary>
/// <remarks>
/// Мутації (локально): у <c>ChangeStreamEnforcementHandler</c> не перевіряти порушення — червоний
/// <c>Увімкнення_відмовляє_поки_є_порушення_а_без_них_проходить</c>; у <c>ReopenCalcSubjectPeriodHandler</c> не перевіряти
/// вікно власника — червоний <c>Місяць_проєкту_поза_вікном_чи_в_архіві_не_повертається</c>; у сховищі не писати
/// <c>Reopen</c> — червоний <c>Погоджений_місяць_у_вікні_повертається_в_роботу_з_журналом</c>.
/// </remarks>
[Collection("SqlServer")]
public sealed class StreamRulesAndPeriodReopenApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Stream-Rules-2026!";

    private const string ReopenPermission = "Calculation.ReopenSubjectPeriod";

    private static readonly string[] Manager = ["Project.Manage", "Document.View"];

    // ───────────────────────────── B. правила потоків на проєкті ─────────────────────────────

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Увімкнення_відмовляє_поки_є_порушення_а_без_них_проходить()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        var other = await OtherProjectAsync(s, GrantLevel.Read);
        var stream = await StreamAsync(s.Tag, "S", methodology: true, s.ProjectId, other);

        // Збережені рядки: січень 2026 накривають ОБИДВА проєкти (власника немає), грудень 2099 — жоден.
        await ExecuteAsync(
            $"""
            INSERT calc.CalcSubjectSourceRow (CalcSubjectId, RowKey, EventId, SourceTime, PeriodKey, ValuesJson, ValuesHash, SyncedAt)
            VALUES ({stream.Id}, N'r1', N'r1', '2026-01-10', 202601, N'[]', 'h', SYSUTCDATETIME()),
                   ({stream.Id}, N'r2', N'r2', '2026-01-11', 202601, N'[]', 'h', SYSUTCDATETIME()),
                   ({stream.Id}, N'r3', N'r3', '2099-12-10', 209912, N'[]', 'h', SYSUTCDATETIME())
            """);

        // Довідковий потік на тих самих двох проєктах — не порушення (рішення 12-A).
        await StreamAsync(s.Tag, "R", methodology: false, s.ProjectId, other);

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var preview = await JsonAsync(app, await client.PostAsync(Url($"{s.ProjectId}/stream-enforcement/preview"), null));
        Assert.Equal("Legacy", preview.GetProperty("level").GetString());
        Assert.False(preview.GetProperty("canEnable").GetBoolean());
        Assert.Equal(1, preview.GetProperty("totalViolations").GetInt32());
        var violation = Assert.Single(preview.GetProperty("violations").EnumerateArray());
        Assert.Equal(stream.Code, violation.GetProperty("streamCode").GetString());
        Assert.Equal("DatesOverlap", violation.GetProperty("kind").GetString());
        Assert.Equal(other, violation.GetProperty("otherProjectId").GetInt32());
        Assert.Equal(2, preview.GetProperty("monthsWithoutOwner").GetInt32());
        Assert.Equal(3, preview.GetProperty("rowsWithoutOwner").GetInt32());

        await AssertErrorAsync(
            await client.PutAsJsonAsync(Url($"{s.ProjectId}/stream-enforcement"), new { level = "Enforced", reason = "Лист №7" }),
            HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.streamEnforcementViolations");
        Assert.Equal(0L, await ScalarAsync($"SELECT StreamEnforcement FROM doc.Project WHERE Id = {s.ProjectId}"));
        Assert.Equal(0L, await ScalarAsync(AuditCount(s.ProjectId)));

        // Парний «дозволено»: порушення прибрано — перегляд чистий, увімкнення проходить і пише журнал.
        await ExecuteAsync($"DELETE FROM calc.CalcSubjectProject WHERE CalcSubjectId = {stream.Id} AND ProjectId = {other}");
        var clean = await JsonAsync(app, await client.PostAsync(Url($"{s.ProjectId}/stream-enforcement/preview"), null));
        Assert.True(clean.GetProperty("canEnable").GetBoolean());
        Assert.Empty(clean.GetProperty("violations").EnumerateArray());

        // Місяць без власника лишився (грудень 2099) — це довідка: увімкненню не заважає.
        Assert.Equal(1, clean.GetProperty("monthsWithoutOwner").GetInt32());
        Assert.Equal(1, clean.GetProperty("rowsWithoutOwner").GetInt32());

        var enabled = await JsonAsync(app, await client.PutAsJsonAsync(
            Url($"{s.ProjectId}/stream-enforcement"), new { level = "Enforced", reason = "  Лист №7  " }));
        Assert.Equal("Enforced", enabled.GetProperty("level").GetString());
        Assert.Equal(1L, await ScalarAsync($"SELECT StreamEnforcement FROM doc.Project WHERE Id = {s.ProjectId}"));
        Assert.Equal(1L, await ScalarAsync(AuditCount(s.ProjectId) + " AND ChangeReason = N'Лист №7'"));

        // Перелік проєктів показує рівень — звідти його бере екран.
        var list = await JsonAsync(app, await client.GetAsync(new Uri("/api/v1/projects?limit=200", UriKind.Relative)));
        var mine = list.GetProperty("items").EnumerateArray().Single(p => p.GetProperty("id").GetInt32() == s.ProjectId);
        Assert.Equal("Enforced", mine.GetProperty("streamEnforcement").GetString());

        // Вимкнення дозволене й тоді, коли порушення знову є.
        await ExecuteAsync(
            $"INSERT calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays) VALUES ({stream.Id}, {other}, 0, 0)");
        var disabled = await JsonAsync(app, await client.PutAsJsonAsync(
            Url($"{s.ProjectId}/stream-enforcement"), new { level = "Legacy", reason = "Відкат" }));
        Assert.Equal("Legacy", disabled.GetProperty("level").GetString());
        Assert.Equal(0L, await ScalarAsync($"SELECT StreamEnforcement FROM doc.Project WHERE Id = {s.ProjectId}"));
        Assert.Equal(2L, await ScalarAsync(AuditCount(s.ProjectId)));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Причина_й_рівень_обов_язкові_а_той_самий_рівень_журналу_не_пише()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        await AssertErrorAsync(
            await client.PutAsJsonAsync(Url($"{s.ProjectId}/stream-enforcement"), new { level = "Enforced", reason = " " }),
            HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.streamEnforcementReasonRequired");
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Url($"{s.ProjectId}/stream-enforcement"), new { reason = "x" }),
            HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.streamEnforcementLevelInvalid");
        Assert.Equal(0L, await ScalarAsync($"SELECT StreamEnforcement FROM doc.Project WHERE Id = {s.ProjectId}"));

        var same = await JsonAsync(app, await client.PutAsJsonAsync(
            Url($"{s.ProjectId}/stream-enforcement"), new { level = "Legacy", reason = "Нічого не змінює" }));
        Assert.Equal("Legacy", same.GetProperty("level").GetString());
        Assert.Equal(0L, await ScalarAsync(AuditCount(s.ProjectId)));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Без_гранта_Manage_правила_потоків_не_видно_й_не_змінити_а_архівний_проєкт_відмовляє()
    {
        var reader = await ArrangeAsync(Manager, GrantLevel.Write);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, reader.UserName);
        foreach (var response in new[]
                 {
                     await client.PostAsync(Url($"{reader.ProjectId}/stream-enforcement/preview"), null),
                     await client.PutAsJsonAsync(Url($"{reader.ProjectId}/stream-enforcement"), new { level = "Enforced", reason = "x" }),
                 })
        {
            await AssertErrorAsync(response, HttpStatusCode.Forbidden, "ECR-AUTH-0403", "err.ECR-AUTH-0403.noProjectManageGrant");
        }

        Assert.Equal(0L, await ScalarAsync($"SELECT StreamEnforcement FROM doc.Project WHERE Id = {reader.ProjectId}"));

        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        await ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {s.ProjectId}");
        var manager = await SignInAsync(app, s.UserName);
        await AssertErrorAsync(
            await manager.PutAsJsonAsync(Url($"{s.ProjectId}/stream-enforcement"), new { level = "Enforced", reason = "x" }),
            HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.projectArchivedStreamEnforcement");
        Assert.Equal(0L, await ScalarAsync($"SELECT StreamEnforcement FROM doc.Project WHERE Id = {s.ProjectId}"));
        Assert.Equal(0L, await ScalarAsync(AuditCount(s.ProjectId)));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Невидимий_інший_проєкт_у_переліку_порушень_без_коду_й_дат()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        var hidden = await OtherProjectAsync(s, level: null);
        var stream = await StreamAsync(s.Tag, "H", methodology: true, s.ProjectId, hidden);

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var preview = await JsonAsync(app, await client.PostAsync(Url($"{s.ProjectId}/stream-enforcement/preview"), null));
        var violation = Assert.Single(preview.GetProperty("violations").EnumerateArray());
        Assert.Equal(stream.Code, violation.GetProperty("streamCode").GetString());
        Assert.Equal(JsonValueKind.Null, violation.GetProperty("otherProjectId").ValueKind);
        Assert.Equal(JsonValueKind.Null, violation.GetProperty("otherProjectCode").ValueKind);
        Assert.Equal(JsonValueKind.Null, violation.GetProperty("otherPeriodStart").ValueKind);
    }

    // ───────────────────────────── A. повернення погодженого місяця ─────────────────────────────

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Погоджений_місяць_у_вікні_повертається_в_роботу_з_журналом()
    {
        var s = await ArrangeAsync([ReopenPermission, "Calculation.View"], GrantLevel.Read);
        var key = await MoveProjectAsync(s.ProjectId, monthsBack: 0);
        var stream = await StreamAsync(s.Tag, "A", methodology: true, s.ProjectId);
        await ApprovedPeriodAsync(stream.Id, key);

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        // Право видно в переліку — звідти його бере екран.
        var list = await JsonAsync(app, await client.GetAsync(new Uri("/api/v1/calc-subjects", UriKind.Relative)));
        Assert.True(list.GetProperty("canReopen").GetBoolean());

        await AssertErrorAsync(
            await client.PostAsJsonAsync(Reopen(stream.Id, key), new { reason = "  " }),
            HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.calcSubjectReopenReasonRequired");
        Assert.Equal(1L, await ScalarAsync(PeriodStatus(stream.Id, key)));

        var reopened = await JsonAsync(app, await client.PostAsJsonAsync(Reopen(stream.Id, key), new { reason = " Виправлення даних PI " }));
        Assert.Equal("Open", reopened.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, reopened.GetProperty("approvedAt").ValueKind);

        Assert.Equal(1L, await ScalarAsync(
            $"""
            SELECT COUNT(*) FROM calc.CalcSubjectPeriod
             WHERE CalcSubjectId = {stream.Id} AND PeriodKey = {key} AND Status = 0 AND ApprovedAt IS NULL AND ApprovedByUserId IS NULL
               AND ReopenedByUserId = {s.UserId} AND ReopenedAt IS NOT NULL AND ReopenReason = N'Виправлення даних PI'
            """));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'CalcSubjectPeriod' AND EntityId = {stream.Id} AND Operation = N'Reopen' AND ChangeReason = N'Виправлення даних PI' AND ChangedByUserId = {s.UserId}"));

        // Удруге повертати нічого: місяць уже відкритий.
        await AssertErrorAsync(
            await client.PostAsJsonAsync(Reopen(stream.Id, key), new { reason = "ще раз" }),
            HttpStatusCode.Conflict, "ECR-CALC-0409", "err.ECR-CALC-0409.calcSubjectPeriodNotApproved");
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'CalcSubjectPeriod' AND EntityId = {stream.Id}"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Без_права_місяць_не_повертається()
    {
        var s = await ArrangeAsync(["Calculation.View", "Document.ApproveAny", "Calculation.Recalculate"], GrantLevel.Manage);
        var key = await MoveProjectAsync(s.ProjectId, monthsBack: 0);
        var stream = await StreamAsync(s.Tag, "N", methodology: true, s.ProjectId);
        await ApprovedPeriodAsync(stream.Id, key);

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var list = await JsonAsync(app, await client.GetAsync(new Uri("/api/v1/calc-subjects", UriKind.Relative)));
        Assert.False(list.GetProperty("canReopen").GetBoolean());

        var denied = await client.PostAsJsonAsync(Reopen(stream.Id, key), new { reason = "x" });
        var body = await denied.Content.ReadAsStringAsync();
        Assert.True(denied.StatusCode == HttpStatusCode.Forbidden, body);
        Assert.Contains(ReopenPermission, body, StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync(PeriodStatus(stream.Id, key)));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Місяць_проєкту_поза_вікном_чи_в_архіві_не_повертається()
    {
        var s = await ArrangeAsync([ReopenPermission, "Calculation.View"], GrantLevel.Read);

        // Проєкт — один місяць три роки тому: вікно (кінець + зміщення) давно закрите.
        var key = await MoveProjectAsync(s.ProjectId, monthsBack: 36);
        var stream = await StreamAsync(s.Tag, "W", methodology: true, s.ProjectId);
        await ApprovedPeriodAsync(stream.Id, key);

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        await AssertErrorAsync(
            await client.PostAsJsonAsync(Reopen(stream.Id, key), new { reason = "x" }),
            HttpStatusCode.Conflict, "ECR-CALC-0409", "err.ECR-CALC-0409.calcSubjectReopenOutsideWindow");
        Assert.Equal(1L, await ScalarAsync(PeriodStatus(stream.Id, key)));

        // Той самий проєкт у вікні, але архівний.
        var current = await MoveProjectAsync(s.ProjectId, monthsBack: 0);
        await ApprovedPeriodAsync(stream.Id, current);
        await ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {s.ProjectId}");
        await AssertErrorAsync(
            await client.PostAsJsonAsync(Reopen(stream.Id, current), new { reason = "x" }),
            HttpStatusCode.Conflict, "ECR-CALC-0409", "err.ECR-CALC-0409.calcSubjectReopenOwnerArchived");
        Assert.Equal(1L, await ScalarAsync(PeriodStatus(stream.Id, current)));
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'CalcSubjectPeriod' AND EntityId = {stream.Id}"));

        // Парний «дозволено»: проєкт знову активний і у вікні — той самий місяць повертається.
        await ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Active} WHERE Id = {s.ProjectId}");
        var reopened = await JsonAsync(app, await client.PostAsJsonAsync(Reopen(stream.Id, current), new { reason = "Дозволено" }));
        Assert.Equal("Open", reopened.GetProperty("status").GetString());
        Assert.Equal(0L, await ScalarAsync(PeriodStatus(stream.Id, current)));
    }

    /// <summary>
    /// fx-stream-clone-viewcolumns-422 (AC-2): a month read by no project — a stream without project links, or a month outside
    /// the dates of its only project — has no project window to protect, so it is returned to work.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stream-clone-viewcolumns-422")]
    public async Task Reopen_of_a_month_read_by_no_project_succeeds()
    {
        var s = await ArrangeAsync([ReopenPermission, "Calculation.View"], GrantLevel.Read);
        var key = await MoveProjectAsync(s.ProjectId, monthsBack: 0);
        var unbound = await StreamAsync(s.Tag, "Z", methodology: true);
        await ApprovedPeriodAsync(unbound.Id, key);

        // One project, month outside its dates.
        var bound = await StreamAsync(s.Tag, "O", methodology: true, s.ProjectId);
        var orphan = key == 209912 ? 209911 : 209912;
        await ApprovedPeriodAsync(bound.Id, orphan);

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        foreach (var (subjectId, periodKey) in new[] { (unbound.Id, key), (bound.Id, orphan) })
        {
            var reopened = await JsonAsync(app, await client.PostAsJsonAsync(Reopen(subjectId, periodKey), new { reason = "No project" }));
            Assert.Equal("Open", reopened.GetProperty("status").GetString());
            Assert.Equal(0L, await ScalarAsync(PeriodStatus(subjectId, periodKey)));
            Assert.Equal(1L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'CalcSubjectPeriod' AND EntityId = {subjectId} AND Operation = N'Reopen' AND ChangeReason = N'No project'"));
        }
    }

    /// <summary>
    /// fx-stream-clone-viewcolumns-422 (AC-2): a month read by two projects (no single owner) is returned to work when every
    /// project reading it is active and in its window; otherwise the refusal names the project that blocks it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stream-clone-viewcolumns-422")]
    public async Task Reopen_of_a_month_read_by_two_projects_checks_every_reader()
    {
        var s = await ArrangeAsync([ReopenPermission, "Calculation.View"], GrantLevel.Read);
        var other = await OtherProjectAsync(s, GrantLevel.Read);
        var key = await MoveProjectAsync(s.ProjectId, monthsBack: 0);
        Assert.Equal(key, await MoveProjectAsync(other, monthsBack: 0));
        var stream = await StreamAsync(s.Tag, "D", methodology: true, s.ProjectId, other);
        await ApprovedPeriodAsync(stream.Id, key);
        var otherCode = await ProjectCodeAsync(other);

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        await ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {other}");
        var refused = await client.PostAsJsonAsync(Reopen(stream.Id, key), new { reason = "x" });
        var refusal = await refused.Content.ReadAsStringAsync();
        Assert.True(refused.StatusCode == HttpStatusCode.Conflict, refusal);
        Assert.Equal("err.ECR-CALC-0409.calcSubjectReopenOwnerArchived", JsonDocument.Parse(refusal).RootElement.GetProperty("messageKey").GetString());
        Assert.Contains(otherCode, refusal, StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync(PeriodStatus(stream.Id, key)));

        await ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Active} WHERE Id = {other}");
        var reopened = await JsonAsync(app, await client.PostAsJsonAsync(Reopen(stream.Id, key), new { reason = "Two readers" }));
        Assert.Equal("Open", reopened.GetProperty("status").GetString());
        Assert.Equal(0L, await ScalarAsync(PeriodStatus(stream.Id, key)));
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private async Task<string> ProjectCodeAsync(int projectId)
    {
        await using var db = Context();
        return await db.Projects.Where(p => p.Id == projectId).Select(p => p.Code).SingleAsync();
    }

    private static Uri Url(string tail) => new($"/api/v1/projects/{tail}", UriKind.Relative);

    private static Uri Reopen(int subjectId, int periodKey)
        => new($"/api/v1/calc-subjects/{subjectId}/periods/{periodKey}/reopen", UriKind.Relative);

    private static string AuditCount(int projectId)
        => $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {projectId} AND Operation = N'ChangeStreamEnforcement'";

    private static string PeriodStatus(int subjectId, int periodKey)
        => $"SELECT Status FROM calc.CalcSubjectPeriod WHERE CalcSubjectId = {subjectId} AND PeriodKey = {periodKey}";

    /// <summary>
    /// Робить проєкт одним календарним місяцем <paramref name="monthsBack"/> місяців тому (0 — поточний, тож сьогодні у вікні)
    /// з власним зміщенням 45 днів; повертає ключ цього місяця.
    /// </summary>
    private async Task<int> MoveProjectAsync(int projectId, int monthsBack)
    {
        var today = DateTime.UtcNow.Date;
        var first = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-monthsBack);
        var last = first.AddMonths(1).AddDays(-1);
        await ExecuteAsync(
            $"""
            UPDATE doc.Project
               SET PeriodStart = '{first:yyyy-MM-dd}', PeriodEnd = '{last:yyyy-MM-dd}', WindowOffsetDays = 45, TimeZoneId = N'UTC'
             WHERE Id = {projectId}
            """);
        return (first.Year * 100) + first.Month;
    }

    private Task ApprovedPeriodAsync(int subjectId, int periodKey)
        => ExecuteAsync(
            $"""
            INSERT calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, SourceRows, ResultRows, ApprovedAt, ApprovedByUserId)
            VALUES ({subjectId}, {periodKey}, {(byte)CalcSubjectPeriodStatus.Approved}, 0, 0, SYSUTCDATETIME(), NULL)
            """);

    /// <summary>Потік (із методологією чи довідковий), прив'язаний до проєктів.</summary>
    private async Task<(int Id, string Code)> StreamAsync(string tag, string prefix, bool methodology, params int[] projects)
    {
        int dataSourceId, entityId;
        int? methodologyId = null;
        await using (var db = Context())
        {
            var source = new DataSource(
                EcrCode.Create($"SR{prefix}_{tag}"), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            Methodology? m = null;
            if (methodology)
            {
                m = new Methodology(EcrCode.Create($"SM{prefix}_{tag}"), Name("stream"));
                db.Methodologies.Add(m);
            }

            await db.SaveChangesAsync();
            var entity = new SourceEntity(source.Id, $"VIEW_{prefix}_{tag}", RegistrySourceKind.External, SourceEntityKind.TemplateView);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            (dataSourceId, entityId, methodologyId) = (source.Id, entity.Id, m?.Id);
        }

        var code = $"ST{prefix}_{tag}";
        var id = (int)await ScalarAsync(
            $"""
            INSERT calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, MethodologyId, Grain, SourceProjectId, SourceEntityId, EventIdColumn)
            VALUES (N'{code}', N'{code}', {dataSourceId}, N'', N'EFID', {methodologyId?.ToString(CultureInfo.InvariantCulture) ?? "NULL"}, 1, NULL, {entityId}, N'EFID');
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """);
        foreach (var projectId in projects)
        {
            await ExecuteAsync(
                $"INSERT calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays) VALUES ({id}, {projectId}, 0, 0)");
        }

        return (id, code);
    }

    /// <summary>Другий проєкт будівника (ті самі дати — перетин); <paramref name="level"/> — грант ролі сценарію, <c>null</c> — жодного.</summary>
    private async Task<int> OtherProjectAsync(Scenario s, GrantLevel? level)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();
        if (level is { } granted)
        {
            await using var db = Context();
            db.ResourceGrants.Add(new ResourceGrant(s.RoleId, ResourceKind.Project, doc.ProjectId, granted));
            await db.SaveChangesAsync();
        }

        return doc.ProjectId;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static async Task<JsonElement> JsonAsync(EcrApiFactory app, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code, string messageKey)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode} (очікувано {status}): {body}");
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal(code, root.GetProperty("errorCode").GetString());
        Assert.Equal(messageKey, root.GetProperty("messageKey").GetString());
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Проєкт будівника; користувач із правами (роль без області) і грантом на проєкт.</summary>
    private async Task<Scenario> ArrangeAsync(IEnumerable<string> permissions, GrantLevel level)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();

        await using var db = Context();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var userName = $"sr_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"SR_{Guid.NewGuid():N}"[..24]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Stream rules" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, level));
        await db.SaveChangesAsync();

        return new Scenario(doc.ProjectId, userName, user.Id, role.Id, tag);
    }

    private async Task<long> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Scenario(int ProjectId, string UserName, int UserId, int RoleId, string Tag);
}
