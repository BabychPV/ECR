// tests/Ecr.Infrastructure.Tests/Reporting/ReportViewYearComputedTests.LateColumn.cs
using System.Globalization;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Reporting;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// F60 (area-f-late-column): a column was added to the template after a month was approved. The page of that month leaves it empty
/// (<c>LateColumnRule</c>), so a report of approved numbers must not show a number nobody approved. The number is not lost: the first month of the
/// year whose approval does not leave it out has it, with the status of that month.
/// </summary>
public sealed partial class ReportViewYearComputedTests
{
    private const int Approved = (int)DocumentStatus.Approved;

    [Theory]
    [Trait("Requirement", "area-f-late-column")]
    [InlineData(DocumentStatus.Approved, WorkflowMode.SubmitApprove, "209901 ; 209902 100")]
    [InlineData(DocumentStatus.Submitted, WorkflowMode.SubmitApprove, "209901 100; 209902 100")] // no approval in force: the mark hides nothing
    [InlineData(DocumentStatus.Approved, WorkflowMode.None, "209901 100; 209902 100")]           // a version without approvals
    public async Task An_approved_month_of_a_monthly_sheet_has_no_number_of_a_column_added_later(DocumentStatus january, WorkflowMode workflow, string expected)
    {
        try
        {
            var world = await LateWorldAsync(0, TableLayoutKind.PerPeriodInstance, 2, workflow);
            await AddCellAsync(world.Doc, world.New.TableId, 209902, world.New.Cols["ADDED"], 100, calculated: false);
            await LateStatesAsync(world, (209901, (int)january));

            // Every month has a row of its own in the data set, as in the table views.
            AssertLate(expected, await TableViewsAsync(world, dataset: true), await LongViewsAsync(world, "209901, 209902"));
        }
        finally
        {
            await LateCleanupAsync();
        }
    }

    /// <summary>The value of the year is kept in January. January was approved without the column, February is open.</summary>
    [Fact]
    [Trait("Requirement", "area-f-late-column")]
    public async Task An_approved_January_of_a_year_sheet_leaves_the_number_to_the_first_open_month()
    {
        try
        {
            var world = await LateWorldAsync(1, TableLayoutKind.MonthsInColumns, 3);
            await LateStatesAsync(world, (209901, Approved), (209902, Approved));

            AssertLate("209901 ; 209902 ; 209903 100", await TableViewsAsync(world, dataset: false));
            AssertLate("209903 100 of 0", await LongRowsAsync(world));
            Assert.Equal("209901 7 100 of 0", await YearRowAsync(world));   // the row of the year is approved only when the month that shows the number is

            // The column that was there before the approval stays where it was.
            Assert.Equal("209901 7 of 2", Texts(await QueryAsync(
                $"SELECT PeriodKey, ValueNumeric, Status FROM rpt.v_DocumentCells WHERE DocumentId = {world.Doc} AND ColumnCode = N'SHARED'")));

            // March approved with the column: the number is approved there.
            await LateStatesAsync(world, [209901, 209902], (209901, Approved), (209902, Approved), (209903, Approved));
            AssertLate("209903 100 of 2", await LongRowsAsync(world));
            Assert.Equal("209901 7 100 of 2", await YearRowAsync(world));

            // January returned to work: the number is January's again.
            await LateStatesAsync(world, [], (209902, Approved));
            AssertLate("209901 100 of 0", await LongRowsAsync(world));
            AssertLate("209901 100; 209902 100; 209903 100", await TableViewsAsync(world, dataset: false));
            Assert.Equal("209901 7 100 of 0", await YearRowAsync(world));
        }
        finally
        {
            await LateCleanupAsync();
        }
    }

    /// <summary>
    /// The number is shown under the first month that has it, so the row of the year has the status of THAT month: what happens to the months after it
    /// says nothing about the number. A report that asks for approved rows must not lose the year because April is still open.
    /// </summary>
    [Theory]
    [Trait("Requirement", "area-f-late-column")]
    [InlineData(Approved, 0, 2)]
    [InlineData(0, Approved, 0)]
    public async Task The_row_of_the_year_has_the_status_of_the_first_month_that_shows_the_number(int march, int april, int expected)
    {
        try
        {
            var world = await LateWorldAsync(1, TableLayoutKind.MonthsInColumns, 4);
            await LateStatesAsync(world, [209901, 209902], (209901, Approved), (209902, Approved), (209903, march), (209904, april));

            AssertLate($"209903 100 of {expected}", await LongRowsAsync(world));
            Assert.Equal($"209901 7 100 of {expected}", await YearRowAsync(world));
        }
        finally
        {
            await LateCleanupAsync();
        }
    }

