// tests/Ecr.Api.Tests/MonthColumnRoleLeakApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Q-17, умови вмикання прапора: роль, звужена ПЕРІОДОМ j, не бачить і не змінює через ЖОДЕН канал значення, що належать
/// власнику поза її областю (M{m}, m≠j — екземпляр періоду m; введені не-місячні — якір року), і не створює/видаляє
/// рядки, що належать якорю поза областю. Усе наскрізно через справжній Api (<c>Collection:MonthColumnRouting</c> = true).
/// </summary>
[Collection("SqlServer")]
public sealed class MonthColumnRoleLeakApiTests(SqlServerFixture sql)
{
    private const string Password = "Month-Role-Leak-Q17!";
    private const string FlagVariable = "ECR_Collection__MonthColumnRouting";
    private const int Oct = 202610;

    private const decimal NovSecret = 7777771m;
    private const decimal AnchorSecret = 7777772m;
    private const decimal HistorySecret = 7777773m;
    private const decimal OwnVisible = 1234m;

    private static readonly DateTime Now = new(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc);

    // ── (1) права на рядок: рядок належить якорю ──

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Роль_лише_на_жовтень_не_створює_і_не_видаляє_рядок_якоря_січня()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        var (app, scoped) = await BootAsync(s, s.UserName, flag: true).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;

        using var create = await scoped.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId = s.Doc.TableInstanceId, rowKey = "LEAKROW" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Empty(await LiveRowCountAsync(s, "LEAKROW").ConfigureAwait(true));

        using var delete = await scoped.DeleteAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/rows/{s.RowKey}", UriKind.Relative))
            .ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.NotEmpty(await LiveRowCountAsync(s, s.RowKey).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Роль_з_областю_січень_жовтень_створює_і_видаляє_рядок()
    {
        var s = await ArrangeAsync(from: 202601, to: Oct).ConfigureAwait(true);
        var (app, scoped) = await BootAsync(s, s.UserName, flag: true).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;

        using var create = await scoped.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId = s.Doc.TableInstanceId, rowKey = "OKROW" }).ConfigureAwait(true);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal(3, (await LiveRowCountAsync(s, "OKROW").ConfigureAwait(true)).Count);

