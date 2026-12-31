using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F399: a dataset that starts from a permit has one row for every permit of the type, out of <c>rpt.pt_&lt;Type&gt;</c>: drafts and permits not in
/// force by the answers of the author, deleted ones never, no project and no month. Its own database, the real generators.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F399")]
public sealed class ReportDatasetPermitBaseTests : IAsyncLifetime
{
    /// <summary>A code with signs that end a string and a name in SQL; its view is <c>rpt.pt_W_1_x</c>.</summary>
    private const string HostileType = "W'1]x";

    private const string HostileText = "it's]; DROP TABLE cfg.ReportDataset; --";

    private static readonly DateTime Now = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_rdspermit");

    public async Task InitializeAsync()
    {
        await _sql.InitializeAsync();

        // Ends are kept as the first day a permit is NOT in force: "ended" is in force through 30 June 2026, "lastDay" ended yesterday.
        await ExecuteAsync("""
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'PRM_ONE', N'{"en":"x"}'), (N'PRM_TWO', N'{"en":"x"}');
            DECLARE @a int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'PRM_ONE'), @b int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'PRM_TWO');
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal, RelationKind) VALUES
                (@a, N'Permit_Number', N'{"en":"x"}', 0, 1, 0), (@a, N'Volume', N'{"en":"x"}', 2, 2, 0), (@b, N'Permit_Number', N'{"en":"x"}', 0, 1, 0);
            DECLARE @today date = CAST(SYSDATETIME() AS date);
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, IsActive, IsDeleted, Ordinal, CreatedAt, CreatedByUserId, ValidFrom, ValidTo)
            SELECT v.reg, v.code, N'{"en":"x"}', v.active, v.deleted, v.n, SYSUTCDATETIME(), 0, v.d1, v.d2
              FROM (VALUES (@a, N'current', 1, 0, 1, CAST('20260101' AS date), CAST(NULL AS date)),
                           (@a, N'draft', 0, 0, 2, NULL, NULL),
                           (@a, N'ended', 1, 0, 3, '20250101', '20260701'),
                           (@a, N'future', 1, 0, 4, '29990101', NULL),
                           (@a, N'openStart', 1, 0, 5, NULL, '29990101'),
                           (@a, N'deleted', 1, 1, 6, NULL, NULL),
                           (@a, N'firstDay', 1, 0, 7, @today, DATEADD(day, 1, @today)),
                           (@a, N'lastDay', 1, 0, 8, DATEADD(day, -1, @today), @today),
                           (@b, N'other', 1, 0, 1, NULL, NULL)) AS v (reg, code, active, deleted, n, d1, d2);
            INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueString, ValueNumeric)
            SELECT e.Id, f.Id, CASE f.Code WHEN N'Permit_Number' THEN N'No''' + e.Code END, CASE f.Code WHEN N'Volume' THEN 12.5 END
              FROM dic.RegistryEntry AS e JOIN cfg.RegistryFieldDef AS f ON f.RegistryDefId = e.RegistryDefId
             WHERE e.RegistryDefId IN (@a, @b) AND (f.Code = N'Permit_Number' OR e.Code = N'current');
            INSERT INTO cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Status, PublishedAt) VALUES
                (N'W''1]x', N'{"en":"x"}', 1, @a, 1, SYSUTCDATETIME()), (N'TWO', N'{"en":"x"}', 1, @b, 1, SYSUTCDATETIME());
            """);
        await using var db = _sql.CreateContext();
        await new ReportDatasetViewGenerator(db).GenerateRegistryViewsAsync(null, default);
    }

    public Task DisposeAsync() => _sql.DisposeAsync();

