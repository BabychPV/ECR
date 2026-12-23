// tests/Ecr.Api.Tests/YearLayoutYearModesApiTests.cs
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ LAND-YEAR L6: «річні режими» читань документа річної розкладки (<c>YearWithMonthColumns</c>, якір 209901) —
/// проблеми розрахунку (<c>monthNumber</c>), Issues (<c>GET …/validation?year=true</c>), журнал переходів
/// (<c>…/workflow/history?year=true</c>) і журнал аркуша (<c>…/sheets/{id}/activity?year=true</c>): дані листопада
/// (209911) видно в річному перегляді з позначкою місяця.
/// </summary>
/// <remarks>
/// Allow/Deny пара (жодних змін фільтрів доступу): два користувачі, що відрізняються лише областю ролі за періодами.
/// «Січень–листопад» бачить і січень, і листопад; «лише січень» — тільки січень: межі кожного місяця — СВОЇ (D-214).
/// </remarks>
[Collection("SqlServer")]
public sealed partial class YearLayoutYearModesApiTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string Password = "Year-Modes-L6-2026!";
    private const string FlagVariable = "ECR_Collection__MonthColumnRouting";
    private const int Jan = 209901;
    private const int Nov = 209911;

    private static readonly DateTime Now = new(2026, 11, 14, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-474")]
    public async Task Проблеми_розрахунку_несуть_місяць_і_рік_збирає_всі_місяці_в_межах_ролі()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                // ✎ P-1124: проблема посилається на справжній прогін свого місяця (FK_CIssue_Run).
                var janRun = new CalculationRun(s.Doc.ProjectId, Jan, triggeredByUserId: null, Now, s.Doc.DocumentId);
                var novRun = new CalculationRun(s.Doc.ProjectId, Nov, triggeredByUserId: null, Now, s.Doc.DocumentId);
                db.CalculationRuns.AddRange(janRun, novRun);
                await db.SaveChangesAsync().ConfigureAwait(true);

                db.CalculationIssues.Add(new CalculationIssue(s.Doc.DocumentId, Jan, s.Doc.TableDefId, null, s.RowKey, 1, null, janRun.Id, Now));
                db.CalculationIssues.Add(new CalculationIssue(s.Doc.DocumentId, Nov, s.Doc.TableDefId, null, s.RowKey, 1, null, novRun.Id, Now));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = CreateApp();
            using var wide = await SignInAsync(app, await AddUserAsync(s, Jan, Nov).ConfigureAwait(true)).ConfigureAwait(true);
            using var narrow = await SignInAsync(app, await AddUserAsync(s, Jan, Jan).ConfigureAwait(true)).ConfigureAwait(true);

            // Один період річного документа — рядок з місяцем свого періоду.
            var single = await GetJsonAsync(app, wide, $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={Jan}")
                .ConfigureAwait(true);
            Assert.Equal([1], Months(single.GetProperty("items"), "monthNumber"));

            // Allow: рік — січень і листопад.
            var year = await GetJsonAsync(app, wide, $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={Jan}&year=true")
                .ConfigureAwait(true);
            Assert.Equal([1, 11], Months(year.GetProperty("items"), "monthNumber"));

            // Deny: роль «лише січень» листопада не бачить.
            var denied = await GetJsonAsync(app, narrow, $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={Jan}&year=true")
                .ConfigureAwait(true);
            Assert.Equal([1], Months(denied.GetProperty("items"), "monthNumber"));
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(true);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-474")]
    public async Task Issues_року_збирають_перевірки_всіх_місяців_з_періодом_у_межах_ролі()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                foreach (var (period, rule) in new[] { (Jan, "RULE-L6-JAN"), (Nov, "RULE-L6-NOV") })
                {
                    var messages = new List<ValidationMessage>
                    {
                        new(ValidationSeverity.Error, rule, "year mode issue " + rule, s.Doc.TableDefId, s.RowKey, null, false),
                    };
                    db.ValidationResults.Add(new ValidationResult(
                        s.Doc.DocumentId, period, Now.AddMinutes(period % 100), 1, 0, 0, JsonSerializer.Serialize(messages)));
                }

                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            using var app = CreateApp();
            using var wide = await SignInAsync(app, await AddUserAsync(s, Jan, Nov).ConfigureAwait(true)).ConfigureAwait(true);
            using var narrow = await SignInAsync(app, await AddUserAsync(s, Jan, Jan).ConfigureAwait(true)).ConfigureAwait(true);

            // Без прапора — як доти: лише січень, без періоду в рядку.
            var single = await GetJsonAsync(app, wide, $"/api/v1/documents/{s.Doc.DocumentId}/validation?periodKey={Jan}")
                .ConfigureAwait(true);
            Assert.Equal(["RULE-L6-JAN"], Rules(single));

            // Allow: рік — обидва місяці, кожне з періодом прогону.
            var year = await GetJsonAsync(app, wide, $"/api/v1/documents/{s.Doc.DocumentId}/validation?periodKey={Jan}&year=true")
                .ConfigureAwait(true);
            Assert.Equal(["RULE-L6-JAN", "RULE-L6-NOV"], Rules(year));
            var nov = year.GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("ruleCode").GetString() == "RULE-L6-NOV");
            Assert.Equal(Nov, nov.GetProperty("periodKey").GetInt32());
            Assert.Equal([Jan, Nov], year.GetProperty("validatedPeriods").EnumerateArray().Select(p => p.GetInt32()).ToList());

            // Deny: «лише січень» не бачить правила листопада (зміст прихованого не доходить).
            var denied = await GetJsonAsync(app, narrow, $"/api/v1/documents/{s.Doc.DocumentId}/validation?periodKey={Jan}&year=true")
                .ConfigureAwait(true);
            Assert.DoesNotContain("RULE-L6-NOV", denied.GetRawText(), StringComparison.Ordinal);
            Assert.Contains("RULE-L6-JAN", Rules(denied));
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(true);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-474")]
    public async Task Журнал_переходів_і_журнал_аркуша_року_містять_листопад_лише_в_межах_ролі()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        try
        {
            await using (var db = s.Builder.CreateContext())
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, ByUserId, At, Reason)
                    VALUES ({s.Doc.DocumentId}, {s.Doc.SheetDefId}, {Jan}, 1, 2, 4, NULL, {DateTime.UtcNow.AddMinutes(-20)}, N'l6-jan'),
                           ({s.Doc.DocumentId}, {s.Doc.SheetDefId}, {Nov}, 1, 2, 4, NULL, {DateTime.UtcNow.AddMinutes(-10)}, N'l6-nov');
                    """).ConfigureAwait(true);

                // Правка НЕМІСЯЧНОЇ колонки в листопаді (власник якої — якір): журнал якоря без року її не бачить.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO aud.CellChange
                        (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId,
                         OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                    VALUES ({DateTime.UtcNow.AddMinutes(-5)}, {Nov}, {s.Doc.DocumentId}, {s.Doc.RowIds[0]}, {s.RowKey},
                            {s.Doc.ColumnDefIds[0]}, N'1', N'l6-nov-cell', 1, N'UserEdit', 0);
                    """).ConfigureAwait(true);
            }

            using var app = CreateApp();
            using var wide = await SignInAsync(app, await AddUserAsync(s, Jan, Nov).ConfigureAwait(true)).ConfigureAwait(true);
            using var narrow = await SignInAsync(app, await AddUserAsync(s, Jan, Jan).ConfigureAwait(true)).ConfigureAwait(true);

            var history = $"/api/v1/documents/{s.Doc.DocumentId}/workflow/history?periodKey={Jan}";
            var activity = $"/api/v1/documents/{s.Doc.DocumentId}/sheets/{s.Doc.SheetDefId}/activity?periodKey={Jan}";

            // Без прапора — лише січень.
            var single = await GetJsonAsync(app, wide, history).ConfigureAwait(true);
            Assert.Equal(["l6-jan"], Reasons(single));
            var singleLog = await GetJsonAsync(app, wide, activity).ConfigureAwait(true);
            Assert.DoesNotContain("l6-nov", singleLog.GetRawText(), StringComparison.Ordinal);

            // Allow: рік — обидва місяці, найновіші перші, з періодом.
            var year = await GetJsonAsync(app, wide, history + "&year=true").ConfigureAwait(true);
            Assert.Equal(["l6-nov", "l6-jan"], Reasons(year));
            Assert.Equal([Nov, Jan], year.EnumerateArray().Select(e => e.GetProperty("periodKey").GetInt32()).ToList());

            var yearLog = await GetJsonAsync(app, wide, activity + "&year=true").ConfigureAwait(true);
            var items = yearLog.GetProperty("items").EnumerateArray().ToList();
            var cell = items.Single(i => i.GetProperty("kind").GetString() == "CellEdit");
            Assert.Equal("l6-nov-cell", cell.GetProperty("newValue").GetString());
            Assert.Equal(Nov, cell.GetProperty("periodKey").GetInt32());
            var events = items.Where(i => i.GetProperty("kind").GetString() == "Workflow").ToList();
            Assert.Equal([Nov, Jan], events.Select(e => e.GetProperty("periodKey").GetInt32()).ToList());

            // Deny: «лише січень» — нічого з листопада ні в журналі переходів, ні в журналі аркуша.
            var denied = await GetJsonAsync(app, narrow, history + "&year=true").ConfigureAwait(true);
            Assert.Equal(["l6-jan"], Reasons(denied));
            var deniedLog = await GetJsonAsync(app, narrow, activity + "&year=true").ConfigureAwait(true);
            Assert.DoesNotContain("l6-nov", deniedLog.GetRawText(), StringComparison.Ordinal);
            Assert.Contains("l6-jan", deniedLog.GetRawText(), StringComparison.Ordinal);
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// ✎ F13 LD2: журнал аркуша року фільтрує рядки (<c>aud.RowChange</c>) КОЖНОГО місяця таблицями, видимими саме в
    /// тому місяці (D-214), а не таблицями місяця перегляду.
    /// </summary>
    /// <remarks>
    /// Таблиця T того самого аркуша: у січні читач її бачить, у листопаді — ні (друга роль, звужена періодом
    /// 209911..209911, несе Deny на T). Базова таблиця відкрита в обох місяцях — тож листопад у журналі лишається, і
    /// зникає лише рядок T листопада. Пара переглядів (з січня і з листопада) і читач без заборони — Allow/Deny пара
    /// на справжньому шляху, без змін фільтрів доступу.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-214")]
    public async Task Журнал_аркуша_року_фільтрує_рядки_кожного_місяця_таблицями_видимими_в_тому_місяці()
    {
        const string JanT = "ld2-jan-t";
        const string NovT = "ld2-nov-t";
        const string NovBase = "ld2-nov-base";

        var s = await ArrangeAsync().ConfigureAwait(true);
        try
        {
            // T — друга таблиця того самого аркуша, з екземплярами в січні і в листопаді.
            var t = await s.Builder.AddTableAsync(s.Doc, TableLayoutKind.MonthsInColumns, monthColumns: 12, columnCount: 2, rowCount: 1)
                .ConfigureAwait(true);
            var tNov = await s.Builder.AddPeriodInstanceAsync(t, new PeriodKey(Nov)).ConfigureAwait(true);

            await using (var db = s.Builder.CreateContext())
            {
                var baseNov = await db.TableInstances.AsNoTracking()
                    .Where(i => i.DocumentId == s.Doc.DocumentId && i.TableDefId == s.Doc.TableDefId && i.PeriodKeyValue == Nov)
                    .Select(i => i.Id).SingleAsync().ConfigureAwait(true);

                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO aud.RowChange
                        (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action,
                         ChangedByUserId, Origin, CorrelationId)
                    VALUES ({DateTime.UtcNow.AddMinutes(-30)}, {s.Doc.DocumentId}, {Jan}, {t.TableInstanceId}, {t.TableDefId},
                            {t.RowIds[0]}, {JanT}, 1, 1, N'UserEdit', NULL),
                           ({DateTime.UtcNow.AddMinutes(-20)}, {s.Doc.DocumentId}, {Nov}, {tNov.TableInstanceId}, {t.TableDefId},
                            {tNov.RowIds[0]}, {NovT}, 1, 1, N'UserEdit', NULL),
                           ({DateTime.UtcNow.AddMinutes(-10)}, {s.Doc.DocumentId}, {Nov}, {baseNov}, {s.Doc.TableDefId},
                            {s.Doc.RowIds[0]}, {NovBase}, 1, 1, N'UserEdit', NULL);
                    """).ConfigureAwait(true);
            }

            var open = await AddPerMonthUserAsync(s, denyTableInNov: null).ConfigureAwait(true);
            var split = await AddPerMonthUserAsync(s, denyTableInNov: t.TableDefId).ConfigureAwait(true);

            // Фікстура справді різна за місяцями: Deny на T діє в листопаді й не діє в січні — і лише в «split».
            Assert.Equal((false, false), await DeniedInAsync(s, open.Name, t.TableDefId).ConfigureAwait(true));
            Assert.Equal((false, true), await DeniedInAsync(s, split.Name, t.TableDefId).ConfigureAwait(true));

            using var app = CreateApp();
            using var openClient = await SignInAsync(app, open.Name, open.Password).ConfigureAwait(true);
            using var splitClient = await SignInAsync(app, split.Name, split.Password).ConfigureAwait(true);

            string Year(int view) => $"/api/v1/documents/{s.Doc.DocumentId}/sheets/{s.Doc.SheetDefId}/activity?periodKey={view}&year=true";

            // Allow: без заборони рядок T листопада в році видно (тобто дані досяжні, і зникнення нижче — через Deny).
            var openLog = RowKeys(await GetJsonAsync(app, openClient, Year(Jan)).ConfigureAwait(true));
            Assert.Equal(Nov, openLog[NovT]);
            Assert.Equal(Jan, openLog[JanT]);
            Assert.Equal(Nov, openLog[NovBase]);

            // Deny, перегляд із січня (T видима в перегляді): рядок T листопада відсутній, листопад не зник цілком.
            var fromJan = RowKeys(await GetJsonAsync(app, splitClient, Year(Jan)).ConfigureAwait(true));
            Assert.False(fromJan.ContainsKey(NovT), $"рядок T листопада просочився в рік із січня: {string.Join(", ", fromJan)}");
            Assert.Equal(Jan, fromJan[JanT]);
            Assert.Equal(Nov, fromJan[NovBase]);

            // Deny, перегляд із листопада (T схована в перегляді): рядок T січня є, з місяцем січня; T листопада — ні.
            var fromNov = RowKeys(await GetJsonAsync(app, splitClient, Year(Nov)).ConfigureAwait(true));
            Assert.False(fromNov.ContainsKey(NovT), $"рядок T листопада в році з листопада: {string.Join(", ", fromNov)}");
            Assert.Equal(Jan, fromNov[JanT]);
            Assert.Equal(Nov, fromNov[NovBase]);
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// fx-doc-list-year-issue-counts (review MED): a person who reads the whole project, but has a second role that denies a table in
    /// November only. The number of the YEAR would include November, so there is none, in the row and in «With issues»; January alone
    /// has its number. The same person without the second role gets the year.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-214")]
    public async Task Year_list_gives_no_number_to_a_reader_who_does_not_see_a_table_in_some_month(bool denyInNov)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        try
        {
            string userName = $"test_yic_{Guid.NewGuid():N}"[..24], password = $"T{Guid.NewGuid():N}!a1";
            await using (var db = s.Builder.CreateContext())
            {
                foreach (var period in new[] { Jan, Nov })
                {
                    var messages = new List<ValidationMessage>
                    {
                        new(ValidationSeverity.Error, "RULE-YIC", "synthetic", s.Doc.TableDefId, s.RowKey, null, false),
                    };
                    db.ValidationResults.Add(new ValidationResult(
                        s.Doc.DocumentId, period, Now, 1, 0, 0, JsonSerializer.Serialize(messages)));
                }

                var user = new User(userName, userName, AuthProvider.Local);
                user.SetPassword(new PasswordHasher().Hash(password));
                db.Users.Add(user);
                await db.SaveChangesAsync().ConfigureAwait(true);

                async Task AddRoleAsync(RoleAssignmentScope? scope, bool deny)
                {
                    var role = new Role(
                        EcrCode.Create($"TYIC{Guid.NewGuid():N}"[..14]),
                        new LocalizedText(new Dictionary<string, string> { ["en"] = "test year issue counts" }));
                    db.Roles.Add(role);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                    db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
                    db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Read));
                    if (deny)
                    {
                        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Table, s.Doc.TableDefId, GrantLevel.Read, isDeny: true));
                    }

                    var assignment = new RoleAssignment(role.Id, user.Id, null);
                    if (scope is not null)
                    {
                        assignment.SetScope(scope);
                    }

                    db.RoleAssignments.Add(assignment);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }

                await AddRoleAsync(scope: null, deny: false).ConfigureAwait(true);
                if (denyInNov)
                {
                    await AddRoleAsync(
                        RoleAssignmentScope.Create([s.Doc.ProjectId], periodFrom: new PeriodKey(Nov), periodTo: new PeriodKey(Nov)),
                        deny: true).ConfigureAwait(true);
                }
            }

            using var app = CreateApp();
            using var client = await SignInAsync(app, userName, password).ConfigureAwait(true);

            async Task<(int? Errors, int WithIssues)> ReadAsync(string when)
            {
                var row = (await GetJsonAsync(app, client, $"/api/v1/documents?limit=200&{when}").ConfigureAwait(false))
                    .GetProperty("items").EnumerateArray().Single(d => d.GetProperty("id").GetInt64() == s.Doc.DocumentId);
                var summary = await GetJsonAsync(app, client, $"/api/v1/documents/summary?{when}").ConfigureAwait(false);
                return (
                    row.TryGetProperty("errorCount", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt32() : null,
                    summary.GetProperty("withIssues").GetInt32());
            }

            Assert.Equal(denyInNov ? (null, 0) : ((int?)2, 1), await ReadAsync("year=2099").ConfigureAwait(true));
            Assert.Equal(((int?)1, 1), await ReadAsync($"periodKey={Jan}").ConfigureAwait(true));
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(true);
        }
    }

    // ───────────────────────────── допоміжне ─────────────────────────────

    /// <summary>Рядки <c>RowChange</c> журналу: ключ рядка → період рядка.</summary>
    private static Dictionary<string, int> RowKeys(JsonElement log)
        => log.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("kind").GetString() == "RowChange")
            .ToDictionary(i => i.GetProperty("rowKey").GetString()!, i => i.GetProperty("periodKey").GetInt32(), StringComparer.Ordinal);

    /// <summary>
    /// Тестовий користувач (<c>test_…</c>, випадковий пароль): роль Document.View + Submit на проєкт у 209901..209911;
    /// за <paramref name="denyTableInNov"/> — друга роль, звужена періодом 209911..209911, з Deny на цю таблицю.
    /// </summary>
    private static async Task<(string Name, string Password)> AddPerMonthUserAsync(Scenario s, int? denyTableInNov)
    {
        var userName = $"test_ld2_{Guid.NewGuid():N}"[..24];
        var password = $"T{Guid.NewGuid():N}!a1";
        await using var db = s.Builder.CreateContext();
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(password));
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);

        async Task AddRoleAsync(int from, int to, Action<int> grants)
        {
            var role = new Role(
                EcrCode.Create($"TLD2{Guid.NewGuid():N}"[..14]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "test LD2 per-month" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            var assignment = new RoleAssignment(role.Id, user.Id, null);
            assignment.SetScope(RoleAssignmentScope.Create(
                [s.Doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
            db.RoleAssignments.Add(assignment);
            grants(role.Id);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await AddRoleAsync(Jan, Nov, roleId => db.ResourceGrants.Add(
            new ResourceGrant(roleId, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Submit))).ConfigureAwait(false);
        if (denyTableInNov is { } table)
        {
            await AddRoleAsync(Nov, Nov, roleId =>
            {
                db.ResourceGrants.Add(new ResourceGrant(roleId, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Read));
                db.ResourceGrants.Add(new ResourceGrant(roleId, ResourceKind.Table, table, GrantLevel.Read, isDeny: true));
            }).ConfigureAwait(false);
        }

        return (userName, password);
    }

    /// <summary>Чи діє на таблицю Deny якоїсь ролі користувача в січні та в листопаді — за даними призначень і грантів.</summary>
    private static async Task<(bool Jan, bool Nov)> DeniedInAsync(Scenario s, string userName, int tableDefId)
    {
        await using var db = s.Builder.CreateContext();
        var userId = await db.Users.AsNoTracking().Where(u => u.UserName == userName).Select(u => u.Id).SingleAsync()
            .ConfigureAwait(false);
        var assignments = await db.RoleAssignments.AsNoTracking().Where(a => a.UserId == userId)
            .Select(a => new { a.RoleId, a.ScopeJson }).ToListAsync().ConfigureAwait(false);
        var denyRoles = await db.ResourceGrants.AsNoTracking()
            .Where(g => g.IsDeny && g.ResourceKind == ResourceKind.Table && g.ResourceId == tableDefId)
            .Select(g => g.RoleId).ToListAsync().ConfigureAwait(false);

        bool DeniedIn(int period) => assignments.Exists(a =>
            denyRoles.Contains(a.RoleId)
            && (a.ScopeJson is null
                || (RoleAssignmentScope.TryParse(a.ScopeJson)! is var scope
                    && scope.ProjectIds.Any(p => scope.IncludesPeriod(p, new PeriodKey(period))))));

        return (DeniedIn(Jan), DeniedIn(Nov));
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName, string password)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private sealed record Scenario(TestDocumentBuilder Builder, TestDocument Doc, string RowKey);

    private static List<int> Months(JsonElement items, string property)
        => [.. items.EnumerateArray().Select(i => i.GetProperty(property).GetInt32()).Order()];

    private static List<string> Rules(JsonElement result)
        => [.. result.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("ruleCode").GetString()!).Order(StringComparer.Ordinal)];

    private static List<string> Reasons(JsonElement events)
        => [.. events.EnumerateArray().Select(e => e.GetProperty("reason").GetString()!)];

    private EcrApiFactory CreateApp(TimeSpan? templateWindow = null)
    {
        Environment.SetEnvironmentVariable(FlagVariable, "false");
        try
        {
            return new EcrApiFactory(sql, revisionWindow: templateWindow);
        }
        finally
        {
            Environment.SetEnvironmentVariable(FlagVariable, null);
        }
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static async Task<JsonElement> GetJsonAsync(EcrApiFactory app, HttpClient client, string url)
    {
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{url}: {(int)response.StatusCode}\n{text}\n{app.ErrorsText}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>
    /// Документ 209901 (якір) версії YearWithMonthColumns: «місяці в колонках», 12 місячних колонок, календар 1..12 (Open),
    /// екземпляр листопада.
    /// </summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Jan, columnCount: 2, rowCount: 1, rowMode: TableRowMode.Mixed,
            layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12).ConfigureAwait(false);

        await using (var db = builder.CreateContext())
        {
            var template = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId).ConfigureAwait(false);
            db.Entry(template).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;

            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            for (var m = 1; m <= 12; m++)
            {
                var key = (2099 * 100) + m;
                var period = key == Jan
                    ? await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == Jan).ConfigureAwait(false)
                    : db.Periods.Add(new Period(
                        doc.ProjectId, new PeriodKey(key), (byte)m,
                        new DateOnly(2099, m, 1), new DateOnly(2099, m, DateTime.DaysInMonth(2099, m)))).Entity;
                period.AdvanceTo(PeriodState.Open, Now);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Nov)).ConfigureAwait(false);

        string rowKey;
        await using (var db = builder.CreateContext())
        {
            rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0])
                .Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        }

        return new Scenario(builder, doc, rowKey);
    }

    /// <summary>
    /// Власні рядки сценарію (проблеми, результати перевірки, події процесу) — геть; версія — назад до
    /// <see cref="TemplateLayout.PerMonthCopies"/>.
    /// </summary>
    /// <remarks>
    /// ⛔ B121: річна розкладка, що лишилася в СПІЛЬНІЙ базі колекції, вмикає роутер місячних колонок у кожному
    /// наступному хості (реєстр розкладок читає базу на старті) — і тести з точною кількістю звернень міряли число,
    /// яке залежить від порядку тестів.
    /// </remarks>
    private static async Task CleanupAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]).ConfigureAwait(false);
        await db.CalculationIssues.Where(i => i.DocumentId == s.Doc.DocumentId).ExecuteDeleteAsync().ConfigureAwait(false);
        await db.ValidationResults.Where(v => v.DocumentId == s.Doc.DocumentId).ExecuteDeleteAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM wf.ApprovalEvent WHERE DocumentId = {s.Doc.DocumentId}")
            .ConfigureAwait(false);
    }

    /// <summary>Користувач з роллю Document.View на проєкт і областю періодів <paramref name="from"/>..<paramref name="to"/>.</summary>
    private static async Task<string> AddUserAsync(Scenario s, int from, int to)
    {
        var userName = $"l6y_{Guid.NewGuid():N}"[..20];
        await using var db = s.Builder.CreateContext();
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);

        var role = new Role(
            EcrCode.Create($"L6Y{Guid.NewGuid():N}"[..14]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "L6 year modes" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(RoleAssignmentScope.Create(
            [s.Doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Submit));
        await db.SaveChangesAsync().ConfigureAwait(false);

        return userName;
    }
}
