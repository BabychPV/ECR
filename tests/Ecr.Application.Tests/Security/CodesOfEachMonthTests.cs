using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// A project stands on two versions of the template that have a sheet, a table and a column under the same codes. A question by the code about a month is
/// answered by the version of that month.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Requirement", "ФВ-6.6")]
public sealed class CodesOfEachMonthTests
{
    private const string Sheet = "SHEET";
    private const string Table = "T";
    private const string Column = "V";
    private const string OfNewerOnly = "N";
    private const string Former = "FORMER";
    private const string Renamed = "RENAMED";
    private static readonly PeriodKey Before = new(202604);
    private static readonly PeriodKey Own = new(202606);

    private readonly SheetDef _newer;
    private readonly SheetDef _older;
    private readonly TableDef _former;
    private readonly TableDef _renamed;
    private readonly TemplateVersionSnapshot _all;

    public CodesOfEachMonthTests()
    {
        var newer = new TemplateBuilder { TemplateVersionId = 2 };
        _newer = newer.Sheet(Sheet);
        var table = newer.Table(_newer, Table);
        newer.Column(table, Column);
        newer.Column(table, OfNewerOnly);
        newer.Column(newer.Table(_newer, OfNewerOnly), Column);
        newer.Table(newer.Sheet(OfNewerOnly), "X");
        _renamed = newer.Table(_newer, Renamed);
        newer.Column(_renamed, Column);
        var older = new TemplateBuilder { TemplateVersionId = 1, NextId = 100 };
        _older = older.Sheet(Sheet);
        older.Column(older.Table(_older, Table), Column);
        _former = older.Table(_older, Former);
        older.Column(_former, Column);
        int[] one = [_former.Id, _renamed.Id];
        var today = newer.Build();
        _all = today with
        {
            Sheets = [.. today.Sheets, .. older.Build().Sheets],
            VersionsByMonth = [new TimelineEntry(202601, 1), new TimelineEntry(Own.Value, 2)],
            RenamedTables = new Dictionary<int, IReadOnlyList<int>> { [_former.Id] = one, [_renamed.Id] = one },
        };
    }

    [Theory]
    [InlineData("none", true, true)]
    [InlineData("older", false, true)]
    [InlineData("newer", true, false)]
    public void A_code_is_that_of_the_version_of_the_month(string closed, bool before, bool own)
    {
        var scope = Scope(closed);

        Assert.Equal((before, own), Answers(m => scope.InPeriod(m).CanReadSheetCode(Sheet)));
        Assert.Equal((before, own), Answers(m => scope.InPeriod(m).CanReadTableCode(Table)));
        Assert.Equal((before, own), Answers(m => scope.InPeriod(m).CanReadTableCode(Table, Sheet)));
        Assert.Equal((before, own), Answers(m => scope.CanReadTableCodeIn(Table, m)));
        Assert.Equal((before, own), Answers(m => scope.CanReadTableCodeIn(Table, Sheet, m)));
        Assert.Equal((before, own), Answers(m => scope.CanReadColumnCodeIn(Table, Column, m)));

        // Without a month the version of the document answers, as before.
        Assert.Equal(own, scope.CanReadSheetCode(Sheet));
        Assert.Equal(own, scope.CanReadTableCode(Table));
        Assert.Equal(_newer.Id, scope.SheetDefIdOfTableCode(Table));
    }

    /// <summary>A table renamed by a move is one table under both codes: in each month it is that of the version of the month.</summary>
    [Theory]
    [InlineData(Former, "none", true, true)]
    [InlineData(Former, "older", false, true)]
    [InlineData(Former, "newer", true, false)]
    [InlineData(Renamed, "none", true, true)]
    [InlineData(Renamed, "older", false, true)]
    [InlineData(Renamed, "newer", true, false)]
    public void A_renamed_table_is_that_of_the_version_of_the_month(string code, string closed, bool before, bool own)
    {
        var scope = closed == "none" ? Scope("none") : Closing(ResourceKind.Table, closed == "older" ? _former.Id : _renamed.Id);

        Assert.Equal((before, own), Answers(m => scope.InPeriod(m).CanReadTableCode(code)));
        Assert.Equal((before, own), Answers(m => scope.CanReadTableCodeIn(code, m)));
        Assert.Equal((before, own), Answers(m => scope.CanReadTableCodeIn(code, Sheet, m)));
        Assert.Equal((before, own), Answers(m => scope.CanReadColumnCodeIn(code, Column, m)));
    }

    /// <summary>
    /// The version of the month has nothing under the code, and no rename leads there: the other version does not answer for it. Only who has nothing closed in
    /// the month is told yes.
    /// </summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("older", false)]
    public void A_code_that_the_version_of_the_month_does_not_have_is_not_answered_by_the_other_one(string closed, bool expected)
    {
        var scope = Scope(closed);

        Assert.Equal(expected, scope.InPeriod(Before).CanReadSheetCode(OfNewerOnly));
        Assert.Equal(expected, scope.CanReadTableCodeIn(OfNewerOnly, Before));
        Assert.Equal(expected, scope.CanReadColumnCodeIn(Table, OfNewerOnly, Before));
        Assert.False(scope.InPeriod(Before).CanReadSheetCode("GONE"));
        Assert.False(scope.CanReadTableCodeIn("GONE", Before));
        Assert.False(scope.CanReadColumnCodeIn(Table, "GONE", Before));
    }

    /// <summary>Months of different versions are not the same limits, although no role is limited to months.</summary>
    [Fact]
    public void The_limits_of_a_year_are_those_of_each_version()
    {
        Assert.Contains(Scope("older").LimitsOfYear(2026), m => !m.CanReadSheetCode(Sheet));
        Assert.All(Scope("none").LimitsOfYear(2026), m => Assert.True(m.CanReadSheetCode(Sheet)));
    }

    private static (bool Before, bool Own) Answers(Func<PeriodKey, bool> ask) => (ask(Before), ask(Own));

    private DocumentReadScope Scope(string closed)
        => closed == "none" ? Closing(ResourceKind.Sheet, 0) : Closing(ResourceKind.Sheet, closed == "older" ? _older.Id : _newer.Id);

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