    [Fact]
    public async Task Rows_are_the_permits_the_author_asked_for_on_the_day_he_asked_for()
    {
        const DatasetRowsAnswer Out = DatasetRowsAnswer.LeaveOut, Show = DatasetRowsAnswer.Show;
        (string Code, DatasetBaseSpec Base, string[] Permits)[] cases =
        [
            ("Today", Start(Out, Out, DatasetInForceDay.Today), ["current", "firstDay", "openStart"]),
            ("TodayDrafts", Start(Show, Out, DatasetInForceDay.Today), ["current", "draft", "firstDay", "openStart"]),
            ("LastDay", Start(Out, Out, DatasetInForceDay.Date, new DateOnly(2026, 6, 30)), ["current", "ended", "openStart"]),
            ("DayAfter", Start(Out, Out, DatasetInForceDay.Date, new DateOnly(2026, 7, 1)), ["current", "openStart"]),
            ("DayBefore", Start(Out, Out, DatasetInForceDay.Date, new DateOnly(2025, 12, 31)), ["ended", "openStart"]),
            ("FirstDay", Start(Out, Out, DatasetInForceDay.Date, new DateOnly(2026, 1, 1)), ["current", "ended", "openStart"]),
            ("RangeEnd", Start(Out, Out, DatasetInForceDay.Range, new DateOnly(2026, 6, 30), new DateOnly(2026, 7, 31)), ["current", "ended", "openStart"]),
            ("RangeAfter", Start(Out, Out, DatasetInForceDay.Range, new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31)), ["current", "openStart"]),
            ("RangeFirst", Start(Out, Out, DatasetInForceDay.Range, new DateOnly(2025, 3, 1), new DateOnly(2026, 1, 1)), ["current", "ended", "openStart"]),
            ("NotInForce", Start(Out, Show), ["current", "ended", "firstDay", "future", "lastDay", "openStart"]),
            ("All", Start(Show, Show), ["current", "draft", "ended", "firstDay", "future", "lastDay", "openStart"]),
        ];