    /// <summary>A year table with one row a year has no row of an open month: its table view is empty until January is returned.</summary>
    [Fact]
    [Trait("Requirement", "area-f-late-column")]
    public async Task A_table_with_one_row_a_year_gives_the_number_in_the_long_view_and_the_data_set()
    {
        try
        {
            var world = await LateWorldAsync(1, TableLayoutKind.PerPeriodInstance, 1);
            await LateStatesAsync(world, (209901, Approved));

            AssertLate("209901 ", await TableViewsAsync(world, dataset: false));
            AssertLate("209902 100 of 0", await LongRowsAsync(world));
            Assert.Equal("209901 7 100 of 0", await YearRowAsync(world));
        }
        finally
        {
            await LateCleanupAsync();
        }
    }

    /// <summary>Two joined tables, the second one with one row a year and a late column: the data set shows the number of the open month.</summary>
    [Fact]
    [Trait("Requirement", "area-f-late-column")]
    public async Task The_second_of_two_joined_tables_gives_the_number_of_a_column_added_later()
    {
        try
        {
            var world = await LateWorldAsync(1, TableLayoutKind.PerPeriodInstance, 1, withOther: true);
            await LateStatesAsync(world, (209901, Approved));

            var view = await PublishDatasetAsync(
                world.Template, ReportDatasetSourceShape.Wide, "ADDED", "OTHER", join: JoinedTable("late", "S", "T"), sharedFrom: JoinedTable("other", "S", "O"));

            Assert.Equal("209901 8 100", Texts(await QueryAsync(
                $"SELECT _PeriodKey, [Shared], [September] FROM rpt.[{view}] WHERE _DocumentId = {world.Doc} AND _RowKey = N'R1'")));
        }
        finally
        {
            await LateCleanupAsync();
        }
    }

    /// <summary>Every month of the year was approved without the column: no month shows it.</summary>
    [Fact]
    [Trait("Requirement", "area-f-late-column")]
    public async Task A_year_approved_without_the_column_has_no_number_of_it()
    {
        try
        {
            var world = await LateWorldAsync(1, TableLayoutKind.MonthsInColumns, 2);
            await LateStatesAsync(world, [.. Enumerable.Range(209901, 12).Select(p => (p, Approved))]);

            AssertLate("209901 ; 209902 ", await TableViewsAsync(world, dataset: false));
            AssertLate(string.Empty, await LongRowsAsync(world));
            Assert.Equal("209901 7  of 2", await YearRowAsync(world));
        }
        finally
        {
            await LateCleanupAsync();
        }
    }

    /// <summary>
    /// The list of archived months is made anew for every part of a view that asks for it, and most of the price of a report of one document is that. The
    /// parts of late columns ask for their own months only: the views make the list twice, for the hot and the archive part, as before.
    /// </summary>
    [Theory]
    [Trait("Requirement", "area-f-late-column")]
    [InlineData("rpt.v_DocumentCells", 2)]
    [InlineData("rpt.v_DocumentNumbersByPermit", 2)]
    [InlineData("rpt.fn_LateYearCells", 0)]
    [InlineData("rpt.fn_LateYearValues", 0)]
    public async Task The_parts_of_late_columns_do_not_make_the_list_of_archived_months_again(string name, int expected)
    {
        var text = (string)(await QueryAsync($"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{name}'))")).Single()[0]!;
        Assert.Equal(expected, text.Split("JOIN rpt.fn_ArchivedMonths()").Length - 1);
    }

    /// <summary>
    /// The column is in version 1 and not in version 2; the document was approved on 2 and moved back to 1. The order of the versions says nothing about
    /// the way a document went, so the views of version 1 ask too, as soon as version 2 is published.
    /// </summary>
    [Fact]
    [Trait("Requirement", "area-f-late-column")]
    public async Task A_document_moved_back_to_a_version_with_the_column_hides_it_in_the_approved_month()
    {
        try
        {
            var world = await LateWorldAsync(0, TableLayoutKind.PerPeriodInstance, 2, dropped: true);
            await AddCellAsync(world.Doc, world.New.TableId, 209902, world.New.Cols["ADDED"], 100, calculated: false);
            await LateStatesAsync(world, (209901, Approved));

            AssertLate("209901 ; 209902 100", await TableViewsAsync(world, dataset: true), await LongViewsAsync(world, "209901, 209902"));
        }
        finally
        {
            await LateCleanupAsync();
        }
    }

    /// <summary>The document, its version (New) and the number of that version.</summary>
    private sealed record LateWorld(string Template, Version New, long Doc, string Number);

