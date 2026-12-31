// tests/Ecr.Infrastructure.Tests/Reporting/ReportDatasetJoinTests.cs
using System.Text.RegularExpressions;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// Приєднання джерела звітного набору (docs/design/report-datasets/PLAN.md, розд. 14): шапка дозволу, таблиця дозволу,
/// реєстр і вбудована шапка документа — <c>LEFT JOIN</c> у вʼюсі <c>rpt.ds_&lt;Код&gt;</c>, перевірка кратності, опис колонок.
/// Власна база.
/// </summary>
/// <remarks>
/// Вʼюхи джерела й приєднань — ПІДСТАВНІ, з наперед відомими рядками й іменами, які дає <c>rpt.fn_DatasetJoinView</c>:
/// тут важить кожен рядок (пара є, пари немає, пар дві). Справжні вʼюхи реєстрів і шапки будує й перевіряє
/// <see cref="ReportRegistryViewTests"/>.
/// </remarks>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "RDS")]
public sealed class ReportDatasetJoinTests : IAsyncLifetime
{
    private const int UserId = 1;

    private static readonly DateTime Now = new(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlyList<DatasetColumnSpec> Columns =
    [
        new("Vol", ReportDatasetColumnKind.Number),
        new("PermitNo", ReportDatasetColumnKind.Text),
        new("Lim", ReportDatasetColumnKind.Number),
        new("SiteTitle", ReportDatasetColumnKind.Text),
        new("Operator", ReportDatasetColumnKind.Text),
        new("HdrPermitNo", ReportDatasetColumnKind.Text),
    ];

    private static readonly DatasetJoinSpec Permit = new(
        "permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: "AIR"), [new("Permit_Id", "_EntryId")]);

    private static readonly DatasetJoinSpec Limits = new(
        "limits", ReportDatasetJoinKind.PermitTable, new DatasetJoinTarget(PermitType: "AIR", Table: "LIMITS"),
        [new("Permit_Id", "_PermitId"), new("Substance", "Substance")]);

    private static readonly DatasetJoinSpec Site = new(
        "site", ReportDatasetJoinKind.Registry, new DatasetJoinTarget(Registry: "SITES"), [new("Site_Id", "_EntryId")]);

    /// <summary>Дозвіл стоїть у шапці документа: ключ береться з неї, а не з рядка.</summary>
    private static readonly DatasetJoinSpec HeaderPermit = new(
        "hpermit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: "AIR"),
        [new("Permit", "_EntryId", DatasetJoinSpec.HeaderAlias)]);

    private static readonly DatasetJoinSpec Unused = new(
        "spare", ReportDatasetJoinKind.Registry, new DatasetJoinTarget(Registry: "SITES"), [new("Site_Id", "_EntryId")]);

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_rdsjoin");

    public async Task InitializeAsync()
    {
        await _sql.InitializeAsync();
        await ExecuteAsync(FakeViews);
    }

    public Task DisposeAsync() => _sql.DisposeAsync();

    [Fact]
    public async Task Приєднання_додають_колонки_дозволу_таблиці_реєстру_і_шапки_а_невжите_у_вʼюху_не_йде()
    {
        var id = await CreateAsync("Joined", Source(Permit, Limits, Site, HeaderPermit, Unused));

        // Опис із приєднаннями переживає збереження: і самі приєднання, і псевдонім у відповідності.
        await using (var db = _sql.CreateContext())
        {
            var draft = await new ReportDatasetStore(db).GetDraftAsync(id, default);
            var source = Assert.Single(draft!.Spec.Sources);
            Assert.Equal(["permit", "limits", "site", "hpermit", "spare"], source.Joins!.Select(j => j.Alias).ToList());
            Assert.Equal(ReportDatasetJoinKind.PermitTable, source.Joins![1].Kind);
            Assert.Equal(new DatasetJoinKey("Permit", "_EntryId", "header"), Assert.Single(source.Joins![3].Keys));
            Assert.Equal("limits", source.Map["Lim"].Join);
            Assert.Null(source.Map["Vol"].Join);
        }

        await PublishAsync(id);
        var result = await GenerateAsync(id);
        Assert.Equal(("ds_Joined", "Created", null), (result.ViewName, result.Action, result.Warning));

        var rows = await QueryAsync("SELECT Vol, PermitNo, Lim, SiteTitle, Operator, HdrPermitNo FROM rpt.ds_Joined ORDER BY Vol, Lim");
        // Перше приєднання дозволу бере ключ із рядка — службова колонка каже «row».
        Assert.Equal(["row"], (await QueryAsync("SELECT DISTINCT _PermitSource FROM rpt.ds_Joined")).Select(r => (string?)r[0]).ToList());
        Assert.Equal(
            ["1|A-1|5|North|Op10|B-2",
             "2|A-1|6||Op10|B-2",       // сайту в рядку немає — колонка реєстру порожня, рядок лишається
             "3|B-2|7|North|Op11|A-1",  // два ліміти на ту саму пару «дозвіл + речовина» — рядок розмножено
             "3|B-2|8|North|Op11|A-1",
             "4|||North|Op11|A-1"],     // дозволу в рядку немає — колонки дозволу й ліміту порожні
            rows.Select(Line).ToList());

        var definition = await DefinitionAsync("ds_Joined");
        Assert.Contains("LEFT JOIN rpt.[hdr_T] AS h ON h.[_DocumentId] = s.[_DocumentId]", definition, StringComparison.Ordinal);
        Assert.Contains("LEFT JOIN rpt.[pt_AIR] AS j1 ON j1.[_EntryId] = s.[Permit_Id]", definition, StringComparison.Ordinal);
        Assert.Contains(
            "LEFT JOIN rpt.[pt_AIR_LIMITS] AS j2 ON j2.[_PermitId] = s.[Permit_Id] AND j2.[Substance] = s.[Substance]", definition, StringComparison.Ordinal);
        Assert.Contains("LEFT JOIN rpt.[pt_AIR] AS j4 ON j4.[_EntryId] = h.[Permit]", definition, StringComparison.Ordinal);
        Assert.DoesNotContain(" AS j5 ", definition, StringComparison.Ordinal);   // з приєднання «spare» нічого не взято

        Assert.Equal("Unchanged", (await GenerateAsync(id)).Action);
    }

    /// <summary>Джерело, чиє приєднання дозволу бере ключ із шапки документа, позначає це службовою колонкою (PLAN.md 14.8).</summary>
    [Fact]
    public async Task Дозвіл_із_шапки_документа_позначено_у_службовій_колонці()
    {
        var source = Source(HeaderPermit) with
        {
            Map = new Dictionary<string, DatasetMapSpec>
            {
                ["Vol"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
                ["HdrPermitNo"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "hpermit"),
            },
        };
        var id = await CreateAsync("HdrSrc", source);
        await PublishAsync(id);
        var result = await GenerateAsync(id);
        Assert.True(result.Action == "Created", $"{result.Action}: {result.Warning}");

        Assert.Equal(["header"], (await QueryAsync("SELECT DISTINCT _PermitSource FROM rpt.ds_HdrSrc")).Select(r => (string?)r[0]).ToList());
    }

    /// <summary>
    /// «Інша таблиця документа»: стабільна вʼюха таблиці того самого шаблону приєднується за тим самим документом і
    /// періодом, а ключ користувача діє лише всередині них — рядок іншого періоду чи документа парою не стає.
    /// </summary>
    [Fact]
    public async Task Інша_таблиця_документа_приєднується_в_межах_документа_і_періоду()
    {
        await ExecuteAsync(
            """
            CREATE VIEW rpt.v_T_S_Aux AS
            SELECT CAST(v.doc AS bigint) AS _DocumentId, v.pk AS _PeriodKey, CAST(N'a' AS nvarchar(100)) AS _RowKey,
                   CAST(v.substance AS nvarchar(1000)) AS Substance, CAST(v.factor AS decimal(34,16)) AS Factor
              FROM (VALUES (10, 202601, N'NOx', 15), (11, 202602, N'NOx', 25), (11, 202601, N'CO', 90), (10, 202602, N'SO2', 70))
                   AS v(doc, pk, substance, factor);
            """);
        var aux = new DatasetJoinSpec(
            "aux", ReportDatasetJoinKind.TemplateTable, new DatasetJoinTarget(Sheet: "S", Table: "Aux"), [new("Substance", "Substance")]);
        var source = Source(aux) with
        {
            Map = new Dictionary<string, DatasetMapSpec>
            {
                ["Vol"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
                ["Lim"] = new(ReportDatasetMapKind.Column, Column: "Factor", Join: "aux"),
            },
        };
        var id = await CreateAsync("Sibling", source);

        await using (var db = _sql.CreateContext())
        {
            var draft = await new ReportDatasetStore(db).GetDraftAsync(id, default);
            var join = Assert.Single(Assert.Single(draft!.Spec.Sources).Joins!);
            Assert.Equal((ReportDatasetJoinKind.TemplateTable, "S", "Aux"), (join.Kind, join.Target.Sheet, join.Target.Table));
        }

        await PublishAsync(id);
        Assert.Equal("Created", (await GenerateAsync(id)).Action);

        // SO2 документа 10 і CO документа 11 в іншій таблиці є лише за ІНШИЙ період — пари немає.
        var rows = await QueryAsync("SELECT Vol, Lim FROM rpt.ds_Sibling ORDER BY Vol");
        // Приєднання дозволу немає — джерело дозволу порожнє.
        Assert.Equal(["-"], (await QueryAsync("SELECT DISTINCT COALESCE(_PermitSource, N'-') FROM rpt.ds_Sibling")).Select(r => (string?)r[0]).ToList());
        Assert.Equal(["1|15", "2|", "3|25", "4|"], rows.Select(Line).ToList());

        Assert.Contains(
            "LEFT JOIN rpt.[v_T_S_Aux] AS j1 ON j1.[_DocumentId] = s.[_DocumentId] AND j1.[_PeriodKey] = s.[_PeriodKey] AND j1.[Substance] = s.[Substance]",
            await DefinitionAsync("ds_Sibling"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Джерело_без_вжитих_приєднань_лишається_без_зʼєднань()
    {
        var plain = Source(Unused) with { Map = new Dictionary<string, DatasetMapSpec> { ["Vol"] = new(ReportDatasetMapKind.Column, Column: "Vol") } };
        var id = await CreateAsync("Plain", plain);
        await PublishAsync(id);

        Assert.Equal("Created", (await GenerateAsync(id)).Action);
        Assert.DoesNotContain("JOIN", await DefinitionAsync("ds_Plain"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Кратність_рахує_рядки_без_пари_і_розмножені()
    {
        var id = await CreateAsync("Card", Source(Permit, Limits, Site, HeaderPermit));
        int revisionId;
        await using (var db = _sql.CreateContext())
        {
            revisionId = (await new ReportDatasetStore(db).GetDraftAsync(id, default))!.RevisionId;
        }

        // Працює на чернетці: перевірка — до публікації.
        Assert.Equal(new DatasetJoinCardinality(4, 1, 0), await CheckAsync(revisionId, "permit"));
        Assert.Equal(new DatasetJoinCardinality(4, 1, 1), await CheckAsync(revisionId, "limits"));
        Assert.Equal(new DatasetJoinCardinality(4, 0, 0), await CheckAsync(revisionId, "hpermit"));   // ключ із шапки документа

        var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => CheckAsync(revisionId, "nope"));
        Assert.Equal("err.ECR-RDS-0422.cannotBuild", ex.Details!["messageKey"]);
    }

    [Fact]
    public async Task Межа_джерела_діє_і_на_лічильник_кратності()
    {
        var bounded = Source(Permit, Limits, Site, HeaderPermit) with { FromYearMonth = 202602 };
        var id = await CreateAsync("Bounded", bounded);
        await using var db = _sql.CreateContext();
        var revisionId = (await new ReportDatasetStore(db).GetDraftAsync(id, default))!.RevisionId;

        // Документ 10 — період 202601 (поза межею), документ 11 — 202602: лишаються рядки 3 і 4.
        Assert.Equal(
            new DatasetJoinCardinality(2, 1, 1), await new ReportDatasetViewGenerator(db).CheckJoinAsync(revisionId, null, 1, "limits", default));
    }

    [Theory]
    [InlineData("types")]
    [InlineData("column")]
    [InlineData("view")]
    [InlineData("alias")]
    public async Task Приєднання_що_не_збирається_лишає_набір_без_вʼюхи_і_називає_причину(string problem)
    {
        var (join, map, reason) = problem switch
        {
            // Текст проти цілого: неявного приведення генератор не пише.
            "types" => (Permit with { Keys = [new("Substance", "_EntryId")] }, "permit", "the types differ"),
            "column" => (Permit with { Keys = [new("Permit_Id", "Nope")] }, "permit", "a column is missing"),
            "view" => (Permit with { Target = new DatasetJoinTarget(PermitType: "WATER") }, "permit", "view rpt.pt_WATER does not exist"),
            _ => (Permit, "ghost", "of join ghost"),
        };
        var source = Source(join) with
        {
            Map = new Dictionary<string, DatasetMapSpec>
            {
                ["Vol"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
                ["PermitNo"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: map),
            },
        };
        var id = await CreateAsync("Bad_" + problem, source);
        await PublishAsync(id);

        var result = await GenerateAsync(id);

        Assert.Equal("Kept", result.Action);
        Assert.Contains(reason, result.Warning, StringComparison.Ordinal);
        Assert.Null(await DefinitionAsync("ds_Bad_" + problem));
    }

    /// <summary>
    /// F421: the preview and the count of a draft read a registry that has no view and leave none; the publication makes it. A join from which no column is
    /// taken makes none at all.
    /// </summary>
    [Fact]
    public async Task A_registry_gets_its_view_when_the_dataset_is_published()
    {
        await ExecuteAsync("""
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'PLACES', N'{"en":"P"}'), (N'SPARE', N'{"en":"S"}');
            DECLARE @r int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'PLACES');
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal, RelationKind) VALUES (@r, N'Title', N'{"en":"T"}', 0, 1, 0);
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, IsActive, IsDeleted, Ordinal, CreatedAt, CreatedByUserId)
            VALUES (@r, N'NOx', N'{"en":"N"}', 1, 0, 0, SYSUTCDATETIME(), 0), (@r, N'SO2', N'{"en":"S"}', 1, 0, 1, SYSUTCDATETIME(), 0);
            INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueString)
            SELECT e.Id, (SELECT Id FROM cfg.RegistryFieldDef WHERE RegistryDefId = @r), CONCAT(N'of ', e.Code) FROM dic.RegistryEntry AS e WHERE e.RegistryDefId = @r;
            """);
        const string Made = "SELECT COUNT(*) FROM sys.views WHERE name IN (N'reg_PLACES', N'reg_SPARE')";
        var source = Source(
            new DatasetJoinSpec("place", ReportDatasetJoinKind.Registry, new DatasetJoinTarget(Registry: "PLACES"), [new("Substance", "_EntryCode")]),
            new DatasetJoinSpec("spare2", ReportDatasetJoinKind.Registry, new DatasetJoinTarget(Registry: "SPARE"), [new("Substance", "_EntryCode")])) with
        {
            Map = new Dictionary<string, DatasetMapSpec>
            {
                ["Vol"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
                ["SiteTitle"] = new(ReportDatasetMapKind.Column, Column: "Title", Join: "place"),
            },
        };
        var id = await CreateAsync("Places", source);
        await using var db = _sql.CreateContext();
        var generator = new ReportDatasetViewGenerator(db);
        var draft = (await new ReportDatasetStore(db).GetDraftAsync(id, default))!;

        var preview = await generator.PreviewAsync(draft.RevisionId, draft.RowVersion, projectId: 1, null, null, null, top: 10, default);
        Assert.Equal(["of NOx", "of SO2", "of NOx", null], preview.Rows.Select(r => r[preview.Columns.ToList().IndexOf("SiteTitle")]));
        Assert.Equal(new DatasetJoinCardinality(4, 1, 0), await generator.CheckJoinAsync(draft.RevisionId, draft.RowVersion, 1, "place", default));
        Assert.Equal(new DatasetJoinCardinality(4, 4, 0), await generator.CheckJoinAsync(draft.RevisionId, draft.RowVersion, 1, "spare2", default));
        Assert.Equal(0, (await QueryAsync(Made))[0][0]);

        await PublishAsync(id);
        Assert.Equal("Created", (await GenerateAsync(id)).Action);
        Assert.Equal(1, (await QueryAsync(Made))[0][0]);
        Assert.Equal(
            ["of NOx", "of SO2", "of NOx", null], (await QueryAsync("SELECT SiteTitle FROM rpt.ds_Places ORDER BY _RowId")).Select(r => r[0]));
        Assert.Equal("Unchanged", (await GenerateAsync(id)).Action);
    }

    /// <summary>
    /// F421: a registry whose view cannot be made at this moment is not told as missing, and the reason is not the error of the server about its transactions
    /// (266). A look waits for another one no longer than a few seconds, whether that one holds the lock of the generator or the name of the view.
    /// </summary>
    /// <param name="hinder">What the other session does in its transaction.</param>
    /// <param name="reason">What the reader is told.</param>
    [Theory]
    [InlineData("CREATE TABLE rpt.reg_PLACES (Id int);", "the name is taken by an object the generator did not create")]
    [InlineData("EXEC sys.sp_getapplock @Resource = N'ecr.rpt.regview.reg_PLACES', @LockMode = N'Exclusive', @LockOwner = N'Transaction';", "try again in a few seconds")]
    [InlineData("EXEC (N'CREATE VIEW rpt.reg_PLACES AS SELECT 1 AS One;');", "try again in a few seconds")]
    public async Task A_look_says_why_the_view_of_a_registry_cannot_be_made(string hinder, string reason)
    {
        await ExecuteAsync("INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'PLACES', N'{\"en\":\"P\"}');");
        var source = Source(new DatasetJoinSpec("place", ReportDatasetJoinKind.Registry, new DatasetJoinTarget(Registry: "PLACES"), [new("Substance", "_EntryCode")])) with
        {
            Map = new Dictionary<string, DatasetMapSpec>
            {
                ["Vol"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
                ["SiteTitle"] = new(ReportDatasetMapKind.Column, Column: "_EntryCode", Join: "place"),
            },
        };
        var id = await CreateAsync("Hindered", source);
        await using var db = _sql.CreateContext();
        var generator = new ReportDatasetViewGenerator(db);
        var draft = (await new ReportDatasetStore(db).GetDraftAsync(id, default))!;
        Func<Task>[] looks =
        [
            () => generator.DescribeJoinAsync(ReportDatasetJoinKind.Registry, "PLACES", null, default),
            () => generator.PreviewAsync(draft.RevisionId, draft.RowVersion, projectId: 1, null, null, null, top: 10, default),
            () => generator.CheckJoinAsync(draft.RevisionId, draft.RowVersion, 1, "place", default),
        ];

        await using (var other = new SqlConnection(_sql.ConnectionString))
        {
            await other.OpenAsync();
            await using var command = other.CreateCommand();
            command.CommandText = "BEGIN TRANSACTION; " + hinder + (hinder.Contains("TABLE", StringComparison.Ordinal) ? " COMMIT;" : string.Empty);
            await command.ExecuteNonQueryAsync();
            foreach (var look in looks)
            {
                var told = await Assert.ThrowsAsync<BusinessRuleException>(look);
                Assert.Equal("err.ECR-RDS-0422.cannotBuild", told.Details!["messageKey"]);
                Assert.Contains("PLACES", (string)told.Details["reason"]!, StringComparison.Ordinal);
                Assert.Contains(reason, (string)told.Details["reason"]!, StringComparison.Ordinal);
            }

            command.CommandText = "IF @@TRANCOUNT > 0 ROLLBACK; DROP TABLE IF EXISTS rpt.reg_PLACES;";
            await command.ExecuteNonQueryAsync();
        }

        foreach (var look in looks)
        {
            await look();
        }

        Assert.Equal(0, (await QueryAsync("SELECT COUNT(*) FROM sys.objects WHERE name = N'reg_PLACES'"))[0][0]);
    }

    /// <summary>F421: the rows are read only of the version whose joins were allowed.</summary>
    [Fact]
    public async Task A_draft_changed_after_it_was_read_is_refused()
    {
        var id = await CreateAsync("Changed", Source(Permit, Limits, Site, HeaderPermit));
        await using var db = _sql.CreateContext();
        var draft = (await new ReportDatasetStore(db).GetDraftAsync(id, default))!;
        await using (var other = _sql.CreateContext())
        {
            Assert.NotNull(await new ReportDatasetStore(other).SaveDraftAsync(id, draft.Spec, draft.RowVersion, Now, default));
        }

        var generator = new ReportDatasetViewGenerator(db);
        Func<Task>[] reads =
        [
            () => generator.PreviewAsync(draft.RevisionId, draft.RowVersion, projectId: 1, null, null, null, top: 10, default),
            () => generator.CheckJoinAsync(draft.RevisionId, draft.RowVersion, 1, "permit", default),
            () => generator.PreviewAsync(-1, draft.RowVersion, projectId: 1, null, null, null, top: 10, default),
        ];
        foreach (var read in reads)
        {
            Assert.Equal("err.ECR-RDS-0409.draftChanged", (await Assert.ThrowsAsync<ConcurrencyConflictException>(read)).Details!["messageKey"]);
        }

        Assert.NotEmpty((await generator.PreviewAsync(draft.RevisionId, null, projectId: 1, null, null, null, top: 10, default)).Rows);
    }

    /// <summary>F421: a kind that is none of a join's, or a code that would name another view, is not read; a code is kept without the spaces around it.</summary>
    [Theory]
    [InlineData("\"kind\":0", "\"kind\":255")]
    [InlineData("\"AIR\"", "\"AIR \"")]
    [InlineData("\"AIR\"", "\"\\tAIR\"")]
    public async Task A_kind_or_a_code_that_is_not_of_a_join_is_not_read(string kept, string stored)
    {
        await ExecuteAsync("""
            CREATE VIEW rpt.hdr_AIR AS SELECT * FROM rpt.pt_AIR;
            GO
            CREATE VIEW rpt.pt_AIR_ AS SELECT * FROM rpt.pt_AIR;
            GO
            CREATE VIEW rpt.pt__AIR AS SELECT * FROM rpt.pt_AIR;
            """);
        var join = Permit with { Target = new DatasetJoinTarget(PermitType: " AIR\t") };
        var id = await CreateAsync("Strange", Source(join) with
        {
            Map = new Dictionary<string, DatasetMapSpec> { ["PermitNo"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit") },
        });
        await using var db = _sql.CreateContext();
        var draft = (await new ReportDatasetStore(db).GetDraftAsync(id, default))!;
        Assert.Equal("AIR", draft.Spec.Sources[0].Joins![0].Target.PermitType);
        var generator = new ReportDatasetViewGenerator(db);
        Assert.NotEmpty((await generator.PreviewAsync(draft.RevisionId, draft.RowVersion, projectId: 1, null, null, null, top: 10, default)).Rows);

        await ExecuteAsync(
            $"UPDATE cfg.ReportDatasetSource SET JoinsJson = REPLACE(JoinsJson, N'{kept}', N'{stored}') WHERE RevisionId = {draft.RevisionId} AND CHARINDEX(N'{kept}', JoinsJson) > 0;");

        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => generator.PreviewAsync(draft.RevisionId, null, projectId: 1, null, null, null, top: 10, default));
        Assert.Contains("a join has no alias or no target", (string)refusal.Details!["reason"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Опис_приєднання_називає_вʼюху_і_колонки_з_супутниками()
    {
        await using var db = _sql.CreateContext();
        var generator = new ReportDatasetViewGenerator(db);

        var limits = await generator.DescribeJoinAsync(ReportDatasetJoinKind.PermitTable, "AIR", "LIMITS", default);
        Assert.Equal(("pt_AIR_LIMITS", true), (limits.ViewName, limits.Exists));
        Assert.Equal(
            ["_EntryId:Number:True:False", "_PermitId:Number:True:False", "Substance:Text:False:False", "Limit_Value:Number:False:False",
             "Site:Number:False:False", "Site_Code:Text:False:True"],
            limits.Columns.Select(c => $"{c.Name}:{c.Kind}:{c.IsService}:{c.IsCompanion}").ToList());

        var header = await generator.DescribeJoinAsync(null, "T", null, default);
        Assert.Equal(("hdr_T", true), (header.ViewName, header.Exists));
        Assert.Contains(header.Columns, c => c.Name == "Operator");

        var missing = await generator.DescribeJoinAsync(ReportDatasetJoinKind.Registry, "NOPE", null, default);
        Assert.Equal(("reg_NOPE", false), (missing.ViewName, missing.Exists));
        Assert.Empty(missing.Columns);
    }

    // ─────────────────────────────── підготовка ───────────────────────────────

    /// <summary>
    /// Підставні вʼюхи. Джерело <c>v_T_S_Fact</c>: документ 10 (202601) — рядки 1 і 2, документ 11 (202602) — рядки 3 і 4.
    /// Дозволи 1 «A-1» і 2 «B-2»; ліміти: дозвіл 1 — NOx 5 і SO2 6, дозвіл 2 — NOx ДВІЧІ (7 і 8); сайт 100 «North»; у шапці
    /// документа 10 стоїть дозвіл 2, документа 11 — дозвіл 1.
    /// </summary>
    private const string FakeViews =
        """
        CREATE VIEW rpt.v_T_S_Fact AS
        SELECT 1 AS _ProjectId, CAST(N'P1' AS nvarchar(64)) AS _ProjectCode, CAST(v.doc AS bigint) AS _DocumentId, CAST(N'D' AS nvarchar(200)) AS _DocumentKey,
               v.pk AS _PeriodKey, CAST(2 AS tinyint) AS _Status, CAST(v.n AS bigint) AS _RowId, CAST(N'r' AS nvarchar(100)) AS _RowKey, v.n AS _RowOrdinal,
               CAST(N'1' AS nvarchar(20)) AS _TemplateVersion,
               CAST(v.n AS decimal(34,16)) AS Vol, CAST(v.permit AS int) AS Permit_Id, CAST(v.substance AS nvarchar(1000)) AS Substance,
               CAST(v.site AS int) AS Site_Id,
               CAST(0 AS smallint) AS _SheetCopyOrdinal, CAST(N's' AS nvarchar(4000)) AS _SheetDisplayName, CAST(0 AS bit) AS _IsArchived,
               CAST(0 AS tinyint) AS _WorkflowMode, CAST(0 AS tinyint) AS _RecalculatedAfterSubmission
          FROM (VALUES (1, 10, 202601, 1, N'NOx', 100), (2, 10, 202601, 1, N'SO2', NULL), (3, 11, 202602, 2, N'NOx', 100), (4, 11, 202602, NULL, N'CO', 100))
               AS v(n, doc, pk, permit, substance, site);
        GO
        CREATE VIEW rpt.pt_AIR AS
        SELECT CAST(v.id AS int) AS _EntryId, CAST(v.code AS nvarchar(100)) AS _EntryCode, CAST(v.number AS nvarchar(1000)) AS Permit_Number
          FROM (VALUES (1, N'PA', N'A-1'), (2, N'PB', N'B-2')) AS v(id, code, number);
        GO
        CREATE VIEW rpt.pt_AIR_LIMITS AS
        SELECT CAST(v.id AS int) AS _EntryId, CAST(v.permit AS int) AS _PermitId, CAST(v.substance AS nvarchar(1000)) AS Substance,
               CAST(v.limit AS decimal(34,16)) AS Limit_Value, CAST(100 AS int) AS Site, CAST(N'S1' AS nvarchar(100)) AS Site_Code
          FROM (VALUES (1, 1, N'NOx', 5), (2, 1, N'SO2', 6), (3, 2, N'NOx', 7), (4, 2, N'NOx', 8)) AS v(id, permit, substance, limit);
        GO
        CREATE VIEW rpt.reg_SITES AS
        SELECT CAST(100 AS int) AS _EntryId, CAST(N'S1' AS nvarchar(100)) AS _EntryCode, CAST(N'North' AS nvarchar(1000)) AS Title;
        GO
        CREATE VIEW rpt.hdr_T AS
        SELECT CAST(v.doc AS bigint) AS _DocumentId, CAST(v.permit AS int) AS Permit, CAST(v.operator AS nvarchar(1000)) AS Operator
          FROM (VALUES (10, 2, N'Op10'), (11, 1, N'Op11')) AS v(doc, permit, operator);
        """;

    private static DatasetSourceSpec Source(params DatasetJoinSpec[] joins) => new(
        "fact", "T", "S", "Fact", ReportDatasetSourceShape.Wide, null, null, null, null, null,
        new Dictionary<string, DatasetMapSpec>
        {
            ["Vol"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
            ["PermitNo"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit"),
            ["Lim"] = new(ReportDatasetMapKind.Column, Column: "Limit_Value", Join: "limits"),
            ["SiteTitle"] = new(ReportDatasetMapKind.FirstNonEmpty, Columns: ["Title"], Join: "site"),
            ["Operator"] = new(ReportDatasetMapKind.Column, Column: "Operator", Join: DatasetJoinSpec.HeaderAlias),
            ["HdrPermitNo"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "hpermit"),
        },
        joins);

    private async Task<int> CreateAsync(string code, DatasetSourceSpec source)
    {
        await using var db = _sql.CreateContext();
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, "SSRS", Columns, [source]);
        var id = await new ReportDatasetStore(db).CreateAsync(spec, Now, default);
        Assert.NotNull(id);
        return id.Value;
    }

    private async Task PublishAsync(int datasetId)
    {
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var draft = await store.GetDraftAsync(datasetId, default);
        Assert.NotNull(draft);
        Assert.NotNull(await store.PublishDraftAsync(datasetId, draft.RowVersion, UserId, "test", Now, default));
    }

    private async Task<DatasetViewResult> GenerateAsync(int datasetId)
    {
        await using var db = _sql.CreateContext();
        return Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(datasetId, default));
    }

    private async Task<DatasetJoinCardinality> CheckAsync(int revisionId, string alias)
    {
        await using var db = _sql.CreateContext();
        return await new ReportDatasetViewGenerator(db).CheckJoinAsync(revisionId, null, 1, alias, default);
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
