// tests/Ecr.Infrastructure.Tests/Reporting/ReportDatasetViewTests.cs
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// Звітні набори (docs/design/report-datasets/PLAN.md, етап 1): сховище опису (<see cref="ReportDatasetStore"/>) і
/// генератор вʼюх <c>rpt.ds_&lt;Код&gt;</c> (<see cref="ReportDatasetViewGenerator"/>, <c>17-rpt-datasets.sql</c>) на справжній
/// базі. Власна база.
/// </summary>
/// <remarks>
/// Два види джерел. СПРАВЖНІ стабільні вʼюхи (шаблон будує <see cref="TestDocumentBuilder"/>, вʼюхи — справжній
/// <see cref="ReportViewGenerator"/>) — звірка імені вʼюхи джерела й переліку службових колонок із тим, що насправді
/// генерує <c>05-rpt-views.sql</c>. ПІДСТАВНІ вʼюхи з наперед відомими рядками — точна семантика межі періодів, відбору
/// й мапінгу: там важить кожен рядок, а справжній документ дав би їх надто мало.
/// </remarks>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "RDS")]
public sealed class ReportDatasetViewTests : IAsyncLifetime
{
    private const int UserId = 1;

    private static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlyList<DatasetColumnSpec> Columns =
    [
        new("Volume", ReportDatasetColumnKind.Number, En("Volume")),
        new("Note", ReportDatasetColumnKind.Text),
        new("Src", ReportDatasetColumnKind.Text),
        new("Yr", ReportDatasetColumnKind.Number),
        new("Mon", ReportDatasetColumnKind.Number),
    ];

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_rds");

    public async Task InitializeAsync()
    {
        await _sql.InitializeAsync();
        await ExecuteAsync(FakeViews);
    }

    public Task DisposeAsync() => _sql.DisposeAsync();

    [Fact]
    public async Task Стара_таблиця_до_місяця_нова_з_місяця_кожен_рядок_рівно_в_одній_гілці()
    {
        var id = await CreateAsync("Water", OldUntil(202606), NewFrom(202607));
        await PublishAsync(id);

        var first = await GenerateAsync(id);
        var second = await GenerateAsync(id);

        Assert.Equal(("ds_Water", "Created"), (first.ViewName, first.Action));
        Assert.Equal("Unchanged", second.Action);

        var rows = await QueryAsync(
            "SELECT _SourceOrdinal, _PeriodKey, _Month, Volume, Note, Src, Yr, Mon, _SourceTable FROM rpt.ds_Water ORDER BY _SourceOrdinal, _PeriodKey, _Month");

        // Стара (широка): періоди 202605 і 202606; 202607 — уже за межею. Нова («місяць — рядок», документ періоду 202601):
        // місяці 7, 8 і 12; місяці 5 і 6 та рядок немісячних колонок (_Month = 0, період 202601) — до межі.
        Assert.Equal(
            ["1|202605||202605|old's|o'ld|2026|5|Old", "1|202606||202606|old's|o'ld|2026|6|Old",
             "2|202601|7|7.5||new|2026|7|New", "2|202601|8|7.5||new|2026|8|New", "2|202601|12|7.5||new|2026|12|New"],
            rows.Select(Line).ToList());
    }

    /// <summary>F442: a new revision with the same columns and rows leaves the view unchanged for its readers, and the view knows its revision.</summary>
    [Fact]
    public async Task A_revision_that_gives_the_same_rows_is_unchanged()
    {
        var id = await CreateAsync("Twice", OldUntil(202606));
        await PublishAsync(id);
        Assert.Equal("Created", (await GenerateAsync(id)).Action);

        await using (var db = _sql.CreateContext())
        {
            Assert.NotNull(await new ReportDatasetStore(db).SaveDraftAsync(id, Spec("Twice", OldUntil(202606)) with { Consumer = "another" }, null, Now, default));
        }

        await PublishAsync(id);
        Assert.Equal("Unchanged", (await GenerateAsync(id)).Action);
        Assert.Contains("revision 2.", await DefinitionAsync("ds_Twice"), StringComparison.Ordinal);

        await using (var db = _sql.CreateContext())
        {
            Assert.NotNull(await new ReportDatasetStore(db).SaveDraftAsync(id, Spec("Twice", OldUntil(202605)), null, Now, default));
        }

        await PublishAsync(id);
        Assert.Equal("Altered", (await GenerateAsync(id)).Action);
    }

    [Fact]
    public async Task Місяць_рядок_рядок_немісячних_колонок_має_власне_відро_0_а_не_дублює_місяць_періоду()
    {
        // Річний документ періоду 202601: рядок _Month = 0 і місячні рядки. Раніше сервісний «місяць» для _Month = 0 брав місяць
        // періоду (1) — рядок з'являвся двічі в місяці 1 і значення подвоювалось.
        var id = await CreateAsync("Yearly", NewFrom(null));
        await PublishAsync(id);
        await GenerateAsync(id);

        var rows = await QueryAsync("SELECT _Month, Mon FROM rpt.ds_Yearly ORDER BY Mon");

        Assert.Equal(["0|0", "5|5", "6|6", "7|7", "8|8", "12|12"], rows.Select(r => $"{r[0]}|{r[1]:0}").ToList());
        Assert.Equal(rows.Count, rows.Select(r => r[1]).Distinct().Count());   // кожне відро (рядок, місяць) — рівно раз
    }

