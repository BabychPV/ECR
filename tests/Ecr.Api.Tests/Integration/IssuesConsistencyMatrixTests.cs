// tests/Ecr.Api.Tests/Integration/IssuesConsistencyMatrixTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests.Integration;

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE AC-1/AC-2/AC-4 (квіз людини 04.12, Q4 «тест-матриця в CI»): стан місяця × правка до/після прогону ×
/// повний/частковий доступ (без першої таблиці аркуша) × місяць/рік — чип (<c>calc-status</c>), збережена перевірка
/// (<c>GET …/validation</c>), «Перевірити» (<c>POST …/validate</c>), перевірка подання (<see cref="SubmitBlockChecks"/>) і
/// <see cref="SheetMonthState"/> дають ОДИН вердикт «застаріло/свіжо» на справжньому SQL Server.
/// </summary>
/// <remarks>
/// <para>
/// Вердикт-істина — «правка входу ПІСЛЯ старту актуального прогону». Стан періоду вердикту не змінює (закритий місяць зі
/// свіжою правкою — застарілий), він змінює лише «перерахується»: відкритий і закритий для адміністратора всього (AC-45) — так,
/// закритий для звичайного читача — ні, з причиною <c>closed</c>; банер (<c>resultsStale</c>) — лише за «перерахується» (BUG-2).
/// </para>
/// <para>
/// ⚠ Звужений читач (схована таблиця): чип за D-446/b30 застарілості не віддає зовсім (<c>resultsStaleUndetermined</c>) — це
/// «не визначено», а не «свіжо», тож суперечності немає; решта поверхонь показують «застаріло» на першій ВИДИМІЙ таблиці аркуша.
/// </para>
/// <para>
/// Мутації (локально, не комітити): (1) у <c>SubmitBlockChecks.FindStaleMethodologyResultsAsync</c> взяти свіжість не з
/// <c>SheetMonthState</c>, а «закритий ⇒ свіжо» — червоні закриті рядки; (2) у <c>GetDocumentCalcStatusHandler</c> повернути старий
/// запит застарілих місяців (<c>IDocumentCalcStatusStore.StaleMonthsAsync</c>) — червоні рядки «правка до прогону» в річній
/// розкладці не зачіпаються, червоні — коли старий запит розходиться зі свіжістю; (3) у <c>GetValidationResultHandler</c> не
/// звіряти збережене з живою свіжістю — червоні рядки «правка після»; (4) у <c>HiddenValidationIssues.ForViewer</c> не перекріплювати знахідку аркуша (<c>sheetTableIds</c>) — червоні
/// рядки часткового доступу.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class IssuesConsistencyMatrixTests(SqlServerFixture sql)
{
    private const string Password = "Issues-One-Source-2026!";
    private const int Anchor = 202601;
    private static readonly DateTime RunAt = new(2026, 9, 20, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>Стан періоду і хто дивиться.</summary>
    public enum Lock
    {
        /// <summary>Відкритий місяць.</summary>
        Open,

        /// <summary>Закритий, звичайний читач.</summary>
        Closed,

        /// <summary>Закритий, адміністратор усього (обхід закриття).</summary>
        ClosedAdmin,

        /// <summary>✎ квіз 04.12: закритий, читач БЕЗ права правки (лише Read) — закритий якір відкритого року йому не «перераховується».</summary>
        ClosedViewer,
    }

    /// <summary>Усі клітинки матриці.</summary>
    /// <remarks>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): основна матриця — проєкт БЕЗ відкритого вікна
    /// (чернетка): закритий місяць не перераховується, як і раніше (виняток «якір відкритого року», B24, прибрано — річна
    /// розкладка тепер поводиться як місячна). Парні клітинки «у вікні»: проєкт активний, вікно відкрите — закритий для
    /// вводу місяць «перерахується» кожному читачеві.
    /// </remarks>
    public static TheoryData<Lock, bool, bool, bool, bool> Cases()
    {
        var data = new TheoryData<Lock, bool, bool, bool, bool>();
        foreach (var state in Enum.GetValues<Lock>())
        {
            foreach (var editAfterRun in new[] { false, true })
            {
                foreach (var partial in new[] { false, true })
                {
                    foreach (var year in new[] { false, true })
                    {
                        data.Add(state, editAfterRun, partial, year, false);
                    }
                }
            }
        }

        foreach (var state in new[] { Lock.Closed, Lock.ClosedViewer })
        {
            foreach (var partial in new[] { false, true })
            {
                foreach (var year in new[] { false, true })
                {
                    data.Add(state, true, partial, year, true);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task Один_вердикт_на_всіх_поверхнях(Lock state, bool editAfterRun, bool partial, bool year, bool inWindow)
    {
        var s = await ArrangeAsync(state, partial, year, inWindow).ConfigureAwait(true);
        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            // Збережена перевірка — ДО правки (знімок «свіжо»).
            Assert.False(HasStale(await ValidateAsync(client, s).ConfigureAwait(true)), "знімок до правки вже застарілий");

            await using (var db = s.Builder.CreateContext())
            {
                await EditAsync(db, s, editAfterRun ? DateTime.UtcNow : RunAt.AddHours(-1)).ConfigureAwait(true);
            }

            var truth = editAfterRun;
            // ✎ live b39 B (AC-3): у річній розкладці закритий місяць — ЯКІР відкритого року (стенд додає відкритий лютий): правку
            // якоря дозволено (B24), тож і перерахунок — «перерахується» й для звичайного читача.
            // ✎ recalc-window (рішення людини 12.12): виняток B24 прибрано — закритий місяць «перерахується» у вікні проєкту
            // (будь-яка розкладка, будь-який читач), а поза вікном — лише адміністраторові всього.
            var recalculable = state is Lock.Open or Lock.ClosedAdmin || inWindow;
            var because = $"{state}, правка {(editAfterRun ? "після" : "до")} прогону, {(partial ? "частковий" : "повний")} доступ, "
                          + (year ? "рік" : "місяць") + (inWindow ? ", у вікні проєкту" : ", поза вікном");

            // (1) SheetMonthState — джерело.
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var viewer = await scope.ServiceProvider.GetRequiredService<IAccessDecisionService>()
                    .BuildProfileAsync(s.UserId, CancellationToken.None).ConfigureAwait(true);
                var verdict = Assert.Single(await scope.ServiceProvider.GetRequiredService<SheetMonthState>()
                    .GetAsync(s.Document.DocumentId, [Anchor], tableDefIds: null, bypassClosed: state == Lock.ClosedAdmin, CancellationToken.None, viewer)
                    .ConfigureAwait(true));
                Assert.True(truth == verdict.IsStale, because);
                if (truth)
                {
                    Assert.True(recalculable == verdict.Recalculable, because);
                    Assert.Equal(recalculable ? null : "closed", verdict.LockedReason);
                }

                // (2) Перевірка подання — та сама, що кидає «Подати».
                var refusal = await SubmitCheckAsync(scope.ServiceProvider, s).ConfigureAwait(true);
                Assert.True(truth == refusal is not null, "подання: " + because);
            }

            // (3) Чип: вердикт екранного місяця.
            var status = await StatusAsync(client, s.Document.DocumentId).ConfigureAwait(true);
            var months = status.GetProperty("staleMonths").EnumerateArray().ToList();
            if (status.GetProperty("resultsStaleUndetermined").ValueKind == JsonValueKind.Null)
            {
                var screen = months.SingleOrDefault(m => m.GetProperty("periodKey").GetInt32() == Anchor);
                Assert.True(truth == (screen.ValueKind != JsonValueKind.Undefined), "чип: " + because + " " + status);
                if (truth)
                {
                    Assert.True(recalculable == screen.GetProperty("recalculable").GetBoolean(), "чип: " + because);
                }

                // BUG-2: банер — лише за «перерахується».
                Assert.True((truth && recalculable) == status.GetProperty("resultsStale").GetBoolean(), "банер: " + because);
            }
            else
            {
                // D-446/b30: звужений читач — «не визначено», не «свіжо».
                Assert.True(partial, "чип не визначив вердикт для незвуженого читача: " + because);
                Assert.Empty(months);
            }

            // (3b) perf-doc-card: the card has the same answer as the chip, also where the answer is «not determined».
            using var card = JsonDocument.Parse(await client.GetStringAsync(new Uri(
                $"/api/v1/documents/{Num(s.Document.DocumentId)}?periodKey={Num(Anchor)}", UriKind.Relative)).ConfigureAwait(true));
            foreach (var name in new[] { "resultsStale", "resultsStaleSince", "resultsStaleUndetermined" })
            {
                Assert.True(
                    status.GetProperty(name).GetRawText() == card.RootElement.GetProperty(name).GetRawText(),
                    $"card, {name}: {because} {card.RootElement.GetProperty(name)} / {status.GetProperty(name)}");
            }

            // (4) Збережена перевірка (Issues) — кеш: жива свіжість перемагає знімок, застарілий знімок позначений.
            var stored = await StoredAsync(client, s).ConfigureAwait(true);
            Assert.True(truth == HasStale(stored), "Issues: " + because + " " + string.Join(" | ", stored.Select(f => f.GetRawText())));
            Assert.True(truth == stored.Exists(f => f.GetProperty("ruleCode").GetString() == SheetMonthState.OutdatedRuleCode), "позначка: " + because);
            AssertStaleVisible(stored, s, partial && state != Lock.ClosedAdmin, because);

            // (5) «Перевірити» — живий прогін.
            var live = await ValidateAsync(client, s).ConfigureAwait(true);
            Assert.True(truth == HasStale(live), "Перевірити: " + because);
            AssertStaleVisible(live, s, partial && state != Lock.ClosedAdmin, because);
        }
        finally
        {
            await ReleaseAsync(s).ConfigureAwait(true);
        }
    }

    private static bool HasStale(List<JsonElement> findings)
        => findings.Exists(f => f.GetProperty("ruleCode").GetString() == "ECR-SUB-4221" && f.GetProperty("tableDefId").GetInt32() != 0);

    /// <summary>«Застаріло» читач бачить як зауваження аркуша — на першій ВИДИМІЙ таблиці, а не як знеособлене.</summary>
    private static void AssertStaleVisible(List<JsonElement> findings, Scenario s, bool firstTableHidden, string because)
    {
        foreach (var f in findings.Where(f => f.GetProperty("ruleCode").GetString() == "ECR-SUB-4221" && f.GetProperty("tableDefId").GetInt32() != 0))
        {
            Assert.Equal(firstTableHidden ? s.SecondTableId : s.Document.TableDefId, f.GetProperty("tableDefId").GetInt32());
        }

        Assert.False(
            findings.Exists(f => f.GetProperty("ruleCode").GetString() == "ECR-SUB-4221" && f.GetProperty("tableDefId").GetInt32() == 0),
            "знеособлене зауваження замість «застаріло»: " + because);
    }

    private static async Task<object?> SubmitCheckAsync(IServiceProvider services, Scenario s)
    {
        var methodologies = services.GetRequiredService<IMethodologyStore>();
        var access = services.GetRequiredService<IAccessDecisionService>();
        var profile = await access.BuildProfileAsync(s.UserId, CancellationToken.None).ConfigureAwait(true);
        var snapshot = await services.GetRequiredService<IMetadataCache>().GetAsync(s.Document.TemplateVersionId, CancellationToken.None)
            .ConfigureAwait(true);
        int[] tables = [s.Document.TableDefId, s.SecondTableId];
        var bound = await methodologies.GetMethodologyIdsBoundToTablesAsync(tables, CancellationToken.None).ConfigureAwait(true);
        return await SubmitBlockChecks.FindStaleMethodologyResultsAsync(
            methodologies, services.GetRequiredService<ITemplateVersionStore>(), services.GetService<IScriptRuntimeStore>(), access,
            profile, snapshot, s.Document.TemplateVersionId, tables, bound, s.Document.DocumentId, Anchor, CancellationToken.None)
            .ConfigureAwait(true);
    }

    private static async Task<List<JsonElement>> ValidateAsync(HttpClient client, Scenario s)
    {
        var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(s.Document.DocumentId)}/validate", UriKind.Relative), new { periodKey = Anchor })
            .ConfigureAwait(true);
        return await FindingsAsync(response).ConfigureAwait(true);
    }

    private static async Task<List<JsonElement>> StoredAsync(HttpClient client, Scenario s)
        => await FindingsAsync(await client.GetAsync(new Uri(
            $"/api/v1/documents/{Num(s.Document.DocumentId)}/validation?periodKey={Num(Anchor)}", UriKind.Relative)).ConfigureAwait(true))
            .ConfigureAwait(true);

    private static async Task<List<JsonElement>> FindingsAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        return [.. json.RootElement.GetProperty("messages").EnumerateArray().Select(f => f.Clone())];
    }

    private static async Task<JsonElement> StatusAsync(HttpClient client, long documentId)
    {
        var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{Num(documentId)}/calc-status?periodKey={Num(Anchor)}", UriKind.Relative)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<Scenario> ArrangeAsync(Lock state, bool partial, bool year, bool inWindow)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: Anchor).ConfigureAwait(true);
        var second = await builder.AddTableAsync(document, TableLayoutKind.PerPeriodInstance, monthColumns: 0).ConfigureAwait(true);

        await using var db = builder.CreateContext();
        if (inWindow)
        {
            // ✎ recalc-window: активний проєкт із найдовшим зміщенням — вікно відкрите незалежно від дня запуску тесту.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Active}, WindowOffsetDays = {Ecr.Domain.Entities.Documents.Project.MaxWindowOffsetDays} WHERE Id = {document.ProjectId};")
                .ConfigureAwait(true);
        }

        if (year)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {document.TemplateVersionId};")
                .ConfigureAwait(true);
        }

        if (year)
        {
            // Рік відкритий: ще один місяць календаря (відкритий) — закритий січень стає якорем відкритого року (B24).
            await builder.AddPeriodAsync(document, new PeriodKey(Anchor + 1)).ConfigureAwait(true);
            var february = await db.Periods.SingleAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == Anchor + 1).ConfigureAwait(true);
            february.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
        }

        var period = await db.Periods.SingleAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == Anchor).ConfigureAwait(true);
        period.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
        if (state != Lock.Open)
        {
            period.AdvanceTo(PeriodState.Closed, DateTime.UtcNow);
        }

        // Методологія, прив'язана до ПЕРШОЇ таблиці аркуша, і актуальний прогін місяця з числом документа.
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var methodology = new Methodology(EcrCode.Create($"IOS_{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(true);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, RunAt);
        db.MethodologyVersions.Add(version);
        db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, document.ColumnDefIds[^1], methodology.Id, "E_CO2", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(true);

        var run = new CalculationRun(document.ProjectId, Anchor, triggeredByUserId: null, RunAt, document.DocumentId);
        run.Complete("Succeeded", RunAt.AddMinutes(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync().ConfigureAwait(true);
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(true);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id},
                    {Anchor}, {document.DocumentId}, N'row-1', N'E_CO2', CAST(1 AS decimal(34,16)), {unitId})
            """).ConfigureAwait(true);

        var userName = $"ios_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"IOS_{Guid.NewGuid():N}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "ios" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(true);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        if (state == Lock.ClosedAdmin)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, AccessProfile.AdministerAllPermission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(
            role.Id, ResourceKind.Project, document.ProjectId, state == Lock.ClosedViewer ? GrantLevel.Read : GrantLevel.Write));
        if (partial)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Table, document.TableDefId, GrantLevel.Read, isDeny: true));
        }

        await db.SaveChangesAsync().ConfigureAwait(true);
        return new Scenario(builder, document, second.TableDefId, userName, user.Id);
    }

    private static Task<int> EditAsync(EcrDbContext db, Scenario s, DateTime changedAt)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId,
                 OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            VALUES ({changedAt}, {Anchor}, {s.Document.DocumentId}, {s.Document.RowIds[0]}, N'R1', {s.Document.ColumnDefIds[0]},
                    N'1', N'2', 1, N'UserEdit', 0);
            """);

    /// <summary>Ізоляція колекції «SqlServer»: актуальні прогони тесту знімаються (як у <c>DocumentCalcStatusApiTests</c>).</summary>
    private static async Task ReleaseAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {s.Document.ProjectId} AND Status = N'Current';")
            .ConfigureAwait(true);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE TableDefId = {s.Document.TableDefId};")
            .ConfigureAwait(true);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET Status = {(int)ProjectStatus.Draft}, WindowOffsetDays = NULL WHERE Id = {s.Document.ProjectId} AND Status = {(int)ProjectStatus.Active};")
            .ConfigureAwait(true);
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(true);
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed record Scenario(TestDocumentBuilder Builder, TestDocument Document, int SecondTableId, string UserName, int UserId);
}
