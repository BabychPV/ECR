using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// fx-migration-changes-approved-month: how far a changed shared column of a year template reaches, and which approved months show it.
/// </summary>
/// <remarks>Sheets S1 (A, B, the months M and M2, methodology output K) and S2 (C). All ids are made up.</remarks>
[Trait("Requirement", "fx-migration-changes-approved-month")]
public sealed class VersionMigrationSharedColumnsTests
{
    private const int SheetOne = 1, SheetTwo = 2, TableOne = 10, TableTwo = 20;
    private const int A = 101, B = 102, M = 103, K = 104, M2 = 105, C = 201;
    private const int FormulaOfB = 1002, FormulaOfC = 2001;
    private const int Methodology = 7, NextMethodology = 8;
    private static readonly Func<int, bool> Everything = _ => true;
    private static readonly int[] ApprovedMonths = [202601, 202611];

    [Fact]
    public void A_change_is_followed_through_formulas_to_another_sheet()
    {
        var graph = Graph([Reads(FormulaOfB, TableOne, A), Reads(FormulaOfC, TableOne, B)]);

        Assert.Equal([B, C], graph.Downstream([A], Everything).Order().ToArray());
        Assert.Equal("S2.T2.C", graph.Find(C)!.Path);
    }

    [Fact]
    public void A_column_nobody_writes_stops_the_way()
        => Assert.Empty(Graph([Reads(FormulaOfB, TableOne, A), Reads(FormulaOfC, TableOne, B)]).Downstream([A], c => c != B));

    /// <summary>B sums two months, so it and what reads it are totals of the year: a change that reaches them is only named.</summary>
    [Fact]
    public void A_total_and_what_reads_it_do_not_count()
    {
        var graph = Graph([.. Sum(FormulaOfB), Reads(FormulaOfC, TableOne, B)]);

        Assert.True(graph.IsTotal(B));
        Assert.True(graph.IsTotal(C));
        Assert.Empty(graph.Downstream([M], Everything));
        Assert.Equal([B, C], graph.TotalsReached([M], Everything).Order().ToArray());
    }

    /// <summary>B sums the months and reads A too, or the whole table with A in it: a changed A changes it without any month.</summary>
    [Theory]
    [InlineData(A)]
    [InlineData(null)]
    public void A_sum_of_months_with_something_else_in_it_counts(int? column)
    {
        var graph = Graph([.. Sum(FormulaOfB), Reads(FormulaOfB, TableOne, column), Reads(FormulaOfC, TableOne, B)]);

        Assert.Equal((SharedNumberKind.OfMonths, SharedNumberKind.OfMonths), (graph.KindOf(B), graph.KindOf(C)));
        Assert.Equal([B, C], graph.Downstream([A], Everything).Order().ToArray());
        Assert.Empty(graph.TotalsReached([A], Everything));
    }

    /// <summary>
    /// The formula of C changed. A total passes and is named; a number of months is refused even when all months are approved: the first one
    /// returned to work would bring the new formula into the others.
    /// </summary>
    [Theory]
    [InlineData(true, new[] { 1, 2 }, false, true)]
    [InlineData(true, new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, false, false)]
    [InlineData(false, new[] { 1, 2 }, true, false)]
    [InlineData(false, new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, true, false)]
    public void A_changed_formula_of_months_is_named_when_it_is_a_total_and_refused_otherwise(bool total, int[] approved, bool refused, bool named)
    {
        var result = LockedMonthChanges.Find(
            [.. approved.Select(m => new VersionMigrationLockedSheet(5, 92, 202600 + m, "Approved"))], Plan(sharedFormula: C),
            Graph(total ? [.. Sum(FormulaOfC)] : [Reads(FormulaOfC, TableOne, M)]), [], yearTarget: true, bindingColumns: [], hidden: [],
            yearSource: true, [.. Enumerable.Range(202601, 12)]);

        Assert.Equal(refused ? approved : [], result.Months.Select(m => m.PeriodKey - 202600).Order().ToArray());
        Assert.Equal(named ? ["S2.T2.C"] : [], result.Notices.Where(n => n.Kind == LockedMonthChanges.YearTotalKind).Select(n => n.Path).ToArray());
    }

