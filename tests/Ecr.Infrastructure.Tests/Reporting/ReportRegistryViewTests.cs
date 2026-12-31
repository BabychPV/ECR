// tests/Ecr.Infrastructure.Tests/Reporting/ReportRegistryViewTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// Широкі вʼюхи реєстрів і типів дозволів (docs/design/report-datasets/PLAN.md, 14.3): <c>rpt.usp_GenerateRegistryViews</c>
/// на справжній базі — рядок на запис, колонка на поле за його типом, супутники довідника й одиниці, контракт «колонки
/// лише додаються», чужі обʼєкти не чіпає.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "RDS")]
public sealed class ReportRegistryViewTests : IAsyncLifetime
{
    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_rdsreg");

    public Task InitializeAsync() => _sql.InitializeAsync();

    public Task DisposeAsync() => _sql.DisposeAsync();

    [Fact]
    public async Task Тип_дозволу_дає_вʼюху_шапки_й_вʼюхи_таблиць_з_колонкою_на_поле()
    {
        var s = await SeedPermitTypeAsync("WAT");

        var results = await GenerateAsync(null);

        Assert.Contains(results, r => r is { ViewName: "pt_WAT", Action: "Created" });
        Assert.Contains(results, r => r is { ViewName: "pt_WAT_LIMITS", Action: "Created" });

        // Шапка: поле кожного типу в колонці свого типу; довідник — Id запису й код запису поруч.
        var header = await QueryAsync(
            "SELECT _EntryId, _EntryCode, _IsActive, _PermitId, Permit_Number, Volume, Issued, Is_Main, Site, Site_Code, Flow, Flow_UnitId, " +
            "_ProjectId, _ProjectCode FROM rpt.pt_WAT ORDER BY _EntryCode");
        Assert.Equal(
            [$"{s.PermitA}|PA|True||W-1|12.5|2026-03-01|True|{s.Site}|SITE1|3|{s.Unit}||", $"{s.PermitB}|PB|True|||||||||||"],
            header.Select(Line).ToList());
        Assert.Equal(
            ["Permit_Number:nvarchar", "Volume:decimal", "Issued:datetime2", "Is_Main:bit", "Site:int", "Site_Code:nvarchar", "Flow:decimal", "Flow_UnitId:int"],
            await ColumnsAsync("pt_WAT", "Permit_Number", "Volume", "Issued", "Is_Main", "Site", "Site_Code", "Flow", "Flow_UnitId"));

        // Таблиця типу: _PermitId — дозвіл рядка; логічно видалений рядок не віддається.
        var limits = await QueryAsync("SELECT _EntryCode, _PermitId, PERMIT, Limit_Value FROM rpt.pt_WAT_LIMITS ORDER BY _EntryCode");
        Assert.Equal([$"L1|{s.PermitA}|{s.PermitA}|7", $"L2|{s.PermitB}|{s.PermitB}|"], limits.Select(Line).ToList());

        // Повтор без змін нічого не переписує.
        Assert.All(await GenerateAsync(null), r => Assert.Equal("Unchanged", r.Action));
    }

    [Fact]
    public async Task Звичайний_реєстр_лише_на_вимогу_і_далі_йде_слідом_за_полями()
    {
        var s = await SeedPermitTypeAsync("REGA");

        // Без вимоги вʼюхи реєстру об'єктів немає.
        await GenerateAsync(null);
        Assert.Null(await ScalarAsync("SELECT OBJECT_ID(N'rpt.reg_SITES_REGA', N'V')"));

        var asked = await GenerateAsync(s.SiteRegistry);
        Assert.Equal(["reg_SITES_REGA|Created"], asked.Select(r => $"{r.ViewName}|{r.Action}").ToList());
        Assert.Equal(
            ["SITE1|North"],
            (await QueryAsync("SELECT _EntryCode, Title FROM rpt.reg_SITES_REGA ORDER BY _EntryCode")).Select(Line).ToList());

        // Нове поле — нова колонка вже загальним прогоном: вʼюха є, тож іде слідом.
        await ExecuteAsync($"""
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal) VALUES ({s.SiteRegistry}, N'Area', N'{L10n}', 2, 2);
            """);
        Assert.Contains(await GenerateAsync(null), r => r is { ViewName: "reg_SITES_REGA", Action: "Altered" });
        Assert.Equal(["Title:nvarchar", "Area:decimal"], await ColumnsAsync("reg_SITES_REGA", "Title", "Area"));
    }

