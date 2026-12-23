// tests/Ecr.Application.Tests/Documents/ShownTableBindingsTests.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// R4: the header of a table names the methodologies of the month a column belongs to: the bindings of the approval where the
/// month is approved, the present ones elsewhere.
/// </summary>
/// <remarks>
/// Mutations: <c>read.Of(instance.PeriodKey, ...)</c> for every column - the year table is red; always <c>Columns: null</c> - the
/// year table is red; leave out <c>known.Columns.UnionWith</c> - the third column has no group.
/// </remarks>
public sealed class ShownTableBindingsTests
{
    private const long Document = 700;
    private const int Table = 3;
    private const int January = 202601;
    private const int February = 202602;
    private const int March = 202603;
    private const int Old = 100;
    private const int New = 200;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Each_month_column_of_a_year_table_goes_by_its_own_month()
    {
        var table = YearTable();
        var store = Store([Binding(11, New), Binding(12, New), Binding(13, New)], [new ApprovedTableBindings(February, null, Table, [Binding(12, Old)])]);

        // Opened in January; the columns of February and March belong to other months.
        var shown = await ShownTableBindings.ReadAsync(store, Router(table), Document, Instance(), table, CancellationToken.None);

        Assert.Equal(2, shown.Groups.Count);
        var present = Assert.Single(shown.Groups, g => g.MethodologyIds.SequenceEqual([New]));
        Assert.Equal([11, 13], present.Columns!.Order());
        var approved = Assert.Single(shown.Groups, g => g.MethodologyIds.SequenceEqual([Old]));
        Assert.Equal([12], approved.Columns!);
        Assert.Equal("11=200.OUT;12=100.OUT;13=200.OUT", shown.Key);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task A_month_approved_without_bindings_takes_none_from_the_others()
    {
        var table = YearTable();
        var store = Store([Binding(11, New), Binding(12, New), Binding(13, New)], [new ApprovedTableBindings(February, null, Table, [])]);

        var shown = await ShownTableBindings.ReadAsync(store, Router(table), Document, Instance(), table, CancellationToken.None);

        Assert.Equal([11, 13], Assert.Single(shown.Groups).Columns!.Order());
        Assert.Equal("11=200.OUT;13=200.OUT", shown.Key);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    public async Task Without_a_difference_there_is_one_group_for_the_whole_table()
    {
        var table = YearTable();
        var store = Store([Binding(11, New), Binding(12, New), Binding(13, New)], []);

        var shown = await ShownTableBindings.ReadAsync(store, Router(table), Document, Instance(), table, CancellationToken.None);

        var group = Assert.Single(shown.Groups);
        Assert.Null(group.Columns);
        Assert.Equal([New], group.MethodologyIds);
    }

    private static TableDef YearTable()
    {
        var table = new TableDef(1, EcrCode.Create("Main"), Text("Main"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
        SetId(table, Table);
        foreach (var id in new[] { 11, 12, 13 })
        {
            var column = new ColumnDef(Table, EcrCode.Create($"M{id}"), Text($"M{id}"), id, CellDataType.Decimal);
            SetId(column, id);
            table.AddColumn(column);
        }

        return table;
    }

    private static IMonthColumnRouter Router(TableDef table)
    {
        var router = Substitute.For<IMonthColumnRouter>();
        var document = new MonthRoutingDocument(Document, 1, 2);
        router.Enabled.Returns(true);
        router.AppliesToTable(table).Returns(true);
        router.GetDocumentAsync(Document, new PeriodKey(January), Arg.Any<CancellationToken>()).Returns(document);
        router.ForeignColumnsAsync(document, table, new PeriodKey(January), Arg.Any<CancellationToken>()).Returns(
            [
                new ForeignColumn(table.Columns.Single(c => c.Id == 12), new PeriodKey(February)),
                new ForeignColumn(table.Columns.Single(c => c.Id == 13), new PeriodKey(March)),
            ]);
        return router;
    }

    private static IMethodologyStore Store(IReadOnlyList<ColumnResultBinding> present, IReadOnlyList<ApprovedTableBindings> approved)
    {
        var store = Substitute.For<IMethodologyStore, IApprovedResultBindings>();

        // Only what is asked for: a reader that forgets the owner months does not get their approvals.
        ((IApprovedResultBindings)store)
            .GetResultBindingsWithoutVersionsAsync(
                Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => new ResultBindings(
                present, [.. approved.Where(a => call.ArgAt<IReadOnlyCollection<int>>(1).Contains(a.PeriodKey))]));
        return store;
    }

    private static TableInstanceRef Instance() => new(500, Document, Table, 2, January);

    private static ColumnResultBinding Binding(int column, int methodology) => new(Table, column, methodology, "OUT", "{}", []);

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static void SetId<T>(T entity, int id)
        where T : Entity<int>
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);
}