    /// <summary>
    /// Two versions of a table, one with ADDED - the second, or the first when a later version <paramref name="dropped"/> it; a document on that one, 7 in
    /// SHARED and 100 in ADDED of January, a permit in its header. The views are made as after a publication: for the version published last.
    /// </summary>
    private async Task<LateWorld> LateWorldAsync(
        byte layout, TableLayoutKind kind, int months, WorkflowMode workflow = WorkflowMode.SubmitApprove, bool dropped = false,
        bool withOther = false)
    {
        var (templateId, tpl) = await NewTemplateAsync();
        var first = await PublishedAsync("1", dropped);
        var second = await PublishedAsync("2", !dropped);
        var v = dropped ? first : second;
        var doc = await NewDocumentAsync(v.VersionId, PeriodKind.Monthly);
        for (var month = 1; month <= months; month++)
        {
            await InstanceAsync(doc, 209900 + month, v.TableId);
        }

        await AddHeaderPermitAsync(v.VersionId, doc);
        await AddCellAsync(doc, v.TableId, 209901, v.Cols["SHARED"], 7, calculated: false);
        await AddCellAsync(doc, v.TableId, 209901, v.Cols["ADDED"], 100, calculated: false);
        if (withOther)
        {
            await InstanceAsync(doc, 209901, v.OtherTableId);
            await AddCellAsync(doc, v.OtherTableId, 209901, v.Cols["OTHER"], 8, calculated: false);
        }

        return new LateWorld(tpl, v, doc, dropped ? "1" : "2");

        async Task<Version> PublishedAsync(string number, bool withAdded)
        {
            var version = await AddLateVersionAsync(templateId, number, kind, withAdded, withOther);
            await SetLayoutAsync(version.VersionId, layout);
            await ExecuteAsync($"UPDATE cfg.TemplateVersion SET WorkflowMode = {(byte)workflow} WHERE Id = {version.VersionId}");
            await using var db = _sql.CreateContext();
            var generator = new ReportViewGenerator(db);
            await generator.GenerateVersionViewsAsync(version.VersionId, default);
            await generator.GenerateStableViewsAsync(templateId, version.VersionId, default);
            // As the job does: the older versions whose views change with this one come last.
            foreach (var other in await generator.OtherVersionsAsync([version.VersionId], default))
            {
                await generator.GenerateVersionViewsAsync(other, default);
            }

            return version;
        }
    }