    /// <summary>F421: a look at the columns of a registry without a view leaves none; the view made by the code later has the same columns.</summary>
    [Fact]
    public async Task Колонки_реєстру_без_вʼюхи_відомі_а_вʼюхи_огляд_не_лишає()
    {
        await SeedPermitTypeAsync("REGC");
        await using var db = _sql.CreateContext();
        var generator = new ReportDatasetViewGenerator(db);

        var before = await generator.DescribeJoinAsync(Domain.Entities.ReportDatasets.ReportDatasetJoinKind.Registry, "SITES_REGC", null, default);
        Assert.Equal(("reg_SITES_REGC", true), (before.ViewName, before.Exists));
        Assert.Null(await ScalarAsync("SELECT OBJECT_ID(N'rpt.reg_SITES_REGC')"));
        Assert.False((await generator.DescribeJoinAsync(Domain.Entities.ReportDatasets.ReportDatasetJoinKind.Registry, "NO_SUCH_REGISTRY", null, default)).Exists);

        // A name that is taken: the look says why the registry cannot be joined and leaves no transaction behind.
        await ExecuteAsync("CREATE TABLE rpt.reg_SITES_REGC (Id int);");
        var told = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(
            () => generator.DescribeJoinAsync(Domain.Entities.ReportDatasets.ReportDatasetJoinKind.Registry, "SITES_REGC", null, default));
        Assert.Contains("the name is taken", (string)told.Details!["reason"]!, StringComparison.Ordinal);
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT @@TRANCOUNT AS Value").SingleAsync());
        await ExecuteAsync("DROP TABLE rpt.reg_SITES_REGC;");

        await ExecuteAsync("EXEC rpt.usp_GenerateRegistryViews @RegistryCode = N'NO_SUCH_REGISTRY'; EXEC rpt.usp_GenerateRegistryViews @RegistryCode = N'SITES_REGC';");

        // Опис приєднання бачить справжню вʼюху: службові колонки й поле реєстру.
        var schema = await generator.DescribeJoinAsync(Domain.Entities.ReportDatasets.ReportDatasetJoinKind.Registry, "SITES_REGC", null, default);
        Assert.Equal(before.Columns, schema.Columns);
        Assert.True(schema.Exists);
        Assert.Contains(schema.Columns, c => c is { Name: "_EntryId", IsService: true });
        Assert.Contains(schema.Columns, c => c is { Name: "Title", IsService: false });

        // Шапка дозволу: супутник довідника <Код>_Code позначено.
        await generator.GenerateRegistryViewsAsync(null, default);
        var permit = await generator.DescribeJoinAsync(Domain.Entities.ReportDatasets.ReportDatasetJoinKind.PermitHeader, "REGC", null, default);
        Assert.Contains(permit.Columns, c => c is { Name: "Site_Code", IsCompanion: true });
        Assert.Contains(permit.Columns, c => c is { Name: "Flow_UnitId", IsCompanion: true });
        Assert.Contains(permit.Columns, c => c is { Name: "Site", IsCompanion: false });
    }