    /// <summary>S1 is read by one methodology, its result by another one, whose output stands in K.</summary>
    [Fact]
    public void A_change_reaches_the_output_of_a_methodology_that_reads_the_table()
    {
        var graph = Graph([], new SharedColumnMethodologies(
            [new ReadTableReader("t1", Methodology)], [new MethodologyEdge(NextMethodology, Methodology)], [(K, NextMethodology)]));

        Assert.False(graph.IsTotal(K));
        Assert.Equal([K], graph.Downstream([A], Everything).ToArray());
    }

    /// <summary>
    /// The formula of B changed and C reads it. An approved month counts, a submitted one doesn't (it is recalculated anyway), and with
    /// the first month of S2 approved nobody writes C.
    /// </summary>
    [Theory]
    [InlineData("Approved", false, true)]
    [InlineData("Submitted", false, false)]
    [InlineData("Approved", true, false)]
    public void Months_that_show_a_column_the_recalculation_writes(string status, bool firstMonthApproved, bool changes)
    {
        List<VersionMigrationLockedSheet> states = [new(5, 92, 202611, status)];
        if (firstMonthApproved)
        {
            states.Add(new(5, 92, 202601, "Approved"));
        }

        var result = LockedMonthChanges.Find(
            states, Plan(sharedFormula: B), Graph([Reads(FormulaOfC, TableOne, B)]), [], yearTarget: true, bindingColumns: [], hidden: [], yearSource: true,
            [202601, 202611]);

        Assert.Equal(changes ? new[] { new LockedMonth(5, 92, null, 202611) } : [], result.Months.ToArray());
        Assert.Equal(changes ? new[] { ("S2.T2.C", 1) } : Array.Empty<(string, int)>(), result.Columns.ToArray());
    }

    /// <summary>
    /// The first month is approved and another one is open: the recalculation still writes C there, so both approved months show another
    /// number. A static table follows the first month alone, and with every month approved nothing is written.
    /// </summary>
    [Theory]
    [InlineData(TableLayoutKind.MonthsInColumns, true, true)]
    [InlineData(TableLayoutKind.PerPeriodInstance, true, true)]
    [InlineData(TableLayoutKind.Static, true, false)]
    [InlineData(TableLayoutKind.MonthsInColumns, false, false)]
    public void An_approved_first_month_shows_the_new_number_while_another_month_is_open(TableLayoutKind layout, bool anotherOpen, bool changes)
    {
        List<VersionMigrationLockedSheet> states = [new(5, 92, 202601, "Approved"), new(5, 92, 202611, "Approved")];
        if (!anotherOpen)
        {
            states.Add(new(5, 92, 202612, "Approved"));
        }

        var result = LockedMonthChanges.Find(
            states, Plan(sharedFormula: C), Graph([], layout: layout), [], yearTarget: true, bindingColumns: [], hidden: [], yearSource: true,
            [202601, 202611, 202612]);

        Assert.Equal(changes ? ApprovedMonths : [], result.Months.Select(m => m.PeriodKey).Order().ToArray());
    }

    /// <summary>
    /// The approved months a changed formula of C makes different, in a year of twelve months: exactly those the recalculation writes over.
    /// </summary>
    [Theory]
    [InlineData(new[] { 1, 2, 3 }, true)]
    [InlineData(new[] { 1 }, true)]
    [InlineData(new[] { 1, 3 }, true)]
    [InlineData(new[] { 2 }, true)]
    [InlineData(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, false)]
    public void Every_approved_month_is_named_while_one_is_open(int[] approved, bool changes)
        => Assert.Equal(changes ? approved : [], MonthsOf(Plan(sharedFormula: C), [.. approved.Select(m => new VersionMigrationLockedSheet(5, 92, 202600 + m, "Approved"))]));

