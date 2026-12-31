// tests/Ecr.Api.Tests/CalcSubjectSourceYearsApiTests.cs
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
/// ✎ project-window (екран «рік → проєкт-джерело»): записи <c>calc.CalcSubjectSourceProject</c> з екрана — перелік,
/// додавання чи заміна проєкту на рік, видалення; права, перевірки проєкту й року, журнал. Наскрізно: справжній SQL, вхід,
/// HTTP. Проєкт будівника — 2026 рік (01.01–31.12).
/// </summary>
/// <remarks>
/// Мутації (локально): у <c>CalcSubjectService.RemoveSourceYearAsync</c> не відмовляти на погоджених місяцях — червоний
/// <see cref="Рік_із_погодженими_місяцями_не_видаляється_й_не_заміняється"/>; у <c>SetSourceYearAsync</c> не перевіряти
/// <c>Covers</c> — червоний <see cref="Проєкт_мусить_існувати_бути_видимим_не_в_архіві_й_відповідати_рокові"/>; писати
/// журнал і для того самого проєкту — червоний <see cref="Додавання_заміна_й_видалення_пишуть_журнал_а_повтор_нічого_не_змінює"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcSubjectSourceYearsApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Source-Years-2026!";

    private const string ApprovedKey = "err.ECR-CALC-0409.calcSubjectSourceYearApproved";

    private const string ReasonKey = "err.ECR-REQ-0422.calcSubjectSourceYearReasonRequired";

    private const string ConcurrentKey = "err.ECR-CALC-0409.calcSubjectSourceYearConcurrent";

    /// <summary>Причина зміни там, де тест перевіряє не її.</summary>
    private const string Why = "Перевірка екрана";

    private static readonly string[] Viewer = ["Calculation.View"];

    private static readonly string[] Manager = ["Calculation.View", "Integration.Manage", "Calculation.ManageSourceBinding"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Перелік_відкриває_право_перегляду_а_зміну_лише_обидва_права_потоку()
    {
        var viewer = await ArrangeAsync(Viewer, GrantLevel.Read);
        var stream = await StreamAsync(viewer.Tag, "P");
        await ExecuteAsync($"INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId) VALUES ({stream.Id}, 2026, {viewer.ProjectId})");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, viewer.UserName);

        var list = await JsonAsync(app, await client.GetAsync(Years(stream.Id)));
        Assert.False(list.GetProperty("canManage").GetBoolean());
        var row = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(2026, row.GetProperty("year").GetInt32());
        Assert.Equal(viewer.ProjectId, row.GetProperty("projectId").GetInt32());

        // Лише перегляд, і лише одне з двох прав потоку — змінювати не можна.
        var half = await ArrangeAsync(["Calculation.View", "Integration.Manage"], GrantLevel.Read);
        foreach (var (who, projectId) in new[] { (client, viewer.ProjectId), (await SignInAsync(app, half.UserName), half.ProjectId) })
        {
            foreach (var response in new[]
                     {
                         await who.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId, reason = Why }),
                         await RemoveAsync(who, Year(stream.Id, 2026)),
                         await who.GetAsync(Candidates(stream.Id, 2026)),
                     })
            {
                var body = await response.Content.ReadAsStringAsync();
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}");
                Assert.Equal("ECR-AUTH-0403", JsonDocument.Parse(body).RootElement.GetProperty("errorCode").GetString());
            }
        }

        Assert.Equal(viewer.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Парний «дозволено»: обидва права — той самий запит проходить.
        var manager = await ArrangeAsync(Manager, GrantLevel.Read);
        var allowed = await JsonAsync(
            app, await (await SignInAsync(app, manager.UserName)).PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = manager.ProjectId, reason = Why }));
        Assert.True(allowed.GetProperty("canManage").GetBoolean());
        Assert.Equal(manager.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
    }

    /// <summary>✎ sync-months-outside-project: rejected rows of a month need <c>Calculation.View</c>, like the results.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Відхилені_рядки_місяця_без_права_перегляду_403_а_з_ним_200()
    {
        var stranger = await ArrangeAsync(["Document.View"], GrantLevel.Read);
        var viewer = await ArrangeAsync(Viewer, GrantLevel.Read);
        var stream = await StreamAsync(stranger.Tag, "R");
        var url = $"/api/v1/calc-subjects/{stream.Id}/periods/202603/rejections";

        using var app = new EcrApiFactory(sql);
        var refused = await (await SignInAsync(app, stranger.UserName)).GetAsync(url);
        var body = await refused.Content.ReadAsStringAsync();
        Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{refused.StatusCode}: {body}");
        Assert.Equal("ECR-AUTH-0403", JsonDocument.Parse(body).RootElement.GetProperty("errorCode").GetString());

        var allowed = await JsonAsync(app, await (await SignInAsync(app, viewer.UserName)).GetAsync(url));
        Assert.Empty(allowed.GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Додавання_заміна_й_видалення_пишуть_журнал_а_повтор_нічого_не_змінює()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Read);
        var other = await OtherProjectAsync(s, GrantLevel.Read);
        var stream = await StreamAsync(s.Tag, "W");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var empty = await JsonAsync(app, await client.GetAsync(Years(stream.Id)));
        Assert.Empty(empty.GetProperty("items").EnumerateArray());
        Assert.True(empty.GetProperty("canManage").GetBoolean());

        // Додавання.
        var added = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId, reason = Why }));
        var row = Assert.Single(added.GetProperty("items").EnumerateArray());
        Assert.Equal((2026, s.ProjectId, false, 0), (
            row.GetProperty("year").GetInt32(), row.GetProperty("projectId").GetInt32(),
            row.GetProperty("projectArchived").GetBoolean(), row.GetProperty("approvedMonths").GetInt32()));
        Assert.Equal(s.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Set") + $" AND ChangeReason = N'{Why}'"));

        // Той самий проєкт ще раз — без змін і без запису в журнал.
        var same = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId, reason = Why }));
        Assert.Single(same.GetProperty("items").EnumerateArray());
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {stream.Id}"));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id)));

        // Заміна проєкту: рядок той самий, проєкт інший; у журналі — що було й що стало.
        var replaced = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other, reason = Why }));
        Assert.Equal(other, Assert.Single(replaced.GetProperty("items").EnumerateArray()).GetProperty("projectId").GetInt32());
        Assert.Equal(other, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(1L, await ScalarAsync(
            AuditCount(stream.Id, "Set") + $" AND OldJson LIKE N'%\"projectId\":{s.ProjectId},%' AND NewJson LIKE N'%\"projectId\":{other},%' AND ChangedByUserId = {s.UserId}"));
        Assert.Equal(2L, await ScalarAsync(AuditCount(stream.Id)));

        // Видалення, і повторне видалення вже відсутнього запису.
        var removed = await JsonAsync(app, await RemoveAsync(client, Year(stream.Id, 2026)));
        Assert.Empty(removed.GetProperty("items").EnumerateArray());
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {stream.Id}"));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Remove") + $" AND OldJson LIKE N'%\"projectId\":{other},%' AND NewJson IS NULL"));

        _ = await JsonAsync(app, await RemoveAsync(client, Year(stream.Id, 2026)));
        Assert.Equal(3L, await ScalarAsync(AuditCount(stream.Id)));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Проєкт_мусить_існувати_бути_видимим_не_в_архіві_й_відповідати_рокові()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Read);
        var hidden = await OtherProjectAsync(s, level: null);
        var archived = await OtherProjectAsync(s, GrantLevel.Read);
        await ExecuteAsync($"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {archived}");
        var stream = await StreamAsync(s.Tag, "V");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        const string Unknown = "err.ECR-CALC-0422.calcSubjectSourceYearProjectUnknown";
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = int.MaxValue, reason = Why }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", Unknown);
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { reason = Why }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", Unknown);

        // Невидимий проєкт — та сама відмова, що й неіснуючий: відповідь не каже, чи він є.
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = hidden, reason = Why }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", Unknown);

        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = archived, reason = Why }),
            HttpStatusCode.Conflict, "ECR-CALC-0409", "err.ECR-CALC-0409.calcSubjectSourceYearProjectArchived");

        // Проєкт 2026 року на 2027 рік — ні; і рік поза межами — ні.
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2027), new { projectId = s.ProjectId, reason = Why }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", "err.ECR-CALC-0422.calcSubjectSourceYearMismatch");
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 1800), new { projectId = s.ProjectId, reason = Why }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", "err.ECR-CALC-0422.calcSubjectSourceYearInvalid");
        await AssertErrorAsync(
            await RemoveAsync(client, Year(stream.Id, 1800)),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", "err.ECR-CALC-0422.calcSubjectSourceYearInvalid");

        var missing = await client.PutAsJsonAsync(Year(int.MaxValue, 2026), new { projectId = s.ProjectId, reason = Why });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {stream.Id}"));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Перелік для вибору — рівно те, що сервер прийме: свій проєкт 2026 є, невидимого й архівного немає; на 2027 — нічого свого.
        var candidates = (await JsonAsync(app, await client.GetAsync(Candidates(stream.Id, 2026))))
            .EnumerateArray().Select(c => c.GetProperty("projectId").GetInt32()).ToList();
        Assert.Contains(s.ProjectId, candidates);
        Assert.DoesNotContain(hidden, candidates);
        Assert.DoesNotContain(archived, candidates);
        var next = (await JsonAsync(app, await client.GetAsync(Candidates(stream.Id, 2027))))
            .EnumerateArray().Select(c => c.GetProperty("projectId").GetInt32()).ToList();
        Assert.DoesNotContain(s.ProjectId, next);

        // Парний «дозволено»: рік проєкту — підпис 2027 при датах 2026 — запис на 2027 проходить (правило міграції 4f).
        await ExecuteAsync($"UPDATE doc.Project SET [Year] = 2027 WHERE Id = {s.ProjectId}");
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2027), new { projectId = s.ProjectId, reason = Why }));
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId, reason = Why }));
        Assert.Equal(2L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {stream.Id} AND ProjectId = {s.ProjectId}"));

        // Запис на невидимий проєкт у переліку — без Id і коду.
        await ExecuteAsync($"INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId) VALUES ({stream.Id}, 2025, {hidden})");
        var list = await JsonAsync(app, await client.GetAsync(Years(stream.Id)));
        var foreign = list.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("year").GetInt32() == 2025);
        Assert.Equal(JsonValueKind.Null, foreign.GetProperty("projectId").ValueKind);
        Assert.Equal(JsonValueKind.Null, foreign.GetProperty("projectCode").ValueKind);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Рік_із_погодженими_місяцями_не_видаляється_й_не_заміняється()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Read);
        var other = await OtherProjectAsync(s, GrantLevel.Read);
        var stream = await StreamAsync(s.Tag, "A");
        await ExecuteAsync(
            $"""
            INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId) VALUES ({stream.Id}, 2026, {s.ProjectId});
            INSERT calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, SourceRows, ResultRows, ApprovedAt, ApprovedByUserId)
            VALUES ({stream.Id}, 202603, {(byte)CalcSubjectPeriodStatus.Approved}, 0, 0, SYSUTCDATETIME(), NULL),
                   ({stream.Id}, 202604, {(byte)CalcSubjectPeriodStatus.Open}, 0, 0, NULL, NULL),
                   ({stream.Id}, 202703, {(byte)CalcSubjectPeriodStatus.Approved}, 0, 0, SYSUTCDATETIME(), NULL)
            """);

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        var list = await JsonAsync(app, await client.GetAsync(Years(stream.Id)));
        Assert.Equal(1, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("approvedMonths").GetInt32());

        var refused = await RemoveAsync(client, Year(stream.Id, 2026));
        var body = await refused.Content.ReadAsStringAsync();
        await AssertErrorAsync(refused, HttpStatusCode.Conflict, "ECR-CALC-0409", ApprovedKey);
        var details = JsonDocument.Parse(body).RootElement;
        Assert.Equal(("2026", "1", "202603"), (
            details.GetProperty("year").GetString(), details.GetProperty("count").GetString(), details.GetProperty("periods").GetString()));

        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other, reason = Why }),
            HttpStatusCode.Conflict, "ECR-CALC-0409", ApprovedKey);
        Assert.Equal(s.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Той самий проєкт — не зміна: повтор проходить і на погодженому році.
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId, reason = Why }));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Парний «дозволено»: місяць повернуто в роботу — той самий запис видаляється (погоджений 2027 рік не заважає).
        await ExecuteAsync(
            $"UPDATE calc.CalcSubjectPeriod SET Status = {(byte)CalcSubjectPeriodStatus.Open}, ApprovedAt = NULL WHERE CalcSubjectId = {stream.Id} AND PeriodKey = 202603");
        var removed = await JsonAsync(app, await RemoveAsync(client, Year(stream.Id, 2026)));
        Assert.Empty(removed.GetProperty("items").EnumerateArray());
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Remove")));
    }

    /// <summary>
    /// Рішення власника: причина зміни ОБОВ'ЯЗКОВА для додавання, заміни й видалення запису року — без неї 422 і нічого не
    /// змінено; причина (обрізана з країв) іде в <c>ChangeReason</c> журналу. Перевіряється до читання стану: повтор того
    /// самого проєкту й видалення відсутнього запису без причини — та сама 422, а з причиною — без змін і без журналу.
    /// </summary>
    /// <remarks>
    /// Мутація (локально): у <c>CalcSubjectService.RequireReason</c> приймати порожню причину — цей тест червоний (перший же
    /// PUT без причини дає 200).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Причина_обов_язкова_для_додавання_заміни_й_видалення_й_іде_в_журнал()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Read);
        var other = await OtherProjectAsync(s, GrantLevel.Read);
        var stream = await StreamAsync(s.Tag, "R");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);
        var rows = $"SELECT COUNT(*) FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {stream.Id}";

        async Task RefusedAsync(HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync();
            await AssertErrorAsync(response, HttpStatusCode.UnprocessableEntity, "ECR-REQ-0422", ReasonKey);
            var details = JsonDocument.Parse(body).RootElement;
            Assert.Equal(("400", "reason"), (details.GetProperty("max").GetString(), details.GetProperty("field").GetString()));
        }

        // Додавання: без причини, з порожньою, із задовгою — ні.
        await RefusedAsync(await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId }));
        await RefusedAsync(await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId, reason = "   " }));
        await RefusedAsync(await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId, reason = new string('x', 401) }));
        Assert.Equal(0L, await ScalarAsync(rows));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Парний «дозволено»: рівно 400 символів — так; причина в журналі без пробілів з країв.
        var longest = new string('x', 400);
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = s.ProjectId, reason = $" {longest} " }));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Set") + $" AND ChangeReason = N'{longest}' AND ChangedByUserId = {s.UserId}"));

        // Заміна: без причини — ні, запис той самий; з причиною — так.
        await RefusedAsync(await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other }));
        Assert.Equal(s.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other, reason = "Документи року перенесено" }));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Set") + " AND ChangeReason = N'Документи року перенесено'"));

        // Повтор того самого проєкту: без причини — та сама 422 (відповідь не залежить від стану); з причиною — без змін і без журналу.
        await RefusedAsync(await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other }));
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other, reason = "Повтор" }));
        Assert.Equal(2L, await ScalarAsync(AuditCount(stream.Id)));

        // Видалення: без тіла, з порожнім тілом, з порожньою причиною — ні; запис на місці.
        await RefusedAsync(await client.DeleteAsync(Year(stream.Id, 2026)));
        await RefusedAsync(await RemoveAsync(client, Year(stream.Id, 2026), reason: null));
        await RefusedAsync(await RemoveAsync(client, Year(stream.Id, 2026), reason: " "));
        Assert.Equal(other, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(2L, await ScalarAsync(AuditCount(stream.Id)));

        _ = await JsonAsync(app, await RemoveAsync(client, Year(stream.Id, 2026), " Рік заведено помилково "));
        Assert.Equal(0L, await ScalarAsync(rows));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Remove") + $" AND ChangeReason = N'Рік заведено помилково' AND ChangedByUserId = {s.UserId}"));

        // Видалення відсутнього запису: без причини — 422, з причиною — без змін і без журналу.
        await RefusedAsync(await client.DeleteAsync(Year(stream.Id, 2026)));
        _ = await JsonAsync(app, await RemoveAsync(client, Year(stream.Id, 2026)));
        Assert.Equal(3L, await ScalarAsync(AuditCount(stream.Id)));
    }

    /// <summary>
    /// Рішення власника: «система дозволяє створювати багато проєктів, вони як група з правилом обмеження по часу» — на рік
    /// підходить кілька проєктів. Перелік для вибору показує ВСІ, що підходять за часом (і видимі, не в архіві), і кожен із
    /// них сервер приймає; проєкт іншого року — ні в переліку, ні в записі.
    /// </summary>
    /// <remarks>
    /// Мутація (локально): у <c>ListSourceYearCandidatesAsync</c> віддавати лише перший проєкт року (<c>.Take(1)</c>) —
    /// цей тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Кандидатів_на_рік_кілька_перелік_показує_всі_проєкти_що_підходять_за_часом()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Read);
        var second = await OtherProjectAsync(s, GrantLevel.Read);
        var crossing = await OtherProjectAsync(s, GrantLevel.Read);
        var next = await OtherProjectAsync(s, GrantLevel.Read);

        // Третій проєкт перетинає межу року (липень 2025 — червень 2026): підходить і 2025, і 2026. Четвертий — лише 2027.
        await ExecuteAsync(
            $"""
            UPDATE doc.Project SET PeriodStart = '2025-07-01', PeriodEnd = '2026-06-30', [Year] = NULL WHERE Id = {crossing};
            UPDATE doc.Project SET PeriodStart = '2027-01-01', PeriodEnd = '2027-12-31', [Year] = NULL WHERE Id = {next};
            """);
        var stream = await StreamAsync(s.Tag, "C");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        async Task<List<int>> CandidatesAsync(int year)
            => [.. (await JsonAsync(app, await client.GetAsync(Candidates(stream.Id, year)))).EnumerateArray().Select(c => c.GetProperty("projectId").GetInt32())];

        var mine = new[] { s.ProjectId, second, crossing, next };
        Assert.Equal(
            new[] { s.ProjectId, second, crossing }.Order(),
            (await CandidatesAsync(2026)).Intersect(mine).Order());
        Assert.Equal([crossing], (await CandidatesAsync(2025)).Intersect(mine));
        Assert.Equal([next], (await CandidatesAsync(2027)).Intersect(mine));

        // Кожного кандидата року сервер приймає: два різні потоки-сусіди не потрібні — проєкт року просто заміняється.
        foreach (var projectId in new[] { s.ProjectId, second, crossing })
        {
            _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId, reason = Why }));
            Assert.Equal(projectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        }

        // Проєкт 2027 року на 2026 рік — ні.
        await AssertErrorAsync(
            await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = next, reason = Why }),
            HttpStatusCode.UnprocessableEntity, "ECR-CALC-0422", "err.ECR-CALC-0422.calcSubjectSourceYearMismatch");
        Assert.Equal(crossing, await ScalarAsync(ProjectOf(stream.Id, 2026)));
    }

    /// <summary>
    /// Гонка двох перших записів на той самий рік: обидва запити читають «запису немає», другого відбиває первинний ключ
    /// <c>PK_CalcSubjectSourceProject</c> — відповідь 409 <c>calcSubjectSourceYearConcurrent</c>, а не сирий виняток бази
    /// (500); запис переможця на місці, журналу переможеного немає; повтор уже бачить запис і заміняє проєкт.
    /// </summary>
    /// <remarks>
    /// Гонку відтворено детерміновано: «переможець» — відкрита транзакція тесту з уже вставленим рядком (RCSI: запит його
    /// ще не бачить і йде вставляти, чекаючи на блок ключа); транзакція комітиться, щойно сервер бази показує, що запит
    /// чекає саме на неї. Мутація (локально): прибрати <c>catch</c> у <c>CalcSubjectStore.SetSourceYearAsync</c> — 500.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Програш_гонки_двох_перших_записів_року_дає_409_а_не_500()
    {
        var s = await ArrangeAsync(Manager, GrantLevel.Read);
        var other = await OtherProjectAsync(s, GrantLevel.Read);
        var stream = await StreamAsync(s.Tag, "G");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        HttpResponseMessage lost;
        await using (var winner = new SqlConnection(sql.ConnectionString))
        {
            await winner.OpenAsync();
            await using var transaction = (SqlTransaction)await winner.BeginTransactionAsync();
            await using (var insert = winner.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText =
                    $"INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId) VALUES ({stream.Id}, 2026, {s.ProjectId}); SELECT @@SPID;";
                var spid = Convert.ToInt32(await insert.ExecuteScalarAsync(), CultureInfo.InvariantCulture);

                var pending = client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other, reason = Why });

                // Чекаємо, поки вставка запиту стане в чергу за блоком переможця (інакше запит просто побачив би готовий запис).
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (await ScalarAsync($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {spid}") == 0)
                {
                    Assert.False(pending.IsCompleted, "Запит завершився, не дочекавшись блоку переможця: гонку не відтворено.");
                    Assert.True(DateTime.UtcNow < deadline, "Запит не став у чергу за блоком переможця за 30 с.");
                    await Task.Delay(50);
                }

                await transaction.CommitAsync();
                lost = await pending;
            }
        }

        var body = await lost.Content.ReadAsStringAsync();
        await AssertErrorAsync(lost, HttpStatusCode.Conflict, "ECR-CALC-0409", ConcurrentKey);
        Assert.Equal("2026", JsonDocument.Parse(body).RootElement.GetProperty("year").GetString());
        Assert.Equal(s.ProjectId, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Повтор: запис уже видно — звичайна заміна проєкту.
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, 2026), new { projectId = other, reason = Why }));
        Assert.Equal(other, await ScalarAsync(ProjectOf(stream.Id, 2026)));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Set")));
    }

    /// <summary>
    /// ✎ project-window (рішення власника 14.12 «закрите вікно блокує все однаково»), наскрізно за HTTP: проєкт-власник
    /// місяця під суворими правилами потоків поза вікном — заміна й видалення запису року та запуск розрахунку місяця
    /// відповідають 409 з окремими ключами (у деталях — проєкт і місяць); вікно продовжено — заміна проходить.
    /// </summary>
    /// <remarks>
    /// Решта випадків (старі правила, автоматичні шляхи, додавання, продовження для запуску) — службами застосунку з
    /// керованим годинником: <c>CalcSubjectClosedWindowSqlTests</c>. Мутація (локально): прибрати
    /// <c>RequireOpenWindowOfYearAsync</c> із <c>CalcSubjectService.SetSourceYearAsync</c> — перший же PUT дає 200.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Закрите_вікно_проєкту_під_суворими_правилами_дає_409_для_запису_року_й_запуску()
    {
        var s = await ArrangeAsync([.. Manager, "Calculation.Recalculate"], GrantLevel.Read);
        var other = await OtherProjectAsync(s, GrantLevel.Read);

        // Проєкт — один місяць три роки тому з власним зміщенням 45 днів: вікно давно закрите. Суворі правила ввімкнено.
        var today = DateTime.UtcNow.Date;
        var first = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-36);
        var (year, key) = (first.Year, (first.Year * 100) + first.Month);
        var stream = await StreamAsync(s.Tag, "X");
        await ExecuteAsync(
            $"""
            UPDATE doc.Project
               SET PeriodStart = '{first:yyyy-MM-dd}', PeriodEnd = '{first.AddMonths(1).AddDays(-1):yyyy-MM-dd}', [Year] = NULL,
                   WindowOffsetDays = 45, TimeZoneId = N'UTC', StreamEnforcement = {(byte)StreamEnforcement.Enforced}, Status = {(byte)ProjectStatus.Active}
             WHERE Id = {s.ProjectId};
            UPDATE doc.Project SET [Year] = {year} WHERE Id = {other};
            INSERT calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays) VALUES ({stream.Id}, {s.ProjectId}, 0, 0);
            INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId) VALUES ({stream.Id}, {year}, {s.ProjectId});
            """);
        var projectCode = await TextAsync($"SELECT Code FROM doc.Project WHERE Id = {s.ProjectId}");

        using var app = new EcrApiFactory(sql);
        var client = await SignInAsync(app, s.UserName);

        const string YearClosedKey = "err.ECR-CALC-0409.calcSubjectSourceYearWindowClosed";
        var replace = await client.PutAsJsonAsync(Year(stream.Id, year), new { projectId = other, reason = Why });
        var body = await replace.Content.ReadAsStringAsync();
        await AssertErrorAsync(replace, HttpStatusCode.Conflict, "ECR-CALC-0409", YearClosedKey);
        var details = JsonDocument.Parse(body).RootElement;
        Assert.Equal(
            (stream.Code, year.ToString(CultureInfo.InvariantCulture), projectCode, "1", key.ToString(CultureInfo.InvariantCulture)),
            (details.GetProperty("code").GetString(), details.GetProperty("year").GetString(), details.GetProperty("projectCode").GetString(),
                details.GetProperty("count").GetString(), details.GetProperty("periods").GetString()));

        await AssertErrorAsync(await RemoveAsync(client, Year(stream.Id, year)), HttpStatusCode.Conflict, "ECR-CALC-0409", YearClosedKey);
        Assert.Equal(s.ProjectId, await ScalarAsync(ProjectOf(stream.Id, year)));
        Assert.Equal(0L, await ScalarAsync(AuditCount(stream.Id)));

        // Запуск розрахунку цього місяця — 409 зі своїм ключем; задачі й прогону немає.
        var run = await client.PostAsync(new Uri($"/api/v1/calc-subjects/{stream.Id}/periods/{key}/run", UriKind.Relative), null);
        body = await run.Content.ReadAsStringAsync();
        await AssertErrorAsync(run, HttpStatusCode.Conflict, "ECR-CALC-0409", "err.ECR-CALC-0409.calcSubjectRunWindowClosed");
        details = JsonDocument.Parse(body).RootElement;
        Assert.Equal(
            (stream.Code, key.ToString(CultureInfo.InvariantCulture), projectCode),
            (details.GetProperty("code").GetString(), details.GetProperty("periodKey").GetString(), details.GetProperty("projectCode").GetString()));
        Assert.Equal(0L, await ScalarAsync($"SELECT COUNT(*) FROM calc.CalculationRun WHERE CalcSubjectId = {stream.Id}"));

        // Парний «дозволено»: адміністратор продовжив вікно (власне зміщення) — та сама заміна проходить.
        await ExecuteAsync($"UPDATE doc.Project SET WindowOffsetDays = 3650 WHERE Id = {s.ProjectId}");
        _ = await JsonAsync(app, await client.PutAsJsonAsync(Year(stream.Id, year), new { projectId = other, reason = Why }));
        Assert.Equal(other, await ScalarAsync(ProjectOf(stream.Id, year)));
        Assert.Equal(1L, await ScalarAsync(AuditCount(stream.Id, "Set")));
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    /// <summary><c>DELETE</c> із причиною в тілі; <paramref name="reason"/> <c>null</c> — тіло без причини.</summary>
    private static Task<HttpResponseMessage> RemoveAsync(HttpClient client, Uri uri, string? reason = Why)
        => client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, uri) { Content = JsonContent.Create(new { reason }) });

    private static Uri Years(int subjectId) => new($"/api/v1/calc-subjects/{subjectId}/source-projects", UriKind.Relative);

    private static Uri Year(int subjectId, int year) => new($"/api/v1/calc-subjects/{subjectId}/source-projects/{year}", UriKind.Relative);

    private static Uri Candidates(int subjectId, int year)
        => new($"/api/v1/calc-subjects/{subjectId}/source-projects/{year}/candidates", UriKind.Relative);

    private static string ProjectOf(int subjectId, int year)
        => $"SELECT ProjectId FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = {subjectId} AND [Year] = {year}";

    private static string AuditCount(int subjectId, string? operation = null)
        => $"SELECT COUNT(*) FROM aud.StructureChange WHERE EntityType = N'CalcSubjectSourceProject' AND EntityId = {subjectId}"
           + (operation is null ? string.Empty : $" AND Operation = N'{operation}'");

    /// <summary>Потік із методологією, без прив'язок до проєктів.</summary>
    private async Task<(int Id, string Code)> StreamAsync(string tag, string prefix)
    {
        int dataSourceId, entityId, methodologyId;
        await using (var db = Context())
        {
            var source = new DataSource(
                EcrCode.Create($"SY{prefix}_{tag}"), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            var m = new Methodology(EcrCode.Create($"SYM{prefix}_{tag}"), Name("stream"));
            db.Methodologies.Add(m);
            await db.SaveChangesAsync();
            var entity = new SourceEntity(source.Id, $"VIEW_{prefix}_{tag}", RegistrySourceKind.External, SourceEntityKind.TemplateView);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            (dataSourceId, entityId, methodologyId) = (source.Id, entity.Id, m.Id);
        }

        var code = $"SY{prefix}_{tag}";
        var id = (int)await ScalarAsync(
            $"""
            INSERT calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, MethodologyId, Grain, SourceProjectId, SourceEntityId, EventIdColumn)
            VALUES (N'{code}', N'{code}', {dataSourceId}, N'', N'EFID', {methodologyId}, 1, NULL, {entityId}, N'EFID');
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """);
        return (id, code);
    }

    /// <summary>Другий проєкт будівника (той самий 2026 рік); <paramref name="level"/> — грант ролі сценарію, <c>null</c> — жодного.</summary>
    private async Task<int> OtherProjectAsync(Scenario s, GrantLevel? level)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();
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
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();

        await using var db = Context();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var userName = $"sy_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"SY_{Guid.NewGuid():N}"[..24]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Source years" }));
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

    private async Task<string> TextAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? string.Empty;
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