    [Fact]
    public async Task Колонка_зниклого_поля_лишається_порожньою_свого_типу()
    {
        var s = await SeedPermitTypeAsync("KEEP");
        await GenerateAsync(null);

        // Поле зникає з реєстру (значення — разом із ним).
        await ExecuteAsync($"""
            DELETE v FROM dic.RegistryValue AS v JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
             WHERE f.RegistryDefId = {s.HeaderRegistry} AND f.Code IN (N'Volume', N'Site');
            DELETE FROM cfg.RegistryFieldDef WHERE RegistryDefId = {s.HeaderRegistry} AND Code IN (N'Volume', N'Site');
            """);

        Assert.Contains(await GenerateAsync(null), r => r is { ViewName: "pt_KEEP", Action: "Altered" });
        Assert.Equal(
            ["Volume:decimal", "Site:int", "Site_Code:nvarchar"],
            await ColumnsAsync("pt_KEEP", "Volume", "Site", "Site_Code"));
        Assert.Equal(
            ["PA|||", "PB|||"],
            (await QueryAsync("SELECT _EntryCode, Volume, Site, Site_Code FROM rpt.pt_KEEP ORDER BY _EntryCode")).Select(Line).ToList());

        // І вдруге текст той самий: збережені колонки не «пливуть».
        Assert.Contains(await GenerateAsync(null), r => r is { ViewName: "pt_KEEP", Action: "Unchanged" });
    }

