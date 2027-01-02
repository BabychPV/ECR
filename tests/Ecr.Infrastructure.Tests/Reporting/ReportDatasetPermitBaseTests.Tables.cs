// tests/Ecr.Infrastructure.Tests/Reporting/ReportDatasetPermitBaseTests.Tables.cs
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>F448: a dataset that starts from a table of a permit, or from a registry.</summary>
public sealed partial class ReportDatasetPermitBaseTests
{
    private const DatasetRowsAnswer Out = DatasetRowsAnswer.LeaveOut, Show = DatasetRowsAnswer.Show;

    /// <summary>A row of a table goes with its permit: a draft, an end or a deletion of the permit is that of its rows, whatever they say themselves.</summary>
    [Fact]
    public async Task Rows_of_a_table_follow_their_permit_and_their_own_days()
    {
        await TablesAsync();
        var day = new DateOnly(2026, 6, 30);
        (string Code, DatasetBaseSpec Base, string Rows)[] cases =
        [
            ("TabDay", Start(Out, Out, DatasetInForceDay.Date, day), "L_current=Active L_ended=Active L_openStart=Active"),
            ("TabDayDrafts", Start(Show, Out, DatasetInForceDay.Date, day), "L_current=Active L_current_draft=Active L_draft=Draft L_ended=Active L_openStart=Active"),
            ("TabNoDrafts", Start(Out, Show, DatasetInForceDay.Date, day),
                "L_current=Active L_current_old=Active L_ended=Active L_firstDay=NotStarted L_future=NotStarted L_lastDay=NotStarted L_openStart=Active"),
        ];
        foreach (var (code, start, expected) in cases)
        {
            var id = await PublishedAsync(code, Of(ReportDatasetSourceShape.PermitTable, start with { Table = "LIM_A" }));
            await using var db = _sql.CreateContext();
            var revision = (await new ReportDatasetStore(db).GetPublishedAsync(id, default))!.RevisionId;
            var look = await new ReportDatasetViewGenerator(db).PreviewAsync(revision, null, projectId: 1, null, null, null, top: 100, default);

            var made = await GenerateAsync(id);
            Assert.True(made.Action == "Created", $"{made.Action}: {made.Warning}");
            var rows = await QueryAsync($"SELECT Code, _PermitStatus, _SourceTable FROM rpt.ds_{code} ORDER BY _RowId");
            Assert.Equal(expected, string.Join(' ', rows.Select(r => $"{r[0]}={r[1]}").Order(StringComparer.Ordinal)));
            Assert.All(rows, r => Assert.Equal(HostileType + "/LIM_A", r[2]));
            var at = look.Columns.ToList().IndexOf("Code");
            Assert.Equal(rows.Select(r => r[0]), look.Rows.Select(r => r[at])); // what was looked at is what is published
        }
    }

    /// <summary>A registry gives its entries; its view is made by the publication, not by a look.</summary>
    [Fact]
    public async Task Entries_of_a_registry_are_rows_and_a_look_leaves_no_view()
    {
        await ExecuteAsync("""
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'PLACES_BASE', N'{"en":"P"}');
            DECLARE @r int = SCOPE_IDENTITY();
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, IsActive, IsDeleted, Ordinal, CreatedAt, CreatedByUserId, ValidTo) VALUES
                (@r, N'here', N'{"en":"x"}', 1, 0, 1, SYSUTCDATETIME(), 0, NULL), (@r, N'draft', N'{"en":"x"}', 0, 0, 2, SYSUTCDATETIME(), 0, NULL),
                (@r, N'over', N'{"en":"x"}', 1, 0, 3, SYSUTCDATETIME(), 0, '20250101'), (@r, N'deleted', N'{"en":"x"}', 1, 1, 4, SYSUTCDATETIME(), 0, NULL);
            """);
        const string Views = "SELECT COUNT(*) FROM sys.views WHERE name = N'reg_PLACES_BASE'";
        var start = new DatasetBaseSpec(Registry: "PLACES_BASE", Drafts: Out, NotInForce: Out, InForce: DatasetInForceDay.Today);
        var id = await PublishedAsync("Places", Of(ReportDatasetSourceShape.Registry, start));
        await using var db = _sql.CreateContext();
        var revision = (await new ReportDatasetStore(db).GetPublishedAsync(id, default))!.RevisionId;
        var look = await new ReportDatasetViewGenerator(db).PreviewAsync(revision, null, projectId: 1, null, null, null, top: 100, default);
        Assert.Equal("here", Assert.Single(look.Rows)[look.Columns.ToList().IndexOf("Code")]);
        Assert.Equal(0, (await QueryAsync(Views))[0][0]);

        var made = await GenerateAsync(id);

        Assert.True(made.Action == "Created", $"{made.Action}: {made.Warning}");
        Assert.Equal(1, (await QueryAsync(Views))[0][0]);
        Assert.Equal(["here|PLACES_BASE"], (await QueryAsync("SELECT Code, _SourceTable FROM rpt.ds_Places")).Select(Line));

        var all = await PublishedAsync("PlacesAll", Of(ReportDatasetSourceShape.Registry, start with { Drafts = Show, NotInForce = Show, InForce = null }));
        Assert.Equal("Created", (await GenerateAsync(all)).Action);
        Assert.Equal(["draft", "here", "over"], (await QueryAsync("SELECT Code FROM rpt.ds_PlacesAll ORDER BY Code")).Select(Line));
    }