    private async Task<Version> AddLateVersionAsync(int templateId, string number, TableLayoutKind kind, bool withAdded, bool withOther = false)
    {
        await using var db = _sql.CreateContext();
        var version = new TemplateVersion(templateId, number, 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        _versions.Add(version.Id);
        var sheet = new SheetDef(version.Id, EcrCode.Create("S"), Name("S"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("T"), Name("T"), 1, kind, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        List<ColumnDef> columns = [new(table.Id, EcrCode.Create("SHARED"), Name("SHARED"), 1, CellDataType.Decimal)];
        if (kind == TableLayoutKind.MonthsInColumns)
        {
            var september = new ColumnDef(table.Id, EcrCode.Create("N_M09"), Name("N_M09"), 2, CellDataType.Decimal);
            september.SetMonth(true, 9);
            columns.Add(september);
        }

        if (withAdded)
        {
            columns.Add(new ColumnDef(table.Id, EcrCode.Create("ADDED"), Name("ADDED"), 3, CellDataType.Decimal));
        }

        var other = new TableDef(sheet.Id, EcrCode.Create("O"), Name("O"), 2, kind, TableRowMode.Fixed);
        if (withOther)
        {
            db.TableDefs.Add(other);
            await db.SaveChangesAsync();
            columns.Add(new ColumnDef(other.Id, EcrCode.Create("OTHER"), Name("OTHER"), 1, CellDataType.Decimal));
        }

        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        version.Publish(1, Now);
        await db.SaveChangesAsync();
        return new Version(version.Id, table.Id, columns.ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal)) { OtherTableId = other.Id };
    }

    private Task LateStatesAsync(LateWorld world, params (int Period, int Status)[] states)
        => LateStatesAsync(world, [.. states.Select(s => s.Period)], states);

    /// <summary>The states of the sheet; the approvals of <paramref name="late"/> are older than the column.</summary>
    private async Task LateStatesAsync(LateWorld world, int[] late, params (int Period, int Status)[] states)
    {
        await ExecuteAsync($"DELETE m FROM wf.ApprovedLateColumn AS m JOIN wf.ApprovalState AS a ON a.Id = m.ApprovalStateId WHERE a.DocumentId = {world.Doc}");
        await StatesAsync(world.Doc, world.New.TableId, states);
        if (late.Length > 0)
        {
            await ExecuteAsync($"""
                INSERT INTO wf.ApprovedLateColumn (ApprovalStateId, ColumnDefId)
                SELECT Id, {world.New.Cols["ADDED"]} FROM wf.ApprovalState WHERE DocumentId = {world.Doc} AND PeriodKey IN ({string.Join(", ", late)});
                """);
        }
    }

    private async Task LateCleanupAsync()
    {
        foreach (var document in _documents.ToList())
        {
            await ExecuteAsync($"DELETE m FROM wf.ApprovedLateColumn AS m JOIN wf.ApprovalState AS a ON a.Id = m.ApprovalStateId WHERE a.DocumentId = {document}");
            await StatesAsync(document, 0);
        }

        await CleanupAsync();
    }

    /// <summary>ADDED of the row R1 in every month: the view of the version, the stable view and, if asked, a data set over it.</summary>
    private async Task<List<(string Name, string Shown)>> TableViewsAsync(LateWorld world, bool dataset)
    {
        var stable = Sanitize($"v_{world.Template}_S_T");
        var views = new List<(string Name, string View, string Column)> { ("view of the version", $"{stable}_v{world.Number}", "ADDED"), ("stable view", stable, "ADDED") };
        if (dataset)
        {
            views.Add(("data set", await PublishDatasetAsync(world.Template, ReportDatasetSourceShape.Wide, "ADDED"), "September"));
        }

        var shown = new List<(string, string)>();
        foreach (var (name, view, column) in views)
        {
            shown.Add((name, Texts(await QueryAsync($"SELECT _PeriodKey, [{column}] FROM rpt.[{view}] WHERE _DocumentId = {world.Doc} AND _RowKey = N'R1' ORDER BY 1"))));
        }

        return shown;
    }

    /// <summary>ADDED in the long views for the given months; a month without it is empty.</summary>
    private async Task<List<(string Name, string Shown)>> LongViewsAsync(LateWorld world, string months)
    {
        var shown = new List<(string, string)>();
        foreach (var view in new[] { "v_DocumentCells", "v_DocumentCellsByPermit" })
        {
            shown.Add((view, Texts(await QueryAsync($"""
                SELECT p.PeriodKey, SUM(c.ValueNumeric)
                  FROM (SELECT DISTINCT PeriodKey FROM doc.Period WHERE PeriodKey IN ({months})) AS p
                  LEFT JOIN rpt.{view} AS c ON c.DocumentId = {world.Doc} AND c.PeriodKey = p.PeriodKey AND c.RowKey = N'R1' AND c.ColumnCode = N'ADDED'
                 GROUP BY p.PeriodKey ORDER BY 1
                """))));
        }

        return shown;
    }

    /// <summary>Every row of ADDED in the long views with the status it stands under.</summary>
    private async Task<List<(string Name, string Shown)>> LongRowsAsync(LateWorld world)
    {
        var shown = new List<(string, string)>();
        foreach (var view in new[] { "v_DocumentCells", "v_DocumentCellsByPermit" })
        {
            shown.Add((view, Texts(await QueryAsync(
                $"SELECT PeriodKey, ValueNumeric, Status FROM rpt.{view} WHERE DocumentId = {world.Doc} AND ColumnCode = N'ADDED' ORDER BY 1"))));
        }

        return shown;
    }

    /// <summary>The one row of the year in a new data set: SHARED, ADDED and the status.</summary>
    private async Task<string> YearRowAsync(LateWorld world)
    {
        var dataset = await PublishDatasetAsync(world.Template, ReportDatasetSourceShape.Wide, "ADDED");
        return Texts(await QueryAsync($"SELECT _PeriodKey, [Shared], [September], _Status FROM rpt.[{dataset}] WHERE _DocumentId = {world.Doc} AND _RowKey = N'R1'"));
    }

    private static string Texts(List<object?[]> rows)
        => string.Join("; ", rows.Select(r => string.Concat(r.Select((value, i) =>
            (i == 0 ? string.Empty : value is byte ? " of " : " ")
            + (value is decimal number ? number.ToString("0.##", CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture))))));

    private static void AssertLate(string expected, params List<(string Name, string Shown)>[] answers)
    {
        var wrong = answers.SelectMany(a => a).Where(a => a.Shown != expected).Select(a => $"{a.Name}: {a.Shown}").ToList();
        Assert.True(wrong.Count == 0, $"expected {expected}, but {string.Join(" | ", wrong)}");
    }
}
