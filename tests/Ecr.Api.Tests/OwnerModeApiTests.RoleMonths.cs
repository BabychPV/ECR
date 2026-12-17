// tests/Ecr.Api.Tests/OwnerModeApiTests.RoleMonths.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class OwnerModeApiTests
{
    /// <summary>
    /// ✎ b30 (role-scope-lows AC-2/AC-3, R3): заступник, звужений аркушем і СІЧНЕМ, у чужому документі не бачить даних лютого через
    /// документні ендпоінти, що досі пускали за видимістю «будь-якого місяця області» (<c>CanReadDocumentAsync</c> без періоду):
    /// прогін лютого (<c>calculation-run</c>), стан розрахунку лютого (<c>calc-status</c>), виняток «місяць відкрито» лютого
    /// (<c>period-reopen</c>) — 404, як картка; у переліку за рік — ні клітинки смуги, ні винятку лютого. Січень — є.
    /// Власник документа (AC-3) бачить усе, як і до зміни.
    /// </summary>
    /// <remarks>
    /// ⛔ МУТАЦІЇ («build OK», червоно): <c>AccessDecisionService.CanReadDocumentAsync</c> — у <c>DocumentsWithinRoleScopeAsync</c>
    /// <c>periodKey: null</c> замість періоду (зріз за місяцем знято); <c>ListDocumentsHandler.RoleMonthsOnly</c> повертає рядок
    /// без змін.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-LIMITS")]
    public async Task Заступник_на_місяць_не_бачить_даних_інших_місяців_документа()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        try
        {
            await DeputyMonthsAsync(s).ConfigureAwait(true);
        }
        finally
        {
            // Спільна тестова база: проєкт режиму власника ховає лічильники аркушів огляду кампанії ВСІМ читачам без
            // Document.ViewAll (OwnerScopedProjectIds — по всій базі), тож режим повертається, щоб не впливати на інші класи.
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET DocumentAccessMode = {(byte)DocumentAccessMode.Legacy} WHERE Id = {s.ProjectId};").ConfigureAwait(true);
        }
    }

    private async Task DeputyMonthsAsync(Scenario s)
    {
        var person = s.Executor;
        var february = s.PeriodKey + 1;
        long januaryRun, februaryRun;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(s.DocumentId, s.SheetDefId));
            var key = new PeriodKey(february);
            db.Periods.Add(new Period(
                s.ProjectId, key, (byte)key.Sequence, new DateOnly(key.Year, key.Sequence, 1),
                new DateOnly(key.Year, key.Sequence, DateTime.DaysInMonth(key.Year, key.Sequence))));

            // Заступник на аркуш і січень; окрема роль без гранта — лише право бачити розрахунки (Calculation.View).
            var deputyRole = await db.Roles.Where(r => r.Code == EcrCode.Create("DocumentDeputy")).Select(r => r.Id).SingleAsync().ConfigureAwait(true);
            var deputy = new RoleAssignment(deputyRole, person.Id, null);
            deputy.SetScope(RoleAssignmentScope.Create([s.ProjectId], [s.SheetCode], new PeriodKey(s.PeriodKey), new PeriodKey(s.PeriodKey)));
            db.RoleAssignments.Add(deputy);
            var calcView = new Role(
                EcrCode.Create($"OM_{Guid.NewGuid():N}"), new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "Calc view" }));
            db.Roles.Add(calcView);
            await db.SaveChangesAsync().ConfigureAwait(true);
            db.RolePermissions.Add(new RolePermission(calcView.Id, "Calculation.View"));
            db.RoleAssignments.Add(new RoleAssignment(calcView.Id, person.Id, null));
            var ownerCalcView = new RoleAssignment(calcView.Id, s.Owner.Id, null);
            db.RoleAssignments.Add(ownerCalcView);

            // Дані обох місяців — виробничими сутностями: актуальні прогони січня й лютого, виняток «відкрито» лютого.
            var startedAt = DateTime.UtcNow.AddHours(-2);
            var jan = new CalculationRun(s.ProjectId, s.PeriodKey, triggeredByUserId: null, startedAt, s.DocumentId);
            jan.Complete("Succeeded", startedAt.AddMinutes(1), "{}", errorMessage: null);
            jan.MakeCurrent();
            var feb = new CalculationRun(s.ProjectId, february, triggeredByUserId: null, startedAt, s.DocumentId);
            feb.Complete("Succeeded", startedAt.AddMinutes(2), "{}", errorMessage: null);
            feb.MakeCurrent();
            db.CalculationRuns.AddRange(jan, feb);
            db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
                s.DocumentId, february, DateTime.UtcNow.AddDays(1), "b30 лютий", s.Admin.Id, DateTime.UtcNow));
            await db.SaveChangesAsync().ConfigureAwait(true);
            (januaryRun, februaryRun) = (jan.Id, feb.Id);
        }

        using var app = new EcrApiFactory(sql);
        using (var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        }

        using var client = await SignedInAsync(app, person).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        Uri Doc(string tail) => new($"/api/v1/documents/{Num(s.DocumentId)}/{tail}", UriKind.Relative);

        // Січень (місяць області) — є.
        var janRun = await JsonAsync(await client.GetAsync(Doc($"calculation-run?periodKey={Num(s.PeriodKey)}")).ConfigureAwait(true), HttpStatusCode.OK, app)
            .ConfigureAwait(true);
        Assert.Equal(januaryRun, janRun.GetProperty("runId").GetInt64());
        await JsonAsync(await client.GetAsync(Doc($"calc-status?periodKey={Num(s.PeriodKey)}")).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);

        // Лютий (поза областю) — документа для заступника немає: 404 замість прогону, стану й винятку чужого місяця.
        // ✎ огляд R3 HIGH-1: і проблеми розрахунку лютого (calculation-issues: проблеми джерела лютого з моментами й документом).
        foreach (var tail in new[] { "calculation-run", "calc-status", "period-reopen", "calculation-issues" })
        {
            using var outside = await client.GetAsync(Doc($"{tail}?periodKey={Num(february)}")).ConfigureAwait(true);
            var body = await outside.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(outside.StatusCode == HttpStatusCode.NotFound, $"{tail} лютого: {outside.StatusCode}: {body}");
        }

        await ValidationMonthsAsync(s, client, owner, app, february).ConfigureAwait(true);

        // Перелік за рік: смуга й винятки — лише січень.
        var year = await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/documents?projectId={Num(s.ProjectId)}&year={Num(s.PeriodKey / 100)}", UriKind.Relative))
                .ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var row = Assert.Single(year.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetInt64() == s.DocumentId);
        Assert.DoesNotContain(february, Periods(row, "periodStates"));
        Assert.Contains(s.PeriodKey, Periods(row, "periodStates"));
        Assert.DoesNotContain(february, Periods(row, "reopenedPeriods"));

        // AC-3: власник — без змін (лютий є всюди).
        var ownerRun = await JsonAsync(await owner.GetAsync(Doc($"calculation-run?periodKey={Num(february)}")).ConfigureAwait(true), HttpStatusCode.OK, app)
            .ConfigureAwait(true);
        Assert.Equal(februaryRun, ownerRun.GetProperty("runId").GetInt64());
        await JsonAsync(await owner.GetAsync(Doc($"calc-status?periodKey={Num(february)}")).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        await JsonAsync(await owner.GetAsync(Doc($"calculation-issues?periodKey={Num(february)}")).ConfigureAwait(true), HttpStatusCode.OK, app)
            .ConfigureAwait(true);
        var reopen = await JsonAsync(await owner.GetAsync(Doc($"period-reopen?periodKey={Num(february)}")).ConfigureAwait(true), HttpStatusCode.OK, app)
            .ConfigureAwait(true);
        Assert.NotEqual(JsonValueKind.Null, reopen.GetProperty("active").ValueKind);
        var ownerYear = await JsonAsync(
            await owner.GetAsync(new Uri($"/api/v1/documents?projectId={Num(s.ProjectId)}&year={Num(s.PeriodKey / 100)}", UriKind.Relative))
                .ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var ownerRow = Assert.Single(ownerYear.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetInt64() == s.DocumentId);
        Assert.Contains(february, Periods(ownerRow, "periodStates"));
        Assert.Contains(february, Periods(ownerRow, "reopenedPeriods"));
    }

    /// <summary>
    /// ⛔ S-3 (аудит 17.12): перевірка, збережена перевірка й ціль подання — теж за місяцем області. Лютий: <c>validate</c>,
    /// <c>validation</c>, <c>submission-target</c> — 404 і ЖОДНОГО запису <c>wf.ValidationResult</c>; <c>revalidate</c> січня з
    /// лютим — лише січень; компактні цілі подання січня — без лютого. Власник — лютий перевіряє як і доти.
    /// </summary>
    /// <remarks>Мутація (червоніє): <c>RequireVisibleAsync</c> замість <c>RequireVisibleInPeriodAsync</c> у перевірці — 200 лютого.</remarks>
    private async Task ValidationMonthsAsync(Scenario s, HttpClient client, HttpClient owner, EcrApiFactory app, int february)
    {
        Uri Doc(string tail) => new($"/api/v1/documents/{Num(s.DocumentId)}/{tail}", UriKind.Relative);

        using (var validate = await client.PostAsJsonAsync(Doc("validate"), new { periodKey = february }).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.NotFound, validate.StatusCode);
        }

        foreach (var tail in new[] { $"validation?periodKey={Num(february)}", $"submission-target?sheetDefId={Num(s.SheetDefId)}&periodKey={Num(february)}" })
        {
            using var outside = await client.GetAsync(Doc(tail)).ConfigureAwait(true);
            Assert.True(outside.StatusCode == HttpStatusCode.NotFound, $"{tail}: {outside.StatusCode}");
        }

        var revalidate = await JsonAsync(
            await client.PostAsJsonAsync(Doc("revalidate"), new { periodKey = s.PeriodKey, months = new[] { s.PeriodKey, february } }).ConfigureAwait(true),
            HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal([s.PeriodKey], revalidate.GetProperty("validations").EnumerateArray().Select(v => v.GetProperty("periodKey").GetInt32()));
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var stored = await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM wf.ValidationResult WHERE DocumentId = {s.DocumentId} AND PeriodKey = {february}")
                .SingleAsync().ConfigureAwait(true);
            Assert.Equal(0, stored);
        }

        using (var compact = await client.GetAsync(Doc($"submission-targets/compact?periodKey={Num(s.PeriodKey)}&sheetDefId={Num(s.SheetDefId)}")).ConfigureAwait(true))
        {
            var body = await compact.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(compact.StatusCode == HttpStatusCode.OK, $"compact: {compact.StatusCode}: {body}");
            Assert.DoesNotContain(Num(february), body, StringComparison.Ordinal);
        }

        // Власник — без змін.
        await JsonAsync(await owner.PostAsJsonAsync(Doc("validate"), new { periodKey = february }).ConfigureAwait(true), HttpStatusCode.OK, app)
            .ConfigureAwait(true);
    }

    private static List<int> Periods(JsonElement row, string property)
        => row.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(p => p.GetProperty("periodKey").GetInt32())]
            : [];
}