    /// <summary>A submitted month is written with a mark, and a copy of the sheet has a number of its own under its own approval.</summary>
    [Theory]
    [InlineData("Submitted", null)]
    [InlineData("Approved", 77L)]
    public void A_submitted_month_and_a_copy_are_not_named(string status, long? copy)
        => Assert.Empty(MonthsOf(Plan(sharedFormula: C), [new(5, 92, 202601, status, copy), new(5, 92, 202603, status, copy)]));

    /// <summary>With every other month submitted the year is not approved as a whole, so it is still written.</summary>
    [Fact]
    public void Submitted_months_beside_an_approved_january_leave_the_year_open()
        => Assert.Equal([1], MonthsOf(
            Plan(sharedFormula: C),
            [.. Enumerable.Range(1, 12).Select(m => new VersionMigrationLockedSheet(5, 92, 202600 + m, m == 1 ? "Approved" : "Submitted"))]));

    /// <summary>A result of a methodology is worked out for the first month: its approval keeps it, that of a later month doesn't.</summary>
    [Theory]
    [InlineData(new[] { 1, 2, 3 }, false)]
    [InlineData(new[] { 2 }, true)]
    public void A_result_of_a_methodology_follows_the_first_month(int[] approved, bool changes)
        => Assert.Equal(changes ? approved : [], MonthsOf(Plan(sharedFormula: K), [.. approved.Select(m => new VersionMigrationLockedSheet(5, 91, 202600 + m, "Approved"))]));

    private static int[] MonthsOf(VersionMigrationPlan plan, IReadOnlyList<VersionMigrationLockedSheet> states)
        => [.. LockedMonthChanges.Find(
                states, plan, Graph([]), [], yearTarget: true, bindingColumns: [], hidden: [], yearSource: true,
                [.. Enumerable.Range(202601, 12)])
            .Months.Select(m => m.PeriodKey - 202600).Order()];

    /// <summary>
    /// A hidden column of a year template: a shared number stands in the first month and every approved month of the original shows it, a
    /// number of the month and one of a copy only where they stand. Another binding reaches the copy too.
    /// </summary>
    [Theory]
    [InlineData(A, null, 202601, true, false)]
    [InlineData(A, null, 202611, false, false)]
    [InlineData(M, null, 202611, true, false)]
    [InlineData(M, null, 202601, false, false)]
    [InlineData(A, 77L, 202611, false, true)]
    public void Approved_months_that_lose_a_hidden_number(int column, long? copy, int storedIn, bool original, bool copyToo)
    {
        List<VersionMigrationLockedSheet> states = [new(5, 91, 202611, "Approved"), new(5, 91, 202611, "Approved", SheetCopyId: 77)];
        var graph = Graph([]);

        var hidden = LockedMonthChanges.Find(
            states, Plan(sharedFormula: 0), graph, [], yearTarget: true, bindingColumns: [], [new(5, copy, column, storedIn)], yearSource: true,
            [202601, 202611]);
        var bound = LockedMonthChanges.Find(
            states, Plan(sharedFormula: 0), graph, [], yearTarget: true, bindingColumns: [column], hidden: [], yearSource: true, [202601, 202611]);

        Assert.Equal((original, copyToo), (hidden.Months.Any(m => m.SheetCopyId is null), hidden.Months.Any(m => m.SheetCopyId == 77)));
        Assert.Equal(2, bound.Months.Count);
    }

    [Theory]
    [InlineData("""{"11":"x","12":1}""", """{ "102": 1, "101": "x" }""", false)]
    [InlineData("""{"11":"x"}""", """{"101":"y"}""", true)]
    [InlineData("{}", null, true)]
    [InlineData(null, "{}", true)]
    public void Bindings_are_compared_with_the_columns_of_the_target(string? before, string? after, bool changed)
    {
        List<VersionMigrationBinding> bindings = [];
        if (before is not null)
        {
            bindings.Add(new(1, 14, Methodology, "OUT", before));
        }

        if (after is not null)
        {
            bindings.Add(new(2, K, Methodology, "out", after));
        }

        // The keys: 11 became A (101), 12 became B (102), 14 became K.
        var found = VersionMigrationBindings.ChangedColumns(bindings, [new(11, A, TableOne), new(12, B, TableOne), new(14, K, TableOne)]);

        Assert.Equal(changed ? new[] { K } : Array.Empty<int>(), found.ToArray());
    }