    private static DatasetSourceSpec Of(ReportDatasetSourceShape shape, DatasetBaseSpec start) => Source(start) with
    {
        Shape = shape,
        Map = new Dictionary<string, DatasetMapSpec> { ["Code"] = new(ReportDatasetMapKind.Column, Column: "_EntryCode") },
    };

    /// <summary>Two tables of the type: a row for every permit, an old and a draft row of "current", and a row of the other table.</summary>
    private async Task TablesAsync()
    {
        await ExecuteAsync("""
            DECLARE @h int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'PRM_ONE');
            INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'LIM_A_ROWS', N'{"en":"x"}'), (N'LIM_B_ROWS', N'{"en":"x"}');
            DECLARE @a int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'LIM_A_ROWS'), @b int = (SELECT Id FROM cfg.RegistryDef WHERE Code = N'LIM_B_ROWS');
            INSERT INTO cfg.RegistryFieldDef (RegistryDefId, Code, NameL10n, DataType, Ordinal, RelationKind, RefRegistryDefId)
            VALUES (@a, N'PERMIT', N'{"en":"x"}', 5, 1, 1, @h), (@b, N'PERMIT', N'{"en":"x"}', 5, 1, 1, @h);
            INSERT INTO cfg.PermitTypeTable (PermitTypeDefId, Code, NameL10n, Ordinal, RegistryDefId)
            SELECT t.Id, v.Code, N'{"en":"x"}', v.N, v.R FROM cfg.PermitTypeDef AS t CROSS JOIN (VALUES (N'LIM_A', 1, @a), (N'LIM_B', 2, @b)) AS v (Code, N, R)
             WHERE t.HeaderRegistryDefId = @h;
            INSERT INTO dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, IsActive, IsDeleted, Ordinal, CreatedAt, CreatedByUserId, ValidTo)
            SELECT v.reg, CONCAT(N'L_', p.Code, v.suffix), N'{"en":"x"}', v.active, 0, 1, SYSUTCDATETIME(), 0, v.ends
              FROM dic.RegistryEntry AS p
              JOIN (VALUES (@a, N'', 1, CAST(NULL AS date), N''), (@a, N'_old', 1, '20260301', N'current'), (@a, N'_draft', 0, NULL, N'current'),
                           (@b, N'_other', 1, NULL, N'current')) AS v (reg, suffix, active, ends, permit) ON v.permit IN (N'', p.Code)
             WHERE p.RegistryDefId = @h;
            INSERT INTO dic.RegistryValue (RegistryEntryId, RegistryFieldDefId, ValueRefEntryId)
            SELECT e.Id, f.Id, p.Id
              FROM dic.RegistryEntry AS e
              JOIN cfg.RegistryFieldDef AS f ON f.RegistryDefId = e.RegistryDefId
              JOIN dic.RegistryEntry AS p ON p.RegistryDefId = @h AND e.Code IN (CONCAT(N'L_', p.Code), CONCAT(N'L_', p.Code, N'_old'), CONCAT(N'L_', p.Code, N'_draft'), CONCAT(N'L_', p.Code, N'_other'))
             WHERE e.RegistryDefId IN (@a, @b);
            """);
        await using var db = _sql.CreateContext();
        await new ReportDatasetViewGenerator(db).GenerateRegistryViewsAsync(null, default);
    }
}
