// tests/Ecr.Api.Tests/ProjectWindowApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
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
/// ✎ project-window (етап 2, §5.2 пп. 4–6, рішення 24-A): дії над вікном проєкту, правилом шаблону, власником і системним
/// типовим — наскрізно: справжній SQL, вхід, HTTP.
/// </summary>
/// <remarks>
/// Мутації (локально): у <c>ChangeProjectWindowHandler</c> не перевіряти <c>WiderTemplates</c> — червоний
/// <c>Шаблон_ширший_за_нове_вікно_відхиляється_зі_списком</c>; не писати <c>AddChange</c> — червоний перший тест (рядка журналу
/// немає); у <c>ProjectWindowSettingsHandlers</c> не фіксувати завершені роки — червоний тест системного типового.
/// <para>
/// ⚠ Системне типове — одне на всю тестову базу. Колекція <c>SqlServer</c> іде послідовно, база — своя на збірку,
/// worktree і шард, тож паралельного тесту на тій самій базі немає; але в базі лишаються проєкти попередніх класів.
/// Тому тести системного типового твердять лише про СВОЇ проєкти, а чужим повертають «як у системі» й прибирають рядки
/// журналу вікна (сире <c>DELETE FROM doc.Project</c> інших тестів інакше вперлося б у FK журналу).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectWindowApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Project-Window-2026!";

    private static readonly string[] Manager = ["Project.Manage", "Document.View"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Перегляд_і_збереження_вікна_дають_те_саме_і_пишуть_журнали()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var preview = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/window/preview"), new { offsetDays = 30 }));
        Assert.Equal(ProjectWindowSettings.DefaultOffsetDays, preview.GetProperty("current").GetProperty("effectiveWindowOffsetDays").GetInt32());
        Assert.Equal("System", preview.GetProperty("current").GetProperty("windowOffsetSource").GetString());
        Assert.Equal(30, preview.GetProperty("proposed").GetProperty("effectiveWindowOffsetDays").GetInt32());
        Assert.Equal("Project", preview.GetProperty("proposed").GetProperty("windowOffsetSource").GetString());
        Assert.Empty(preview.GetProperty("widerTemplates").EnumerateArray());

        var saved = await JsonAsync(app, await client.PutAsJsonAsync(Url($"{s.ProjectId}/window"), new { offsetDays = 30, reason = "Лист №5" }));
        Assert.Equal(
            preview.GetProperty("proposed").GetProperty("windowEndsAtUtc").GetString(),
            saved.GetProperty("window").GetProperty("windowEndsAtUtc").GetString());
        Assert.Equal(
            Keys(preview.GetProperty("periods")), Keys(saved.GetProperty("periods")));

        Assert.Equal(30L, await ScalarAsync($"SELECT WindowOffsetDays FROM doc.Project WHERE Id = {s.ProjectId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {s.ProjectId} AND OldOffsetDays IS NULL AND NewOffsetDays = 30 AND Reason = N'Лист №5'"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {s.ProjectId} AND Operation = N'ChangeWindow' AND ChangeReason = N'Лист №5'"));

        // Причина обов'язкова.
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Url($"{s.ProjectId}/window"), new { offsetDays = 20, reason = " " }),
            HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.windowReasonRequired");
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Без_гранта_Manage_вікно_правило_й_власник_не_змінюються()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Write);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        foreach (var response in new[]
                 {
                     await client.PostAsJsonAsync(Url($"{s.ProjectId}/window/preview"), new { offsetDays = 30 }),
                     await client.PutAsJsonAsync(Url($"{s.ProjectId}/window"), new { offsetDays = 30, reason = "x" }),
                     await client.PutAsJsonAsync(Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"), new { ruleKind = "Inherit" }),
                     await client.PutAsJsonAsync(Url($"{s.ProjectId}/owner"), new { userId = (int?)null }),
                 })
        {
            await AssertErrorAsync(response, HttpStatusCode.Forbidden, "ECR-AUTH-0403", "err.ECR-AUTH-0403.noProjectManageGrant");
        }

        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {s.ProjectId}"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Архівований_проєкт_відхиляє_вікно_правило_й_власника()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        await ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {s.ProjectId}");
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        foreach (var response in new[]
                 {
                     await client.PostAsJsonAsync(Url($"{s.ProjectId}/window/preview"), new { offsetDays = 30 }),
                     await client.PutAsJsonAsync(Url($"{s.ProjectId}/window"), new { offsetDays = 30, reason = "x" }),
                     await client.PutAsJsonAsync(Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"), new { ruleKind = "Inherit" }),
                     await client.PutAsJsonAsync(Url($"{s.ProjectId}/owner"), new { userId = (int?)null }),
                 })
        {
            await AssertErrorAsync(response, HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.projectArchivedWindow");
        }

        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {s.ProjectId}"));
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityId = {s.ProjectId} AND EntityType = N'Project' AND Operation IN (N'ChangeWindow', N'ChangeOwner')"));
    }

    /// <summary>F328: the window, the rule of a template and the owner don't change in a year archived while the change waited.</summary>
    /// <remarks>Mutation: <c>EnsureNotArchived</c> instead of <c>LockNotArchivedAsync</c> - the answer is 200.</remarks>
    [Theory]
    [InlineData("window")]
    [InlineData("rule")]
    [InlineData("owner")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Nothing_changes_in_a_project_archived_while_the_change_waits(string what)
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var response = await ArchivingRace.ArchivedWhileWaitingAsync(
            sql.ConnectionString, s.ProjectId,
            () => what switch
            {
                "window" => client.PutAsJsonAsync(Url($"{s.ProjectId}/window"), new { offsetDays = 30, reason = "x" }),
                "rule" => client.PutAsJsonAsync(Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"), new { ruleKind = "Inherit" }),
                _ => client.PutAsJsonAsync(Url($"{s.ProjectId}/owner"), new { userId = s.UserId }),
            });

        await AssertErrorAsync(response, HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.projectArchivedWindow");
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {s.ProjectId}"));
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.Project WHERE Id = {s.ProjectId} AND (OwnerUserId IS NOT NULL OR WindowOffsetDays IS NOT NULL)"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Шаблон_ширший_за_нове_вікно_відхиляється_зі_списком()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        // Правило шаблону: «усе вікно — річні дані», власне вікно 40 (≤ типового вікна проєкту).
        var rule = await JsonAsync(app, await client.PutAsJsonAsync(
            Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"),
            new { ruleKind = "WholeWindowYearData", windowOffsetDays = 40 }));
        Assert.Equal("WholeWindowYearData", rule.GetProperty("ruleKind").GetString());
        Assert.Equal(40, rule.GetProperty("windowOffsetDays").GetInt32());
        Assert.True(rule.TryGetProperty("templateWindowEndsAtUtc", out var end) && end.ValueKind == JsonValueKind.String);
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'ProjectTemplate' AND EntityId = {s.ProjectTemplateId} AND Operation = N'SetRule'"));

        // Ширше за проєкт — 422; помісячне без набору — 422.
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"), new { ruleKind = "WholeWindowYearData", windowOffsetDays = ProjectWindowSettings.DefaultOffsetDays + 1 }),
            HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.templateWindowWider");
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"), new { ruleKind = "Monthly" }),
            HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.templateRulePolicy");

        // Вікно проєкту 30 < 40 шаблону: перегляд називає шаблон, збереження відмовляє, нічого не змінено.
        var preview = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/window/preview"), new { offsetDays = 30 }));
        var wider = Assert.Single(preview.GetProperty("widerTemplates").EnumerateArray());
        Assert.Equal(s.ProjectTemplateId, wider.GetProperty("projectTemplateId").GetInt32());

        await AssertErrorAsync(
            await client.PutAsJsonAsync(Url($"{s.ProjectId}/window"), new { offsetDays = 30, reason = "x" }),
            HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.templateWindowWider");
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {s.ProjectId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE Id = {s.ProjectId} AND WindowOffsetDays IS NOT NULL"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Власник_призначається_знімається_і_видний_у_переліку()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var owner = await JsonAsync(app, await client.PutAsJsonAsync(Url($"{s.ProjectId}/owner"), new { userId = s.UserId }));
        Assert.Equal(s.UserId, owner.GetProperty("ownerUserId").GetInt32());
        Assert.Equal(s.UserName, owner.GetProperty("ownerDisplayName").GetString());

        var list = await JsonAsync(app, await client.GetAsync(new Uri("/api/v1/projects?limit=200", UriKind.Relative)));
        var item = Assert.Single(list.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetInt32() == s.ProjectId);
        Assert.Equal(s.UserId, item.GetProperty("ownerUserId").GetInt32());
        Assert.Equal(ProjectWindowSettings.DefaultOffsetDays, item.GetProperty("effectiveWindowOffsetDays").GetInt32());
        Assert.Equal("System", item.GetProperty("windowOffsetSource").GetString());

        await AssertErrorAsync(
            await client.PutAsJsonAsync(Url($"{s.ProjectId}/owner"), new { userId = int.MaxValue }),
            HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.projectOwnerUnknown");

        var cleared = await JsonAsync(app, await client.PutAsJsonAsync(Url($"{s.ProjectId}/owner"), new { userId = (int?)null }));
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("ownerUserId").ValueKind);
        Assert.Equal(2L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {s.ProjectId} AND Operation = N'ChangeOwner'"));
    }

    /// <summary>
    /// Перегляд = те, що зробить збереження, на справжньому переході стану: рік проєкту завершився (2024), власне вікно
    /// 3660 днів тримає червень у <c>Grace</c>; вікно 0 — закриває його. Дати не залежать від дня прогону (до 2035 року).
    /// </summary>
    /// <remarks>Що ловить: перегляд, який рахує цільовий стан не з нового вікна, — перелік переходів порожній.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Перегляд_називає_рівно_ті_переходи_стану_які_робить_збереження()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        await ExecuteAsync(
            $"""
            UPDATE doc.Project SET PeriodStart = '2024-01-01', PeriodEnd = '2024-12-31', Status = {(byte)ProjectStatus.Active},
                   WindowOffsetDays = 3660 WHERE Id = {s.ProjectId};
            UPDATE doc.Period SET PeriodStart = '2024-06-01', PeriodEnd = '2024-06-30', ComputedOpenAt = '2024-06-01',
                   ComputedGraceAt = '2024-07-15', ComputedCloseAt = '2024-08-15', State = {(byte)PeriodState.Grace},
                   ReopenedUntil = NULL, ReopenReason = NULL
             WHERE ProjectId = {s.ProjectId};
            """);
        var periodId = await ScalarAsync($"SELECT Id FROM doc.Period WHERE ProjectId = {s.ProjectId}");
        var periodKey = (int)await ScalarAsync($"SELECT PeriodKey FROM doc.Period WHERE ProjectId = {s.ProjectId}");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        // Те саме вікно — жодного переходу.
        var same = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/window/preview"), new { offsetDays = 3660 }));
        Assert.Empty(same.GetProperty("periods").EnumerateArray());

        var preview = await JsonAsync(app, await client.PostAsJsonAsync(Url($"{s.ProjectId}/window/preview"), new { offsetDays = 0 }));
        var planned = Assert.Single(preview.GetProperty("periods").EnumerateArray());
        Assert.Equal(periodKey, planned.GetProperty("periodKey").GetInt32());
        Assert.Equal("Grace", planned.GetProperty("before").GetString());
        Assert.Equal("Closed", planned.GetProperty("after").GetString());

        // Перегляд нічого не змінив.
        Assert.Equal((long)PeriodState.Grace, await ScalarAsync($"SELECT State FROM doc.Period WHERE Id = {periodId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {s.ProjectId}"));

        var saved = await JsonAsync(app, await client.PutAsJsonAsync(Url($"{s.ProjectId}/window"), new { offsetDays = 0, reason = "Рік закрито" }));
        Assert.Equal(preview.GetProperty("periods").GetRawText(), saved.GetProperty("periods").GetRawText());
        Assert.Equal(preview.GetProperty("proposed").GetRawText(), saved.GetProperty("window").GetRawText());

        Assert.Equal((long)PeriodState.Closed, await ScalarAsync($"SELECT State FROM doc.Period WHERE Id = {periodId}"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {s.ProjectId} AND OldOffsetDays = 3660 AND NewOffsetDays = 0"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Period' AND EntityId = {periodId} AND ChangeReason = N'Project window changed'"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Помісячне_правило_шаблону_зберігається_з_набором_і_журналом()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Manage);
        var policyId = (int)await ScalarAsync("SELECT TOP (1) Id FROM doc.PeriodPolicy ORDER BY Id");
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var rule = await JsonAsync(app, await client.PutAsJsonAsync(
            Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"),
            new { ruleKind = "Monthly", periodPolicyId = policyId, windowOffsetDays = 10, yearEndAutoReopen = false }));
        Assert.Equal("Monthly", rule.GetProperty("ruleKind").GetString());
        Assert.Equal(policyId, rule.GetProperty("periodPolicyId").GetInt32());
        Assert.Equal(10, rule.GetProperty("windowOffsetDays").GetInt32());
        Assert.False(rule.GetProperty("yearEndAutoReopen").GetBoolean());

        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM doc.ProjectTemplate WHERE Id = {s.ProjectTemplateId} AND RuleKind = {(byte)Ecr.Domain.Entities.Documents.ProjectTemplateRuleKind.Monthly} AND PeriodPolicyId = {policyId} AND WindowOffsetDays = 10 AND YearEndAutoReopen = 0"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'ProjectTemplate' AND EntityId = {s.ProjectTemplateId} AND Operation = N'SetRule' AND NewJson LIKE N'%\"ruleKind\":\"Monthly\"%'"));

        // Перелік шаблонів проєкту показує правило й кінець вікна шаблону.
        var list = await JsonAsync(app, await client.GetAsync(Url($"{s.ProjectId}/templates")));
        var row = Assert.Single(list.EnumerateArray(), r => r.GetProperty("projectTemplateId").GetInt32() == s.ProjectTemplateId);
        Assert.Equal("Monthly", row.GetProperty("ruleKind").GetString());
        Assert.Equal(JsonValueKind.String, row.GetProperty("templateWindowEndsAtUtc").ValueKind);

        // Назад «як у проєкті»: набір і зміщення знято.
        var inherit = await JsonAsync(app, await client.PutAsJsonAsync(
            Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"), new { ruleKind = "Inherit" }));
        Assert.Equal("Inherit", inherit.GetProperty("ruleKind").GetString());
        Assert.Equal(JsonValueKind.Null, inherit.GetProperty("periodPolicyId").ValueKind);

        // Рядка шаблону в проєкті немає — 404.
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Url($"{s.ProjectId}/templates/{int.MaxValue}/rule"), new { ruleKind = "Inherit" }),
            HttpStatusCode.NotFound, "ECR-TMPL-0404", "err.ECR-TMPL-0404.templateNotInProject");
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Без_права_Project_Manage_дії_відхиляються_навіть_із_грантом_Manage()
    {
        var s = await ArrangeAsync(["Document.View"], GrantLevel.Manage);
        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        foreach (var response in new[]
                 {
                     await client.PostAsJsonAsync(Url($"{s.ProjectId}/window/preview"), new { offsetDays = 30 }),
                     await client.PutAsJsonAsync(Url($"{s.ProjectId}/window"), new { offsetDays = 30, reason = "x" }),
                     await client.PutAsJsonAsync(Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"), new { ruleKind = "Inherit" }),
                     await client.PutAsJsonAsync(Url($"{s.ProjectId}/owner"), new { userId = s.UserId }),
                 })
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}");
            Assert.Equal("ECR-AUTH-0403", JsonDocument.Parse(body).RootElement.GetProperty("errorCode").GetString());
        }

        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {s.ProjectId}"));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE Id = {s.ProjectId} AND OwnerUserId IS NOT NULL"));
    }

    /// <remarks>
    /// ⚠ Системне налаштування спільне для всієї тестової бази: тест відновлює сирі значення обох ключів і знімає власне
    /// зміщення, яке поставив проєктам із завершеним роком, у <c>finally</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Системне_типове_рухає_незавершені_роки_і_фіксує_завершені()
    {
        var s = await ArrangeAsync(["Project.Manage", "Document.View"], GrantLevel.Manage);
        var ended = await ArrangeAsync(Manager, GrantLevel.Manage);
        await ExecuteAsync($"UPDATE doc.Project SET PeriodStart = '2024-01-01', PeriodEnd = '2024-12-31' WHERE Id = {ended.ProjectId}");
        await GrantReadAsync(s.UserId, ended.ProjectId);

        // ⛔ S-1 (аудит 17.12): проєкт, якого користувач не бачить, — у переліках лише лічильником (id 0, код «+N»).
        var hidden = await ArrangeAsync(Manager, GrantLevel.Manage);
        await ExecuteAsync($"UPDATE doc.Project SET PeriodStart = '2099-01-01', PeriodEnd = '2099-12-31' WHERE Id = {hidden.ProjectId}");

        // Рік «що рухається» — далеко в майбутньому: тест не залежить від дати прогону. Проєкт активний, а збережений стан
        // його місяця розійшовся з годинником (Grace, хоча за строками він Open): зміна системного типового станів НЕ веде.
        await ExecuteAsync(
            $"""
            UPDATE doc.Project SET PeriodStart = '2099-01-01', PeriodEnd = '2099-12-31', Status = {(byte)ProjectStatus.Active}
             WHERE Id = {s.ProjectId};
            UPDATE doc.Period SET PeriodStart = '2024-06-01', PeriodEnd = '2024-06-30', ComputedOpenAt = '2024-06-01',
                   ComputedGraceAt = '2099-07-15', ComputedCloseAt = '2099-08-15', State = {(byte)PeriodState.Grace},
                   ReopenedUntil = NULL, ReopenReason = NULL
             WHERE ProjectId = {s.ProjectId};
            """);
        var periodId = await ScalarAsync($"SELECT Id FROM doc.Period WHERE ProjectId = {s.ProjectId}");

        var offsetBefore = await RawSettingAsync(ProjectWindowSettings.OffsetDaysKey);
        var flagBefore = await RawSettingAsync(ProjectWindowSettings.YearEndAutoReopenKey);
        var current = ProjectWindowSettings.Parse(offsetBefore);
        var target = current == 60 ? 61 : 60;
        int[] frozen = [];
        try
        {
            using var app = new EcrApiFactory(sql);
            var client = await SignInAsync(app, s.UserName);

            var get = await JsonAsync(app, await client.GetAsync(new Uri("/api/v1/settings/project-window", UriKind.Relative)));
            Assert.Equal(current, get.GetProperty("offsetDays").GetInt32());

            var preview = await JsonAsync(app, await client.PostAsJsonAsync(
                new Uri("/api/v1/settings/project-window/preview", UriKind.Relative), new { offsetDays = target }));
            Assert.Contains(Ids(preview.GetProperty("moving")), id => id == s.ProjectId);
            Assert.Contains(Ids(preview.GetProperty("frozen")), id => id == ended.ProjectId);
            Assert.Empty(preview.GetProperty("blocking").EnumerateArray());
            int[] seen = [0, s.ProjectId, ended.ProjectId];
            Assert.All(Ids(preview.GetProperty("moving")).Concat(Ids(preview.GetProperty("frozen"))), id => Assert.Contains(id, seen));
            var counter = Assert.Single(preview.GetProperty("moving").EnumerateArray(), p => p.GetProperty("projectId").GetInt32() == 0);
            Assert.StartsWith("+", counter.GetProperty("code").GetString(), StringComparison.Ordinal);

            // Причина обов'язкова — нічого не змінено.
            await AssertErrorAsync(
                await client.PutAsJsonAsync(new Uri("/api/v1/settings/project-window", UriKind.Relative), new { offsetDays = target, reason = " " }),
                HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.windowReasonRequired");
            Assert.Equal(offsetBefore, await RawSettingAsync(ProjectWindowSettings.OffsetDaysKey));

            var saved = await JsonAsync(app, await client.PutAsJsonAsync(
                new Uri("/api/v1/settings/project-window", UriKind.Relative),
                new { offsetDays = target, yearEndAutoReopen = false, reason = "Наказ №7" }));
            frozen = [.. Ids(saved.GetProperty("frozen"))];

            // Станів періодів дія не веде (їх веде задача станів): місяць лишився як був, запису переходу немає.
            Assert.Equal((long)PeriodState.Grace, await ScalarAsync($"SELECT State FROM doc.Period WHERE Id = {periodId}"));
            Assert.Equal(0L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Period' AND EntityId = {periodId} AND ChangedByUserId = {s.UserId}"));
            Assert.Equal(Ids(preview.GetProperty("frozen")).Order(), frozen.Order());
            Assert.Equal(Ids(preview.GetProperty("moving")).Order(), Ids(saved.GetProperty("moving")).Order());
            Assert.Equal(1L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'ProjectWindowSettingsUpdated' AND ChangedByUserId = {s.UserId}"));
            Assert.Equal(target, saved.GetProperty("current").GetProperty("offsetDays").GetInt32());
            Assert.False(saved.GetProperty("current").GetProperty("yearEndAutoReopen").GetBoolean());

            // Завершений рік — чинне (старе) число стало власним; незавершений — успадковує далі.
            Assert.Equal((long)current, await ScalarAsync($"SELECT WindowOffsetDays FROM doc.Project WHERE Id = {ended.ProjectId}"));
            Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE Id = {s.ProjectId} AND WindowOffsetDays IS NOT NULL"));
            Assert.Equal(1L, await ScalarAsync(
                $"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE ProjectId = {ended.ProjectId} AND OldOffsetDays IS NULL AND NewOffsetDays = {current} AND Reason LIKE N'{FreezeReason}%Наказ №7'"));
            Assert.Equal(1L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {ended.ProjectId} AND Operation = N'ChangeWindow' AND ChangedByUserId = {s.UserId} AND ChangeReason LIKE N'{FreezeReason}%Наказ №7'"));
            Assert.Equal(0L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'Project' AND EntityId = {s.ProjectId} AND Operation = N'ChangeWindow'"));
            Assert.Equal("0", await RawSettingAsync(ProjectWindowSettings.YearEndAutoReopenKey));

            // Вікно незавершеного проєкту зсунулось (кеш типових скинуто на цьому вузлі).
            var calendar = await JsonAsync(app, await client.GetAsync(new Uri($"/api/v1/projects/{s.ProjectId}/periods", UriKind.Relative)));
            Assert.Equal(target, calendar.GetProperty("effectiveWindowOffsetDays").GetInt32());
            Assert.Equal(target, calendar.GetProperty("projectYearGraceOffsetDays").GetInt32());

            // Без глобального Project.Manage — 403, хоч би й із Security.ManageUsers (рішення 13.12).
            var plain = await ArrangeAsync(["Security.ManageUsers", "Document.View"], GrantLevel.Manage);
            var other = await SignInAsync(app, plain.UserName);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(new Uri("/api/v1/settings/project-window", UriKind.Relative))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(
                new Uri("/api/v1/settings/project-window/preview", UriKind.Relative), new { offsetDays = 10 })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PutAsJsonAsync(
                new Uri("/api/v1/settings/project-window", UriKind.Relative), new { offsetDays = 10, reason = "x" })).StatusCode);
            Assert.Equal(target.ToString(System.Globalization.CultureInfo.InvariantCulture), await RawSettingAsync(ProjectWindowSettings.OffsetDaysKey));

            // Поза межами — 422, нічого не змінено.
            await AssertErrorAsync(
                await client.PutAsJsonAsync(new Uri("/api/v1/settings/project-window", UriKind.Relative), new { offsetDays = 3661, reason = "x" }),
                HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", "err.ECR-REQ-0422.windowOffsetOutOfRange");
        }
        finally
        {
            await RestoreSettingAsync(ProjectWindowSettings.OffsetDaysKey, offsetBefore);
            await RestoreSettingAsync(ProjectWindowSettings.YearEndAutoReopenKey, flagBefore);
            await UnfreezeAsync(frozen);
        }

        // Після тесту на жодному проєкті бази не лишилось рядка журналу вікна від зміни системного типового.
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE Reason LIKE N'{FreezeReason}%'"));
    }

    /// <summary>
    /// Шаблон із власним зміщенням, ширшим за нове вікно проєкту «як у системі», блокує зміну системного типового: перегляд
    /// називає його, збереження відмовляє тим самим ключем, що й зміна вікна одного проєкту, і нічого не змінює.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Системне_типове_не_звужується_нижче_власного_вікна_шаблону()
    {
        var s = await ArrangeAsync(["Project.Manage", "Document.View"], GrantLevel.Manage);
        await ExecuteAsync($"UPDATE doc.Project SET PeriodStart = '2099-01-01', PeriodEnd = '2099-12-31' WHERE Id = {s.ProjectId}");

        var offsetBefore = await RawSettingAsync(ProjectWindowSettings.OffsetDaysKey);
        var current = ProjectWindowSettings.Parse(offsetBefore);
        Assert.True(current >= 2, $"Тест розрахований на системне типове від 2 днів, а воно {current}.");
        int[] frozen = [];
        try
        {
            using var app = new EcrApiFactory(sql);
            var client = await SignInAsync(app, s.UserName);
            await JsonAsync(app, await client.PutAsJsonAsync(
                Url($"{s.ProjectId}/templates/{s.ProjectTemplateId}/rule"),
                new { ruleKind = "WholeWindowYearData", windowOffsetDays = current - 1 }));

            var preview = await JsonAsync(app, await client.PostAsJsonAsync(
                new Uri("/api/v1/settings/project-window/preview", UriKind.Relative), new { offsetDays = current - 2 }));
            var blocking = Assert.Single(
                preview.GetProperty("blocking").EnumerateArray(), b => b.GetProperty("projectId").GetInt32() == s.ProjectId);
            Assert.Equal(s.ProjectTemplateId, blocking.GetProperty("projectTemplateId").GetInt32());
            Assert.Equal(current - 1, blocking.GetProperty("windowOffsetDays").GetInt32());

            var refused = await client.PutAsJsonAsync(
                new Uri("/api/v1/settings/project-window", UriKind.Relative), new { offsetDays = current - 2, reason = "Наказ №8" });
            if (refused.IsSuccessStatusCode)
            {
                // Червоний шлях: прибрати за собою до того, як твердження впаде.
                frozen = [.. Ids((await JsonAsync(app, refused)).GetProperty("frozen"))];
            }

            await AssertErrorAsync(refused, HttpStatusCode.Conflict, "ECR-PRD-0409", "err.ECR-PRD-0409.templateWindowWider");
            Assert.Equal(offsetBefore, await RawSettingAsync(ProjectWindowSettings.OffsetDaysKey));
            Assert.Equal(0L, await ScalarAsync(
                $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'ProjectWindowSettingsUpdated' AND ChangedByUserId = {s.UserId}"));

            // Те саме чи ширше вікно — шаблон не блокує.
            var same = await JsonAsync(app, await client.PostAsJsonAsync(
                new Uri("/api/v1/settings/project-window/preview", UriKind.Relative), new { offsetDays = current - 1 }));
            Assert.DoesNotContain(
                same.GetProperty("blocking").EnumerateArray(), b => b.GetProperty("projectId").GetInt32() == s.ProjectId);
        }
        finally
        {
            await RestoreSettingAsync(ProjectWindowSettings.OffsetDaysKey, offsetBefore);
            await UnfreezeAsync(frozen);
        }

        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM doc.ProjectWindowChange WHERE Reason LIKE N'{FreezeReason}%'"));
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private const string FreezeReason = Ecr.Application.Projects.ProjectWindowSettingsHandlers.FreezeReason;

    /// <summary>
    /// ⚠ Зміна системного типового фіксує ВСІ проєкти спільної бази із завершеним роком (і чужі, що лишились від попередніх
    /// класів): повертаємо їм «як у системі» і прибираємо рядки журналу вікна — інакше сире <c>DELETE FROM doc.Project</c>
    /// інших тестів упреться у FK журналу.
    /// </summary>
    private async Task UnfreezeAsync(int[] frozen)
    {
        if (frozen.Length == 0)
        {
            return;
        }

        // ⚠ S-1: відповідь називає лише видимі проєкти (решта — лічильником), тож прибираємо за журналом вікна, а не за списком.
        await ExecuteAsync(
            $"""
            UPDATE p SET WindowOffsetDays = NULL
              FROM doc.Project p
             WHERE EXISTS (SELECT 1 FROM doc.ProjectWindowChange c WHERE c.ProjectId = p.Id AND c.Reason LIKE N'{FreezeReason}%');
            DELETE FROM doc.ProjectWindowChange WHERE Reason LIKE N'{FreezeReason}%';
            """);
    }

    private static Uri Url(string tail) => new($"/api/v1/projects/{tail}", UriKind.Relative);

    private static List<int> Keys(JsonElement periods)
        => [.. periods.EnumerateArray().Select(p => p.GetProperty("periodKey").GetInt32())];

    private static List<int> Ids(JsonElement projects)
        => [.. projects.EnumerateArray().Select(p => p.GetProperty("projectId").GetInt32())];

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

    /// <summary>Проєкт будівника (2026, «як у системі») з рядком шаблону; користувач із правами й грантом на проєкт.</summary>
    private async Task<Scenario> ArrangeAsync(IEnumerable<string> permissions, GrantLevel level)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();

        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var projectTemplateId = await db.ProjectTemplates
            .Where(pt => pt.ProjectId == doc.ProjectId)
            .Select(pt => (int?)pt.Id)
            .FirstOrDefaultAsync();
        if (projectTemplateId is null)
        {
            var row = new Ecr.Domain.Entities.Documents.ProjectTemplate(doc.ProjectId, doc.TemplateId, doc.TemplateVersionId);
            db.ProjectTemplates.Add(row);
            await db.SaveChangesAsync();
            projectTemplateId = row.Id;
        }

        var userName = $"pw_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"PW_{Guid.NewGuid():N}"[..24]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Project window" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in permissions)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, level));
        await db.SaveChangesAsync();

        return new Scenario(doc.ProjectId, projectTemplateId.Value, userName, user.Id);
    }

    /// <summary>Грант <c>Read</c> на проєкт ролі користувача (проєкт видимий).</summary>
    private async Task GrantReadAsync(int userId, int projectId)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var roleId = await db.RoleAssignments.Where(a => a.UserId == userId).Select(a => a.RoleId).FirstAsync();
        db.ResourceGrants.Add(new ResourceGrant(roleId, ResourceKind.Project, projectId, GrantLevel.Read));
        await db.SaveChangesAsync();
    }

    private async Task<string?> RawSettingAsync(string key)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM sys_ecr.SystemSetting WHERE [Key] = @key";
        command.Parameters.AddWithValue("@key", key);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task RestoreSettingAsync(string key, string? value)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = value is null
            ? "DELETE FROM sys_ecr.SystemSetting WHERE [Key] = @key"
            : "UPDATE sys_ecr.SystemSetting SET Value = @value WHERE [Key] = @key";
        command.Parameters.AddWithValue("@key", key);
        if (value is not null)
        {
            command.Parameters.AddWithValue("@value", value);
        }

        await command.ExecuteNonQueryAsync();
    }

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

    private sealed record Scenario(int ProjectId, int ProjectTemplateId, string UserName, int UserId);
}