    /// <summary>
    /// Period 2 of a project of quarters is April-June: its month is 4, the one it begins in. A period the project does not have keeps its number.
    /// </summary>
    [Fact]
    public async Task The_month_of_a_quarter_is_the_one_it_begins_in()
    {
        var doc = await new TestDocumentBuilder(_sql.ConnectionString).BuildAsync(202602, columnCount: 1, rowCount: 1);
        await ExecuteAsync($"""
            UPDATE doc.Project SET PeriodKind = 1 WHERE Id = {doc.ProjectId};
            UPDATE doc.Period SET PeriodStart = '2026-04-01', PeriodEnd = '2026-06-30' WHERE ProjectId = {doc.ProjectId} AND PeriodKey = 202602;
            GO
            CREATE VIEW rpt.v_T_S_Quarter AS
            SELECT {doc.ProjectId} AS _ProjectId, o._ProjectCode, o._DocumentId, o._DocumentKey, v.pk AS _PeriodKey, o._Status, CAST(v.pk AS bigint) AS _RowId,
                   o._RowKey, o._RowOrdinal, o._TemplateVersion, o.Vol, o.Note, o.Blank, o.Unit_Id, o._SheetCopyOrdinal, o._SheetDisplayName, o._IsArchived,
                   o._WorkflowMode, o._RecalculatedAfterSubmission
              FROM rpt.v_T_S_Old AS o CROSS JOIN (VALUES (202602), (202603)) AS v(pk) WHERE o._PeriodKey = 202605;
            """);
        var id = await CreateAsync("Quarters", OldUntil(null) with { TableCode = "Quarter" });
        await PublishAsync(id);
        await GenerateAsync(id);

        Assert.Equal(["202602|4", "202603|3"], (await QueryAsync("SELECT _PeriodKey, Mon FROM rpt.ds_Quarters ORDER BY _PeriodKey")).Select(Line).ToList());
    }

    [Fact]
    public async Task Колонки_вʼюхи_мають_тип_свого_виду_а_службові_тип_джерела()
    {
        var id = await CreateAsync("Typed", OldUntil(null));
        await PublishAsync(id);
        await GenerateAsync(id);

        var types = (await QueryAsync(
            """
            SELECT c.name, TYPE_NAME(c.system_type_id) + CASE WHEN TYPE_NAME(c.system_type_id) = 'nvarchar' THEN '(' + CAST(c.max_length / 2 AS varchar(10)) + ')'
                                                             WHEN TYPE_NAME(c.system_type_id) = 'decimal' THEN '(' + CAST(c.[precision] AS varchar(10)) + ',' + CAST(c.scale AS varchar(10)) + ')'
                                                             ELSE '' END
              FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'rpt.ds_Typed')
            """)).ToDictionary(r => (string)r[0]!, r => (string)r[1]!);

        Assert.Equal("decimal(34,16)", types["Volume"]);
        Assert.Equal("nvarchar(4000)", types["Note"]);
        Assert.Equal("decimal(34,16)", types["Yr"]);
        Assert.Equal("tinyint", types["_Month"]);          // широке джерело _Month не має — у наборі він NULL того самого типу
        Assert.Equal("int", types["_SourceOrdinal"]);
        Assert.Equal("int", types["_PeriodKey"]);
        Assert.Equal("nvarchar(64)", types["_ProjectCode"]);
    }

    [Fact]
    public async Task Відбір_рядків_перелік_версій_і_перша_непорожня_потрапляють_у_вʼюху()
    {
        var source = OldUntil(null) with
        {
            TemplateVersions = ["1", "7"],
            RowFilter = [new("Unit_Id", "in", ["5", "6"]), new("Note", "notEmpty"), new("_RowKey", "eq", ["r"])],
            Map = new Dictionary<string, DatasetMapSpec>
            {
                ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
                // Текст і число в одному переліку: кожна колонка зводиться до типу окремо, читання не падає.
                ["Note"] = new(ReportDatasetMapKind.FirstNonEmpty, Columns: ["Blank", "Vol", "Note"]),
                ["Src"] = new(ReportDatasetMapKind.Service, Service: "projectCode"),
            },
        };
        var id = await CreateAsync("Filtered", source);
        await PublishAsync(id);
        Assert.Equal("Created", (await GenerateAsync(id)).Action);

        var rows = await QueryAsync("SELECT _PeriodKey, Note, Src, Yr FROM rpt.ds_Filtered ORDER BY _PeriodKey");
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal("P1", r[2]));
        Assert.StartsWith("202605", (string)rows[0][1]!, StringComparison.Ordinal);   // перша непорожня — Vol (Blank порожня)
        Assert.All(rows, r => Assert.Null(r[3]));                                      // колонка без мапінгу — NULL