        using var delete = await scoped.DeleteAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/rows/OKROW", UriKind.Relative))
            .ConfigureAwait(true);
        Assert.True(delete.StatusCode == HttpStatusCode.OK, await delete.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Empty(await LiveRowCountAsync(s, "OKROW").ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Прапор_вимкнено_роль_лише_на_жовтень_створює_рядок_у_своєму_екземплярі_як_раніше()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        var (app, scoped) = await BootAsync(s, s.UserName, flag: false).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;

        using var create = await scoped.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId = s.Doc.TableInstanceId, rowKey = "OLDROW" }).ConfigureAwait(true);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync().ConfigureAwait(true));
        Assert.Equal([Oct], (await LiveRowCountAsync(s, "OLDROW").ConfigureAwait(true)).Select(r => r).ToList());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Прапор_вимкнено_роль_лише_на_жовтень_видаляє_рядок_свого_екземпляра_без_відмови_якоря()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        var (app, scoped) = await BootAsync(s, s.UserName, flag: false).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;

        using var create = await scoped.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId = s.Doc.TableInstanceId, rowKey = "OLDDEL" }).ConfigureAwait(true);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync().ConfigureAwait(true));

        using var delete = await scoped.DeleteAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/rows/OLDDEL", UriKind.Relative))
            .ConfigureAwait(true);
        var body = await delete.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(delete.StatusCode == HttpStatusCode.OK, body);
        Assert.DoesNotContain("deleteRowAnchorPeriod", body, StringComparison.Ordinal);
        Assert.Empty(await LiveRowCountAsync(s, "OLDDEL").ConfigureAwait(true));
    }

    // ── (2) експорт: csv/json не віддають значення власників поза областю ──

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Експорт_жовтня_не_віддає_M11_листопада_і_якір_січня_поза_областю_ролі(string format)
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        await PutAsync(s, 202611, "M11", NovSecret).ConfigureAwait(true);
        await PutAsync(s, 202601, "PLAIN", AnchorSecret).ConfigureAwait(true);
        await PutAsync(s, Oct, "M10", OwnVisible).ConfigureAwait(true);
        var (app, scoped) = await BootAsync(s, s.UserName, flag: true).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;

        var text = await ExportTextAsync(app, scoped, s, format).ConfigureAwait(true);
        Assert.Contains(OwnVisible.ToString(CultureInfo.InvariantCulture), text, StringComparison.Ordinal);
        Assert.DoesNotContain(Digits(NovSecret), text, StringComparison.Ordinal);
        Assert.DoesNotContain(Digits(AnchorSecret), text, StringComparison.Ordinal);

        // Регресія: користувач без звуження бачить усе.
        var (app2, admin) = await BootAsync(s, s.AdminName, flag: true).ConfigureAwait(true);
        using var _c = app2;
        using var _d = admin;
        var full = await ExportTextAsync(app2, admin, s, format).ConfigureAwait(true);
        Assert.Contains(Digits(NovSecret), full, StringComparison.Ordinal);
        Assert.Contains(Digits(AnchorSecret), full, StringComparison.Ordinal);
    }

    // ── (3) історія комірки: журнал не віддає значення власника поза областю ──

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Історія_комірки_M11_не_віддає_значення_листопада_ролі_лише_на_жовтень()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        var (appAdmin, admin) = await BootAsync(s, s.AdminName, flag: true).ConfigureAwait(true);
        using var _a = appAdmin;
        using var _b = admin;
        var ok = await PatchAsync(admin, s, ("M11", HistorySecret)).ConfigureAwait(true);
        Assert.True(ok.Status == HttpStatusCode.OK, $"{(int)ok.Status}\n{ok.Body}\n{appAdmin.ErrorsText}");

        var (app, scoped) = await BootAsync(s, s.UserName, flag: true).ConfigureAwait(true);
        using var _c = app;
        using var _d = scoped;

        var from = Uri.EscapeDataString(DateTime.UtcNow.AddDays(-1).ToString("O", CultureInfo.InvariantCulture));
        var to = Uri.EscapeDataString(DateTime.UtcNow.AddMinutes(5).ToString("O", CultureInfo.InvariantCulture));
        using var response = await scoped.GetAsync(new Uri(
            $"/api/v1/audit/cells?from={from}&to={to}&limit=50&documentId={s.Doc.DocumentId}&rowKey={s.RowKey}&columnDefId={s.ColumnIds["M11"]}",
            UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.DoesNotContain(Digits(HistorySecret), body, StringComparison.Ordinal);
    }

    // ── (4) порівняння версій: збережений зріз (до прапора) містить усі колонки, роль бачить лише свої ──

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Порівняння_версій_жовтня_не_віддає_колонки_інших_власників_ролі_лише_на_жовтень()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        var rowId = s.Doc.RowIds[0];
        string[] aliases = ["M1", "M9", "M10", "M11", "M12", "PLAIN"];

        // Зріз подання, зроблений до прапора: усі колонки в екземплярі жовтня (старі значення 1..).
        await using (var db = s.Builder.CreateContext())
        {
            foreach (var alias in aliases)
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(Oct), rowId, s.ColumnIds[alias]), s.Doc.TableDefId,
                    new CellValueData { ValueNumeric = 1m }));
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var versionId = await SnapshotOctAsync(s).ConfigureAwait(true);

        var secrets = new Dictionary<string, decimal>
        {
            ["M1"] = 8800001m, ["M9"] = 8800009m, ["M10"] = OwnVisible, ["M11"] = 8800011m, ["M12"] = 8800012m,
            ["PLAIN"] = 8800099m,
        };
        // Q-17.fix (B3): поточний стан — ЛОГІЧНИЙ (значення живуть у власників: M1 і не-місячна PLAIN - січень-якір,
        // M11 - листопад, M10 - жовтень); колонки M9/M12 власника не мають (екземплярів нема) - їхній поточний стан порожній.
        await using (var db = s.Builder.CreateContext())
        {
            var own = await db.CellValues.SingleAsync(c =>
                c.TableRowId == rowId && c.ColumnDefId == s.ColumnIds["M10"]).ConfigureAwait(true);
            own.Apply(new CellValueData { ValueNumeric = secrets["M10"] });
            foreach (var (alias, owner) in new[] { ("M1", s.January), ("PLAIN", s.January), ("M11", s.November) })
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(owner == s.January ? 202601 : 202611), owner.RowIds[0], s.ColumnIds[alias]),
                    s.Doc.TableDefId, new CellValueData { ValueNumeric = secrets[alias] }));
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var (app, scoped) = await BootAsync(s, s.UserName, flag: true).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;
        var (app2, admin) = await BootAsync(s, s.AdminName, flag: true).ConfigureAwait(true);
        using var _c = app2;
        using var _d = admin;
        var full = await CompareAsync(admin, s, versionId).ConfigureAwait(true);
        foreach (var alias in new[] { "M1", "M10", "M11", "PLAIN" })
        {
            Assert.True(full.Contains(Digits(secrets[alias]), StringComparison.Ordinal), $"{alias}: {full}");
        }

        var narrow = await CompareAsync(scoped, s, versionId).ConfigureAwait(true);
        Assert.True(
            narrow.Contains(OwnVisible.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal), narrow);
        foreach (var alias in aliases.Where(a => a != "M10"))
        {
            Assert.DoesNotContain(Digits(secrets[alias]), narrow, StringComparison.Ordinal);
            Assert.DoesNotContain($"\"{s.ColumnCodes[alias]}\"", narrow, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Прапор_вимкнено_порівняння_версій_не_маскує_колонок_ні_ролі_ні_адміну()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        var rowId = s.Doc.RowIds[0];
        string[] aliases = ["M1", "M9", "M10", "M11", "M12", "PLAIN"];

        await using (var db = s.Builder.CreateContext())
        {
            foreach (var alias in aliases)
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(Oct), rowId, s.ColumnIds[alias]), s.Doc.TableDefId,
                    new CellValueData { ValueNumeric = 1m }));
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var versionId = await SnapshotOctAsync(s).ConfigureAwait(true);
        var secrets = aliases.Select((a, i) => (Alias: a, Value: 8810001m + i)).ToDictionary(x => x.Alias, x => x.Value);
        await using (var db = s.Builder.CreateContext())
        {
            foreach (var alias in aliases)
            {
                var cell = await db.CellValues.SingleAsync(c =>
                    c.TableRowId == rowId && c.ColumnDefId == s.ColumnIds[alias]).ConfigureAwait(true);
                cell.Apply(new CellValueData { ValueNumeric = secrets[alias] });
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var (app, scoped) = await BootAsync(s, s.UserName, flag: false).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;
        var (app2, admin) = await BootAsync(s, s.AdminName, flag: false).ConfigureAwait(true);
        using var _c = app2;
        using var _d = admin;

        var narrow = await CompareAsync(scoped, s, versionId).ConfigureAwait(true);
        var full = await CompareAsync(admin, s, versionId).ConfigureAwait(true);
        foreach (var alias in aliases)
        {
            Assert.True(full.Contains(Digits(secrets[alias]), StringComparison.Ordinal), $"admin {alias}: {full}");
        }

        // The comparison of a month shows a role the columns the grid of that month shows it, no more and no fewer. With the switch off
        // the grid of October shows all columns kept in October's table.
        var grid = await scoped.GetStringAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}", UriKind.Relative)).ConfigureAwait(true);
        foreach (var alias in aliases)
        {
            Assert.True(grid.Contains(Digits(secrets[alias]), StringComparison.Ordinal), $"grid {alias}: {grid}");
            Assert.True(narrow.Contains(Digits(secrets[alias]), StringComparison.Ordinal), $"role {alias}: {narrow}");
        }
    }

    // ── (4b) B3 (QA2): «подання без правок -> поточний стан» = 0 змін, бо обидві сторони читають ВЛАСНИКІВ ──

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Подання_без_правок_порівняння_з_поточним_станом_0_змін_для_повної_і_звуженої_ролі_а_зміна_власника_рівно_1()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        // Значення живуть у власників (копій в екземплярі жовтня немає): M11 - листопад, PLAIN - якір січня, M10 - жовтень.
        await PutAsync(s, 202611, "M11", NovSecret).ConfigureAwait(true);
        await PutAsync(s, 202601, "PLAIN", AnchorSecret).ConfigureAwait(true);
        await PutAsync(s, Oct, "M10", OwnVisible).ConfigureAwait(true);

        var (app, scoped) = await BootAsync(s, s.UserName, flag: true).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;
        var (app2, admin) = await BootAsync(s, s.AdminName, flag: true).ConfigureAwait(true);
        using var _c = app2;
        using var _d = admin;

        // Зріз подання - як у SubmitSheetHandler: маршрутизований ICellStore (значення власників).
        var versionId = await SnapshotRoutedAsync(app2, s).ConfigureAwait(true);

        var fullBefore = await CompareCountsAsync(admin, s, versionId).ConfigureAwait(true);
        Assert.Equal(0, fullBefore.Changes);
        var narrowBefore = await CompareCountsAsync(scoped, s, versionId).ConfigureAwait(true);
        Assert.Equal(0, narrowBefore.Changes);

        // Зміна значення ВЛАСНИКА (M11 листопада) -> рівно одна зміна для повної ролі; звужена роль її не бачить.
        await using (var db = s.Builder.CreateContext())
        {
            var cell = await db.CellValues.SingleAsync(c =>
                c.TableRowId == s.November.RowIds[0] && c.ColumnDefId == s.ColumnIds["M11"]).ConfigureAwait(true);
            cell.Apply(new CellValueData { ValueNumeric = NovSecret + 1m });
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var fullAfter = await CompareCountsAsync(admin, s, versionId).ConfigureAwait(true);
        Assert.Equal(1, fullAfter.Changes);
        var narrowAfter = await CompareCountsAsync(scoped, s, versionId).ConfigureAwait(true);
        Assert.Equal(0, narrowAfter.Changes);
    }

    // ── (4c) валідація: правило з чужою M{m} спрацьовує по значенню ВЛАСНИКА, повідомлення без значень поза областю ──

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Правило_з_M11_листопада_спрацьовує_по_власнику_а_відповідь_ролі_лише_на_жовтень_без_значення()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        await PutAsync(s, Oct, "M10", 1000m).ConfigureAwait(true);
        await PutAsync(s, 202611, "M11", NovSecret).ConfigureAwait(true);

        // F334: October answers for a rule that reads a number of October too; a rule over November alone is left to November.
        const string ruleCode = "Q17M11LIM";
        const string novemberCode = "Q17ONLYNOV";
        await using (var db = s.Builder.CreateContext())
        {
            foreach (var (code, limit) in new[] { (ruleCode, $"[{s.ColumnCodes["M10"]}]"), (novemberCode, "1000") })
            {
                db.ValidationRules.Add(new ValidationRule(
                    s.Doc.TableDefId, EcrCode.Create(code), ValidationSeverity.Error, scope: 1,
                    $"[{s.ColumnCodes["M11"]}] <= {limit}",
                    new LocalizedText(new Dictionary<string, string> { ["en"] = $"{code} exceeded" })));
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var (app2, admin) = await BootAsync(s, s.AdminName, flag: true).ConfigureAwait(true);
        using var _c = app2;
        using var _d = admin;
        var fullBody = await ValidateAsync(admin, s).ConfigureAwait(true);
        Assert.Contains(ruleCode, fullBody, StringComparison.Ordinal);
        Assert.DoesNotContain(novemberCode, fullBody, StringComparison.Ordinal);
        Assert.Contains(novemberCode, await ValidateAsync(admin, s, 202611).ConfigureAwait(true), StringComparison.Ordinal);

        var (app, scoped) = await BootAsync(s, s.UserName, flag: true).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;
        var narrowBody = await ValidateAsync(scoped, s).ConfigureAwait(true);
        Assert.DoesNotContain(Digits(NovSecret), narrowBody, StringComparison.Ordinal);
        Assert.DoesNotContain(Digits(NovSecret), fullBody, StringComparison.Ordinal);
        Assert.DoesNotContain(novemberCode, narrowBody, StringComparison.Ordinal);

        // November itself, asked by the role of October, whether refused or answered.
        using var november = await scoped.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/validate", UriKind.Relative), new { periodKey = 202611 }).ConfigureAwait(true);
        var novemberBody = await november.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.DoesNotContain(novemberCode, novemberBody, StringComparison.Ordinal);
        Assert.DoesNotContain(Digits(NovSecret), novemberBody, StringComparison.Ordinal);
    }

    /// <summary>F334: a rule over November alone stops November. The stored check and the submission of October say nothing of it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task A_rule_over_another_month_is_told_in_that_month_by_the_stored_check_and_the_submission()
    {
        const int nov = 202611;
        const string ruleCode = "Q17NOVSTORED";
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        await PutAsync(s, nov, "M11", NovSecret).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            db.ValidationRules.Add(new ValidationRule(
                s.Doc.TableDefId, EcrCode.Create(ruleCode), ValidationSeverity.Error, scope: 1, $"[{s.ColumnCodes["M11"]}] <= 1000",
                new LocalizedText(new Dictionary<string, string> { ["en"] = $"{ruleCode} exceeded" })));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var (app2, admin) = await BootAsync(s, s.AdminName, flag: true).ConfigureAwait(true);
        using var _c = app2;
        using var _d = admin;
        var (app, scoped) = await BootAsync(s, s.UserName, flag: true).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;

        // Both months are checked by a reader of both, so the stored checks hold all there is.
        await ValidateAsync(admin, s).ConfigureAwait(true);
        await ValidateAsync(admin, s, nov).ConfigureAwait(true);
        var owner = await StoredAsync(admin, nov).ConfigureAwait(true);
        Assert.True(owner.Body.Contains(ruleCode, StringComparison.Ordinal), $"{(int)owner.Status} {owner.Body}");
        var october = await StoredAsync(scoped, Oct).ConfigureAwait(true);
        Assert.True(october.Status == HttpStatusCode.OK, $"{(int)october.Status} {october.Body}");
        Silent(october.Body);
        Silent((await StoredAsync(scoped, nov).ConfigureAwait(true)).Body);

        Silent((await SubmitAsync(scoped, nov).ConfigureAwait(true)).Body);
        var submitted = await SubmitAsync(scoped, Oct).ConfigureAwait(true);
        Assert.True(submitted.Status == HttpStatusCode.NoContent, $"{(int)submitted.Status} {submitted.Body}");
        var refused = await SubmitAsync(admin, nov).ConfigureAwait(true);
        Assert.True(
            refused.Status == HttpStatusCode.UnprocessableEntity && refused.Body.Contains(ruleCode, StringComparison.Ordinal),
            $"{(int)refused.Status} {refused.Body}");

        static void Silent(string body)
        {
            Assert.DoesNotContain(ruleCode, body, StringComparison.Ordinal);
            Assert.DoesNotContain(Digits(NovSecret), body, StringComparison.Ordinal);
        }

        async Task<(HttpStatusCode Status, string Body)> StoredAsync(HttpClient client, int periodKey)
        {
            using var response = await client.GetAsync(new Uri(
                $"/api/v1/documents/{s.Doc.DocumentId}/validation?periodKey={periodKey}", UriKind.Relative)).ConfigureAwait(false);
            return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        async Task<(HttpStatusCode Status, string Body)> SubmitAsync(HttpClient client, int periodKey)
        {
            using var response = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/submit", UriKind.Relative),
                new { sheetDefId = s.Doc.SheetDefId, periodKey, acknowledgeWarnings = true }).ConfigureAwait(false);
            return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
    }

    private static async Task<string> ValidateAsync(HttpClient client, Scenario s, int periodKey = Oct)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/validate", UriKind.Relative),
            new { periodKey }).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"validate: {response.StatusCode}\n{body}");
        return body;
    }

    private static async Task<long> SnapshotRoutedAsync(EcrApiFactory app, Scenario s)
    {
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICellStore>();
        var slices = await store.ReadSlicesAsync([s.Doc.TableInstanceId], new PeriodKey(Oct), CancellationToken.None)
            .ConfigureAwait(false);
        var payload = SubmissionPayload.Write(slices.Values.SelectMany(x => x));
        await using var db = s.Builder.CreateContext();
        var userId = await db.Users.AsNoTracking().Where(u => u.UserName == s.AdminName)
            .Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var snapshot = new SubmissionSnapshot(
            s.Doc.DocumentId, s.Doc.SheetDefId, Oct, s.Doc.TemplateVersionId,
            "[]", null, null, payload, new byte[32], DateTime.UtcNow, userId);
        db.SubmissionSnapshots.Add(snapshot);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return snapshot.Id;
    }

    private static async Task<(int Changes, int Added, int Removed)> CompareCountsAsync(
        HttpClient client, Scenario s, long from)
    {
        var body = await CompareAsync(client, s, from).ConfigureAwait(false);
        var root = JsonDocument.Parse(body).RootElement;
        return (
            root.GetProperty("changes").GetArrayLength(),
            root.GetProperty("addedRows").GetArrayLength(),
            root.GetProperty("removedRows").GetArrayLength());
    }

    // ── (4d) D6 (QA3): маска області для КОЖНОЇ форми доступу, реальна маршрутизована правка власника ──

    /// <summary>
    /// Колонка власника поза областю (M11 листопада для перегляду жовтня) відсутня ПОВНІСТЮ - ні значення, ні коду
    /// колонки - у compare, зрізі й експорті для ролі-рецензента, ролі-погоджувача, звуженої ролі і виконавця
    /// передачі (EditAssignment періоду). Контроль: власник без звуження (owner) значення бачить.
    /// Правку M11 робить власник через справжній PATCH з перегляду жовтня (шлях QA3), а не прямим записом у БД.
    /// </summary>
    [Theory]
    [InlineData("owner")]
    [InlineData("reviewer")]
    [InlineData("approver")]
    [InlineData("scoped")]
    [InlineData("editAssignment")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Колонка_власника_поза_областю_відсутня_у_compare_зрізі_й_експорті_для_кожної_форми_доступу(string form)
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        var (appAdmin, admin) = await BootAsync(s, s.AdminName, flag: true).ConfigureAwait(true);
        using var _a = appAdmin;
        using var _b = admin;

        // Рядок має бути в зрізі ДО правки (інакше compare бачить його «доданим», а не зміненим).
        await PutAsync(s, Oct, "M10", OwnVisible).ConfigureAwait(true);
        await PutAsync(s, 202611, "M11", 1m).ConfigureAwait(true);

        // Зріз подання ДО правки; далі власник правит M11 (екземпляр листопада) з перегляду жовтня.
        var versionId = await SnapshotRoutedAsync(appAdmin, s).ConfigureAwait(true);
        var patched = await PatchAsync(admin, s, ("M11", NovSecret)).ConfigureAwait(true);
        Assert.True(patched.Status == HttpStatusCode.OK, $"{(int)patched.Status}\n{patched.Body}");

        var userName = form == "owner" ? s.AdminName : await CreateFormUserAsync(s, form).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, userName, flag: true).ConfigureAwait(true);
        using var _c = app;
        using var _d = client;

        var compare = await CompareAsync(client, s, versionId).ConfigureAwait(true);
        using var sliceResponse = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}", UriKind.Relative)).ConfigureAwait(true);
        var slice = await sliceResponse.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(sliceResponse.IsSuccessStatusCode, $"slice {form}: {sliceResponse.StatusCode}\n{slice}");

        var texts = new List<(string Channel, string Text)> { ("compare", compare), ("slice", slice) };
        if (form != "editAssignment")
        {
            texts.Add(("export", await ExportTextAsync(app, client, s, "json").ConfigureAwait(true)));
        }

        foreach (var (channel, text) in texts)
        {
            if (form == "owner")
            {
                Assert.True(text.Contains(Digits(NovSecret), StringComparison.Ordinal), $"контроль {channel}: {text}");
                continue;
            }

            Assert.False(text.Contains(Digits(NovSecret), StringComparison.Ordinal), $"{form}/{channel} значення: {text}");
            if (channel == "slice")
            {
                // Зріз віддає перелік колонок таблиці як структуру (заголовки), але КОМІРКИ колонки поза областю - ні:
                // у cells рядків коду M11 немає.
                foreach (var row in JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray())
                {
                    Assert.False(row.GetProperty("cells").TryGetProperty(s.ColumnCodes["M11"], out _), $"{form}/slice комірка M11: {text}");
                }

                continue;
            }

            Assert.False(text.Contains(s.ColumnCodes["M11"], StringComparison.Ordinal), $"{form}/{channel} код колонки: {text}");
        }
    }

    /// <summary>
    /// D6 (продуктовий шлях): користувач з широкою областю бачить значення власника; адмін звужує область його
    /// призначення через API (PUT /users/{id}/roles); наступний запит ТОГО Ж клієнта (та сама сесія) значення вже не
    /// віддає - сесія гасне (штамп безпеки крутиться) або відповідь замаскована. Закріплює: кеш профілю не переживає
    /// зміну області через продукт (на відміну від прямого SQL).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Звуження_області_призначення_через_API_одразу_діє_на_ту_саму_сесію()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        var (appAdmin, admin) = await BootAsync(s, s.AdminName, flag: true).ConfigureAwait(true);
        using var _a = appAdmin;
        using var _b = admin;
        await PutAsync(s, Oct, "M10", OwnVisible).ConfigureAwait(true);
        await PutAsync(s, 202611, "M11", 1m).ConfigureAwait(true);
        var versionId = await SnapshotRoutedAsync(appAdmin, s).ConfigureAwait(true);
        var patched = await PatchAsync(admin, s, ("M11", NovSecret)).ConfigureAwait(true);
        Assert.True(patched.Status == HttpStatusCode.OK, $"{(int)patched.Status}\n{patched.Body}");

        // Користувач із широкою областю (без звуження) і менеджер користувачів.
        var wideName = $"q17w_{Guid.NewGuid():N}"[..20];
        var managerName = $"q17m_{Guid.NewGuid():N}"[..20];
        string roleCode;
        int wideId;
        await using (var db = s.Builder.CreateContext())
        {
            var wide = new User(wideName, wideName, AuthProvider.Local);
            wide.SetPassword(new PasswordHasher().Hash(Password));
            var manager = new User(managerName, managerName, AuthProvider.Local);
            manager.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.AddRange(wide, manager);
            await db.SaveChangesAsync().ConfigureAwait(true);
            wideId = wide.Id;

            var role = new Role(
                EcrCode.Create($"Q17W{Guid.NewGuid():N}"[..14]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Q-17 wide" }));
            var managerRole = new Role(
                EcrCode.Create($"Q17M{Guid.NewGuid():N}"[..14]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Q-17 manager" }));
            db.Roles.AddRange(role, managerRole);
            await db.SaveChangesAsync().ConfigureAwait(true);
            roleCode = role.Code;

            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            db.RolePermissions.Add(new RolePermission(role.Id, "Document.Export"));
            db.RolePermissions.Add(new RolePermission(managerRole.Id, "Security.ManageUsers"));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, wide.Id, null));
            db.RoleAssignments.Add(new RoleAssignment(managerRole.Id, manager.Id, null));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Submit));
            // Обмежити роль проєктом може лише той, хто має на нього Manage.
            db.ResourceGrants.Add(new ResourceGrant(managerRole.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Manage));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var (appWide, wideClient) = await BootAsync(s, wideName, flag: true).ConfigureAwait(true);
        using var _c = appWide;
        using var _d = wideClient;
        var before = await CompareAsync(wideClient, s, versionId).ConfigureAwait(true);
        Assert.Contains(Digits(NovSecret), before, StringComparison.Ordinal);

        var (appManager, manager2) = await BootAsync(s, managerName, flag: true).ConfigureAwait(true);
        using var _e = appManager;
        using var _f = manager2;
        using var put = await manager2.PutAsJsonAsync(
            new Uri($"/api/v1/users/{wideId}/roles", UriKind.Relative),
            new
            {
                roleCodes = new[] { roleCode },
                scopes = new Dictionary<string, object>
                {
                    [roleCode] = new { projects = new[] { s.Doc.ProjectId }, periods = new { from = Oct, to = Oct } },
                },
            }).ConfigureAwait(true);
        Assert.True(put.IsSuccessStatusCode, $"PUT roles: {put.StatusCode}\n{await put.Content.ReadAsStringAsync().ConfigureAwait(true)}");

        // Та сама сесія: або 401 (штамп змінено), або замаскована відповідь; значення власника поза областю - ніколи.
        using var after = await wideClient.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/compare?from={versionId}&to=current", UriKind.Relative)).ConfigureAwait(true);
        var afterBody = await after.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(
            after.StatusCode == HttpStatusCode.Unauthorized
            || (after.StatusCode == HttpStatusCode.OK && afterBody.Contains("\"changes\"", StringComparison.Ordinal)),
            $"{(int)after.StatusCode}: {afterBody}");
        Assert.False(afterBody.Contains(Digits(NovSecret), StringComparison.Ordinal), $"{(int)after.StatusCode}: {afterBody}");

        // Новий вхід того ж користувача: 200 з непорожнім тілом compare, значення власника поза областю відсутнє.
        var (appNew, newClient) = await BootAsync(s, wideName, flag: true).ConfigureAwait(true);
        using var _g = appNew;
        using var _h = newClient;
        using var relogin = await newClient.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/compare?from={versionId}&to=current", UriKind.Relative)).ConfigureAwait(true);
        var reloginBody = await relogin.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, relogin.StatusCode);
        Assert.Contains("\"changes\"", reloginBody, StringComparison.Ordinal);
        Assert.DoesNotContain(Digits(NovSecret), reloginBody, StringComparison.Ordinal);
    }

    private async Task<string> CreateFormUserAsync(Scenario s, string form)
    {
        var name = $"q17f_{Guid.NewGuid():N}"[..20];
        await using var db = s.Builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);

        if (form == "editAssignment")
        {
            // Делегатор мусить керувати передачами (рівень проєкту Manage) - інакше надання не діє.
            await db.ResourceGrants.Where(g => g.ResourceKind == ResourceKind.Project && g.ResourceId == s.Doc.ProjectId)
                .ExecuteUpdateAsync(x => x.SetProperty(g => g.Level, GrantLevel.Manage)).ConfigureAwait(false);
            var delegator = await db.Users.AsNoTracking().Where(u => u.UserName == s.AdminName).Select(u => u.Id).SingleAsync()
                .ConfigureAwait(false);
            var assignment = new EditAssignment(
                s.Doc.DocumentId, EditAssignmentSlice.Create(null, null, null, Oct), isExclusive: false,
                delegatedByUserId: delegator, handoffId: Guid.NewGuid(), createdByUserId: delegator, utcNow: DateTime.UtcNow);
            assignment.AddRecipient(user.Id, delegator, DateTime.UtcNow);
            db.EditAssignments.Add(assignment);
            await db.SaveChangesAsync().ConfigureAwait(false);
            return name;
        }

        var role = new Role(
            EcrCode.Create($"Q17F{Guid.NewGuid():N}"[..14]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Q-17 form " + form }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.Export"));
        if (form is "reviewer" or "approver")
        {
            db.RolePermissions.Add(new RolePermission(role.Id, "Document.Submit"));
        }

        var assignmentScope = new RoleAssignment(role.Id, user.Id, null);
        assignmentScope.SetScope(RoleAssignmentScope.Create(
            [s.Doc.ProjectId], periodFrom: new PeriodKey(Oct), periodTo: new PeriodKey(Oct)));
        db.RoleAssignments.Add(assignmentScope);
        db.ResourceGrants.Add(new ResourceGrant(
            role.Id, ResourceKind.Project, s.Doc.ProjectId, form == "approver" ? GrantLevel.Approve : GrantLevel.Submit));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    // ── (5) відмова на рядок називає період-якір ──

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Відмова_на_рядок_без_якоря_в_області_називає_період_якір()
    {
        var s = await ArrangeAsync(from: Oct, to: Oct).ConfigureAwait(true);
        var (app, scoped) = await BootAsync(s, s.UserName, flag: true).ConfigureAwait(true);
        using var _a = app;
        using var _b = scoped;

        using var create = await scoped.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/rows", UriKind.Relative),
            new { tableInstanceId = s.Doc.TableInstanceId, rowKey = "ANCHORMSG" }).ConfigureAwait(true);
        var createBody = await create.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Contains("err.ECR-ACCS-0403.addRowAnchorPeriod", createBody, StringComparison.Ordinal);
        Assert.Contains("202601", createBody, StringComparison.Ordinal);

        using var delete = await scoped.DeleteAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}/rows/{s.RowKey}", UriKind.Relative))
            .ConfigureAwait(true);
        var deleteBody = await delete.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.Contains("err.ECR-ACCS-0403.deleteRowAnchorPeriod", deleteBody, StringComparison.Ordinal);
        Assert.Contains("202601", deleteBody, StringComparison.Ordinal);
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    private static async Task<string> CompareAsync(HttpClient client, Scenario s, long from)
    {
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/compare?from={from}&to=current", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"compare: {response.StatusCode}\n{body}");
        return body;
    }

    /// <summary>Зріз подання жовтня з поточних комірок екземпляра жовтня.</summary>
    private static async Task<long> SnapshotOctAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var cells = await db.CellValues.AsNoTracking()
            .Where(c => c.TableRowId == s.Doc.RowIds[0]).ToListAsync().ConfigureAwait(false);
        var payload = SubmissionPayload.Write(cells.Select(c => new CellRecord(
            new CellAddress(new PeriodKey(Oct), c.TableRowId, c.ColumnDefId), c.TableDefId,
            new CellValueData { ValueNumeric = c.ValueNumeric, ValueString = c.ValueString })));
        var userId = await db.Users.AsNoTracking().Where(u => u.UserName == s.UserName)
            .Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var snapshot = new SubmissionSnapshot(
            s.Doc.DocumentId, s.Doc.SheetDefId, Oct, s.Doc.TemplateVersionId,
            "[]", null, null, payload, new byte[32], DateTime.UtcNow, userId);
        db.SubmissionSnapshots.Add(snapshot);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return snapshot.Id;
    }

    private sealed record Scenario(
        TestDocumentBuilder Builder, TestDocument Doc, string UserName, string AdminName, string RowKey,
        Dictionary<string, int> ColumnIds, Dictionary<string, string> ColumnCodes, TestPeriodInstance November,
        TestPeriodInstance January);

    private static string Digits(decimal value) => decimal.Truncate(value).ToString(CultureInfo.InvariantCulture);

    private async Task<(EcrApiFactory App, HttpClient Client)> BootAsync(Scenario s, string userName, bool flag)
    {
        Environment.SetEnvironmentVariable(FlagVariable, flag ? "true" : "false");
        try
        {
            var app = new EcrApiFactory(sql);
            var client = app.CreateClient();
            var login = await client.PostAsJsonAsync(
                new Uri("/api/v1/login/local", UriKind.Relative),
                new { userName, password = Password }).ConfigureAwait(false);
            Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");

            return (app, client);
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> PatchAsync(
        HttpClient client, Scenario s, params (string Alias, decimal Value)[] cells)
    {
        using var read = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{s.Doc.TableInstanceId}", UriKind.Relative)).ConfigureAwait(false);
        var text = await read.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(read.IsSuccessStatusCode, $"GET зрізу: {read.StatusCode}\n{text}");
        var version = JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray()
            .First(r => r.GetProperty("rowKey").GetString() == s.RowKey)
            .GetProperty("rowVersion").GetString()!;

        using var response = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Doc.TableInstanceId,
                periodKey = Oct,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKey,
                        baseVersion = version,
                        cells = cells.Select(c => new
                        {
                            columnCode = s.ColumnCodes[c.Alias],
                            value = (object)c.Value.ToString(CultureInfo.InvariantCulture),
                            expected = SeenCell.Of(text, s.RowKey, s.ColumnCodes[c.Alias]),
                        }).ToArray(),
                    },
                },
            }).ConfigureAwait(false);

        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>Періоди, в екземплярах яких є ЖИВИЙ рядок із цим ключем.</summary>
    private static async Task<List<int>> LiveRowCountAsync(Scenario s, string rowKey)
    {
        await using var db = s.Builder.CreateContext();
        return await (
                from instance in db.TableInstances.AsNoTracking()
                where instance.DocumentId == s.Doc.DocumentId && instance.TableDefId == s.Doc.TableDefId
                join row in db.TableRows.AsNoTracking()
                    on new { P = instance.PeriodKeyValue, I = instance.Id }
                    equals new { P = row.PeriodKeyValue, I = row.TableInstanceId }
                where row.RowKeyValue == rowKey && !row.IsDeleted
                orderby instance.PeriodKeyValue
                select instance.PeriodKeyValue)
            .ToListAsync().ConfigureAwait(false);
    }

    private static async Task PutAsync(Scenario s, int period, string alias, decimal value)
    {
        var rowId = period switch
        {
            Oct => s.Doc.RowIds[0],
            202611 => s.November.RowIds[0],
            _ => s.January.RowIds[0],
        };
        await using var db = s.Builder.CreateContext();
        db.CellValues.Add(new CellValue(
            new CellAddress(new PeriodKey(period), rowId, s.ColumnIds[alias]), s.Doc.TableDefId,
            new CellValueData { ValueNumeric = value }));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Вивантажує період документа й повертає ВЕСЬ текст файлу (json — як є; csv — склеєний zip).</summary>
    private static async Task<string> ExportTextAsync(EcrApiFactory app, HttpClient client, Scenario s, string format)
    {
        var start = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/export", UriKind.Relative),
            new { includeFormulas = false, includeStyles = false, language = "en", periodKey = Oct, format })
            .ConfigureAwait(false);
        Assert.True(start.StatusCode == HttpStatusCode.Accepted, $"експорт: {start.StatusCode}: {app.ErrorsText}");
        var jobId = (await start.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false)).GetProperty("jobId").GetString()!;

        JsonElement job = default;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            job = await client.GetFromJsonAsync<JsonElement>(
                new Uri($"/api/v1/jobs/{Uri.EscapeDataString(jobId)}", UriKind.Relative)).ConfigureAwait(false);
            if (job.GetProperty("state").GetString() is not ("Queued" or "Running"))
            {
                break;
            }

            await Task.Delay(200).ConfigureAwait(false);
        }

        Assert.True(job.GetProperty("state").GetString() == "Succeeded", $"задача: {job.GetRawText()}\n{app.ErrorsText}");

        var download = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/export/{job.GetProperty("message").GetString()}", UriKind.Relative))
            .ConfigureAwait(false);
        Assert.True(download.StatusCode == HttpStatusCode.OK, $"файл: {download.StatusCode}: {app.ErrorsText}");
        var bytes = await download.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

        if (format == "json")
        {
            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes));
        var all = new System.Text.StringBuilder();
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            all.Append(entry.FullName).Append('\n').Append(await reader.ReadToEndAsync().ConfigureAwait(false));
        }

        return all.ToString();
    }

    /// <summary>
    /// Документ 202610 (Mixed «місяці в колонках»), календар 1..12 Open, екземпляри січня (якір), жовтня, листопада;
    /// <c>UserName</c> — роль з областю періодів [from..to] (Submit), <c>AdminName</c> — роль без звуження.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(int from, int to)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Oct, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);

        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = (2026 * 100) + m;
                var period = key == Oct
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Oct).ConfigureAwait(false)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var codes = new Dictionary<string, string>();
        var ids = new Dictionary<string, int>();
        await using (var db = builder.CreateContext())
        {
            var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId)
                .ToDictionaryAsync(c => c.Id).ConfigureAwait(false);
            ids["PLAIN"] = doc.ColumnDefIds[1];
            codes["PLAIN"] = columns[doc.ColumnDefIds[1]].Code;
            for (var m = 1; m <= 12; m++)
            {
                ids[$"M{m}"] = doc.MonthColumnDefIds[m - 1];
                codes[$"M{m}"] = columns[doc.MonthColumnDefIds[m - 1]].Code;
            }
        }

        var userName = $"q17l_{Guid.NewGuid():N}"[..20];
        var adminName = $"q17a_{Guid.NewGuid():N}"[..20];
        await using (var db = builder.CreateContext())
        {
            foreach (var (name, narrowed) in new[] { (userName, true), (adminName, false) })
            {
                var user = new User(name, name, AuthProvider.Local);
                user.SetPassword(new PasswordHasher().Hash(Password));
                db.Users.Add(user);

                var role = new Role(
                    EcrCode.Create($"Q17{(narrowed ? "N" : "A")}{Guid.NewGuid():N}"[..14]),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Q-17 role leak" }));
                db.Roles.Add(role);
                await db.SaveChangesAsync().ConfigureAwait(false);

                db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
                db.RolePermissions.Add(new RolePermission(role.Id, "Document.Export"));
                var assignment = new RoleAssignment(role.Id, user.Id, null);
                if (narrowed)
                {
                    assignment.SetScope(RoleAssignmentScope.Create(
                        [doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
                }

                db.RoleAssignments.Add(assignment);
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Submit));
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }

        string rowKey;
        await using (var db = builder.CreateContext())
        {
            rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0])
                .Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        }

        var january = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202601)).ConfigureAwait(false);
        var november = await builder.AddPeriodInstanceAsync(doc, new PeriodKey(202611)).ConfigureAwait(false);
        return new Scenario(builder, doc, userName, adminName, rowKey, ids, codes, november, january);
    }
}
