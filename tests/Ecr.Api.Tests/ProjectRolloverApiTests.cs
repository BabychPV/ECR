// tests/Ecr.Api.Tests/ProjectRolloverApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Rollover;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window (план 12.12, етап 5, §8.2–8.4, §8.6): проєкт наступного року — наскрізно: справжній SQL, вхід, HTTP.
/// </summary>
/// <remarks>
/// Мутації (локально): у <c>ProjectRolloverStore.CopyGrantsAsync</c> не переносити <c>IsDeny</c> — червоний перший тест
/// (заборона стала дозволом); у <c>ExtendRoleScopesAsync</c> нічого не додавати — червоний перший тест (область ролі);
/// у <c>AccessDecisionService.NarrowedLayersAsync</c> брати спільні межі області замість меж проєкту
/// (<c>scope.PeriodsFor(projectId)</c> → <c>PeriodFrom/PeriodTo</c>) — червоний тест доступу після переходу року;
/// у <c>ProjectStore.RemoveFromRoleScopesAsync</c> знімати область замість видалення призначення — червоний тест
/// видалення чернетки; у <c>CopyStreamBindingsAsync</c> прибрати
/// <c>computed.Contains</c> — червоний тест довідкового потоку;
/// у <c>ProjectSuccessorFactory</c> прибрати <c>LockPredecessorAsync</c> — червоний тест гонки; у
/// <c>ProjectStore.DeleteAsync</c> прибрати оновлення <c>doc.ProjectRollover</c> — червоний тест видаленої чернетки.
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectRolloverApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Project-Rollover-2026!";

    private static readonly string[] Manager = ["Project.Manage", "Document.View"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Чернетка_наступного_року_переносить_налаштування_доступи_маршрути_й_потоки_але_не_дані()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var before = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.True(before.GetProperty("eligible").GetBoolean());
        Assert.True(before.GetProperty("canCreate").GetBoolean());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("status").ValueKind);
        Assert.Equal(2027, before.GetProperty("targetYear").GetInt32());
        Assert.Equal(s.NextCode, before.GetProperty("suggestedCode").GetString());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("copied").ValueKind);

        var created = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }));
        Assert.Equal("Created", created.GetProperty("status").GetString());
        Assert.False(created.GetProperty("createdAutomatically").GetBoolean());
        Assert.False(created.GetProperty("canCreate").GetBoolean());
        var successorId = created.GetProperty("successor").GetProperty("projectId").GetInt32();
        Assert.Equal(s.NextCode, created.GetProperty("successor").GetProperty("code").GetString());
        Assert.Equal("Draft", created.GetProperty("successor").GetProperty("status").GetString());

        // ✎ §8.5: що перенесено — лічильники лише у відповіді на дію (екран результату); читання стану їх не має.
        var copied = created.GetProperty("copied");
        Assert.Equal(1, copied.GetProperty("templates").GetInt32());
        Assert.Equal(2, copied.GetProperty("routes").GetInt32());
        Assert.True(copied.GetProperty("grants").GetInt32() > 0);

        // Проєкт: дати +1 рік, чернетка, попередник, «як у системі» лишилось «як у системі», режим доступу, власник, правила.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM doc.Project n JOIN doc.Project o ON o.Id = {s.ProjectId}
             WHERE n.Id = {successorId} AND n.PredecessorProjectId = o.Id AND n.Status = {(byte)ProjectStatus.Draft}
               AND n.PeriodStart = '2027-01-01' AND n.PeriodEnd = '2027-12-31'
               AND n.WindowOffsetDays IS NULL AND n.DocumentAccessMode = o.DocumentAccessMode AND n.OwnerUserId = {s.UserId}
               AND n.StreamEnforcement = o.StreamEnforcement AND n.PeriodPolicyId = o.PeriodPolicyId AND n.TimeZoneId = o.TimeZoneId
               AND n.PeriodKind = o.PeriodKind AND n.TemplateVersionId = o.TemplateVersionId
               AND n.RolloverEnabled = 0 AND n.RolloverLeadDays = 45 AND n.CurrentPeriodId IS NULL
               AND JSON_VALUE(n.NameL10n, '$.en') = N'{s.NextName}'
            """));

        // Шаблони: та сама версія й правило.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM doc.ProjectTemplate n
              JOIN doc.ProjectTemplate o ON o.ProjectId = {s.ProjectId} AND o.TemplateId = n.TemplateId
             WHERE n.ProjectId = {successorId} AND n.CurrentTemplateVersionId = o.CurrentTemplateVersionId
               AND n.RuleKind = o.RuleKind AND n.RuleKind = 3 AND n.WindowOffsetDays = 10
            """));

        // ⛔ Не переноситься: документи, періоди, часова шкала версій, журнал вікна.
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Document WHERE ProjectId = {successorId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Period WHERE ProjectId = {successorId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectTemplateVersion WHERE ProjectId = {successorId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {successorId}"));

        // Маршрути: область проєкту отримала код області наступника, іменований — суфікс року; кроки ті самі.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM wf.ApprovalRoute r
             WHERE r.ProjectId = {successorId} AND r.Code = N'PRJ_{successorId}' AND r.TemplateId IS NULL
               AND (SELECT COUNT(*) FROM wf.ApprovalStep st WHERE st.ApprovalRouteId = r.Id AND st.RoleId = {s.RoleId}) = 2
            """));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM wf.ApprovalRoute r
             WHERE r.ProjectId = {successorId} AND r.Code = N'{s.NamedRouteCode}_2027' AND r.TemplateId = {s.TemplateId}
               AND r.TemplateVersionId = {s.TemplateVersionId}
               AND (SELECT COUNT(*) FROM wf.ApprovalStep st WHERE st.ApprovalRouteId = r.Id AND st.IsOptional = 1) = 1
            """));

        // Доступи: наданий і ЗАБОРОНЕНИЙ — тим самим ролям, з тим самим рівнем.
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM sec.ResourceGrant WHERE ResourceKind = {(int)ResourceKind.Project} AND ResourceId = {successorId} AND RoleId = {s.RoleId} AND Level = {(int)GrantLevel.Manage} AND IsDeny = 0"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM sec.ResourceGrant WHERE ResourceKind = {(int)ResourceKind.Project} AND ResourceId = {successorId} AND RoleId = {s.DeniedRoleId} AND IsDeny = 1"));
        Assert.Equal(2L, await ScalarAsync(
            $"SELECT COUNT(*) FROM sec.ResourceGrant WHERE ResourceKind = {(int)ResourceKind.Project} AND ResourceId = {successorId}"));

        // Область дії ролі (варіант B): наступник додано, аркуші не змінено, спільні межі (попередника) ті самі, а
        // наступник має ВЛАСНІ межі, зсунуті на рік; чужа область не зачеплена.
        await using (var db = Context())
        {
            var scoped = RoleAssignmentScope.TryParse((await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.ScopedAssignmentId)).ScopeJson!);
            Assert.NotNull(scoped);
            Assert.Equal([s.ProjectId, successorId], scoped.ProjectIds);
            Assert.Equal(["S1"], scoped.SheetCodes);
            Assert.Equal(new RoleScopePeriodBounds(new PeriodKey(202601), new PeriodKey(202612)), scoped.PeriodsFor(s.ProjectId));
            Assert.Equal(new RoleScopePeriodBounds(new PeriodKey(202701), new PeriodKey(202712)), scoped.PeriodsFor(successorId));
            Assert.Equal((202601, 202612), (scoped.PeriodFrom!.Value.Value, scoped.PeriodTo!.Value.Value));

            var foreign = RoleAssignmentScope.TryParse((await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.ForeignAssignmentId)).ScopeJson!);
            Assert.Equal([s.OtherProjectId], foreign!.ProjectIds);
        }

        // Потоки: прив'язка зі зміщеннями; проєкт-джерело на 2027 — наступник; торішній запис на місці.
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM calc.CalcSubjectProject WHERE CalcSubjectId = {s.SubjectId} AND ProjectId = {successorId} AND OffsetBeforeDays = 3 AND OffsetAfterDays = 5"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {s.SubjectId} AND [Year] = 2027 AND ProjectId = {successorId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {s.SubjectId} AND [Year] = 2026 AND ProjectId = {s.ProjectId}"));

        // Рядок переходу й журнали.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM doc.ProjectRollover
             WHERE PredecessorProjectId = {s.ProjectId} AND SuccessorProjectId = {successorId} AND Status = {(byte)ProjectRolloverStatus.Created}
               AND TargetYear = 2027 AND CreatedByUserId = {s.UserId} AND ActivatedAt IS NULL AND Message IS NULL
            """));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM aud.StructureChange
             WHERE EntityType = N'Project' AND EntityId = {successorId} AND Operation = N'Rollover' AND ChangedByUserId = {s.UserId}
               AND ChangeReason LIKE N'%audit.reason.projectRolledOver%'
            """));
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM aud.SecurityEvent
             WHERE EventType = N'{ProjectSuccessorFactory.AccessCopiedEventType}' AND ChangedByUserId = {s.UserId}
               AND JSON_VALUE(DetailsJson, '$.projectId') = N'{successorId}' AND JSON_VALUE(DetailsJson, '$.grants') = N'2'
               AND JSON_VALUE(DetailsJson, '$.roleScopes') = N'1'
            """));

        // Наступник бачить попередника; удруге наступник не створюється.
        var next = await JsonAsync(app, await client.GetAsync(Url($"{successorId}/rollover")));
        Assert.Equal(s.ProjectId, next.GetProperty("predecessor").GetProperty("projectId").GetInt32());
        Assert.True(next.GetProperty("canCreate").GetBoolean());

        await AssertErrorAsync(
            await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }),
            HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.rolloverSuccessorExists");
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Зайнятий_код_багаторічний_проєкт_і_брак_гранта_відхиляються_без_слідів()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        // Код наступника зайнятий іншим проєктом.
        await ExecuteAsync($"UPDATE doc.Project SET Code = N'{s.NextCode}' WHERE Id = {s.OtherProjectId}");
        await AssertErrorAsync(
            await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }),
            HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.rolloverCodeTaken");

        // Код не за правилом.
        await AssertErrorAsync(
            await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { code = "2027 next" }),
            HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.rolloverCodeInvalid");

        // Багаторічний проєкт.
        await ExecuteAsync($"UPDATE doc.Project SET PeriodEnd = '2027-06-30' WHERE Id = {s.ProjectId}");
        var view = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.False(view.GetProperty("eligible").GetBoolean());
        Assert.False(view.GetProperty("canCreate").GetBoolean());
        await AssertErrorAsync(
            await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { code = "NEXT_" + s.ProjectCode }),
            HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.rolloverNotSingleYear");
        await ExecuteAsync($"UPDATE doc.Project SET PeriodEnd = '2026-12-31' WHERE Id = {s.ProjectId}");

        // Грант нижчий за Manage.
        var weak = await ArrangeAsync(Manager, GrantLevel.Write);
        var other = await SignInAsync(app, weak.UserName);
        await AssertErrorAsync(
            await other.GetAsync(Url($"{weak.ProjectId}/rollover")),
            HttpStatusCode.Forbidden, "ECR-AUTH-0403", "err.ECR-AUTH-0403.noProjectManageGrant");
        await AssertErrorAsync(
            await other.PostAsJsonAsync(Url($"{weak.ProjectId}/rollover"), new { }),
            HttpStatusCode.Forbidden, "ECR-AUTH-0403", "err.ECR-AUTH-0403.noProjectManageGrant");

        Assert.Equal(0L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId IN ({s.ProjectId}, {weak.ProjectId})"));
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId IN ({s.ProjectId}, {weak.ProjectId})"));

        // З явним кодом — створюється.
        var created = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { code = "NEXT_" + s.ProjectCode }));
        Assert.Equal("NEXT_" + s.ProjectCode, created.GetProperty("successor").GetProperty("code").GetString());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Видалена_чернетка_лишає_слід_і_відновлюється_лише_дією_а_активація_лягає_в_рядок_переходу()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var created = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }));
        var firstId = created.GetProperty("successor").GetProperty("projectId").GetInt32();

        // Видалення чернетки: разом із прив'язками потоків і записом джерела на рік; у рядку переходу — DeletedByUser.
        var deleted = await client.DeleteAsync(Url($"{firstId}"));
        Assert.True(deleted.IsSuccessStatusCode, $"{deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE Id = {firstId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectProject WHERE ProjectId = {firstId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE ProjectId = {firstId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId} AND SuccessorProjectId IS NULL AND Status = {(byte)ProjectRolloverStatus.DeletedByUser}"));

        var view = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.Equal("DeletedByUser", view.GetProperty("status").GetString());
        Assert.True(view.GetProperty("canCreate").GetBoolean());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("successor").ValueKind);

        // Дія «створити» відновлює; тепер від імені системи (як зробить завдання) — це видно у відповіді й журналі.
        ProjectSuccessorResult result;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<ProjectSuccessorFactory>()
                .CreateAsync(s.ProjectId, null, new ProjectRolloverActor(null, "rollover-test"), CancellationToken.None);
        }

        Assert.Equal(ProjectSuccessorOutcome.Created, result.Outcome);
        var secondId = result.SuccessorProjectId!.Value;
        var again = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.Equal("Created", again.GetProperty("status").GetString());
        Assert.True(again.GetProperty("createdAutomatically").GetBoolean());
        Assert.Equal(secondId, again.GetProperty("successor").GetProperty("projectId").GetInt32());
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {secondId} AND Operation = N'Rollover' AND ChangedByUserId = 0 AND CorrelationId = N'rollover-test'"));

        // Активація наступника — момент у рядку переходу попередника.
        var activated = await client.PostAsync(Url($"{secondId}/activate"), null);
        Assert.True(activated.IsSuccessStatusCode, $"{activated.StatusCode}: {await activated.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId} AND SuccessorProjectId = {secondId} AND ActivatedAt IS NOT NULL"));
    }

    /// <summary>
    /// Рішення власника 14.12 (варіант B): (3) область ролі З МЕЖАМИ періодів дає наступникові ВЛАСНІ межі, зсунуті на рік
    /// (межі попередника не змінюються), область БЕЗ меж — наступник просто додається; (4) прив'язка розрахункового потоку, що порушила б «один потік — один об'єкт», пропускається
    /// з лічильником, а ДОВІДКОВИЙ потік (без методології й правил рядка) правилу не підлягає — переноситься.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Наступник_дістає_власні_межі_області_ролі_а_довідковий_потік_переноситься_попри_правило_одного_обєкта()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        int unboundedId, lowerOnlyId, referenceId, crossingId;
        await using (var db = Context())
        {
            // Пара областей: без меж (наступник — теж без меж) і лише з нижньою межею (зсувається вона одна).
            var unbounded = new RoleAssignment(s.DeniedRoleId, null, $"S-1-5-21-{Random.Shared.Next(1000, int.MaxValue)}");
            unbounded.SetScope(RoleAssignmentScope.Create([s.ProjectId]));
            var lowerOnly = new RoleAssignment(s.DeniedRoleId, null, $"S-1-5-21-{Random.Shared.Next(1000, int.MaxValue)}");
            lowerOnly.SetScope(RoleAssignmentScope.Create([s.ProjectId], null, new PeriodKey(202603)));
            db.RoleAssignments.AddRange(unbounded, lowerOnly);

            // Пара потоків, прив'язаних і до попередника (2026), і до ЧУЖОГО проєкту на 2027 рік з увімкненими правилами:
            // наступник (2027) перетнувся б із ним датами.
            var sourceId = await db.CalcSubjects.Where(c => c.Id == s.SubjectId).Select(c => c.DataSourceId).SingleAsync();
            var methodologyId = await db.CalcSubjects.Where(c => c.Id == s.SubjectId).Select(c => c.MethodologyId).SingleAsync();
            const string Query = "SELECT EFID, StartTime FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd";
            var entity = new SourceEntity(sourceId, "ROREFV_" + tag, RegistrySourceKind.External, SourceEntityKind.TemplateView);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            var reference = new CalcSubject(
                "RO_REF_" + tag, "Reference " + tag, sourceId, string.Empty, "K", "T", null, CalcSubjectGrain.Event, null,
                new CalcSubjectStreamSettings(entity.Id, "K", null, null, null, null, null, CalcSubjectUnpackKind.None, null, null, false, null));
            var crossing = new CalcSubject("RO_X_" + tag, "Crossing " + tag, sourceId, Query, "EFID", "StartTime", methodologyId, CalcSubjectGrain.Event);
            db.CalcSubjects.AddRange(reference, crossing);
            await db.SaveChangesAsync();
            db.CalcSubjectProjects.AddRange(
                new CalcSubjectProject(reference.Id, s.ProjectId, 1, 2),
                new CalcSubjectProject(reference.Id, s.OtherProjectId, 0, 0),
                new CalcSubjectProject(crossing.Id, s.ProjectId, 0, 0),
                new CalcSubjectProject(crossing.Id, s.OtherProjectId, 0, 0));
            await db.SaveChangesAsync();
            (unboundedId, lowerOnlyId, referenceId, crossingId) = (unbounded.Id, lowerOnly.Id, reference.Id, crossing.Id);
        }

        await ExecuteAsync(
            $"UPDATE doc.Project SET PeriodStart = '2027-01-01', PeriodEnd = '2027-12-31', StreamEnforcement = 1 WHERE Id = {s.OtherProjectId}");

        using var app = new EcrApiFactory(sql);
        ProjectSuccessorResult result;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<ProjectSuccessorFactory>()
                .CreateAsync(s.ProjectId, null, new ProjectRolloverActor(null, null), CancellationToken.None);
        }

        Assert.Equal(ProjectSuccessorOutcome.Created, result.Outcome);
        var successorId = result.SuccessorProjectId!.Value;
        Assert.Equal(3, result.Copied!.RoleScopes);
        Assert.Equal(2, result.Copied.StreamBindings);
        Assert.Equal(1, result.Copied.StreamBindingsSkipped);

        await using (var db = Context())
        {
            async Task<RoleAssignmentScope> ScopeAsync(int id)
                => RoleAssignmentScope.TryParse((await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == id)).ScopeJson!)!;

            var bounded = await ScopeAsync(s.ScopedAssignmentId);
            Assert.Equal([s.ProjectId, successorId], bounded.ProjectIds);
            Assert.Equal(new RoleScopePeriodBounds(new PeriodKey(202601), new PeriodKey(202612)), bounded.PeriodsFor(s.ProjectId));
            Assert.Equal(new RoleScopePeriodBounds(new PeriodKey(202701), new PeriodKey(202712)), bounded.PeriodsFor(successorId));

            var unbounded = await ScopeAsync(unboundedId);
            Assert.Equal([s.ProjectId, successorId], unbounded.ProjectIds);
            Assert.False(unbounded.HasPeriods);
            Assert.Empty(unbounded.ProjectPeriods);

            var lowerOnly = await ScopeAsync(lowerOnlyId);
            Assert.Equal([s.ProjectId, successorId], lowerOnly.ProjectIds);
            Assert.Equal(new RoleScopePeriodBounds(new PeriodKey(202603), null), lowerOnly.PeriodsFor(s.ProjectId));
            Assert.Equal(new RoleScopePeriodBounds(new PeriodKey(202703), null), lowerOnly.PeriodsFor(successorId));
        }

        // Довідковий потік перенесено зі зміщеннями; розрахунковий, що перетнувся б датами з чужим проєктом, — ні, з лічильником.
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM calc.CalcSubjectProject WHERE CalcSubjectId = {referenceId} AND ProjectId = {successorId} AND OffsetBeforeDays = 1 AND OffsetAfterDays = 2"));
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT COUNT(*) FROM calc.CalcSubjectProject WHERE CalcSubjectId = {crossingId} AND ProjectId = {successorId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM calc.CalcSubjectProject WHERE CalcSubjectId = {s.SubjectId} AND ProjectId = {successorId}"));
        // ✎ 15.12: пояснення — ключем каталогу з параметром; відповідь несе ключ, параметри і запасний англійський текст.
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectRollover WHERE PredecessorProjectId = {s.ProjectId} AND Message LIKE N'%projects.rollover.message.streamBindingsSkipped%'"));
        var client = await SignInAsync(app, s.UserName);
        var view = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.Equal("projects.rollover.message.streamBindingsSkipped", view.GetProperty("messageKey").GetString());
        Assert.Equal("1", view.GetProperty("messageParams").GetProperty("streams").GetString());
        Assert.Equal("Stream bindings not copied (one stream - one object rule): 1", view.GetProperty("message").GetString());

        // Історичний рядок (готовий текст до 15.12) читається як є, без ключа.
        await ExecuteAsync(
            $"UPDATE doc.ProjectRollover SET Message = N'Old free text' WHERE PredecessorProjectId = {s.ProjectId}");
        var old = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
        Assert.Equal("Old free text", old.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, old.GetProperty("messageKey").ValueKind);
    }

    /// <summary>
    /// §8.6 «гонка двох екземплярів»: дві одночасні спроби для одного попередника — рівно один наступник, друга спроба
    /// каже «уже є» (замок на рядок попередника, а не відмова унікального індексу).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Дві_одночасні_спроби_створюють_рівно_одного_наступника()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        _ = app.Services;

        async Task<ProjectSuccessorResult> AttemptAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ProjectSuccessorFactory>()
                .CreateAsync(s.ProjectId, null, new ProjectRolloverActor(null, null), CancellationToken.None);
        }

        var results = await Task.WhenAll(Task.Run(AttemptAsync), Task.Run(AttemptAsync));

        Assert.Single(results, r => r.Outcome == ProjectSuccessorOutcome.Created);
        Assert.Single(results, r => r.Outcome == ProjectSuccessorOutcome.SuccessorExists);
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE PredecessorProjectId = {s.ProjectId}"));
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectProject WHERE CalcSubjectId = {s.SubjectId} AND ProjectId <> {s.ProjectId}"));
    }

    /// <summary>
    /// Етап 5b: системні типові переходу року й налаштування на проєкті (читання колонок, «як у системі»), попередження
    /// перед активацією чернетки (не відмова) і постановка синхронізації прив'язаного потоку після активації.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Налаштування_переходу_системні_й_на_проєкті_попередження_перед_активацією_і_синхронізація_потоків_після()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        using var baseApp = new EcrApiFactory(sql);
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton(jobs)));
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = s.UserName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {baseApp.ErrorsText}");
        var settingsUrl = new Uri("/api/v1/settings/project-rollover", UriKind.Relative);
        const string Reset = "DELETE FROM sys_ecr.SystemSetting WHERE [Key] LIKE N'Projects.Rollover.%'";
        await ExecuteAsync(Reset);
        try
        {
            // Рядків налаштувань немає — типові: УВІМКНЕНО (рішення людини 13.12), 60 і 14 днів.
            var defaults = await JsonAsync(baseApp, await client.GetAsync(settingsUrl));
            Assert.True(defaults.GetProperty("enabled").GetBoolean());
            Assert.Equal((60, 14, 1, 366), (
                defaults.GetProperty("leadDays").GetInt32(), defaults.GetProperty("reminderDays").GetInt32(),
                defaults.GetProperty("minDays").GetInt32(), defaults.GetProperty("maxDays").GetInt32()));

            // Проєкт сценарію має власні значення (вимкнено, 45): чинні — вони.
            var own = await JsonAsync(baseApp, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
            Assert.False(own.GetProperty("effectiveRolloverEnabled").GetBoolean());
            Assert.Equal(45, own.GetProperty("effectiveRolloverLeadDays").GetInt32());
            Assert.Empty(own.GetProperty("activationWarnings").EnumerateArray());

            // «Як у системі» — чинні системні; зміна системних одразу видна на проєкті.
            var inherited = await JsonAsync(baseApp, await client.PutAsJsonAsync(
                Url($"{s.ProjectId}/rollover/settings"), new { enabled = (bool?)null, leadDays = (int?)null }));
            Assert.Equal(JsonValueKind.Null, inherited.GetProperty("rolloverEnabled").ValueKind);
            Assert.True(inherited.GetProperty("effectiveRolloverEnabled").GetBoolean());
            Assert.Equal(60, inherited.GetProperty("effectiveRolloverLeadDays").GetInt32());

            var saved = await JsonAsync(baseApp, await client.PutAsJsonAsync(settingsUrl, new { enabled = false, leadDays = 30, reminderDays = 7 }));
            Assert.False(saved.GetProperty("enabled").GetBoolean());
            Assert.Equal(3L, await ScalarAsync(
                "SELECT COUNT(*) FROM sys_ecr.SystemSetting WHERE ([Key] = N'Projects.Rollover.Enabled' AND Value = N'0') OR ([Key] = N'Projects.Rollover.LeadDays' AND Value = N'30') OR ([Key] = N'Projects.Rollover.ReminderDays' AND Value = N'7')"));
            var after = await JsonAsync(baseApp, await client.GetAsync(Url($"{s.ProjectId}/rollover")));
            Assert.False(after.GetProperty("effectiveRolloverEnabled").GetBoolean());
            Assert.Equal(30, after.GetProperty("effectiveRolloverLeadDays").GetInt32());

            // Власні значення проєкту — у колонки, із записом у журнал структурних змін.
            var overridden = await JsonAsync(baseApp, await client.PutAsJsonAsync(
                Url($"{s.ProjectId}/rollover/settings"), new { enabled = true, leadDays = 10 }));
            Assert.True(overridden.GetProperty("effectiveRolloverEnabled").GetBoolean());
            Assert.Equal(10, overridden.GetProperty("rolloverLeadDays").GetInt32());
            Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE Id = {s.ProjectId} AND RolloverEnabled = 1 AND RolloverLeadDays = 10"));
            Assert.Equal(2L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {s.ProjectId} AND Operation = N'{ProjectRolloverHandlers.SettingsAuditOperation}' AND ChangedByUserId = {s.UserId}"));
            Assert.Equal(1L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'{ProjectRolloverSettingsHandlers.UpdatedEventType}' AND ChangedByUserId = {s.UserId} AND JSON_VALUE(DetailsJson, '$.leadDays') = N'30' AND JSON_VALUE(DetailsJson, '$.previousLeadDays') = N'60'"));

            // Числа поза межами — відмова, нічого не збережено.
            await AssertErrorAsync(
                await client.PutAsJsonAsync(settingsUrl, new { enabled = true, leadDays = 30, reminderDays = 400 }),
                HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.rolloverDaysOutOfRange");
            await AssertErrorAsync(
                await client.PutAsJsonAsync(Url($"{s.ProjectId}/rollover/settings"), new { enabled = true, leadDays = 0 }),
                HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.rolloverDaysOutOfRange");
            Assert.Equal(1L, await ScalarAsync("SELECT COUNT(*) FROM sys_ecr.SystemSetting WHERE [Key] = N'Projects.Rollover.ReminderDays' AND Value = N'7'"));
        }
        finally
        {
            await ExecuteAsync(Reset);
        }

        // Чернетка наступного року: усе перенесено — попереджень немає.
        var created = await JsonAsync(baseApp, await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }));
        var successorId = created.GetProperty("successor").GetProperty("projectId").GetInt32();
        var clean = await JsonAsync(baseApp, await client.GetAsync(Url($"{successorId}/rollover")));
        Assert.Empty(clean.GetProperty("activationWarnings").EnumerateArray());

        // Бракує маршрутів, прив'язок і запису джерела на рік — три попередження; активація все одно проходить.
        await ExecuteAsync($"""
            DELETE st FROM wf.ApprovalStep st JOIN wf.ApprovalRoute r ON r.Id = st.ApprovalRouteId WHERE r.ProjectId = {successorId};
            DELETE FROM wf.ApprovalRoute WHERE ProjectId = {successorId};
            DELETE FROM calc.CalcSubjectSourceProject WHERE ProjectId = {successorId};
            """);
        int secondSubjectId;
        await using (var db = Context())
        {
            // Друга прив'язка лише в попередника: у наступника прив'язок менше.
            var first = await db.CalcSubjects.AsNoTracking().SingleAsync(c => c.Id == s.SubjectId);
            var second = new CalcSubject(
                "RO_2ND_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), "Second", first.DataSourceId,
                "SELECT EFID, StartTime FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
                "EFID", "StartTime", first.MethodologyId, CalcSubjectGrain.Event);
            db.CalcSubjects.Add(second);
            await db.SaveChangesAsync();
            db.CalcSubjectProjects.Add(new CalcSubjectProject(second.Id, s.ProjectId, 0, 0));
            await db.SaveChangesAsync();
            secondSubjectId = second.Id;
        }

        var warned = await JsonAsync(baseApp, await client.GetAsync(Url($"{successorId}/rollover")));
        Assert.Equal(
            [ProjectRolloverHandlers.WarningNoRoutes, ProjectRolloverHandlers.WarningStreamBindingsMissing, ProjectRolloverHandlers.WarningYearSourcesMissing],
            warned.GetProperty("activationWarnings").EnumerateArray().Select(w => w.GetString()!).ToArray());

        jobs.ClearReceivedCalls();
        var activated = await client.PostAsync(Url($"{successorId}/activate"), null);
        Assert.True(activated.IsSuccessStatusCode, $"{activated.StatusCode}: {await activated.Content.ReadAsStringAsync()}\n{baseApp.ErrorsText}");

        // Після активації: синхронізація потоку, прив'язаного до наступника, — у черзі; чужого (лише попередника) — ні.
        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectSyncJob>(
            CalcSubjectSyncHandler.TargetKey(s.SubjectId),
            Arg.Is<object?>(p => p is CalcSubjectSyncRequest && ((CalcSubjectSyncRequest)p).SubjectId == s.SubjectId),
            Arg.Any<CancellationToken>(), Arg.Any<int?>());
        await jobs.DidNotReceive().EnqueueCoalescedAsync<ICalcSubjectSyncJob>(
            CalcSubjectSyncHandler.TargetKey(secondSubjectId), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());

        // Активний проєкт попереджень не показує.
        var active = await JsonAsync(baseApp, await client.GetAsync(Url($"{successorId}/rollover")));
        Assert.Empty(active.GetProperty("activationWarnings").EnumerateArray());
    }

    /// <summary>
    /// Варіант B (рішення власника 14.12), КЛЮЧОВИЙ тест доступу: роль з областю «попередник, 2026-01…2026-12» після
    /// переходу року діє в попереднику як діяла (лише 2026), а в наступнику — лише у 2027; роль без меж діє в обох
    /// без меж. Повторний перехід нічого не зсуває; рядок, який устиг змінити попередній варіант (спільна верхня межа
    /// +1 рік, наступник уже в області), перехід не ламає й не чіпає.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Після_переходу_року_роль_діє_в_попереднику_як_була_а_в_наступнику_лише_в_його_році()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        int viewerId, boundedRoleId, openRoleId, boundedAssignmentId, openAssignmentId, predecessorPeriod;
        string storedBefore;
        await using (var db = Context())
        {
            var viewer = new User($"rov_{tag}", $"rov_{tag}", AuthProvider.Local);
            viewer.SetPassword(new PasswordHasher().Hash(Password));
            var bounded = new Role(EcrCode.Create($"ROB_{tag}"), Name("Rollover bounded"));
            var open = new Role(EcrCode.Create($"ROO_{tag}"), Name("Rollover open"));
            db.Users.Add(viewer);
            db.Roles.AddRange(bounded, open);
            await db.SaveChangesAsync();
            db.RolePermissions.AddRange(new RolePermission(bounded.Id, "Document.View"), new RolePermission(open.Id, "Document.View"));
            db.ResourceGrants.AddRange(
                new ResourceGrant(bounded.Id, ResourceKind.Project, s.ProjectId, GrantLevel.Read),
                new ResourceGrant(open.Id, ResourceKind.Project, s.ProjectId, GrantLevel.Read));

            // Старий формат: спільні межі, ключа `projectPeriods` немає.
            var boundedAssignment = new RoleAssignment(bounded.Id, viewer.Id, null);
            boundedAssignment.SetScope(RoleAssignmentScope.Create([s.ProjectId], null, new PeriodKey(202601), new PeriodKey(202612)));
            var openAssignment = new RoleAssignment(open.Id, viewer.Id, null);
            openAssignment.SetScope(RoleAssignmentScope.Create([s.ProjectId]));
            db.RoleAssignments.AddRange(boundedAssignment, openAssignment);
            await db.SaveChangesAsync();

            (viewerId, boundedRoleId, openRoleId) = (viewer.Id, bounded.Id, open.Id);
            (boundedAssignmentId, openAssignmentId) = (boundedAssignment.Id, openAssignment.Id);
            storedBefore = boundedAssignment.ScopeJson!;
            predecessorPeriod = await db.Periods.Where(p => p.ProjectId == s.ProjectId).Select(p => p.PeriodKeyValue).FirstAsync();
        }

        Assert.DoesNotContain("projectPeriods", storedBefore, StringComparison.Ordinal);
        Assert.Equal(2026, predecessorPeriod / 100);

        using var app = new EcrApiFactory(sql);

        async Task<Ecr.Application.Security.AccessProfile> ProfileAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<Ecr.Application.Security.IAccessDecisionService>()
                .BuildProfileAsync(viewerId, CancellationToken.None);
        }

        async Task<string> StoredAsync(int assignmentId)
        {
            await using var db = Context();
            return (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == assignmentId)).ScopeJson!;
        }

        // До переходу (сумісність старого формату): роль діє в попереднику у 2026 і не діє у 2027.
        var before = await ProfileAsync();
        Assert.Contains(boundedRoleId, before.RoleIdsAt(s.ProjectId, null, new PeriodKey(predecessorPeriod)));
        Assert.DoesNotContain(boundedRoleId, before.RoleIdsAt(s.ProjectId, null, new PeriodKey(202701)));

        ProjectSuccessorResult result;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<ProjectSuccessorFactory>()
                .CreateAsync(s.ProjectId, null, new ProjectRolloverActor(null, null), CancellationToken.None);
        }

        Assert.Equal(ProjectSuccessorOutcome.Created, result.Outcome);
        var successorId = result.SuccessorProjectId!.Value;

        // Періоди наступника з'являються з його календарем; для перевірки доступу досить одного періоду 2027 року.
        await using (var db = Context())
        {
            db.Periods.Add(new Ecr.Domain.Entities.Documents.Period(
                successorId, new PeriodKey(202701), 1, new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31)));
            await db.SaveChangesAsync();
        }

        var stored = await StoredAsync(boundedAssignmentId);
        Assert.Equal(
            $"{{\"projects\":[{s.ProjectId},{successorId}],\"periods\":{{\"from\":202601,\"to\":202612}},"
            + $"\"projectPeriods\":{{\"{successorId}\":{{\"from\":202701,\"to\":202712}}}}}}",
            stored);
        Assert.Equal($"{{\"projects\":[{s.ProjectId},{successorId}]}}", await StoredAsync(openAssignmentId));

        var after = await ProfileAsync();

        // Попередник: доступ не змінився — 2026 є, 2027 немає.
        Assert.Contains(boundedRoleId, after.RoleIdsAt(s.ProjectId, null, new PeriodKey(predecessorPeriod)));
        Assert.DoesNotContain(boundedRoleId, after.RoleIdsAt(s.ProjectId, null, new PeriodKey(202701)));
        Assert.DoesNotContain(boundedRoleId, after.RoleIdsAt(s.ProjectId, null, new PeriodKey(202712)));

        // Наступник: 2027 є, 2026 немає.
        Assert.Contains(boundedRoleId, after.RoleIdsAt(successorId, null, new PeriodKey(202701)));
        Assert.Contains(boundedRoleId, after.RoleIdsAt(successorId, null, new PeriodKey(202712)));
        Assert.DoesNotContain(boundedRoleId, after.RoleIdsAt(successorId, null, new PeriodKey(202612)));
        Assert.DoesNotContain(boundedRoleId, after.RoleIdsAt(successorId, null, new PeriodKey(predecessorPeriod)));
        Assert.DoesNotContain(boundedRoleId, after.RoleIdsAt(successorId, null, new PeriodKey(202801)));

        // Роль без меж: в обох проєктах, без огляду на період.
        Assert.Contains(openRoleId, after.RoleIdsIn(s.ProjectId));
        Assert.Contains(openRoleId, after.RoleIdsIn(successorId));

        // Журнал безпеки: чиї області змінено і з якими межами наступника.
        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM aud.SecurityEvent
             WHERE EventType = N'{ProjectSuccessorFactory.AccessCopiedEventType}'
               AND JSON_VALUE(DetailsJson, '$.projectId') = N'{successorId}'
               AND EXISTS (SELECT 1 FROM OPENJSON(DetailsJson, '$.roleScopeChanges') WITH (
                               assignmentId int, userId int, periodFrom int, periodTo int) c
                            WHERE c.assignmentId = {boundedAssignmentId} AND c.userId = {viewerId}
                              AND c.periodFrom = 202701 AND c.periodTo = 202712)
               AND EXISTS (SELECT 1 FROM OPENJSON(DetailsJson, '$.roleScopeChanges') WITH (
                               assignmentId int, periodFrom int, periodTo int) c
                            WHERE c.assignmentId = {openAssignmentId} AND c.periodFrom IS NULL AND c.periodTo IS NULL)
            """));

        // Повторний перехід: наступник уже є — нічого не створюється й область не зсувається вдруге.
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var repeated = await scope.ServiceProvider.GetRequiredService<ProjectSuccessorFactory>()
                .CreateAsync(s.ProjectId, null, new ProjectRolloverActor(null, null), CancellationToken.None);
            Assert.Equal(ProjectSuccessorOutcome.SuccessorExists, repeated.Outcome);
        }

        Assert.Equal(stored, await StoredAsync(boundedAssignmentId));

        // Те саме на рівні сховища (без збереження): повторне перенесення на ту саму пару областей не чіпає — і для
        // рядка варіанту B, і для рядка, який устиг змінити попередній варіант (спільна верхня межа +1 рік).
        var legacy = $"{{\"projects\":[{s.ProjectId},{successorId}],\"periods\":{{\"from\":202601,\"to\":202712}}}}";
        foreach (var state in new[] { stored, legacy })
        {
            await ExecuteAsync($"UPDATE sec.RoleAssignment SET ScopeJson = N'{state}' WHERE Id = {boundedAssignmentId}");
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            var source = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            var successor = await db.Projects.SingleAsync(p => p.Id == successorId);
            var copied = await scope.ServiceProvider.GetRequiredService<IProjectRolloverStore>()
                .CopyBoundSettingsAsync(source, successor, CancellationToken.None);

            Assert.Equal(0, copied.RoleScopes);
            Assert.Empty(copied.RoleScopeChanges);
            Assert.Equal(state, (await db.RoleAssignments.SingleAsync(a => a.Id == boundedAssignmentId)).ScopeJson);

            // Запит із нотаток випуску (лише читання) знаходить рядок попереднього варіанту й не знаходить рядок варіанту B.
            Assert.Equal(state == legacy ? 1L : 0L, await ScalarAsync($"""
                SELECT COUNT(*)
                  FROM doc.ProjectRollover r
                  JOIN doc.Project p ON p.Id = r.PredecessorProjectId
                  JOIN sec.RoleAssignment a ON a.ScopeJson IS NOT NULL
                 CROSS APPLY (SELECT CASE WHEN ISJSON(a.ScopeJson) = 1 THEN a.ScopeJson END AS J) s
                 WHERE r.SuccessorProjectId IS NOT NULL
                   AND JSON_QUERY(s.J, '$.projectPeriods') IS NULL
                   AND TRY_CONVERT(int, JSON_VALUE(s.J, '$.periods.to')) / 100 = YEAR(p.PeriodEnd) + 1
                   AND EXISTS (SELECT 1 FROM OPENJSON(s.J, '$.projects') j WHERE TRY_CONVERT(int, j.[value]) = r.PredecessorProjectId)
                   AND EXISTS (SELECT 1 FROM OPENJSON(s.J, '$.projects') j WHERE TRY_CONVERT(int, j.[value]) = r.SuccessorProjectId)
                   AND a.Id = {boundedAssignmentId}
                """));
        }
    }

    /// <summary>
    /// Рішення власника 14.12: видалення проєкту (тут — чернетки наступника) прибирає його з областей ролей разом із
    /// власними межами періодів; попередник не зачеплений. Область, де це був ЄДИНИЙ проєкт, не стає «всі проєкти» —
    /// призначення видаляється; усе — в журналі безпеки.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Видалення_чернетки_прибирає_її_з_областей_ролей_а_призначення_лише_на_неї_видаляється_без_розширення()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        string scopedBefore;
        await using (var db = Context())
        {
            scopedBefore = (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.ScopedAssignmentId)).ScopeJson!;
        }

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);
        var created = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/rollover"), new { }));
        var successorId = created.GetProperty("successor").GetProperty("projectId").GetInt32();

        // Призначення, яке адміністратор видав ЛИШЕ на чернетку наступника.
        int soloId;
        await using (var db = Context())
        {
            var solo = new RoleAssignment(s.DeniedRoleId, null, $"S-1-5-21-{Random.Shared.Next(1000, int.MaxValue)}");
            solo.SetScope(RoleAssignmentScope.Create([successorId], null, new PeriodKey(202701), new PeriodKey(202712)));
            db.RoleAssignments.Add(solo);
            await db.SaveChangesAsync();
            soloId = solo.Id;

            Assert.Contains(
                $"\"projectPeriods\":{{\"{successorId}\"",
                (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.ScopedAssignmentId)).ScopeJson!,
                StringComparison.Ordinal);
        }

        var deleted = await client.DeleteAsync(Url($"{successorId}"));
        Assert.True(deleted.IsSuccessStatusCode, $"{deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync()}\n{app.ErrorsText}");

        await using (var db = Context())
        {
            // Область попередника — дослівно така, як до переходу: ні наступника, ні його власних меж.
            Assert.Equal(scopedBefore, (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.ScopedAssignmentId)).ScopeJson);

            // ⛔ Єдиний проєкт області: призначення видалено, а не лишено без області («усі проєкти»).
            Assert.False(await db.RoleAssignments.AnyAsync(a => a.Id == soloId));

            // Чужа область і призначення без області не зачеплені.
            Assert.Equal(
                $"{{\"projects\":[{s.OtherProjectId}]}}",
                (await db.RoleAssignments.AsNoTracking().SingleAsync(a => a.Id == s.ForeignAssignmentId)).ScopeJson);
            Assert.True(await db.RoleAssignments.AnyAsync(a => a.UserId == s.UserId && a.RoleId == s.RoleId && a.ScopeJson == null));
        }

        Assert.Equal(1L, await ScalarAsync($"""
            SELECT COUNT(*) FROM aud.SecurityEvent
             WHERE EventType = N'{Ecr.Application.Projects.ProjectRoleScopeCleanup.EventType}'
               AND JSON_VALUE(DetailsJson, '$.projectId') = N'{successorId}' AND ChangedByUserId = {s.UserId}
               AND EXISTS (SELECT 1 FROM OPENJSON(DetailsJson, '$.assignments') WITH (assignmentId int, assignmentRemoved bit) c
                            WHERE c.assignmentId = {s.ScopedAssignmentId} AND c.assignmentRemoved = 0)
               AND EXISTS (SELECT 1 FROM OPENJSON(DetailsJson, '$.assignments') WITH (assignmentId int, assignmentRemoved bit) c
                            WHERE c.assignmentId = {soloId} AND c.assignmentRemoved = 1)
            """));
    }

    private static Uri Url(string tail) => new($"/api/v1/projects/{tail}", UriKind.Relative);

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

    /// <summary>
    /// Проєкт будівника (2026) з усім, що має перейти: власник, налаштування переходу, правило шаблону, два маршрути
    /// (область проєкту й іменований на версію), наданий і заборонений доступи, область дії ролі, прив'язка потоку й
    /// проєкт-джерело; поруч — чужий проєкт із власною областю ролі.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(IEnumerable<string> permissions, GrantLevel level)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();
        var otherDoc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = Context();
        var userName = $"ro_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"RO_{tag}"), Name("Rollover"));
        var denied = new Role(EcrCode.Create($"ROD_{tag}"), Name("Rollover denied"));
        db.Roles.AddRange(role, denied);
        var methodology = new Ecr.Domain.Entities.Calculations.Methodology(EcrCode.Create("RO_" + tag), Name("rollover"));
        db.Methodologies.Add(methodology);
        var source = new DataSource(EcrCode.Create("ROSRC_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, level));
        db.ResourceGrants.Add(new ResourceGrant(denied.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Read, isDeny: true));

        // Область дії ролі з попередником (аркуш і межа періоду) та чужа — лише з іншим проєктом.
        var scoped = new RoleAssignment(denied.Id, null, $"S-1-5-21-{Random.Shared.Next(1000, int.MaxValue)}");
        scoped.SetScope(RoleAssignmentScope.Create([doc.ProjectId], ["S1"], new PeriodKey(202601), new PeriodKey(202612)));
        var foreign = new RoleAssignment(denied.Id, null, $"S-1-5-21-{Random.Shared.Next(1000, int.MaxValue)}");
        foreign.SetScope(RoleAssignmentScope.Create([otherDoc.ProjectId]));
        db.RoleAssignments.AddRange(scoped, foreign);

        if (!await db.ProjectTemplates.AnyAsync(pt => pt.ProjectId == doc.ProjectId))
        {
            db.ProjectTemplates.Add(new Ecr.Domain.Entities.Documents.ProjectTemplate(doc.ProjectId, doc.TemplateId, doc.TemplateVersionId));
        }

        var scopeRoute = new ApprovalRoute(
            EcrCode.Create(ApprovalRoute.ScopeCode(doc.ProjectId, null)), Name(ApprovalRoute.ScopeCode(doc.ProjectId, null)), doc.ProjectId);
        var namedCode = $"RT_{tag}";
        var namedRoute = new ApprovalRoute(EcrCode.Create(namedCode), Name("Named"), doc.ProjectId, doc.TemplateVersionId, doc.TemplateId);
        db.ApprovalRoutes.AddRange(scopeRoute, namedRoute);
        scopeRoute.AddStep(role.Id);
        scopeRoute.AddStep(role.Id);
        namedRoute.AddStep(denied.Id, isOptional: true);

        var subject = new CalcSubject(
            "RO_STREAM_" + tag, "Rollover " + tag, source.Id,
            "SELECT EFID, StartTime FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
            "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();

        db.CalcSubjectProjects.Add(new CalcSubjectProject(subject.Id, doc.ProjectId, 3, 5));
        db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subject.Id, 2026, doc.ProjectId));
        await db.SaveChangesAsync();

        await ExecuteAsync($"""
            UPDATE doc.Project SET OwnerUserId = {user.Id}, RolloverEnabled = 0, RolloverLeadDays = 45 WHERE Id = {doc.ProjectId};
            UPDATE doc.ProjectTemplate SET RuleKind = 3, WindowOffsetDays = 10 WHERE ProjectId = {doc.ProjectId};
            """);

        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == doc.ProjectId);
        return new Scenario(
            doc.ProjectId, project.Code, ProjectRolloverNaming.NextYearText(project.Code, 2026),
            ProjectRolloverNaming.NextYearText(project.NameL10n.Get("en")!, 2026), otherDoc.ProjectId, doc.TemplateId, doc.TemplateVersionId, userName, user.Id, role.Id, denied.Id,
            scoped.Id, foreign.Id, namedCode, subject.Id);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private async Task<long> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? 0 : Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Scenario(
        int ProjectId, string ProjectCode, string NextCode, string NextName, int OtherProjectId, int TemplateId, int TemplateVersionId, string UserName, int UserId,
        int RoleId, int DeniedRoleId, int ScopedAssignmentId, int ForeignAssignmentId, string NamedRouteCode, int SubjectId);
}