    private static VersionMigrationPlan Plan(int sharedFormula)
        => new(
            new Dictionary<int, int> { [91] = SheetOne, [92] = SheetTwo }, new Dictionary<int, int>(), [], new Dictionary<int, int>(),
            new Dictionary<int, int>(), [], [], 0, 0, 0)
        {
            SharedFormulaColumnIds = new HashSet<int> { sharedFormula },
        };

    private static FormulaDependency[] Sum(int formula) => [Reads(formula, TableOne, M), Reads(formula, TableOne, M2)];

    private static FormulaDependency Reads(int formula, int table, int? column)
        => FormulaDependency.ForFormula(formula, dependsOnKind: 0, table, rowKey: null, column, filterJson: null, periodOffset: null, sortOrder: 1);

    private static SharedColumnGraph Graph(IReadOnlyList<FormulaDependency> dependencies, SharedColumnMethodologies? methodologies = null,
        TableLayoutKind layout = TableLayoutKind.MonthsInColumns)
    {
        var one = Table(TableOne, "T1", layout, [(A, "A", CellDataType.Decimal), (B, "B", CellDataType.Formula), (M, "M", CellDataType.Decimal), (M2, "M2", CellDataType.Decimal), (K, "K", CellDataType.Calculated)]);
        one.Columns.Single(c => c.Id == M).SetMonth(true, 1);
        one.Columns.Single(c => c.Id == M2).SetMonth(true, 2);
        AddFormula(one, FormulaOfB, B, SumOf(FormulaOfB));
        var two = Table(TableTwo, "T2", layout, [(C, "C", CellDataType.Formula)]);
        AddFormula(two, FormulaOfC, C, SumOf(FormulaOfC));
        return new SharedColumnGraph(
            new TemplateVersionSnapshot(
                2, PresentationRevision: 0, Sheets: [Sheet(SheetOne, "S1", one), Sheet(SheetTwo, "S2", two)],
                ColumnsById: new Dictionary<int, ColumnDef>(), RowsByKey: new Dictionary<(int, string), RowDef>()),
            dependencies, methodologies);

        // The text says the same as the dependencies: a total is told by both.
        string SumOf(int formula)
        {
            var read = dependencies.Where(d => d.FormulaDefId == formula).Select(d => one.Columns.FirstOrDefault(c => c.Id == d.ColumnDefId)?.Code.ToString());
            return string.Join(" + ", read.OfType<string>().Select(code => $"[T1].[{code}]").DefaultIfEmpty("1"));
        }
    }

    private static SheetDef Sheet(int id, string code, TableDef table)
    {
        var sheet = new SheetDef(2, EcrCode.Create(code), Name(code), 1);
        SetId(sheet, id);
        sheet.AddTable(table);
        return sheet;
    }

    private static TableDef Table(int id, string code, TableLayoutKind layout, (int Id, string Code, CellDataType Type)[] columns)
    {
        var table = new TableDef(1, EcrCode.Create(code), Name(code), 1, layout, TableRowMode.Fixed);
        SetId(table, id);
        foreach (var (columnId, columnCode, type) in columns)
        {
            var column = new ColumnDef(id, EcrCode.Create(columnCode), Name(columnCode), 1, type);
            SetId(column, columnId);
            table.AddColumn(column);
        }

        return table;
    }

    private static void AddFormula(TableDef table, int id, int columnId, string text)
    {
        var formula = new FormulaDef(table.Id, FormulaScope.Column, text, ExpressionDialect.Template);
        formula.AssignColumn(columnId);
        SetId(formula, id);
        table.AddFormula(formula);
    }

    private static void SetId(object entity, int id) => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