        foreach (var (code, start, permits) in cases)
        {
            var id = await PublishedAsync(code, Source(start));
            var made = await GenerateAsync(id);
            Assert.True(made.Action == "Created", $"{code}: {made.Action}, {made.Warning}");
            var rows = await QueryAsync($"SELECT Code FROM rpt.ds_{code}");
            Assert.True(
                permits.SequenceEqual(rows.Select(r => (string)r[0]!).Order(StringComparer.Ordinal)),
                $"{code}: {string.Join(", ", rows.Select(r => r[0]))}");
        }
    }

    [Fact]
    public async Task A_row_has_the_values_of_the_permit_and_no_project_or_month_and_the_preview_is_the_view()
    {
        var id = await PublishedAsync("Values", Source(Start(DatasetRowsAnswer.Show, DatasetRowsAnswer.Show)) with
        {
            RowFilter = [new DatasetRowFilterSpec("Permit_Number", "in", ["No'current", "No'draft", HostileText])],
        });
        Assert.Equal("Created", (await GenerateAsync(id)).Action);
        const string Columns = "Code, Number, Volume, Active, Since, Note, _ProjectId, _ProjectCode, _DocumentId, _PeriodKey, _Month, _Status, _RowKey, _SourceTemplate, _SourceTable";

        var rows = await QueryAsync($"SELECT {Columns} FROM rpt.ds_Values ORDER BY Code");

        Assert.Equal(
            [
                $"current|No'current|12.5|True|2026-01-01|{HostileText}|||||||||{HostileType}",
                $"draft|No'draft||False||{HostileText}|||||||||{HostileType}",
            ],
            rows.Select(Line));
        Assert.Equal(
            ["_DocumentId bigint", "_Month tinyint", "_PeriodKey int", "_ProjectCode nvarchar", "_ProjectId int", "_Status tinyint"],
            (await QueryAsync("SELECT c.name, TYPE_NAME(c.system_type_id) FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'rpt.ds_Values') "
                + "AND c.name IN (N'_DocumentId', N'_Month', N'_PeriodKey', N'_ProjectCode', N'_ProjectId', N'_Status')"))
            .Select(r => $"{r[0]} {r[1]}").Order(StringComparer.Ordinal));

        // Months chosen in the preview do not hide rows that have none.
        await using var db = _sql.CreateContext();
        var revision = (await new ReportDatasetStore(db).GetPublishedAsync(id, default))!.RevisionId;
        var preview = await new ReportDatasetViewGenerator(db).PreviewAsync(revision, null, projectId: 1, 202601, 202603, null, top: 100, default);
        var at = Columns.Split(", ").Select(c => preview.Columns.ToList().IndexOf(c)).ToArray();
        Assert.Equal(
            rows.Select(Line), preview.Rows.Select(r => Line([.. at.Select(i => r[i])])).Order(StringComparer.Ordinal));
        Assert.Equal("Unchanged", (await GenerateAsync(id)).Action);
    }

    [Fact]
    public async Task What_cannot_be_read_is_refused_and_the_old_view_stays()
    {
        var good = Source(Start(DatasetRowsAnswer.LeaveOut, DatasetRowsAnswer.Show));
        await RefusedAsync("NoType", good with { Base = good.Base! with { PermitType = "NOPE" } }, "NOPE");
        await RefusedAsync("NoAnswer", good with { Base = good.Base! with { Drafts = null } }, "drafts");
        await RefusedAsync("NoDay", good with { Base = good.Base! with { NotInForce = DatasetRowsAnswer.LeaveOut } }, "which day");
        await RefusedAsync("NoField", good with { Map = new Dictionary<string, DatasetMapSpec> { ["Code"] = new(ReportDatasetMapKind.Column, Column: "Renamed") } }, "Renamed");
        await RefusedAsync("Later", good with { Shape = ReportDatasetSourceShape.PermitTable, Base = good.Base! with { Table = "LIMITS" } }, "cannot read");

        var id = await PublishedAsync("Shared", good);
        Assert.Equal("Created", (await GenerateAsync(id)).Action);
        var before = await QueryAsync("SELECT Code FROM rpt.ds_Shared ORDER BY Code");

        // Another type whose code gives the same name of a view: once it is published, the rows could be of either; a draft has no view.
        await ExecuteAsync("""
            INSERT INTO cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Status)
            SELECT N'W-1-x', N'{"en":"x"}', 1, Id, 0 FROM cfg.RegistryDef WHERE Code = N'PRM_TWO';
            """);
        Assert.Equal("Unchanged", (await GenerateAsync(id)).Action);
        Assert.False(await SharedAsync());
        await ExecuteAsync("UPDATE cfg.PermitTypeDef SET Status = 1, PublishedAt = SYSUTCDATETIME() WHERE Code = N'W-1-x';");
        Assert.True(await SharedAsync());
        var again = await GenerateAsync(id);
        Assert.False(again.IsCurrent);
        Assert.Contains("shared", again.Warning, StringComparison.Ordinal);
        Assert.Equal(before.Select(Line), (await QueryAsync("SELECT Code FROM rpt.ds_Shared ORDER BY Code")).Select(Line));
    }

    [Fact]
    public async Task A_join_is_built_only_from_the_view_of_the_code_it_names()
    {
        // A table of the first type; another type shares the name of the header's view, not of the table's.
        await ExecuteAsync("""
            INSERT INTO cfg.PermitTypeTable (PermitTypeDefId, Code, NameL10n, Ordinal, RegistryDefId)
            SELECT t.Id, N'T1', N'{"en":"x"}', 1, r.Id FROM cfg.PermitTypeDef AS t CROSS JOIN cfg.RegistryDef AS r WHERE t.Code = N'W''1]x' AND r.Code = N'PRM_TWO';
            INSERT INTO cfg.PermitTypeDef (Code, NameL10n, Category, HeaderRegistryDefId, Status, PublishedAt)
            SELECT N'W-1-x', N'{"en":"x"}', 1, Id, 1, SYSUTCDATETIME() FROM cfg.RegistryDef WHERE Code = N'PRM_TWO';
            """);
        await using (var db = _sql.CreateContext())
        {
            var generator = new ReportDatasetViewGenerator(db);
            Assert.True((await generator.DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, HostileType, null, default)).NameShared);
            Assert.False((await generator.DescribeJoinAsync(ReportDatasetJoinKind.PermitTable, HostileType, "T1", default)).NameShared);
        }

        var good = Source(Start(DatasetRowsAnswer.LeaveOut, DatasetRowsAnswer.Show)) with
        {
            Base = Start(DatasetRowsAnswer.LeaveOut, DatasetRowsAnswer.Show) with { PermitType = "TWO" },
            Map = new Dictionary<string, DatasetMapSpec> { ["Number"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "other") },
        };
        DatasetSourceSpec With(ReportDatasetJoinKind kind, string? type, string? registry = null) => good with
        {
            Joins = [new DatasetJoinSpec("other", kind, new DatasetJoinTarget(PermitType: type, Registry: registry), [new("_EntryCode", "_EntryCode")])],
        };
        await RefusedAsync("JShared", With(ReportDatasetJoinKind.PermitHeader, HostileType), "join other");
        await RefusedAsync("JKind", With((ReportDatasetJoinKind)255, "TWO"), "join other");
        await RefusedAsync("JNone", With(ReportDatasetJoinKind.Registry, null, "NOPE"), "join other");

        // A code with spaces is kept without them; one kept with them before is not taken for another view.
        await using var context = _sql.CreateContext();
        var store = new ReportDatasetStore(context);
        var id = (await store.CreateAsync(Spec("JSpaces", With(ReportDatasetJoinKind.PermitHeader, " TWO ")), Now, default))!.Value;
        var draft = (await store.GetDraftAsync(id, default))!;
        Assert.Equal("TWO", draft.Spec.Sources[0].Joins![0].Target.PermitType);
        var preview = await new ReportDatasetViewGenerator(context).PreviewAsync(draft.RevisionId, null, projectId: 1, null, null, null, top: 10, default);
        Assert.Equal("No'other", Assert.Single(preview.Rows)[preview.Columns.ToList().IndexOf("Number")]);
        await ExecuteAsync($"UPDATE cfg.ReportDatasetSource SET JoinsJson = REPLACE(JoinsJson, N'\"TWO\"', N'\"TWO \"') WHERE RevisionId = {draft.RevisionId};");
        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => new ReportDatasetViewGenerator(context).PreviewAsync(draft.RevisionId, null, projectId: 1, null, null, null, top: 10, default));
        Assert.Contains("join other", (string)refusal.Details!["reason"]!, StringComparison.Ordinal);
    }

    /// <summary>The view says of every permit whether it is a draft, active or expired: in the words of the list of permits, on the day the source asks about.</summary>
    /// <remarks>Mutation: the day of a range or a date not taken, today always.</remarks>
    [Theory]
    [InlineData("SToday", null, null, null, "current=Active draft=Draft ended=Expired firstDay=Active future=Active lastDay=Expired openStart=Active")]
    [InlineData("SDate", DatasetInForceDay.Date, "2026-06-30", null, "current=Active draft=Draft ended=Active firstDay=Active future=Active lastDay=Active openStart=Active")]
    [InlineData("SAfter", DatasetInForceDay.Date, "2026-07-01", null, "current=Active draft=Draft ended=Expired firstDay=Active future=Active lastDay=Active openStart=Active")]
    [InlineData("SRange", DatasetInForceDay.Range, "2026-06-30", "2026-07-31", "current=Active draft=Draft ended=Active firstDay=Active future=Active lastDay=Active openStart=Active")]
    public async Task The_state_of_a_permit_is_a_word(string code, DatasetInForceDay? day, string? from, string? to, string expected)
    {
        static DateOnly? Day(string? text) => text is null ? null : DateOnly.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var id = await PublishedAsync(code, Source(Start(DatasetRowsAnswer.Show, DatasetRowsAnswer.Show, day, Day(from), Day(to))));
        Assert.Equal("Created", (await GenerateAsync(id)).Action);

        var rows = await QueryAsync($"SELECT Code, _PermitStatus, _ValidTo = (SELECT e.ValidTo FROM dic.RegistryEntry AS e WHERE e.Id = _RowId) FROM rpt.ds_{code}");

        Assert.Equal(expected, string.Join(' ', rows.Select(r => $"{r[0]}={r[1]}").Order(StringComparer.Ordinal)));
        var asked = Day(from) ?? DateOnly.FromDateTime(DateTime.Now);
        Assert.All(rows, r => Assert.Equal(
            Application.Permits.PermitLifecycle.StatusOf((string)r[0]! != "draft", r[2] is DateTime end ? DateOnly.FromDateTime(end) : null, null, asked), r[1]));
    }

    /// <summary>A field that is no longer in the registry leaves its column empty: the reports go on and the permits stay.</summary>
    [Fact]
    public async Task A_field_deleted_from_the_registry_is_empty()
    {
        const string Rows = "SELECT Code, Number, Volume FROM rpt.ds_Gone WHERE Code IN (N'current', N'ended') ORDER BY Code";
        var id = await PublishedAsync("Gone", Source(Start(DatasetRowsAnswer.LeaveOut, DatasetRowsAnswer.Show)));
        Assert.Equal("Created", (await GenerateAsync(id)).Action);
        Assert.Equal(["current|No'current|12.5", "ended|No'ended|"], (await QueryAsync(Rows)).Select(Line));

        await ExecuteAsync("""
            DELETE v FROM dic.RegistryValue AS v JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId WHERE f.Code = N'Volume';
            DELETE FROM cfg.RegistryFieldDef WHERE Code = N'Volume';
            """);
        await using (var db = _sql.CreateContext())
        {
            await new ReportDatasetViewGenerator(db).GenerateRegistryViewsAsync(null, default);
        }

        Assert.True((await GenerateAsync(id)).IsCurrent);
        Assert.Equal(["current|No'current|", "ended|No'ended|"], (await QueryAsync(Rows)).Select(Line));
    }

    /// <summary>A permit costs the same pages among seven and among a thousand: the values are looked up by it, not in all values of the registries.</summary>
    /// <remarks>Mutation: the values read without a seek by the entry.</remarks>
    [Fact]
    public async Task A_permit_costs_the_same_among_many()
    {
        const int Added = 1_000;
        const long PerPermit = 12, Beside = 300;
        var id = await PublishedAsync("Price", Source(Start(DatasetRowsAnswer.Show, DatasetRowsAnswer.Show)));
        Assert.Equal("Created", (await GenerateAsync(id)).Action);
        var (few, page) = await PriceAsync(7);
        await ExecuteAsync($"""
            DECLARE @a int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'PRM_ONE');
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, IsActive, IsDeleted, Ordinal, CreatedAt, CreatedByUserId)
            SELECT TOP ({Added}) @a, CONCAT(N'more', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), N'{"{"}"en":"x"{"}"}', 1, 0, 9, SYSUTCDATETIME(), 0
              FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueString, ValueNumeric)
            SELECT e.Id, f.Id, CASE f.Code WHEN N'Permit_Number' THEN e.Code END, CASE f.Code WHEN N'Volume' THEN 1 END
              FROM dic.RegistryEntry AS e JOIN cfg.RegistryFieldDef AS f ON f.RegistryDefId = e.RegistryDefId WHERE e.RegistryDefId = @a AND e.Code LIKE N'more%';
            """);

        var (many, laterPage) = await PriceAsync(7 + Added);

        var seen = $"view: {few} pages of 7 permits, {many} of {7 + Added}; preview of 5: {page} and {laterPage}";
        Assert.True(many - few <= Beside + (PerPermit * Added) && laterPage - page <= Beside + (PerPermit * Added), seen);

        async Task<(long View, long Preview)> PriceAsync(int permits)
        {
            await using var db = _sql.CreateContext();
            var revision = (await new ReportDatasetStore(db).GetPublishedAsync(id, default))!.RevisionId;
            var (view, rows) = await PagesOf.SmallestAsync(
                db, () => db.Database.SqlQueryRaw<int>("SELECT COUNT(Number) + COUNT(Volume) * 0 AS Value FROM rpt.ds_Price").SingleAsync());
            Assert.Equal(permits, rows);
            var (preview, first) = await PagesOf.SmallestAsync(
                db, () => new ReportDatasetViewGenerator(db).PreviewAsync(revision, null, projectId: 1, null, null, null, top: 5, default));
            Assert.Equal(5, first.Rows.Count);
            return (view, preview);
        }
    }

    private async Task<bool> SharedAsync()
    {
        await using var db = _sql.CreateContext();
        return (await new ReportDatasetViewGenerator(db).DescribeJoinAsync(ReportDatasetJoinKind.PermitHeader, HostileType, null, default)).NameShared;
    }

    [Fact]
    public async Task Registries_of_permit_types_are_found_by_code()
    {
        await using var db = _sql.CreateContext();

        var found = await new ReportDatasetStore(db).PermitTypeRegistriesAsync(["two", HostileType, "NOPE"], default);

        Assert.Equal(2, found.Count);
        Assert.NotEqual(found["TWO"], found[HostileType]);
        Assert.Equal(found["TWO"], Assert.Single(await new ReportDatasetStore(db).RegistryIdsAsync(["prm_two", "NOPE"], default)).Value);
        Assert.Empty(await new ReportDatasetStore(db).PermitTableRegistriesAsync(["TWO"], default));
    }

    [Fact]
    public async Task Months_bound_the_rows_of_a_template_and_leave_the_permits_beside_them()
    {
        await ExecuteAsync("""
            CREATE VIEW rpt.v_T_S_Fact AS
            SELECT v.p AS _ProjectId, CAST(N'P' AS nvarchar(64)) AS _ProjectCode, CAST(10 AS bigint) AS _DocumentId, CAST(N'D' AS nvarchar(200)) AS _DocumentKey,
                   v.pk AS _PeriodKey, CAST(2 AS tinyint) AS _Status, CAST(v.pk AS bigint) AS _RowId, CAST(N'r' AS nvarchar(100)) AS _RowKey, 1 AS _RowOrdinal,
                   CAST(N'1' AS nvarchar(20)) AS _TemplateVersion, CAST(0 AS smallint) AS _SheetCopyOrdinal, CAST(N's' AS nvarchar(4000)) AS _SheetDisplayName,
                   CAST(0 AS bit) AS _IsArchived, CAST(0 AS tinyint) AS _WorkflowMode, CAST(0 AS tinyint) AS _RecalculatedAfterSubmission,
                   CAST(v.name AS nvarchar(1000)) AS Name
              FROM (VALUES (1, 202512, N'before'), (1, 202602, N'inside'), (1, 202604, N'after'), (2, 202602, N'elsewhere')) AS v (p, pk, name);
            """);
        var permits = Source(Start(DatasetRowsAnswer.LeaveOut, DatasetRowsAnswer.LeaveOut, DatasetInForceDay.Date, new DateOnly(2026, 7, 1)));
        var joined = permits.Map.ToDictionary(m => m.Key, m => m.Value);
        joined["Number"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "same");
        var spec = Spec("Both", permits) with
        {
            Sources =
            [
                new DatasetSourceSpec(
                    "rows", "T", "S", "Fact", ReportDatasetSourceShape.Wide, null, null, null, null, null,
                    new Dictionary<string, DatasetMapSpec> { ["Code"] = new(ReportDatasetMapKind.Column, Column: "Name") }),
                permits with
                {
                    Map = joined,
                    Joins = [new DatasetJoinSpec("same", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: HostileType), [new("_EntryId", "_EntryId")])],
                },
            ],
        };
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(spec, Now, default))!.Value;
        var revision = (await store.GetDraftAsync(id, default))!.RevisionId;

        var preview = await new ReportDatasetViewGenerator(db).PreviewAsync(revision, null, projectId: 1, 202601, 202603, null, top: 100, default);

        var (code, number) = (preview.Columns.ToList().IndexOf("Code"), preview.Columns.ToList().IndexOf("Number"));
        Assert.Equal(
            ["current|No'current", "inside|", "openStart|No'openStart"],
            preview.Rows.Select(r => Line([r[code], r[number]])).Order(StringComparer.Ordinal));

        // The published view has no months to choose and every project: all rows of both, each with its own service columns.
        Assert.NotNull(await store.PublishDraftAsync(id, (await store.GetDraftAsync(id, default))!.RowVersion, 1, "test", Now, default));
        Assert.Equal("Created", (await GenerateAsync(id)).Action);
        Assert.Equal(
            ["after|202604|1|", "before|202512|1|", "current|||Active", "elsewhere|202602|2|", "inside|202602|1|", "openStart|||Active"],
            (await QueryAsync("SELECT Code, _PeriodKey, _ProjectId, _PermitStatus FROM rpt.ds_Both")).Select(Line).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A page of permits is a fixed one: the first by the id of the entry, which is the id of the row in the view too. Of a data set too wide to be sorted whole
    /// the page is chosen by its keys, and the permits, which had none, came all for one place in it.
    /// </summary>
    /// <param name="numbers">Columns of numbers; over 440 columns the rows are chosen by their keys.</param>
    /// <remarks>Mutation: <c>_RowId</c> of a permit empty again, or not in the order.</remarks>
    [Theory]
    [InlineData(0)]
    [InlineData(450)]
    public async Task A_page_has_the_rows_of_the_template_and_the_first_permits(int numbers)
    {
        // The entries come in the opposite order of their names, and the view gives them as the server likes.
        await ExecuteAsync("""
            CREATE VIEW rpt.v_T_S_Page AS
            SELECT 1 AS _ProjectId, CAST(N'P' AS nvarchar(64)) AS _ProjectCode, CAST(10 AS bigint) AS _DocumentId, CAST(N'D' AS nvarchar(200)) AS _DocumentKey,
                   202601 AS _PeriodKey, CAST(2 AS tinyint) AS _Status, CAST(100 - v.n AS bigint) AS _RowId, CAST(CONCAT(N'r', v.n) AS nvarchar(100)) AS _RowKey, v.n AS _RowOrdinal,
                   CAST(N'1' AS nvarchar(20)) AS _TemplateVersion, CAST(0 AS smallint) AS _SheetCopyOrdinal, CAST(N's' AS nvarchar(4000)) AS _SheetDisplayName,
                   CAST(0 AS bit) AS _IsArchived, CAST(0 AS tinyint) AS _WorkflowMode, CAST(0 AS tinyint) AS _RecalculatedAfterSubmission,
                   CAST(CONCAT(N'row', v.n) AS nvarchar(1000)) AS Name
              FROM (VALUES (3), (1), (2)) AS v (n);
            """);
        var permits = Source(Start(DatasetRowsAnswer.Show, DatasetRowsAnswer.Show));
        var spec = Spec("Page", permits);
        spec = spec with
        {
            Columns = [.. spec.Columns, .. Enumerable.Range(1, numbers).Select(n => new DatasetColumnSpec($"N{n:000}", ReportDatasetColumnKind.Number))],
            Sources =
            [
                new DatasetSourceSpec(
                    "rows", "T", "S", "Page", ReportDatasetSourceShape.Wide, null, null, null, null, null,
                    new Dictionary<string, DatasetMapSpec> { ["Code"] = new(ReportDatasetMapKind.Column, Column: "Name") }),
                permits,
            ],
        };
        var entries = (await QueryAsync(
            "SELECT e.Code, e.Id FROM dic.RegistryEntry AS e JOIN cfg.RegistryDef AS r ON r.Id = e.RegistryDefId WHERE r.Code = N'PRM_ONE' AND e.IsDeleted = 0 ORDER BY e.Id"))
            .Select(Line).ToList();
        Assert.Equal(7, entries.Count);
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(spec, Now, default))!.Value;
        var draft = (await store.GetDraftAsync(id, default))!;

        foreach (var top in new[] { 4, 6, 100 })
        {
            var page = await new ReportDatasetViewGenerator(db).PreviewAsync(draft.RevisionId, null, projectId: 1, null, null, null, top, default);
            var (code, row) = (page.Columns.ToList().IndexOf("Code"), page.Columns.ToList().IndexOf("_RowId"));
            Assert.Equal(
                ["row1|99", "row2|98", "row3|97", .. entries.Take(top - 3)],
                page.Rows.Select(r => Line([r[code], r[row]])));
        }

        Assert.NotNull(await store.PublishDraftAsync(id, draft.RowVersion, 1, "test", Now, default));
        Assert.Equal("Created", (await GenerateAsync(id)).Action);
        Assert.Equal(
            entries, (await QueryAsync("SELECT Code, _RowId FROM rpt.ds_Page WHERE _SourceOrdinal = 2 ORDER BY _RowId")).Select(Line));
    }

    private async Task RefusedAsync(string code, DatasetSourceSpec source, string said)
    {
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(Spec(code, source), Now, default))!.Value;
        var draft = (await store.GetDraftAsync(id, default))!;
        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => new ReportDatasetViewGenerator(db).PreviewAsync(draft.RevisionId, null, projectId: 1, null, null, null, top: 10, default));
        Assert.Contains(said, (string)refusal.Details!["reason"]!, StringComparison.Ordinal);
    }

    private static DatasetBaseSpec Start(
        DatasetRowsAnswer drafts, DatasetRowsAnswer notInForce, DatasetInForceDay? day = null, DateOnly? from = null, DateOnly? to = null)
        => new(PermitType: HostileType, Drafts: drafts, NotInForce: notInForce, InForce: day, InForceFrom: from, InForceTo: to);

    private static DatasetSourceSpec Source(DatasetBaseSpec start) => new(
        "permits", string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.Permit, null, null, null, null, null,
        new Dictionary<string, DatasetMapSpec>
        {
            ["Code"] = new(ReportDatasetMapKind.Column, Column: "_EntryCode"),
            ["Number"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number"),
            ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Volume"),
            ["Active"] = new(ReportDatasetMapKind.Column, Column: "_IsActive"),
            ["Since"] = new(ReportDatasetMapKind.Column, Column: "_ValidFrom"),
            ["Note"] = new(ReportDatasetMapKind.Constant, Value: HostileText),
        },
        Base: start);

    private static ReportDatasetSpec Spec(string code, DatasetSourceSpec source) => new(
        ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, "SSRS",
        [
            new("Code", ReportDatasetColumnKind.Text), new("Number", ReportDatasetColumnKind.Text), new("Volume", ReportDatasetColumnKind.Number),
            new("Active", ReportDatasetColumnKind.Bool), new("Since", ReportDatasetColumnKind.Date), new("Note", ReportDatasetColumnKind.Text),
        ],
        [source]);

    private async Task<int> PublishedAsync(string code, DatasetSourceSpec source)
    {
        await using var db = _sql.CreateContext();
        var store = new ReportDatasetStore(db);
        var id = (await store.CreateAsync(Spec(code, source), Now, default))!.Value;
        var draft = (await store.GetDraftAsync(id, default))!;
        Assert.NotNull(await store.PublishDraftAsync(id, draft.RowVersion, 1, "test", Now, default));
        return id;
    }

    private async Task<DatasetViewResult> GenerateAsync(int datasetId)
    {
        await using var db = _sql.CreateContext();
        return Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(datasetId, default));
    }

    private static string Line(object?[] row) => string.Join("|", row.Select(v => v switch
    {
        null => string.Empty,
        decimal d => (d / 1.0000000000000000000000000000m).ToString(System.Globalization.CultureInfo.InvariantCulture),
        DateTime t => t.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString(),
    }));

    private async Task ExecuteAsync(string script)
    {
        await using var connection = new SqlConnection(_sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = script;
        await command.ExecuteNonQueryAsync();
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