        // Відбір, який нічого не лишає: значення одиниці, якої в джерелі немає.
        var none = await CreateAsync("FilteredOut", source with { RowFilter = [new("Unit_Id", "eq", ["99"])] });
        await PublishAsync(none);
        await GenerateAsync(none);
        Assert.Empty(await QueryAsync("SELECT 1 FROM rpt.ds_FilteredOut"));

        // Версії, якої в джерелі немає.
        var otherVersion = await CreateAsync("OtherVersion", source with { TemplateVersions = ["7"], RowFilter = null });
        await PublishAsync(otherVersion);
        await GenerateAsync(otherVersion);
        Assert.Empty(await QueryAsync("SELECT 1 FROM rpt.ds_OtherVersion"));
    }

    [Fact]
    public async Task Опублікована_редакція_незмінна_а_правка_йде_новою_чернеткою()
    {
        var id = await CreateAsync("Frozen", OldUntil(null));
        var published = await PublishAsync(id);
        Assert.Equal("Created", (await GenerateAsync(id)).Action);

        foreach (var sql in new[]
        {
            $"UPDATE cfg.ReportDatasetColumn SET Note = N'x' WHERE RevisionId = {published.RevisionId}",
            $"DELETE FROM cfg.ReportDatasetMap WHERE RevisionId = {published.RevisionId}",
            $"UPDATE cfg.ReportDatasetSource SET ToYearMonth = 202612 WHERE RevisionId = {published.RevisionId}",
            $"UPDATE cfg.ReportDatasetRevision SET PublishReason = N'x' WHERE Id = {published.RevisionId}",
            $"UPDATE cfg.ReportDatasetRevision SET Status = 0 WHERE Id = {published.RevisionId}",
        })
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(sql));
            Assert.True(ex.Number == 50433, $"{sql}: {ex.Number} {ex.Message}");
        }

        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        Assert.Null(await store.GetDraftAsync(id, default));

        // Нова чернетка — редакція 2; опублікована лишається діючою, доки чернетку не опублікують.
        var version = await store.SaveDraftAsync(id, Spec("Frozen", OldUntil(202606)), rowVersion: null, Now, default);
        Assert.NotNull(version);
        var draft = await store.GetDraftAsync(id, default);
        Assert.Equal(2, draft!.Revision);
        Assert.Equal(202606, draft.Spec.Sources[0].ToYearMonth);
        Assert.Equal(1, (await store.GetPublishedAsync(id, default))!.Revision);

        await PublishAsync(id);
        var history = await store.ListRevisionsAsync(id, default);
        Assert.Equal(
            [(2, ReportDatasetRevisionStatus.Published), (1, ReportDatasetRevisionStatus.Superseded)],
            history.Select(r => (r.Revision, r.Status)).ToList());
        Assert.Equal("Altered", (await GenerateAsync(id)).Action);
    }

    [Fact]
    public async Task Опис_що_не_збирається_лишає_попередню_вʼюху_і_називає_причину()
    {
        var id = await CreateAsync("Kept", OldUntil(null));
        await PublishAsync(id);
        await GenerateAsync(id);
        var before = await DefinitionAsync("ds_Kept");

        await using (var db = _sql.CreateContext())
        {
            var broken = OldUntil(null) with { TableCode = "Gone" };
            Assert.NotNull(await new ReportDatasetStore(db).SaveDraftAsync(id, Spec("Kept", broken), null, Now, default));
        }

        await PublishAsync(id);
        var result = await GenerateAsync(id);

        Assert.Equal("Kept", result.Action);
        Assert.Contains("v_T_S_Gone", result.Warning, StringComparison.Ordinal);
        Assert.False(result.IsCurrent);
        Assert.Equal(before, await DefinitionAsync("ds_Kept"));
        Assert.NotEmpty(await QueryAsync("SELECT 1 FROM rpt.ds_Kept"));
    }

    [Fact]
    public async Task Чужу_вʼюху_з_іменем_набору_генератор_не_чіпає()
    {
        await ExecuteAsync("CREATE VIEW rpt.ds_Taken AS SELECT 1 AS Mine");
        var id = await CreateAsync("Taken", OldUntil(null));
        await PublishAsync(id);

        var result = await GenerateAsync(id);

        Assert.Equal("Blocked", result.Action);
        Assert.Contains("SELECT 1 AS Mine", await DefinitionAsync("ds_Taken"), StringComparison.Ordinal);
    }

    /// <summary>Стан вʼюх для картки <c>reportdatasets</c>: чотири стани на чотирьох наборах; чернетка без публікації — не рядок.</summary>
    [Fact]
    public async Task Стан_вʼюх_розрізняє_поточну_відсутню_застарілу_і_чужу()
    {
        var current = await CreateAsync("StCurrent", OldUntil(null));
        await PublishAsync(current);
        await GenerateAsync(current);

        var missing = await CreateAsync("StMissing", OldUntil(null));
        await PublishAsync(missing);                                   // опубліковано, вʼюху не будували

        var stale = await CreateAsync("StStale", OldUntil(null));
        await PublishAsync(stale);
        await GenerateAsync(stale);
        await using (var db = _sql.CreateContext())
        {
            Assert.NotNull(await new ReportDatasetStore(db).SaveDraftAsync(stale, Spec("StStale", OldUntil(null) with { TableCode = "Gone" }), null, Now, default));
        }

        await PublishAsync(stale);
        Assert.Equal("Kept", (await GenerateAsync(stale)).Action);    // редакція 2 не зібралась — вʼюха від редакції 1

        await ExecuteAsync("CREATE VIEW rpt.ds_StForeign AS SELECT 1 AS Mine");
        await PublishAsync(await CreateAsync("StForeign", OldUntil(null)));
        await CreateAsync("StDraft", OldUntil(null));

        await using var check = _sql.CreateContext();
        var states = await DatasetViewStates.ReadAsync(check);

        Assert.Equal(
            ["ds_StCurrent|1|1|Current", "ds_StForeign|1||Foreign", "ds_StMissing|1||Missing", "ds_StStale|2|1|Stale"],
            states.Select(s => $"{s.ViewName}|{s.PublishedRevision}|{s.ViewRevision}|{s.State}").ToList());
        Assert.Single(states, s => s.IsCurrent);
    }

    [Fact]
    public async Task Набір_без_опублікованої_редакції_вʼюхи_не_має()
    {
        var id = await CreateAsync("DraftOnly", OldUntil(null));

        await using var db = _sql.CreateContext();
        var results = await new ReportDatasetViewGenerator(db).GenerateAsync(id, default);

        Assert.Empty(results);
        Assert.Null(await DefinitionAsync("ds_DraftOnly"));
    }

    [Fact]
    public async Task Перегляд_читає_чернетку_лише_обраного_проєкту_і_не_більше_за_межу()
    {
        var id = await CreateAsync("Peek", OldUntil(null), NewFrom(202601));
        await using var db = _sql.CreateContext();
        var draft = await new ReportDatasetStore(db).GetDraftAsync(id, default);
        var generator = new ReportDatasetViewGenerator(db);

        var all = await generator.PreviewAsync(draft!.RevisionId, null, projectId: 1, null, null, null, top: 100, default);
        var two = await generator.PreviewAsync(draft.RevisionId, null, projectId: 1, null, null, null, top: 2, default);
        var june = await generator.PreviewAsync(draft.RevisionId, null, projectId: 1, 202606, 202606, sourceOrdinal: 1, top: 100, default);
        var foreign = await generator.PreviewAsync(draft.RevisionId, null, projectId: 2, null, null, null, top: 100, default);

        Assert.Equal(3 + 6, all.Rows.Count);
        Assert.Contains("Volume", all.Columns);
        Assert.Equal(2, two.Rows.Count);
        Assert.Single(june.Rows);
        Assert.Empty(foreign.Rows);
        Assert.Null(await DefinitionAsync("ds_Peek"));   // перегляд вʼюхи не створює
    }

    [Fact]
    public async Task Опис_джерела_називає_вʼюху_і_колонки_з_видом()
    {
        await using var db = _sql.CreateContext();
        var generator = new ReportDatasetViewGenerator(db);

        var wide = await generator.DescribeSourceAsync("T", "S", "Old", ReportDatasetSourceShape.Wide, default);
        var months = await generator.DescribeSourceAsync("T", "S", "New", ReportDatasetSourceShape.MonthRows, default);
        var missing = await generator.DescribeSourceAsync("T", "S", "Gone", ReportDatasetSourceShape.Wide, default);

        Assert.True(wide.Exists);
        Assert.EndsWith("v_T_S_Old", wide.ViewName, StringComparison.Ordinal);
        Assert.EndsWith("v_T_S_New_m", months.ViewName, StringComparison.Ordinal);
        Assert.False(missing.Exists);
        Assert.Empty(missing.Columns);

        var vol = Assert.Single(wide.Columns, c => c.Name == "Vol");
        Assert.Equal((ReportDatasetColumnKind.Number, false), (vol.Kind, vol.IsService));
        Assert.True(Assert.Single(wide.Columns, c => c.Name == "_PeriodKey").IsService);
        Assert.Equal(ReportDatasetColumnKind.Text, Assert.Single(wide.Columns, c => c.Name == "Note").Kind);
    }

    /// <summary>
    /// Імʼя вʼюхи джерела рахує <c>rpt.fn_DatasetSourceView</c> — копія правила з <c>rpt.usp_GenerateStableViews</c>. Тут воно
    /// звіряється зі СПРАВЖНІМИ вʼюхами шаблону, і набір поверх них читається: перелік службових колонок генератора наборів
    /// той самий, що у вʼюх (нова службова колонка у вʼюхах без неї в наборі — цей тест червоний на «немає колонки»).
    /// </summary>
    [Fact]
    public async Task Набір_збирається_поверх_справжніх_стабільних_вʼюх_шаблону()
    {
        var doc = await new TestDocumentBuilder(_sql.ConnectionString).BuildAsync(202601, columnCount: 2, rowCount: 3);
        string template, table;
        await using (var db = _sql.CreateContext())
        {
            var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
            version.Publish(publishedByUserId: UserId, new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc));
            await db.SaveChangesAsync();
            template = (await db.Templates.SingleAsync(t => t.Id == version.TemplateId)).Code;
            table = (await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId)).Code;
            await new ReportViewGenerator(db).GenerateAsync(null, default);
        }

        var expected = Regex.Replace($"v_{template}_{doc.SheetCode}_{table}", "[^A-Za-z0-9_]", "_");
        DatasetSourceSchema schema;
        await using (var db = _sql.CreateContext())
        {
            schema = await new ReportDatasetViewGenerator(db).DescribeSourceAsync(template, doc.SheetCode, table, ReportDatasetSourceShape.Wide, default);
        }

        Assert.True(schema.Exists, $"стабільної вʼюхи {expected} немає: {schema.ViewName}");
        Assert.EndsWith(expected, schema.ViewName, StringComparison.Ordinal);
        var column = schema.Columns.First(c => !c.IsService && !c.IsCompanion);

        var source = new DatasetSourceSpec(null, template, doc.SheetCode, table, ReportDatasetSourceShape.Wide, null, null, null, null, null,
            new Dictionary<string, DatasetMapSpec>
            {
                ["Value"] = new(ReportDatasetMapKind.Column, Column: column.Name),
                ["AsText"] = new(ReportDatasetMapKind.Column, Column: column.Name),
                ["Period"] = new(ReportDatasetMapKind.Service, Service: "periodKey"),
            });
        var spec = new ReportDatasetSpec(ReportDatasetSpec.CurrentSchema, "Real", En("Real"), null, null,
            [new("Value", column.Kind), new("AsText", ReportDatasetColumnKind.Text), new("Period", ReportDatasetColumnKind.Key)], [source]);
        var id = await CreateAsync(spec);
        await PublishAsync(id);

        var result = await GenerateAsync(id);

        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");
        var sourceRows = await QueryAsync($"SELECT _RowId, _PeriodKey FROM rpt.[{expected}] ORDER BY _RowId");
        var datasetRows = await QueryAsync("SELECT _RowId, Period, _SourceTable FROM rpt.ds_Real ORDER BY _RowId");
        Assert.NotEmpty(sourceRows);
        Assert.Equal(sourceRows.Select(r => $"{r[0]}|{r[1]}").ToList(), datasetRows.Select(r => $"{r[0]}|{r[1]}").ToList());
        Assert.All(datasetRows, r => Assert.Equal(table, r[2]));

        // Довідкова вʼюха для автора звіту: колонки опублікованих наборів.
        var described = await QueryAsync("SELECT ColumnCode, KindName FROM rpt.v_DatasetColumn WHERE DatasetCode = N'Real' ORDER BY Ordinal");
        Assert.Equal(["Value", "AsText", "Period"], described.Select(r => (string)r[0]!).ToList());
    }

    /// <summary>
    /// Покриття читає історію таблиці з <c>cfg.*</c>: опублікована версія зі своїми колонками — без зауважень; набір поверх
    /// таблиці, якої в шаблонах немає, — попередження; з версією-кандидатом лишаються тільки набори її шаблону.
    /// </summary>
    [Fact]
    public async Task Покриття_читає_історію_версій_шаблону_з_бази()
    {
        var doc = await new TestDocumentBuilder(_sql.ConnectionString).BuildAsync(202601, columnCount: 2, rowCount: 1);
        string template, table;
        await using (var db = _sql.CreateContext())
        {
            var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
            version.Publish(publishedByUserId: UserId, new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc));
            await db.SaveChangesAsync();
            template = (await db.Templates.SingleAsync(t => t.Id == version.TemplateId)).Code;
            table = (await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId)).Code;
        }

        IReadOnlyList<TemplateTableHistory> histories;
        await using (var db = _sql.CreateContext())
        {
            histories = await new ReportDatasetStore(db).TableHistoriesAsync(
                [new DatasetTableKey(template, doc.SheetCode, table), new DatasetTableKey(template, doc.SheetCode, "NoSuchTable")], null, default);
        }

        var real = histories[0].Versions.Single();
        Assert.True(real.HasTable);
        Assert.False(real.IsCandidate);
        Assert.Equal(doc.TemplateVersionId, real.TemplateVersionId);
        Assert.Equal(2, real.Columns.Count);
        Assert.False(histories[1].Versions.Single().HasTable);

        var source = new DatasetSourceSpec(null, template, doc.SheetCode, table, ReportDatasetSourceShape.Wide, null, null, null, null, null,
            new Dictionary<string, DatasetMapSpec> { ["Value"] = new(ReportDatasetMapKind.Column, Column: real.Columns[0].Code) });
        var covered = await CreateAsync(new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, "CovReal", En("CovReal"), null, null, [new("Value", ReportDatasetColumnKind.Text)], [source]));
        await PublishAsync(covered);
        var orphan = await CreateAsync("CovOrphan", OldUntil(null));
        await PublishAsync(orphan);

        await using (var db = _sql.CreateContext())
        {
            var coverage = new ReportDatasetCoverage(new ReportDatasetStore(db));

            Assert.Empty(await coverage.EvaluateAsync(covered, null, default));
            var item = Assert.Single(await coverage.EvaluateAsync(orphan, null, default));
            Assert.Equal(("CovOrphan", "rds.coverage.tableUnknown", DatasetDiagnosticLevel.Warning), (item.DatasetCode, item.MessageKey, item.Level));

            // Кандидат: лишаються набори, що читають його шаблон; сама версія — остання, тож зауважень знову немає.
            var all = await coverage.EvaluateAsync(null, null, default);
            Assert.Contains(all, i => i.DatasetCode == "CovOrphan");
            var forVersion = await coverage.EvaluateAsync(null, doc.TemplateVersionId, default);
            Assert.DoesNotContain(forVersion, i => i.DatasetCode == "CovOrphan");
            Assert.DoesNotContain(forVersion, i => i.DatasetCode == "CovReal");
        }
    }

    /// <summary>
    /// «Рядки поза межею» (<c>rpt.usp_DatasetOutOfRangeRows</c>): місяці вʼюхи-джерела, яких не читає жодна гілка набору.
    /// Стара таблиця до 2026-06 має рядок за 2026-07; нова «місяць — рядок» з 2026-07 має місяці до нього.
    /// </summary>
    [Fact]
    public async Task Рядки_поза_межею_рахуються_за_місяцями_вʼюхи_джерела()
    {
        var split = await CreateAsync("OorSplit", OldUntil(202606), NewFrom(202607));
        await PublishAsync(split);

        // Без межі — вʼюха покрита цілком.
        var open = await CreateAsync("OorOpen", OldUntil(null));
        await PublishAsync(open);

        // Дві гілки над однією вʼюхою з межами, що доповнюють одна одну: поза межею нічого.
        var whole = await CreateAsync("OorWhole", OldUntil(202606), OldUntil(null) with { Label = "old2", FromYearMonth = 202607 });
        await PublishAsync(whole);

        // Гілка мапить лише порожню колонку: рядки поза межею є, але даних, які читав би набір, у них немає.
        var blank = await CreateAsync("OorBlank", OldUntil(202606) with
        {
            Map = new Dictionary<string, DatasetMapSpec> { ["Note"] = new(ReportDatasetMapKind.Column, Column: "Blank") },
        });
        await PublishAsync(blank);

        // «Перша непорожня» теж рахується колонкою з даними.
        var first = await CreateAsync("OorFirst", OldUntil(202605) with
        {
            Map = new Dictionary<string, DatasetMapSpec> { ["Note"] = new(ReportDatasetMapKind.FirstNonEmpty, Columns: ["Blank", "Note"]) },
        });
        await PublishAsync(first);

        var draftOnly = await CreateAsync("OorDraft", OldUntil(202606));

        await using var db = _sql.CreateContext();
        var generator = new ReportDatasetViewGenerator(db);

        Assert.Equal(
            ["1|v_T_S_Old|202607|1", "2|v_T_S_New_m|202601|1", "2|v_T_S_New_m|202605|1", "2|v_T_S_New_m|202606|1"],
            (await generator.OutOfRangeRowsAsync(split, default)).Select(r => $"{r.SourceOrdinal}|{r.ViewName}|{r.PeriodKey}|{r.Rows}").ToList());
        Assert.Empty(await generator.OutOfRangeRowsAsync(open, default));
        Assert.Empty(await generator.OutOfRangeRowsAsync(whole, default));
        Assert.Empty(await generator.OutOfRangeRowsAsync(blank, default));
        Assert.Equal(
            ["202606|1", "202607|1"],
            (await generator.OutOfRangeRowsAsync(first, default)).Select(r => $"{r.PeriodKey}|{r.Rows}").ToList());
        Assert.Empty(await generator.OutOfRangeRowsAsync(draftOnly, default));
        Assert.Empty(await generator.OutOfRangeRowsAsync(int.MaxValue, default));

        // Нічна перевірка: до першого прогону набір «ще не перевірявся»; після — підсумок читається з журналу
        // обслуговування без повторного читання даних.
        Assert.Null((await generator.LastRangeCheckAsync(split, default)).CheckedAt);
        var at = new DateTime(2026, 12, 4, 1, 0, 0, DateTimeKind.Utc);
        var job = new DatasetRangeCheckJob(db, generator, new TestClock(at), NullLogger<DatasetRangeCheckJob>.Instance);
        await job.ExecuteAsync(null, Substitute.For<IJobProgress>(), default);

        var nightly = await generator.LastRangeCheckAsync(split, default);
        Assert.Equal(at, nightly.CheckedAt);
        Assert.False(nightly.Truncated);
        Assert.Equal(
            ["1|202607|1", "2|202601|1", "2|202605|1", "2|202606|1"],
            nightly.Rows.Select(r => $"{r.SourceOrdinal}|{r.PeriodKey}|{r.Rows}").ToList());
        var clean = await generator.LastRangeCheckAsync(open, default);
        Assert.Equal(at, clean.CheckedAt);
        Assert.Empty(clean.Rows);
        Assert.Null((await generator.LastRangeCheckAsync(int.MaxValue, default)).CheckedAt);
    }

    [Fact]
    public async Task Перелік_наборів_показує_стан_редакцій_і_шаблони_джерел()
    {
        var id = await CreateAsync("Listed", OldUntil(202606), NewFrom(202607));
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);

        var draftOnly = Assert.Single(await store.ListAsync("T", true, default), d => d.Id == id);
        Assert.Equal((true, (int?)null, "Listed"), (draftOnly.HasDraft, draftOnly.PublishedRevision, draftOnly.Code));
        Assert.Equal(["T"], draftOnly.Templates);
        Assert.DoesNotContain(await store.ListAsync("Other", true, default), d => d.Id == id);

        await PublishAsync(id);
        var published = Assert.Single(await store.ListAsync(null, true, default), d => d.Id == id);
        Assert.Equal((false, (int?)1), (published.HasDraft, published.PublishedRevision));

        Assert.Null(await store.CreateAsync(Spec("Listed", OldUntil(null)), Now, default));   // код зайнятий
        Assert.Equal(id, await store.FindIdByCodeAsync("Listed", default));
    }

    /// <summary>Раундів у тестах гонки: кожен раунд — свій набір у тій самій базі (правило «новий тест гонки — 20 разів»).</summary>
    private const int RaceRounds = 20;

    /// <summary>Гонка: двоє зберігають ту саму чернетку з однією позначкою версії — виграє рівно один, опис не змішується.</summary>
    /// <remarks>
    /// Мутація (знайдена цим тестом у першій версії сховища): звіряти позначку версії лише в памʼяті, без безумовного
    /// <c>UPDATE … WHERE RowVersion = @rv</c> — обидва збереження «вдалі», тест червоний на першому ж раунді.
    /// </remarks>
    [Fact]
    public async Task Дві_одночасні_правки_чернетки_виграє_рівно_одна()
    {
        for (var round = 1; round <= RaceRounds; round++)
        {
            await SaveRaceRoundAsync($"Race{round}");
        }
    }

    private async Task SaveRaceRoundAsync(string code)
    {
        var id = await CreateAsync(code, OldUntil(null));
        byte[] version;
        await using (var db = _sql.CreateContext())
        {
            version = (await new ReportDatasetStore(db).GetDraftAsync(id, default))!.RowVersion;
        }

        using var start = new SemaphoreSlim(0, 2);
        async Task<byte[]?> SaveAsync(int until)
        {
            await using var db = _sql.CreateContext();
            var store = new ReportDatasetStore(db);
            await start.WaitAsync();
            return await store.SaveDraftAsync(id, Spec(code, OldUntil(until), NewFrom(until + 1)), version, Now, default);
        }

        var first = Task.Run(() => SaveAsync(202603));
        var second = Task.Run(() => SaveAsync(202609));
        start.Release(2);
        var results = await Task.WhenAll(first, second);

        Assert.True(results.Count(r => r is not null) == 1, $"{code}: вдалих збережень {results.Count(r => r is not null)}, очікується 1");
        await using var check = _sql.CreateContext();
        var saved = await new ReportDatasetStore(check).GetDraftAsync(id, default);
        var winner = results[0] is not null ? 202603 : 202609;
        Assert.Equal(2, saved!.Spec.Sources.Count);
        Assert.Equal((int?)winner, saved.Spec.Sources[0].ToYearMonth);
        Assert.Equal((int?)(winner + 1), saved.Spec.Sources[1].FromYearMonth);
        Assert.Equal(Columns.Count, saved.Spec.Columns.Count);
    }

    /// <summary>Гонка: дві генерації того самого набору — жодна не падає, вʼюха одна й ціла.</summary>
    [Fact]
    public async Task Дві_одночасні_генерації_не_падають_і_лишають_цілу_вʼюху()
    {
        for (var round = 1; round <= RaceRounds; round++)
        {
            var code = $"Twice{round}";
            var id = await CreateAsync(code, OldUntil(202606), NewFrom(202607));
            await PublishAsync(id);

            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => GenerateAsync(id))));

            Assert.All(results, r => Assert.True(r.Action is "Created" or "Altered" or "Unchanged" or "Busy", $"{code}: {r.Action}: {r.Warning}"));
            Assert.True(results.Count(r => r.Action == "Created") == 1, $"{code}: {string.Join(", ", results.Select(r => r.Action))}");
            Assert.Equal(5, (await QueryAsync($"SELECT 1 FROM rpt.ds_{code}")).Count);
        }
    }

    // ─────────────────────────────── підготовка ───────────────────────────────

    /// <summary>
    /// Підставні стабільні вʼюхи. <c>v_T_S_Old</c> — широка, три періоди (202605–202607), проєкт 1. <c>v_T_S_New_m</c> —
    /// «місяць — рядок» документа періоду 202601: рядок немісячних колонок (_Month = 0) і місяці 5, 6, 7, 8, 12.
    /// </summary>
    private const string FakeViews =
        """
        CREATE VIEW rpt.v_T_S_Old AS
        SELECT 1 AS _ProjectId, CAST(N'P1' AS nvarchar(64)) AS _ProjectCode, CAST(10 AS bigint) AS _DocumentId, CAST(N'D' AS nvarchar(200)) AS _DocumentKey,
               v.pk AS _PeriodKey, CAST(2 AS tinyint) AS _Status, CAST(v.pk AS bigint) AS _RowId, CAST(N'r' AS nvarchar(100)) AS _RowKey, 1 AS _RowOrdinal,
               CAST(N'1' AS nvarchar(20)) AS _TemplateVersion,
               CAST(v.pk AS decimal(34,16)) AS Vol, CAST(N'old''s' AS nvarchar(1000)) AS Note, CAST(NULL AS nvarchar(1000)) AS Blank, CAST(5 AS int) AS Unit_Id,
               CAST(0 AS smallint) AS _SheetCopyOrdinal, CAST(N's' AS nvarchar(4000)) AS _SheetDisplayName, CAST(0 AS bit) AS _IsArchived,
               CAST(0 AS tinyint) AS _WorkflowMode, CAST(0 AS tinyint) AS _RecalculatedAfterSubmission
          FROM (VALUES (202605), (202606), (202607)) AS v(pk);
        GO
        CREATE VIEW rpt.v_T_S_New_m AS
        SELECT 1 AS _ProjectId, CAST(N'P1' AS nvarchar(64)) AS _ProjectCode, CAST(11 AS bigint) AS _DocumentId, CAST(N'D' AS nvarchar(200)) AS _DocumentKey,
               202601 AS _PeriodKey, CAST(v.m AS tinyint) AS _Month, CAST(2 AS tinyint) AS _Status, CAST(v.m AS bigint) AS _RowId, CAST(N'r' AS nvarchar(100)) AS _RowKey,
               1 AS _RowOrdinal, CAST(N'2' AS nvarchar(20)) AS _TemplateVersion,
               CAST(N'7.5' AS nvarchar(1000)) AS Volume,
               CAST(0 AS smallint) AS _SheetCopyOrdinal, CAST(N's' AS nvarchar(4000)) AS _SheetDisplayName, CAST(0 AS bit) AS _IsArchived,
               CAST(0 AS tinyint) AS _WorkflowMode, CAST(0 AS tinyint) AS _RecalculatedAfterSubmission
          FROM (VALUES (0), (5), (6), (7), (8), (12)) AS v(m);
        """;

    private static DatasetSourceSpec OldUntil(int? to) => new(
        "old", "T", "S", "Old", ReportDatasetSourceShape.Wide, null, to, null, null, null,
        new Dictionary<string, DatasetMapSpec>
        {
            ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
            ["Note"] = new(ReportDatasetMapKind.Column, Column: "Note"),
            ["Src"] = new(ReportDatasetMapKind.Constant, Value: "o'ld"),
            ["Yr"] = new(ReportDatasetMapKind.Service, Service: "year"),
            ["Mon"] = new(ReportDatasetMapKind.Service, Service: "month"),
        });

    private static DatasetSourceSpec NewFrom(int? from) => new(
        "new", "T", "S", "New", ReportDatasetSourceShape.MonthRows, from, null, null, 1, null,
        new Dictionary<string, DatasetMapSpec>
        {
            ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Volume"),   // текст у джерелі → число в наборі
            ["Note"] = new(ReportDatasetMapKind.Empty),
            ["Src"] = new(ReportDatasetMapKind.Constant, Value: "new"),
            ["Yr"] = new(ReportDatasetMapKind.Service, Service: "year"),
            ["Mon"] = new(ReportDatasetMapKind.Service, Service: "month"),
        });

    private static Dictionary<string, string> En(string text) => new() { ["en"] = text };

    private static ReportDatasetSpec Spec(string code, params DatasetSourceSpec[] sources)
        => new(ReportDatasetSpec.CurrentSchema, code, En(code), null, "SSRS", Columns, sources);

    private Task<int> CreateAsync(string code, params DatasetSourceSpec[] sources) => CreateAsync(Spec(code, sources));

    private async Task<int> CreateAsync(ReportDatasetSpec spec)
    {
        await using var db = _sql.CreateContext();
        var id = await new ReportDatasetStore(db).CreateAsync(spec, Now, default);
        Assert.NotNull(id);
        return id.Value;
    }

    private async Task<ReportDatasetRevisionInfo> PublishAsync(int datasetId)
    {
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var draft = await store.GetDraftAsync(datasetId, default);
        Assert.NotNull(draft);
        var published = await store.PublishDraftAsync(datasetId, draft.RowVersion, UserId, "test", Now, default);
        Assert.NotNull(published);
        return published;
    }

    private async Task<DatasetViewResult> GenerateAsync(int datasetId)
    {
        await using var db = _sql.CreateContext();
        return Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(datasetId, default));
    }

    private async Task<string?> DefinitionAsync(string view)
        => (await QueryAsync($"SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.{view}', N'V'))"))[0][0] as string;

    /// <summary>Рядок результату для звірки: числа без хвостових нулів, NULL — порожньо.</summary>
    private static string Line(object?[] row) => string.Join("|", row.Select(v => v switch
    {
        null => string.Empty,
        decimal d => (d / 1.0000000000000000000000000000m).ToString(System.Globalization.CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString(),
    }));

    private async Task ExecuteAsync(string script)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline).Where(b => !string.IsNullOrWhiteSpace(b)))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task<List<object?[]>> QueryAsync(string sql)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = await reader.IsDBNullAsync(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }
}
