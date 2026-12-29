using Ecr.Application.Security;
using Ecr.Application.Tests.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// A project stands on two versions of the template. A question by id about a month: the part itself has to be readable, and so has what it is in the version of
/// that month. A part that the version of the month does not have is read only by who has nothing closed there.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "ФВ-6.6")]
public sealed class PartsOfEachMonthTests
{
    private static readonly PeriodKey Before = new(202604);
    private static readonly PeriodKey Own = new(202606);

    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _newer;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _older;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _renamed;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _former;
    private readonly (SheetDef Sheet, TableDef Table, ColumnDef Column) _added;
    private readonly ColumnDef _addedColumn;
    private readonly SheetDef _empty;
    private readonly TemplateVersionSnapshot _all;

    public PartsOfEachMonthTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _newer = Parts(newer, "SHEET", "T", "V");
        _addedColumn = newer.Column(_newer.Table, "X");
        _renamed = Parts(newer, "RENAMED", "R", "RV");
        _added = Parts(newer, "ADDED", "A", "AV");
        _empty = newer.Sheet("EMPTY");
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        _older = Parts(older, "SHEET", "T", "V");
        _former = Parts(older, "FORMER", "F", "FV");
        older.Sheet("EMPTY");
        var today = newer.Build();
        _all = today with
        {
            Sheets = [.. today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Own.Value, 2)],
            RenamedTables = Pair(_renamed.Table.Id, _former.Table.Id),
            RenamedColumns = Pair(_renamed.Column.Id, _former.Column.Id),
        };
    }

    /// <summary>The parts of a sheet known by the same codes, and those of one that a move renamed as a whole.</summary>
    [Theory]
    [InlineData(false, ResourceKind.Sheet)]
    [InlineData(false, ResourceKind.Table)]
    [InlineData(false, ResourceKind.Column)]
    [InlineData(true, ResourceKind.Sheet)]
    [InlineData(true, ResourceKind.Table)]
    [InlineData(true, ResourceKind.Column)]
    public void A_part_is_readable_when_it_is_so_on_the_version_of_the_month_too(bool renamed, ResourceKind kind)
    {
        var (newer, older) = renamed ? (_renamed, _former) : (_newer, _older);

        // The one is closed on the former version: its own month is closed, for both ids, and the newer month is open for the newer id only.
        var former = Closing(kind, IdOf(older, kind));
        Assert.Equal((false, true), Answers(former, kind, IdOf(newer, kind)));
        Assert.Equal((false, false), Answers(former, kind, IdOf(older, kind)));

        // Closed on the newer version: the newer month is closed for both ids.
        var current = Closing(kind, IdOf(newer, kind));
        Assert.Equal((false, false), Answers(current, kind, IdOf(newer, kind)));
        Assert.Equal((true, false), Answers(current, kind, IdOf(older, kind)));

        var open = Closing(kind, id: 0);
        Assert.Equal((true, true), Answers(open, kind, IdOf(newer, kind)));
        Assert.Equal((true, true), Answers(open, kind, IdOf(older, kind)));
    }

    /// <summary>A part that is new in the later version is nothing known in the months of the former one.</summary>
    [Theory]
    [InlineData(ResourceKind.Sheet)]
    [InlineData(ResourceKind.Table)]
    [InlineData(ResourceKind.Column)]
    public void A_part_that_the_version_of_the_month_does_not_have_is_for_who_has_nothing_closed(ResourceKind kind)
    {
        Assert.Equal((true, true), Answers(Closing(kind, id: 0), kind, IdOf(_added, kind)));
        Assert.Equal((false, true), Answers(Closing(ResourceKind.Column, _older.Column.Id), kind, IdOf(_added, kind)));
    }

    /// <summary>A sheet without tables is known by its code; nobody loses a month because of it.</summary>
    [Fact]
    public void A_sheet_without_tables_is_known_by_its_code()
        => Assert.Equal((true, true), Answers(Closing(ResourceKind.Column, _older.Column.Id), ResourceKind.Sheet, _empty.Id));

    /// <summary>Renamed columns are asked by either code.</summary>
    [Theory]
    [InlineData("none", true, true)]
    [InlineData("former", false, true)]
    [InlineData("renamed", true, false)]
    public void A_renamed_column_is_that_of_the_version_of_the_month(string closed, bool before, bool own)
    {
        var scope = Closing(ResourceKind.Column, closed switch { "former" => _former.Column.Id, "renamed" => _renamed.Column.Id, _ => 0 });

        foreach (var (table, column) in new[] { ("R", "RV"), ("F", "FV") })
        {
            Assert.Equal((before, own), (scope.CanReadColumnCodeIn(table, column, Before), scope.CanReadColumnCodeIn(table, column, Own)));
        }
    }

    /// <summary>A sheet that a move renamed with its tables is one sheet under both codes.</summary>
    [Theory]
    [InlineData("none", true, true)]
    [InlineData("former", false, true)]
    [InlineData("renamed", true, false)]
    public void A_renamed_sheet_is_that_of_the_version_of_the_month(string closed, bool before, bool own)
    {
        var scope = Closing(ResourceKind.Sheet, closed switch { "former" => _former.Sheet.Id, "renamed" => _renamed.Sheet.Id, _ => 0 });

        foreach (var code in new[] { "RENAMED", "FORMER" })
        {
            Assert.Equal((before, own), (scope.InPeriod(Before).CanReadSheetCode(code), scope.InPeriod(Own).CanReadSheetCode(code)));
        }
    }

    /// <summary>
    /// The spans of months change where the version does. Who has nothing closed has one span as before, and his months have the same limits.
    /// </summary>
    [Fact]
    public void The_limits_change_with_the_version_only_for_who_has_something_closed()
    {
        var open = Closing(ResourceKind.Sheet, id: 0);
        Assert.Single(open.MonthSpans());
        Assert.False(open.DependsOnPeriod);

        var closed = Closing(ResourceKind.Sheet, _newer.Sheet.Id);
        Assert.True(closed.DependsOnPeriod);
        bool Sees(int month) => closed.MonthSpans().Single(s => month >= s.From && month <= s.To).Scope.CanReadColumn(_older.Column.Id);
        Assert.Equal([true, true, false, false], new List<int> { 202512, 202605, 202606, 202701 }.Select(Sees));
    }

    /// <summary>A role over months of both versions closes a column of the later one: the former months keep it, the later ones do not have it by either id.</summary>
    [Fact]
    public void A_role_over_months_of_both_versions_is_asked_version_by_version()
    {
        var basis = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build();
        var scope = DocumentReadScope.For(
            NarrowedReader.ClosedIn(basis, 202603, $"{ResourceKind.Column}:{_newer.Column.Id}", to: 202608), AccessBuilder.ProjectId, _all);

        bool Sees(int month) => scope.MonthSpans().Single(s => month >= s.From && month <= s.To).Scope.CanReadColumn(_older.Column.Id);
        Assert.Equal([true, true, false, false, true], new List<int> { 202602, 202604, 202606, 202608, 202609 }.Select(Sees));
    }

    /// <summary>A sheet is seen as a whole when nothing is closed in what it is in the version of the month: a column that is new there counts.</summary>
    [Fact]
    public void A_sheet_is_whole_when_that_of_the_version_of_the_month_is()
    {
        var scope = Closing(ResourceKind.Column, _addedColumn.Id);

        Assert.Equal((true, false), (scope.InPeriod(Before).SeesWholeSheet(_older.Sheet.Id), scope.InPeriod(Own).SeesWholeSheet(_older.Sheet.Id)));
        Assert.False(scope.InPeriod(Own).SeesWholeSheet(_newer.Sheet.Id));
        Assert.True(Closing(ResourceKind.Sheet, id: 0).InPeriod(Own).SeesWholeSheet(_older.Sheet.Id));
    }

    private static (SheetDef Sheet, TableDef Table, ColumnDef Column) Parts(TemplateBuilder builder, string sheetCode, string tableCode, string columnCode)
    {
        var sheet = builder.Sheet(sheetCode);
        var table = builder.Table(sheet, tableCode);
        return (sheet, table, builder.Column(table, columnCode));
    }

    private static Dictionary<int, IReadOnlyList<int>> Pair(int newer, int older) => new() { [newer] = [newer, older], [older] = [newer, older] };

    private static int IdOf((SheetDef Sheet, TableDef Table, ColumnDef Column) parts, ResourceKind kind)
        => kind switch { ResourceKind.Sheet => parts.Sheet.Id, ResourceKind.Table => parts.Table.Id, _ => parts.Column.Id };

    private static (bool Before, bool Own) Answers(DocumentReadScope scope, ResourceKind kind, int id)
    {
        bool In(PeriodKey month) => kind switch
        {
            ResourceKind.Sheet => scope.InPeriod(month).CanReadSheet(id),
            ResourceKind.Table => scope.InPeriod(month).CanReadTable(id),
            _ => scope.InPeriod(month).CanReadColumn(id),
        };
        return (In(Before), In(Own));
    }

    /// <param name="kind">What is closed.</param>
    /// <param name="id">Its id; <c>0</c> - nothing.</param>
    private DocumentReadScope Closing(ResourceKind kind, int id)
    {
        var reader = new AccessBuilder().Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (id != 0)
        {
            reader.Deny(kind, id);
        }

        return DocumentReadScope.For(reader.Build(), AccessBuilder.ProjectId, _all);
    }
}