    [Fact]
    public async Task Чуже_імʼя_не_чіпає_а_поле_з_іменем_службової_колонки_пропускає()
    {
        var s = await SeedPermitTypeAsync("TAKEN");
        await ExecuteAsync("CREATE VIEW rpt.pt_TAKEN AS SELECT 1 AS Mine");
        await ExecuteAsync($"""
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal) VALUES ({s.LimitsRegistry}, N'_EntryId', N'{L10n}', 0, 9);
            """);

        var results = await GenerateAsync(null);

        var taken = Assert.Single(results, r => r.ViewName == "pt_TAKEN");
        Assert.Equal("Blocked", taken.Action);
        Assert.Contains("SELECT 1 AS Mine", (string)(await ScalarAsync("SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.pt_TAKEN', N'V'))"))!, StringComparison.Ordinal);

        var limits = Assert.Single(results, r => r.ViewName == "pt_TAKEN_LIMITS");
        Assert.Equal("Created", limits.Action);
        Assert.Contains("_EntryId", limits.Warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// Вʼюха шапки документа <c>rpt.hdr_&lt;Шаблон&gt;</c> (PLAN.md, 14.8): рядок на документ шаблону, колонка на поле шапки за
    /// його типом, довідник — із супутниками <c>_Id</c> і <c>_Code</c>; порожнє значення — NULL; чернетка версії вʼюхи не дає.
    /// </summary>
    [Fact]
    public async Task Шапка_документа_дає_рядок_на_документ_і_колонку_на_поле()
    {
        var s = await SeedPermitTypeAsync("HDR");
        var doc = await new TestDocumentBuilder(_sql.ConnectionString).BuildAsync(202601, columnCount: 1, rowCount: 1);
        await ExecuteAsync($"""
            INSERT INTO cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType, LookupRegistryDefId) VALUES
                ({doc.TemplateVersionId}, N'Site_Name', N'{L10n}', 1, 0, NULL), ({doc.TemplateVersionId}, N'Depth', N'{L10n}', 2, 2, NULL),
                ({doc.TemplateVersionId}, N'Permit', N'{L10n}', 3, 5, {s.HeaderRegistry}), ({doc.TemplateVersionId}, N'Checked', N'{L10n}', 4, 3, NULL),
                ({doc.TemplateVersionId}, N'_DocumentId', N'{L10n}', 5, 0, NULL);
            INSERT INTO doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueString, ValueNumeric, ValueRegistryEntryId, ValueBool, IsEmpty)
            SELECT {doc.DocumentId}, f.Id, x.S, x.N, x.R, NULL, x.E
              FROM (VALUES (N'Site_Name', N'North', NULL, NULL, 0), (N'Depth', NULL, 4.5, NULL, 0), (N'Permit', NULL, NULL, {s.PermitA}, 0),
                           (N'Checked', NULL, NULL, NULL, 1)) AS x (Field, S, N, R, E)
              JOIN cfg.HeaderFieldDef AS f ON f.TemplateVersionId = {doc.TemplateVersionId} AND f.Code = x.Field;
            """);
        string view;
        await using (var db = _sql.CreateContext())
        {
            // Поки версія — чернетка, вʼюхи шапки немає.
            Assert.DoesNotContain(
                await new ReportDatasetViewGenerator(db).GenerateHeaderViewsAsync(doc.TemplateId, default), r => r.Action == "Created");

            var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
            version.Publish(publishedByUserId: 1, new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc));
            await db.SaveChangesAsync();
            view = "hdr_" + Regex.Replace((await db.Templates.SingleAsync(t => t.Id == doc.TemplateId)).Code, "[^A-Za-z0-9_]", "_");
        }

        IReadOnlyList<Application.Ports.DatasetViewResult> results;
        await using (var db = _sql.CreateContext())
        {
            results = await new ReportDatasetViewGenerator(db).GenerateHeaderViewsAsync(doc.TemplateId, default);
        }

        var created = Assert.Single(results);
        Assert.Equal((view, "Created"), (created.ViewName, created.Action));
        Assert.Contains("_DocumentId", created.Warning, StringComparison.Ordinal);   // поле з іменем службової колонки пропущено

        Assert.Equal(
            ["Site_Name:nvarchar", "Depth:decimal", "Permit:int", "Permit_Id:int", "Permit_Code:nvarchar", "Checked:bit"],
            await ColumnsAsync(view, "Site_Name", "Depth", "Permit", "Permit_Id", "Permit_Code", "Checked"));
        var rows = await QueryAsync(
            $"SELECT _ProjectId, _DocumentId, Site_Name, Depth, Permit, Permit_Id, Permit_Code, Checked FROM rpt.[{view}]");
        Assert.Equal([$"{doc.ProjectId}|{doc.DocumentId}|North|4.5|{s.PermitA}|{s.PermitA}|PA|"], rows.Select(Line).ToList());

        await using (var db = _sql.CreateContext())
        {
            Assert.Equal("Unchanged", Assert.Single(await new ReportDatasetViewGenerator(db).GenerateHeaderViewsAsync(doc.TemplateId, default)).Action);
        }
    }

    /// <summary>
    /// Обірваний виклик генератора не лишає відкритої транзакції на зʼєднанні контексту.
    ///
    /// ⚠ Процедури генерації працюють із <c>XACT_ABORT OFF</c> (помилка однієї вʼюхи не рве решту), тож скасування чи тайм-аут
    /// клієнта посеред <c>BEGIN TRANSACTION</c> транзакцію НЕ відкочує. Наступний запис того самого контексту (стан задачі в
    /// <c>ops.JobProgress</c>) потрапляв у цю «осиротілу» транзакцію і тримав блокування, доки зʼєднання не перевикористає
    /// пул, — старт наступного екземпляра застосунку чекав на ньому до тайм-ауту (повний CI, api-3, 04.12).
    /// </summary>
    [Fact]
    public async Task Скасований_виклик_генератора_не_лишає_відкритої_транзакції()
    {
        var doc = await new TestDocumentBuilder(_sql.ConnectionString).BuildAsync(202601, columnCount: 1, rowCount: 1);
        await using (var db = _sql.CreateContext())
        {
            var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
            version.Publish(publishedByUserId: 1, new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc));
            await db.SaveChangesAsync();
        }

        // Чужий сеанс тримає замок вʼюхи шапки цього шаблону: процедура чекає на ньому ВСЕРЕДИНІ своєї транзакції.
        await using var holder = new SqlConnection(_sql.ConnectionString);
        await holder.OpenAsync();
        await using var holderTransaction = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var take = holder.CreateCommand())
        {
            take.Transaction = holderTransaction;
            take.CommandText =
                $"EXEC sys.sp_getapplock @Resource = N'ecr.rpt.hdrview.{doc.TemplateId}', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 0;";
            await take.ExecuteNonQueryAsync();
        }

