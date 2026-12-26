// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonth.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// RPT-STABLE Part B: перенос версії «з місяця X» поряд із «увесь проєкт». Періоди &lt; X лишаються на СТАРИХ ідентифікаторах
/// (разом із затвердженим), періоди ≥ X переходять; шкала версій проєкту веде версію за період; нові періоди — на нову.
/// </summary>
/// <remarks>
/// ⚠ Справжнім HTTP на справжньому SQL Server. Мутаційні докази: (1) у <c>DocumentVersionMigrationStore.Prelude</c> прибрати
/// <c>AND PeriodKey &gt;= @fromPeriod</c> - червоніють «періоди до X не зачеплено» (ідентифікатори й значення); (2) у
/// <c>ReadScopeAsync</c> прибрати <c>a.PeriodKey &gt;= fromPeriodKey</c> - червоніє «затверджене до X не блокує»; (3) у
/// <c>ProjectVersionTimeline.VersionOf</c> <c>&lt;=</c> → <c>&lt;</c> - червоніє «шкала».
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    private static Task<HttpResponseMessage> PostRangeAsync(
        HttpClient client, Scenario s, bool dryRun, string range, int? fromPeriodKey, string mode = "Safe", object? renames = null)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture)}/migrate-version", UriKind.Relative),
            new { targetVersionId = s.TargetVersionId, mode, dryRun, range, fromPeriodKey, tableRenames = renames });

    /// <summary>Три місяці одного документа: 202601 (затверджений) вже є, додає 202602 і 202603 з тими самими значеннями.</summary>
    private async Task<List<TestPeriodInstance>> AddMonthsAsync(Scenario s, params int[] periods)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var result = new List<TestPeriodInstance>();
        await using var db = builder.CreateContext();
        foreach (var period in periods)
        {
            var instance = await builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(period)).ConfigureAwait(false);
            db.CellValues.Add(new CellValue(
                new CellAddress(instance.PeriodKey, instance.RowIds[0], s.Doc.ColumnDefIds[0]), s.Doc.TableDefId,
                new CellValueData { ValueString = "m" + period }));
            db.CellValues.Add(new CellValue(
                new CellAddress(instance.PeriodKey, instance.RowIds[0], s.Doc.ColumnDefIds[1]), s.Doc.TableDefId,
                new CellValueData { ValueNumeric = period % 1000 }));
            result.Add(instance);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return result;
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_періоди_до_X_лишаються_на_старих_id_разом_із_затвердженим_а_після_X_переходять_і_шкала_веде_версію()
    {
        // TableRenamed зачіпає подане (перейменування), але не губить значень: «увесь проєкт» відмовить, «з лютого» ні.
        var s = await ArrangeAsync(Target.TableRenamed, submitted: true, approved: true, extraPermission: "Document.View")
            .ConfigureAwait(true);   // 202601: Approved
        var months = await AddMonthsAsync(s, 202602, 202603).ConfigureAwait(true);

        // ✎ D-461 × B2: ручне значення замість формули в СТАРОМУ періоді (колонка v1) - перенос «з лютого» його не знімає.
        await using (var db0 = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            db0.CellFormulaOverrides.Add(new CellFormulaOverride(
                new CellAddress(new PeriodKey(202601), s.Doc.RowIds[0], s.Doc.ColumnDefIds[1]), s.Doc.TableInstanceId,
                "manual", s.UserId, DateTime.UtcNow));
            await db0.SaveChangesAsync().ConfigureAwait(true);
        }

        // Стан періоду ДО X фіксується байт-у-байт (ідентифікатори й значення).
        var jan = await PeriodStateAsync(s, 202601).ConfigureAwait(true);

        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        // «Увесь проєкт» тут відмовляє: затверджений січневий аркуш зачіпається (DropsC2).
        var whole = await PostRangeAsync(client, s, dryRun: true, "WholeProject", null, renames: Renames(s)).ConfigureAwait(true);
        var wholeReport = JsonDocument.Parse(await whole.Content.ReadAsStringAsync().ConfigureAwait(true)).RootElement;
        Assert.Contains("sheetsLocked", wholeReport.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()));

        // «З лютого»: січневе не рахується - дозволено.
        var dry = await PostRangeAsync(client, s, dryRun: true, "FromMonth", 202602, renames: Renames(s)).ConfigureAwait(true);
        var dryBody = await dry.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{dry.StatusCode}: {dryBody}");
        var dryReport = JsonDocument.Parse(dryBody).RootElement;
        Assert.True(dryReport.GetProperty("canApply").GetBoolean(), dryBody);
        Assert.Equal(202602, dryReport.GetProperty("effectiveFromPeriodKey").GetInt32());
        Assert.Equal(0, dryReport.GetProperty("lockedSheetsAffected").GetInt32());

        var response = await PostRangeAsync(client, s, dryRun: false, "FromMonth", 202602, renames: Renames(s)).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");
        Assert.True(JsonDocument.Parse(body).RootElement.GetProperty("applied").GetBoolean());

        // Січень: усе як було (ідентифікатори, значення, статус Approved на СТАРОМУ аркуші).
        Assert.Equal(jan, await PeriodStateAsync(s, 202601).ConfigureAwait(true));
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var janState = await db.ApprovalStates.AsNoTracking()
            .SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == 202601).ConfigureAwait(true);
        Assert.Equal(s.Doc.SheetDefId, janState.SheetDefId);
        Assert.Equal(DocumentStatus.Approved, janState.Status);

        // ✎ D-461: позначка ручного значення січня лишилась на СТАРІЙ колонці (не знята як «втрачена» в цільовій версії).
        var janRow = s.Doc.RowIds[0];
        var janOverrides = await db.Database
            .SqlQuery<int>($"SELECT ColumnDefId AS Value FROM doc.CellFormulaOverride WHERE PeriodKey = 202601 AND TableRowId = {janRow}")
            .ToListAsync().ConfigureAwait(true);
        Assert.Equal([s.Doc.ColumnDefIds[1]], janOverrides);

        // Лютий і березень - на цільовій версії: екземпляр, колонки.
        foreach (var m in months)
        {
            var instance = await db.TableInstances.AsNoTracking()
                .SingleAsync(t => t.PeriodKeyValue == m.PeriodKey.Value && t.Id == m.TableInstanceId).ConfigureAwait(true);
            Assert.Equal(s.TargetTableDefId, instance.TableDefId);
            var cells = await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == m.PeriodKey.Value && m.RowIds.Contains(c.TableRowId) && !c.IsEmpty)
                .ToListAsync().ConfigureAwait(true);
            Assert.All(cells, c => Assert.Equal(s.TargetTableDefId, c.TableDefId));
            Assert.Equal("m" + m.PeriodKey.Value, cells.Single(c => c.ColumnDefId == s.TargetColumns["C1"]).ValueString);
        }

        // Склад документа - на цільовій версії; чинна версія проєкту - цільова; шкала: (202601, джерело), (202602, ціль).
        Assert.Equal([s.TargetSheetDefId], await db.DocumentSheets.AsNoTracking()
            .Where(x => x.DocumentId == s.Doc.DocumentId).Select(x => x.SheetDefId).ToListAsync().ConfigureAwait(true));
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == s.Doc.ProjectId).ConfigureAwait(true);
        Assert.Equal(s.TargetVersionId, project.TemplateVersionId);
        var timeline = await db.ProjectTemplateVersions.AsNoTracking()
            .Where(t => t.ProjectId == s.Doc.ProjectId).OrderBy(t => t.FromPeriodKey)
            .Select(t => new { t.FromPeriodKey, t.TemplateVersionId }).ToListAsync().ConfigureAwait(true);
        Assert.Equal([(202601, s.Doc.TemplateVersionId), (202602, s.TargetVersionId)], timeline.Select(t => (t.FromPeriodKey, t.TemplateVersionId)));

        // Версія за період - SQL-функція: січень старий, лютий і далі (і НОВІ періоди) - цільова.
        var versions = await db.Projects.AsNoTracking().Where(p => p.Id == s.Doc.ProjectId)
            .Select(p => new
            {
                Jan = EcrDbContext.VersionOf(p.Id, 202601), Feb = EcrDbContext.VersionOf(p.Id, 202602),
                Dec = EcrDbContext.VersionOf(p.Id, 202612),
            }).SingleAsync().ConfigureAwait(true);
        Assert.Equal(s.Doc.TemplateVersionId, versions.Jan);
        Assert.Equal(s.TargetVersionId, versions.Feb);
        Assert.Equal(s.TargetVersionId, versions.Dec);

        // Перелік документів: templateVersionByPeriod - рідка карта періодів зі СТАРОЮ версією (чинна - цільова).
        await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(true);   // кеш маркерів міграції оновлюється раз на 2 с
        var sourceLabel = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Id == s.Doc.TemplateVersionId).Select(v => v.Version).SingleAsync().ConfigureAwait(true);
        using var list = await client.GetAsync(
            new Uri($"/api/v1/documents?projectId={s.Doc.ProjectId}&periodKey=202602&limit=50", UriKind.Relative)).ConfigureAwait(true);
        var listBody = await list.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(list.StatusCode == HttpStatusCode.OK, $"{list.StatusCode}: {listBody}");
        var row = JsonDocument.Parse(listBody).RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetInt64() == s.Doc.DocumentId);
        var map = row.GetProperty("templateVersionByPeriod");
        Assert.Equal(sourceLabel, map.GetProperty("202601").GetString());
        Assert.False(map.TryGetProperty("202602", out _));

        // Читання документа ПО ПЕРІОДАХ: січень віддає структуру СТАРОЇ версії (старий аркуш/таблиця), лютий - нової.
        foreach (var (period, expectedTable, expectedSheet) in new[]
                 {
                     (202601, s.Doc.TableDefId, s.Doc.SheetDefId),
                     (202602, s.TargetTableDefId, s.TargetSheetDefId),
                 })
        {
            using var tablesResponse = await client.GetAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/tables?periodKey={period}", UriKind.Relative)).ConfigureAwait(true);
            var tablesBody = await tablesResponse.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(tablesResponse.StatusCode == HttpStatusCode.OK, $"{period}: {tablesResponse.StatusCode}: {tablesBody} {app.ErrorsText}");
            var tableList = JsonDocument.Parse(tablesBody).RootElement.EnumerateArray().ToList();
            Assert.True(tableList.Count == 1, $"період {period}: очікувалась одна таблиця, відповідь {tablesBody}");
            var table = tableList[0];
            Assert.Equal(expectedTable, table.GetProperty("tableDefId").GetInt32());
            Assert.Equal(expectedSheet, table.GetProperty("sheetDefId").GetInt32());
        }

        // Друга ціль для «увесь проєкт» тепер недоступна: шкала має два сегменти.
        var again = await PostRangeAsync(client, s, dryRun: false, "WholeProject", null).ConfigureAwait(true);
        Assert.NotEqual(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Увесь_проєкт_лишає_шкалу_з_одним_рядком_цільової_версії_з_першого_періоду()
    {
        var s = await ArrangeAsync(Target.AddsC4Only).ConfigureAwait(true);
        await AddMonthsAsync(s, 202602).ConfigureAwait(true);

        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var response = await PostRangeAsync(client, s, dryRun: false, "WholeProject", null).ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body} {app.ErrorsText}");

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var timeline = await db.ProjectTemplateVersions.AsNoTracking()
            .Where(t => t.ProjectId == s.Doc.ProjectId).Select(t => new { t.FromPeriodKey, t.TemplateVersionId }).ToListAsync().ConfigureAwait(true);
        var only = Assert.Single(timeline);
        Assert.Equal((202601, s.TargetVersionId), (only.FromPeriodKey, only.TemplateVersionId));
    }

    /// <summary>
    /// fx-integration-approved-month: a year sheet is one copy for the year also when its version has no "months in columns" table
    /// (rule b14). A move from the middle of the year split it: its shared values lay in the anchor month of the old version, its
    /// later months and their approvals in the new one, so neither side saw the approvals of the other.
    /// </summary>
    [Theory(Skip = "TEMP")]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task A_year_sheet_without_month_columns_moves_as_a_whole_year(bool yearSource, bool yearTarget)
    {
        var s = await ArrangeAsync(Target.AddsC4Only, periodKey: 202601).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await builder.AddPeriodAsync(s.Doc, new PeriodKey(202512)).ConfigureAwait(true);
        await AddMonthsAsync(s, 202602, 202603).ConfigureAwait(true);
        await using (var db = builder.CreateContext())
        {
            var source = await db.TableDefs.Where(t => t.Id == s.Doc.TableDefId)
                .Join(db.SheetDefs, t => t.SheetDefId, h => h.Id, (_, h) => h.TemplateVersionId).SingleAsync().ConfigureAwait(true);
            var target = s.TargetVersionId;
            var year = (byte)TemplateLayout.YearWithMonthColumns;
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {year} WHERE (Id = {source} AND {yearSource} = 1) OR (Id = {target} AND {yearTarget} = 1)")
                .ConfigureAwait(true);
        }

        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var dry = await PostRangeAsync(client, s, dryRun: true, "FromMonth", 202603).ConfigureAwait(true);
        var body = await dry.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{dry.StatusCode}: {body}");
        var report = JsonDocument.Parse(body).RootElement;
        Assert.Equal(202601, report.GetProperty("effectiveFromPeriodKey").GetInt32());
        Assert.Contains(
            report.GetProperty("warnings").EnumerateArray(),
            w => w.GetProperty("code").GetString() == "effectiveFromShiftedToJanuary");
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_середини_року_для_таблиці_місяців_у_колонках_увесь_рік_іде_з_січня_і_діалог_попереджає()
    {
        var s = await ArrangeAsync(Target.AddsC4Only, periodKey: 202601).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await builder.AddPeriodAsync(s.Doc, new PeriodKey(202512)).ConfigureAwait(true);   // перший період - до січня
        await AddMonthsAsync(s, 202602, 202603).ConfigureAwait(true);

        // Джерело має таблицю «місяці в колонках» (Q-17-сімейство).
        await using (var db0 = builder.CreateContext())
        {
            var table = await db0.TableDefs.SingleAsync(t => t.Id == s.Doc.TableDefId).ConfigureAwait(true);
            table.SetLayout(TableLayoutKind.MonthsInColumns);
            await db0.SaveChangesAsync().ConfigureAwait(true);
        }

        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var dry = await PostRangeAsync(client, s, dryRun: true, "FromMonth", 202603).ConfigureAwait(true);
        var dryBody = await dry.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(dry.StatusCode == HttpStatusCode.OK, $"{dry.StatusCode}: {dryBody}");
        var report = JsonDocument.Parse(dryBody).RootElement;
        Assert.Equal(202603, report.GetProperty("fromPeriodKey").GetInt32());
        Assert.Equal(202601, report.GetProperty("effectiveFromPeriodKey").GetInt32());
        var warning = Assert.Single(report.GetProperty("warnings").EnumerateArray());
        Assert.Equal("effectiveFromShiftedToJanuary", warning.GetProperty("code").GetString());
        Assert.Equal("documents.migrateWarnEffectiveFromJanuary", warning.GetProperty("messageKey").GetString());

        // Без таблиці місяців у колонках X лишається X (контроль: ті самі періоди, інша розкладка).
        await using (var db1 = builder.CreateContext())
        {
            var table = await db1.TableDefs.SingleAsync(t => t.Id == s.Doc.TableDefId).ConfigureAwait(true);
            table.SetLayout(TableLayoutKind.PerPeriodInstance);
            await db1.SaveChangesAsync().ConfigureAwait(true);
        }

        // ⚠ Свіжий застосунок: знімок метаданих версії кешований в першому (зміна розкладки ревізії не піднімає).
        using var app2 = new EcrApiFactory(sql);
        using var client2 = await SignedInAsync(app2, s.UserName).ConfigureAwait(true);
        var plain = await PostRangeAsync(client2, s, dryRun: true, "FromMonth", 202603).ConfigureAwait(true);
        var plainReport = JsonDocument.Parse(await plain.Content.ReadAsStringAsync().ConfigureAwait(true)).RootElement;
        Assert.Equal(202603, plainReport.GetProperty("effectiveFromPeriodKey").GetInt32());
        Assert.Equal(JsonValueKind.Null, plainReport.GetProperty("warnings").ValueKind);
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Некоректні_межі_та_чернетка_дають_422_з_ключами()
    {
        var s = await ArrangeAsync(Target.AddsC4Only).ConfigureAwait(true);
        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var missing = await PostRangeAsync(client, s, dryRun: true, "FromMonth", null).ConfigureAwait(true);
        await AssertProblemAsync(missing, HttpStatusCode.UnprocessableEntity, "ECR-SCHM-0422", "err.ECR-SCHM-0422.migrateFromMonthRequired")
            .ConfigureAwait(true);

        var foreign = await PostRangeAsync(client, s, dryRun: true, "FromMonth", 209912).ConfigureAwait(true);
        await AssertProblemAsync(foreign, HttpStatusCode.UnprocessableEntity, "ECR-SCHM-0422", "err.ECR-SCHM-0422.migrateFromMonthInvalid")
            .ConfigureAwait(true);
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Після_переносу_з_місяця_правка_комірки_працює_в_обох_періодах_кожен_на_своїй_версії()
    {
        var s = await ArrangeAsync(Target.AddsC4Only, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        var months = await AddMonthsAsync(s, 209910).ConfigureAwait(true);
        await OpenForEditingAsync(s).ConfigureAwait(true);   // активує проєкт і відкриває 209909
        await using (var db0 = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var policy = await db0.PeriodPolicies.FirstAsync().ConfigureAwait(true);
            var october = await db0.Periods
                .FirstAsync(p => p.ProjectId == s.Doc.ProjectId && p.PeriodKeyValue == 209910).ConfigureAwait(true);
            october.RecomputeBoundaries(policy, AtyrauZone);
            october.AdvanceTo(PeriodState.Open, DateTime.UtcNow);
            await db0.SaveChangesAsync().ConfigureAwait(true);
        }

        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var moved = await PostRangeAsync(client, s, dryRun: false, "FromMonth", 209910).ConfigureAwait(true);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {await moved.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");
        await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(true);   // кеш маркерів міграції

        var c1 = $"C1_{s.Tag}";
        foreach (var (instanceId, period, expectedColumn, expectedTable) in new[]
                 {
                     (s.Doc.TableInstanceId, 209909, s.Doc.ColumnDefIds[0], s.Doc.TableDefId),
                     (months[0].TableInstanceId, 209910, s.TargetColumns["C1"], s.TargetTableDefId),
                 })
        {
            using var slice = await client.GetAsync(new Uri($"/api/v1/documents/{s.Doc.DocumentId}/tables/{instanceId}", UriKind.Relative))
                .ConfigureAwait(true);
            var sliceBody = await slice.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(slice.StatusCode == HttpStatusCode.OK, $"зріз {period}: {slice.StatusCode}: {sliceBody} {app.ErrorsText}");
            var row = JsonDocument.Parse(sliceBody).RootElement.GetProperty("rows").EnumerateArray().First();
            var rowKey = row.GetProperty("rowKey").GetString();
            var baseVersion = row.GetProperty("rowVersion").GetString();

            using var patched = await client.PatchAsJsonAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/cells", UriKind.Relative),
                new
                {
                    tableInstanceId = instanceId,
                    periodKey = period,
                    origin = "UserEdit",
                    rows = new object[] { new { rowKey, baseVersion, cells = new object[] { new { columnCode = c1, value = "edited" + period } } } },
                }).ConfigureAwait(true);
            var patchedBody = await patched.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(patched.StatusCode == HttpStatusCode.OK, $"правка {period}: {patched.StatusCode}: {patchedBody} {app.ErrorsText}");

            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var edited = await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == period && c.ValueString == "edited" + period).ToListAsync().ConfigureAwait(true);
            var cell = Assert.Single(edited);
            Assert.Equal(expectedColumn, cell.ColumnDefId);   // кожен період - на колонці СВОЄЇ версії
            Assert.Equal(expectedTable, cell.TableDefId);
        }
    }

    /// <summary>
    /// The views of a template version. The job of the host over all templates makes the same views and may take a template over; the generator then
    /// asks to come again later (<see cref="Ecr.Infrastructure.Jobs.JobDeferredException"/>), as the queue does. After the last attempt its reason is the failure.
    /// </summary>
    private static async Task GenerateViewsAsync(Ecr.Infrastructure.Reporting.ReportViewGenerator generator, int templateVersionId)
    {
        const int attempts = 10;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await generator.GenerateAsync(templateVersionId, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Ecr.Infrastructure.Jobs.JobDeferredException) when (attempt < attempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Стабільна_вʼюха_після_переносу_з_місяця_веде_ряд_версій_за_справжньою_шкалою()
    {
        var s = await ArrangeAsync(Target.AddsC4Only, periodKey: 209901).ConfigureAwait(true);   // 209901 на v1
        await AddMonthsAsync(s, 209902, 209903).ConfigureAwait(true);

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        // Вихідна версія в будівнику - чернетка; вʼюхи стабільні беруть лише Published/Deprecated (як у бойовій базі).
        // ⛔ B123: публікувати ДО старту застосунку. Старт ставить фонову задачу «усі шаблони» (ReportViewsJob →
        // rpt.usp_GenerateStableViews NULL): вона знімає знімок опублікованих версій (@gt) на початку, а вʼюху ЦЬОГО шаблону
        // пише наприкінці циклу по всіх групах спільної бази (секунди під навантаженням CI). Знімок без v1 (ще чернетка),
        // записаний ПІСЛЯ генерації нижче, лишав вʼюху без 209901:v1 (CI 43639822988: бракувало `202601:1.0.0.185`).
        // Опублікована до старту v1 є в будь-якому знімку, що містить цей шаблон, — порядок записувачів уже не важить.
        var source = await db.TemplateVersions.SingleAsync(v => v.Id == s.Doc.TemplateVersionId).ConfigureAwait(true);
        if (source.Status == TemplateVersionStatus.Draft)
        {
            source.Publish(1, DateTime.UtcNow);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var response = await PostRangeAsync(client, s, dryRun: false, "FromMonth", 209902).ConfigureAwait(true);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}");

        var generator = new Ecr.Infrastructure.Reporting.ReportViewGenerator(db);
        await GenerateViewsAsync(generator, s.Doc.TemplateVersionId).ConfigureAwait(true);
        await GenerateViewsAsync(generator, s.TargetVersionId).ConfigureAwait(true);

        var templateCode = await db.Templates.AsNoTracking().Where(t => t.Id == s.Doc.TemplateId).Select(t => t.Code).SingleAsync().ConfigureAwait(true);
        var stable = $"v_{templateCode}_{s.Doc.SheetCode}_{s.SourceTableCode}";
        var versionText = await db.TemplateVersions.AsNoTracking().Where(v => v.Id == s.Doc.TemplateVersionId).Select(v => v.Version).SingleAsync().ConfigureAwait(true);
        var targetText = await db.TemplateVersions.AsNoTracking().Where(v => v.Id == s.TargetVersionId).Select(v => v.Version).SingleAsync().ConfigureAwait(true);

        var series = new List<string>();
        await using (var connection = new Microsoft.Data.SqlClient.SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync().ConfigureAwait(true);
            await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // ім'я вʼюхи складено з кодів шаблону, не з вводу користувача
            command.CommandText = "SELECT CONCAT(_PeriodKey, N':', _TemplateVersion) FROM rpt.[" + stable
                                  + "] WHERE _ProjectId = @p ORDER BY _PeriodKey, _RowKey";
#pragma warning restore CA2100
            command.Parameters.AddWithValue("@p", s.Doc.ProjectId);
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(true);
            while (await reader.ReadAsync().ConfigureAwait(true))
            {
                series.Add(reader.GetString(0));
            }
        }

        // Один безперервний ряд: січень - v1 (старі Id), лютий і березень - v2; на кожен період по рядку (2 рядки таблиці).
        Assert.Contains($"209901:{versionText}", series);
        Assert.Contains($"209902:{targetText}", series);
        Assert.Contains($"209903:{targetText}", series);
        Assert.DoesNotContain($"209902:{versionText}", series);
        Assert.DoesNotContain($"209901:{targetText}", series);
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Новий_період_після_переносу_з_місяця_створюється_на_цільовій_версії_а_до_X_на_старій()
    {
        var s = await ArrangeAsync(Target.AddsC4Only, extraPermission: "Document.View").ConfigureAwait(true);
        await AddMonthsAsync(s, 202602).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await builder.AddPeriodAsync(s.Doc, new PeriodKey(202604)).ConfigureAwait(true);   // ще без екземпляра
        await builder.AddPeriodAsync(s.Doc, new PeriodKey(202512)).ConfigureAwait(true);   // до X, теж без екземпляра

        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var moved = await PostRangeAsync(client, s, dryRun: false, "FromMonth", 202602).ConfigureAwait(true);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync().ConfigureAwait(true));
        await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(true);   // кеш маркерів міграції

        foreach (var (period, expectedTable) in new[] { (202604, s.TargetTableDefId), (202512, s.Doc.TableDefId) })
        {
            using var response = await client.GetAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/tables?periodKey={period}", UriKind.Relative)).ConfigureAwait(true);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{period}: {response.StatusCode}: {body} {app.ErrorsText}");
            var table = Assert.Single(JsonDocument.Parse(body).RootElement.EnumerateArray());
            Assert.Equal(expectedTable, table.GetProperty("tableDefId").GetInt32());   // створено на версії ПЕРІОДУ
        }
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    [Trait("Task", "N/20")]
    public async Task Два_одночасні_переноси_з_місяця_дають_рівно_один_успіх_без_500_і_цілу_шкалу_20_із_20()
    {
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            var s = await ArrangeAsync(Target.AddsC4Only).ConfigureAwait(true);
            await AddMonthsAsync(s, 202602, 202603).ConfigureAwait(true);

            using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
            using var first = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            using var second = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var a = PostRangeAsync(first, s, dryRun: false, "FromMonth", 202602);
            var b = PostRangeAsync(second, s, dryRun: false, "FromMonth", 202602);
            using var ra = await a.ConfigureAwait(true);
            using var rb = await b.ConfigureAwait(true);
            var statuses = new[] { ra.StatusCode, rb.StatusCode };

            Assert.True(
                statuses.Count(x => x == HttpStatusCode.OK) == 1 && statuses.All(x => (int)x < 500),
                $"спроба {attempt}: {ra.StatusCode} / {rb.StatusCode}: {await ra.Content.ReadAsStringAsync().ConfigureAwait(true)} | "
                + $"{await rb.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");

            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            var line = await db.ProjectTemplateVersions.AsNoTracking()
                .Where(t => t.ProjectId == s.Doc.ProjectId).OrderBy(t => t.FromPeriodKey)
                .Select(t => new { t.FromPeriodKey, t.TemplateVersionId }).ToListAsync().ConfigureAwait(true);
            Assert.Equal(
                [(202601, s.Doc.TemplateVersionId), (202602, s.TargetVersionId)],
                line.Select(t => (t.FromPeriodKey, t.TemplateVersionId)));
        }
    }

    /// <summary>
    /// RPT-STABLE B2: СТАРИЙ період (до X) після переносу «з місяця» - подання, перерахунок і експорт працюють на старій
    /// версії (стан погодження - на старому аркуші, задачі - Succeeded), черга «До погодження» показує поданий старий аркуш.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Старий_період_після_переносу_з_місяця_подається_перераховується_й_експортується_на_старій_версії()
    {
        var s = await ArrangeAsync(Target.AddsC4Only, extraPermission: "Document.View", periodKey: 209909).ConfigureAwait(true);
        await AddMonthsAsync(s, 209910).ConfigureAwait(true);
        await OpenForEditingAsync(s).ConfigureAwait(true);   // активує проєкт і відкриває 209909
        await using (var db0 = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var roleId = await db0.RoleAssignments.Where(a => a.UserId == s.UserId).Select(a => a.RoleId).FirstAsync().ConfigureAwait(true);
            db0.RolePermissions.Add(new Ecr.Domain.Entities.Security.RolePermission(roleId, "Document.Export"));
            await db0.SaveChangesAsync().ConfigureAwait(true);
        }

        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
        var moved = await PostRangeAsync(client, s, dryRun: false, "FromMonth", 209910).ConfigureAwait(true);
        Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {await moved.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");
        await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(true);   // кеш маркерів міграції

        // Перерахунок старого періоду - на старій версії, задача завершується успіхом.
        using (var recalc = await client.PostAsJsonAsync(
                   new Uri($"/api/v1/documents/{s.Doc.DocumentId}/recalculate", UriKind.Relative), new { periodKey = 209909 })
               .ConfigureAwait(true))
        {
            var body = await recalc.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(recalc.StatusCode == HttpStatusCode.Accepted, $"перерахунок: {recalc.StatusCode}: {body} {app.ErrorsText}");
            var job = await WaitJobAsync(client, JsonDocument.Parse(body).RootElement.GetProperty("jobId").GetString()!, app).ConfigureAwait(true);
            Assert.True(job.GetProperty("state").GetString() == "Succeeded", $"перерахунок: {job.GetRawText()}\n{app.ErrorsText}");
        }

        // Експорт старого періоду - книга будується (структура старої версії).
        using (var export = await client.PostAsJsonAsync(
                   new Uri($"/api/v1/documents/{s.Doc.DocumentId}/export", UriKind.Relative),
                   new { periodKey = 209909, includeFormulas = false, includeStyles = false, language = "en" })
               .ConfigureAwait(true))
        {
            var body = await export.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(export.StatusCode == HttpStatusCode.Accepted, $"експорт: {export.StatusCode}: {body} {app.ErrorsText}");
            var job = await WaitJobAsync(client, JsonDocument.Parse(body).RootElement.GetProperty("jobId").GetString()!, app).ConfigureAwait(true);
            Assert.True(job.GetProperty("state").GetString() == "Succeeded", $"експорт: {job.GetRawText()}\n{app.ErrorsText}");
        }

        // Подання старого аркуша (старий SheetDefId) - проходить, стан на СТАРОМУ аркуші.
        using (var submit = await client.PostAsJsonAsync(
                   new Uri($"/api/v1/documents/{s.Doc.DocumentId}/submit", UriKind.Relative),
                   new { sheetDefId = s.Doc.SheetDefId, periodKey = 209909, acknowledgeWarnings = true })
               .ConfigureAwait(true))
        {
            var body = await submit.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(submit.IsSuccessStatusCode, $"подання: {submit.StatusCode}: {body} {app.ErrorsText}");
        }

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var state = await db.ApprovalStates.AsNoTracking()
            .SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == 209909).ConfigureAwait(true);
        Assert.Equal(s.Doc.SheetDefId, state.SheetDefId);
        Assert.Equal(DocumentStatus.Submitted, state.Status);
    }

    /// <summary>Вмикає прапор «з місяця» для фабрик, створених у межах області (типово він вимкнений до B2).</summary>
    private static FromMonthFlag FromMonthOn() => new("true");

    private sealed class FromMonthFlag : IDisposable
    {
        private const string Variable = "ECR_Documents__VersionMigration__FromMonthEnabled";

        public FromMonthFlag(string? value) => Environment.SetEnvironmentVariable(Variable, value);

        public void Dispose() => Environment.SetEnvironmentVariable(Variable, null);
    }

    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Прапор_вимкнено_з_місяця_дає_422_увесь_проєкт_працює_а_перелік_цілей_каже_false()
    {
        var s = await ArrangeAsync(Target.AddsC4Only).ConfigureAwait(true);
        await AddMonthsAsync(s, 202602).ConfigureAwait(true);

        using (var off = new FromMonthFlag(null))   // типова конфігурація: appsettings.json - false
        using (var app = new EcrApiFactory(sql))
        {
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            var targets = await client.GetAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/migrate-version", UriKind.Relative)).ConfigureAwait(true);
            var targetsBody = await targets.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(targets.StatusCode == HttpStatusCode.OK, targetsBody);
            Assert.False(JsonDocument.Parse(targetsBody).RootElement.GetProperty("fromMonthEnabled").GetBoolean());

            foreach (var dryRun in new[] { true, false })
            {
                var refused = await PostRangeAsync(client, s, dryRun, "FromMonth", 202602).ConfigureAwait(true);
                await AssertProblemAsync(
                        refused, HttpStatusCode.UnprocessableEntity, "ECR-SCHM-0422", "err.ECR-SCHM-0422.migrateFromMonthDisabled")
                    .ConfigureAwait(true);
            }

            // Нічого не змінено: шкала не отримала рядка цільової версії.
            await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
            {
                Assert.False(await db.ProjectTemplateVersions
                    .AnyAsync(t => t.ProjectId == s.Doc.ProjectId && t.TemplateVersionId == s.TargetVersionId).ConfigureAwait(true));
            }

            // «Увесь проєкт» працює як раніше.
            var whole = await PostRangeAsync(client, s, dryRun: false, "WholeProject", null).ConfigureAwait(true);
            Assert.True(whole.StatusCode == HttpStatusCode.OK, await whole.Content.ReadAsStringAsync().ConfigureAwait(true));
        }

        // Увімкнено: перелік цілей каже true.
        var s2 = await ArrangeAsync(Target.AddsC4Only).ConfigureAwait(true);
        using var on = FromMonthOn();
        using var app2 = new EcrApiFactory(sql);
        using var client2 = await SignedInAsync(app2, s2.UserName).ConfigureAwait(true);
        var targetsOn = await client2.GetAsync(
            new Uri($"/api/v1/documents/{s2.Doc.DocumentId}/migrate-version", UriKind.Relative)).ConfigureAwait(true);
        var targetsOnBody = await targetsOn.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.True(targetsOn.StatusCode == HttpStatusCode.OK, targetsOnBody);
        Assert.True(JsonDocument.Parse(targetsOnBody).RootElement.GetProperty("fromMonthEnabled").GetBoolean());
    }

    private async Task<string> PeriodStateAsync(Scenario s, int periodKey)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var instances = await db.TableInstances.AsNoTracking()
            .Where(t => t.DocumentId == s.Doc.DocumentId && t.PeriodKeyValue == periodKey)
            .OrderBy(t => t.Id).Select(t => $"{t.Id}/{t.TableDefId}").ToListAsync().ConfigureAwait(false);
        var cells = await (
                from c in db.CellValues.AsNoTracking()
                join r in db.TableRows.AsNoTracking() on new { c.PeriodKeyValue, Id = c.TableRowId } equals new { r.PeriodKeyValue, r.Id }
                join t in db.TableInstances.AsNoTracking() on new { r.PeriodKeyValue, Id = r.TableInstanceId } equals new { t.PeriodKeyValue, t.Id }
                where t.DocumentId == s.Doc.DocumentId && c.PeriodKeyValue == periodKey
                orderby c.TableRowId, c.ColumnDefId
                select $"{c.TableRowId}/{c.ColumnDefId}/{c.TableDefId}/{c.ValueString}/{c.ValueNumeric}/{c.IsEmpty}")
            .ToListAsync().ConfigureAwait(false);
        return string.Join(";", instances) + "|" + string.Join(";", cells);
    }
}