        await using (var db = _sql.CreateContext())
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAnyAsync<Exception>(
                () => new ReportDatasetViewGenerator(db).GenerateHeaderViewsAsync(doc.TemplateId, cancel.Token));

            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT @@TRANCOUNT AS Value").SingleAsync());
        }
    }

    // ─────────────────────────────── підготовка ───────────────────────────────

    private const string L10n = """{"en":"x"}""";

    /// <summary>
    /// Кандидати ключа дозволу в описі джерела (PLAN.md, 14.8) — тим самим правилом, що у застосунку: поки таблиця не має
    /// колонки-довідника дозволу, ключ — поле шапки; щойно така колонка є — вона, а шапка вже не пропонується.
    /// </summary>
    [Fact]
    public async Task Опис_джерела_називає_ключ_дозволу_рядок_раніше_за_шапку()
    {
        var s = await SeedPermitTypeAsync("PKEY");

        var fromHeader = await DescribeWithPermitAsync(s, rowLookup: false);
        var fromRow = await DescribeWithPermitAsync(s, rowLookup: true);
        DatasetSourceSchema join;
        await using (var db = _sql.CreateContext())
        {
            join = await new ReportDatasetViewGenerator(db).DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, "PKEY", null, default);
        }

        Assert.Equal([new DatasetPermitKeyCandidate(DatasetPermitKeySource.Header, "Permit")], fromHeader.Schema.PermitKeys);
        Assert.Equal([new DatasetPermitKeyCandidate(DatasetPermitKeySource.Row, fromRow.Column)], fromRow.Schema.PermitKeys);
        Assert.Null(join.PermitKeys);   // опис вʼюхи приєднання ключа дозволу не визначає
    }

    /// <summary>Новий шаблон із полем дозволу в шапці (і, за бажанням, колонкою дозволу в рядку), опублікований; опис його таблиці.</summary>
    private async Task<(DatasetSourceSchema Schema, string Column)> DescribeWithPermitAsync(Seeded s, bool rowLookup)
    {
        var doc = await new TestDocumentBuilder(_sql.ConnectionString).BuildAsync(202601, columnCount: 2, rowCount: 1);
        var codes = (await QueryAsync($"""
            SELECT TOP (1) t.Code, sd.Code, td.Code, td.Id,
                   (SELECT TOP (1) c.Code FROM cfg.ColumnDef AS c WHERE c.TableDefId = td.Id AND c.IsDeleted = 0 ORDER BY c.Ordinal DESC)
              FROM cfg.TableDef AS td
              JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
              JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
              JOIN cfg.Template AS t ON t.Id = tv.TemplateId
             WHERE tv.Id = {doc.TemplateVersionId} ORDER BY td.Id
            """))[0];
        var (template, sheet, table, tableId, column) = ((string)codes[0]!, (string)codes[1]!, (string)codes[2]!, (int)codes[3]!, (string)codes[4]!);

        // Версія ще чернетка: структуру міняти можна лише зараз.
        await ExecuteAsync($"""
            INSERT INTO cfg.HeaderFieldDef (TemplateVersionId, Code, LabelL10n, Ordinal, DataType, LookupRegistryDefId) VALUES
                ({doc.TemplateVersionId}, N'Site_Name', N'{L10n}', 1, 0, NULL), ({doc.TemplateVersionId}, N'Permit', N'{L10n}', 2, 5, {s.HeaderRegistry}),
                ({doc.TemplateVersionId}, N'Site', N'{L10n}', 3, 5, {s.SiteRegistry});
            """);
        if (rowLookup)
        {
            await ExecuteAsync($"UPDATE cfg.ColumnDef SET DataType = 5, LookupRegistryDefId = {s.HeaderRegistry} WHERE TableDefId = {tableId} AND Code = N'{column}';");
        }

        await using var db = _sql.CreateContext();
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
        version.Publish(publishedByUserId: 1, new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync();
        return (await new ReportDatasetViewGenerator(db).DescribeSourceAsync(template, sheet, table, ReportDatasetSourceShape.Wide, default), column);
    }

    private sealed record Seeded(int HeaderRegistry, int LimitsRegistry, int SiteRegistry, int PermitA, int PermitB, int Site, int Unit);

    /// <summary>Тип дозволу <paramref name="code"/>: шапка з полями всіх типів, таблиця LIMITS, реєстр обʼєктів.</summary>
    private async Task<Seeded> SeedPermitTypeAsync(string code)
    {
        await ExecuteAsync($"""
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'PRM_{code}', N'{L10n}'), (N'LIM_{code}', N'{L10n}'), (N'SITES_{code}', N'{L10n}');
            DECLARE @h int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'PRM_{code}'),
                    @l int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'LIM_{code}'),
                    @s int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'SITES_{code}'),
                    @u int = (SELECT TOP (1) Id FROM uom.Unit ORDER BY Id);

            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal, RefRegistryDefId, RelationKind) VALUES
                (@h, N'Permit_Number', N'{L10n}', 0, 1, NULL, 0), (@h, N'Volume', N'{L10n}', 2, 2, NULL, 0), (@h, N'Issued', N'{L10n}', 4, 3, NULL, 0),
                (@h, N'Is_Main', N'{L10n}', 3, 4, NULL, 0), (@h, N'Site', N'{L10n}', 5, 5, @s, 0), (@h, N'Flow', N'{L10n}', 7, 6, NULL, 0),
                (@l, N'PERMIT', N'{L10n}', 5, 1, @h, 1), (@l, N'Limit_Value', N'{L10n}', 1, 2, NULL, 0),
                (@s, N'Title', N'{L10n}', 0, 1, NULL, 0);

            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, IsActive, IsDeleted, Ordinal, CreatedAt, CreatedByUserId) VALUES
                (@h, N'PA', N'{L10n}', 1, 0, 0, SYSUTCDATETIME(), 0), (@h, N'PB', N'{L10n}', 1, 0, 1, SYSUTCDATETIME(), 0),
                (@l, N'L1', N'{L10n}', 1, 0, 0, SYSUTCDATETIME(), 0), (@l, N'L2', N'{L10n}', 1, 0, 1, SYSUTCDATETIME(), 0),
                (@l, N'L3', N'{L10n}', 1, 1, 2, SYSUTCDATETIME(), 0),
                (@s, N'SITE1', N'{L10n}', 1, 0, 0, SYSUTCDATETIME(), 0);
            DECLARE @pa int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @h AND Code = N'PA'),
                    @pb int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @h AND Code = N'PB'),
                    @site int = (SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @s AND Code = N'SITE1');

            INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueString, ValueNumeric, ValueDate, ValueBool, ValueRefEntryId, ValueUnitId)
            SELECT x.EntryId, f.Id, x.S, x.N, x.D, x.B, x.R, x.U
              FROM (VALUES
                    (@pa, @h, N'Permit_Number', N'W-1', NULL, NULL, NULL, NULL, NULL),
                    (@pa, @h, N'Volume', NULL, 12.5, NULL, NULL, NULL, NULL),
                    (@pa, @h, N'Issued', NULL, NULL, CAST('2026-03-01' AS datetime2(3)), NULL, NULL, NULL),
                    (@pa, @h, N'Is_Main', NULL, NULL, NULL, CAST(1 AS bit), NULL, NULL),
                    (@pa, @h, N'Site', NULL, NULL, NULL, NULL, @site, NULL),
                    (@pa, @h, N'Flow', NULL, 3, NULL, NULL, NULL, @u),
                    ((SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @l AND Code = N'L1'), @l, N'PERMIT', NULL, NULL, NULL, NULL, @pa, NULL),
                    ((SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @l AND Code = N'L1'), @l, N'Limit_Value', NULL, 7, NULL, NULL, NULL, NULL),
                    ((SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @l AND Code = N'L2'), @l, N'PERMIT', NULL, NULL, NULL, NULL, @pb, NULL),
                    ((SELECT Id FROM dic.RegistryEntry WHERE RegistryDefId = @l AND Code = N'L3'), @l, N'PERMIT', NULL, NULL, NULL, NULL, @pa, NULL),
                    (@site, @s, N'Title', N'North', NULL, NULL, NULL, NULL, NULL)
                   ) AS x (EntryId, Reg, Field, S, N, D, B, R, U)
              JOIN cfg.RegistryFieldDef AS f ON f.RegistryDefId = x.Reg AND f.Code = x.Field;

            INSERT INTO cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Status, PublishedAt) VALUES (N'{code}', N'{L10n}', 1, @h, 1, SYSUTCDATETIME());
            INSERT INTO cfg.PermitTypeTable (PermitTypeDefId, Code, NameL10n, Ordinal, RegistryDefId)
            VALUES ((SELECT Id FROM cfg.PermitTypeDef WHERE Code = N'{code}'), N'LIMITS', N'{L10n}', 1, @l);
            """);

        var ids = (await QueryAsync($"""
            SELECT (SELECT Id FROM cfg.RegistryDef WHERE Code = N'PRM_{code}'), (SELECT Id FROM cfg.RegistryDef WHERE Code = N'LIM_{code}'),
                   (SELECT Id FROM cfg.RegistryDef WHERE Code = N'SITES_{code}'),
                   (SELECT e.Id FROM dic.RegistryEntry AS e JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId WHERE d.Code = N'PRM_{code}' AND e.Code = N'PA'),
                   (SELECT e.Id FROM dic.RegistryEntry AS e JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId WHERE d.Code = N'PRM_{code}' AND e.Code = N'PB'),
                   (SELECT e.Id FROM dic.RegistryEntry AS e JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId WHERE d.Code = N'SITES_{code}' AND e.Code = N'SITE1'),
                   (SELECT TOP (1) Id FROM uom.Unit ORDER BY Id)
            """))[0];
        return new Seeded((int)ids[0]!, (int)ids[1]!, (int)ids[2]!, (int)ids[3]!, (int)ids[4]!, (int)ids[5]!, (int)ids[6]!);
    }

    private async Task<IReadOnlyList<Application.Ports.DatasetViewResult>> GenerateAsync(int? registryDefId)
    {
        await using var db = _sql.CreateContext();
        return await new ReportDatasetViewGenerator(db).GenerateRegistryViewsAsync(registryDefId, default);
    }

    /// <summary>Типи названих колонок вʼюхи, у порядку запиту: <c>Імʼя:тип</c>.</summary>
    private async Task<List<string>> ColumnsAsync(string view, params string[] names)
    {
        var rows = await QueryAsync(
            $"SELECT c.name, TYPE_NAME(c.system_type_id) FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'rpt.{view}', N'V')");
        return [.. names.Select(n => rows.Where(r => (string)r[0]! == n).Select(r => $"{r[0]}:{r[1]}").SingleOrDefault() ?? $"{n}:—")];
    }

    private async Task<object?> ScalarAsync(string sql) => (await QueryAsync(sql))[0][0];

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

    /// <summary>Рядок для звірки: числа без хвостових нулів, дата без часу, NULL — порожньо.</summary>
    private static string Line(object?[] row) => string.Join("|", row.Select(v => v switch
    {
        null => string.Empty,
        decimal d => (d / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture),
        DateTime t => t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString(),
    }));
}
