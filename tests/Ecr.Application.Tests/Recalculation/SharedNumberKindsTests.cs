using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Xunit;

namespace Ecr.Application.Tests.Recalculation;

/// <summary>
/// fx-shared-number-of-approved-months: which shared number of a year follows the open months, and which stays while a month that shows it is
/// approved.
/// </summary>
/// <remarks>
/// Table T: typed A and B, the months M1 and M2, the formula columns F, G and H. Table MR has its months in rows: R1, R2, and a
/// row REST without a month. All ids are made up.
/// </remarks>
[Trait("Requirement", "fx-shared-number-of-approved-months")]
public sealed class SharedNumberKindsTests
{
    private const int Sheet = 1, Table = 10, RowTable = 20;
    private const int A = 101, B = 102, M1 = 103, M2 = 104, F = 105, G = 106, H = 107;
    private const int V = 201, X = 301, W = 401, J = 108;
    private const int FormulaF = 1001, FormulaG = 1002, FormulaH = 1003, FormulaOfMonth = 1004;
    private const string Registry = "REGCOUNT('X', 1 = 1)";

    /// <summary>The sum of the columns the formula reads.</summary>
    private const string Text = "";
    private static readonly DateTime January = new(2026, 2, 3, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>What F reads, by the case of the test.</summary>
    private static readonly Dictionary<string, (string Expression, FormulaDependency[] Reads)> Formulas = new(StringComparer.Ordinal)
    {
        ["nothing"] = (Text, []),
        ["a typed value"] = (Text, [Cell(FormulaF, A)]),
        ["one month"] = (Text, [Cell(FormulaF, M1)]),
        ["two months"] = (Text, [Cell(FormulaF, M1), Cell(FormulaF, M2)]),
        ["two months and a typed value"] = (Text, [Cell(FormulaF, M1), Cell(FormulaF, M2), Cell(FormulaF, A)]),
        ["two months and a registry by its text"] = (Registry, [Cell(FormulaF, M1), Cell(FormulaF, M2)]),
        ["two months and a registry by its dependency"] = (Text, [Cell(FormulaF, M1), Cell(FormulaF, M2), Of(FormulaF, DependencyExtractor.KindRegistry)]),
        ["two months and the header"] = (Text, [Cell(FormulaF, M1), Cell(FormulaF, M2), Of(FormulaF, DependencyExtractor.KindHeader)]),
        ["two months and another document"] = (Text, [Cell(FormulaF, M1), Cell(FormulaF, M2), Of(FormulaF, DependencyExtractor.KindSourceDocument)]),
        ["two months where a typed value fits"] = (Text, [Where(FormulaF, M1, "[A] = 1"), Cell(FormulaF, M2)]),
        ["two months where a month fits"] = (Text, [Where(FormulaF, M1, "[M2] = 1"), Cell(FormulaF, M2)]),
        ["a total"] = (Text, [Cell(FormulaF, G)]),
        ["a total and a typed value"] = (Text, [Cell(FormulaF, G), Cell(FormulaF, A)]),
        ["a number without a month"] = (Text, [Cell(FormulaF, H)]),
        ["two months and a number without a month"] = (Text, [Cell(FormulaF, M1), Cell(FormulaF, M2), Cell(FormulaF, H)]),
        ["rows of two months"] = (Text, [RowCell(FormulaF, "R1"), RowCell(FormulaF, "R2")]),
        ["a row of one month"] = (Text, [RowCell(FormulaF, "R1")]),
        ["rows of a month and one without"] = (Text, [RowCell(FormulaF, "R1"), RowCell(FormulaF, "R2"), RowCell(FormulaF, "REST")]),
    };

    [Theory]
    [InlineData("nothing", "Shared")]
    [InlineData("a typed value", "Shared")]
    [InlineData("a number without a month", "Shared")]
    [InlineData("one month", "OfMonths")]
    [InlineData("two months", "Total")]
    [InlineData("a total", "Total")]
    [InlineData("rows of two months", "Total")]
    [InlineData("a row of one month", "OfMonths")]
    [InlineData("rows of a month and one without", "OfMonths")]
    [InlineData("two months and a typed value", "OfMonths")]
    [InlineData("two months and a registry by its text", "OfMonths")]
    [InlineData("two months and a registry by its dependency", "OfMonths")]
    [InlineData("two months and the header", "OfMonths")]
    [InlineData("two months and another document", "OfMonths")]
    [InlineData("two months where a typed value fits", "OfMonths")]
    [InlineData("two months where a month fits", "Total")]
    [InlineData("a total and a typed value", "OfMonths")]
    [InlineData("two months and a number without a month", "OfMonths")]
    public void The_kind_of_a_number_is_what_it_reads(string reads, string kind)
    {
        var kinds = Kinds(reads);

        Assert.Equal(kind, kinds.Kind(FormulaF).ToString());
        Assert.Equal(kind, kinds.KindOfColumn(F).ToString());
        Assert.Equal(SharedNumberKind.None, kinds.Kind(FormulaOfMonth));    // a number of a month is no shared one
    }

    /// <summary>
    /// The question others ask: is a number of the year a total? Only a total goes with the open months, so only a total is left out of the marks of
    /// approved months.
    /// </summary>
    /// <param name="reads">What the formula reads.</param>
    /// <param name="total">Whether it is one.</param>
    [Theory]
    [InlineData("two months", true)]
    [InlineData("a total", true)]
    [InlineData("rows of two months", true)]
    [InlineData("one month", false)]
    [InlineData("nothing", false)]
    [InlineData("a total and a typed value", false)]
    public void A_total_of_the_year_is_told_from_the_other_numbers(string reads, bool total)
    {
        var (version, dependencies) = Version(reads);
        var totals = YearTotals.Of(version, dependencies);

        Assert.Equal(total, totals.IsMadeBy(FormulaF));
        Assert.Equal(total, totals.IsRead(F, rowKey: null));
        Assert.Equal(total, totals.IsRead(F, "ANY"));
        Assert.False(totals.IsRead(A, rowKey: null));   // typed
        Assert.False(totals.IsRead(M1, rowKey: null));  // a month
    }

    /// <summary>
    /// A total is a value made of months: added, subtracted, multiplied or divided by a constant, rounded, converted. Where a constant can be the
    /// number itself, by a choice, a comparison or as a part of the sum, another constant would be another number without any month.
    /// </summary>
    [Theory]
    [InlineData("[M1] + [M2]", "Total")]
    [InlineData("-([M1] - [M2]) * 1000 / 3", "Total")]
    [InlineData("1000 * SUM([M1], [M2])", "Total")]
    [InlineData("ROUND([M1] + [M2], 2)", "Total")]
    [InlineData("CONVERT([M1] + [M2], 'kg', 't')", "Total")]
    [InlineData("AVERAGE([M1], [M2])", "Total")]
    [InlineData("COUNT([M1], [M2])", "Total")]
    [InlineData("MAX([M1], [M2]) - MIN([M1], [M2])", "Total")]
    [InlineData("SUM([M1], [M2]) / COUNT([M1], [M2])", "Total")]
    [InlineData("([M1] - [M2]) / ([M1] + [M2]) * 100", "Total")]
    [InlineData("[M1] / IF([M2] = 0, 1, [M2])", "OfMonths")]
    [InlineData("MAX([M1], [M2], 5)", "OfMonths")]
    [InlineData("IF([M1] + [M2] > 0, 500, 0)", "OfMonths")]
    [InlineData("IFERROR([M1] + [M2], 0)", "OfMonths")]
    [InlineData("[M1] + [M2] + 500", "OfMonths")]
    [InlineData("[M1] + [M2] > 5", "OfMonths")]
    [InlineData("[M1] * [M2]", "OfMonths")]
    [InlineData("100 / ([M1] + [M2])", "OfMonths")]
    [InlineData("PRODUCT([M1], [M2])", "OfMonths")]
    public void A_total_is_made_of_months(string text, string kind)
    {
        var (version, dependencies) = Version("two months", text);
        Assert.NotNull(new Ecr.Expressions.Parsing.Parser().Parse(text, ExpressionDialect.Template).Expression);

        Assert.Equal(kind, SharedNumberKinds.Of(version, dependencies).Kind(FormulaF).ToString());
    }

    /// <summary>What makes a total is listed by name, so a function somebody adds later makes none until it is looked at.</summary>
    [Fact]
    public void Only_these_functions_make_a_total()
    {
        var found = Ecr.Expressions.Functions.FunctionRegistry.Names.Concat(["CASE", "AND", "OR"])
            .Where(name => new[] { $"{name}([M1], [M2])", $"{name}([M1] + [M2], 2)", $"{name}([M1] + [M2], 'kg', 't')", $"{name}([M1] + [M2])" }
                .Any(text =>
                {
                    var (version, dependencies) = Version("two months", text);
                    return SharedNumberKinds.Of(version, dependencies).Kind(FormulaF) == SharedNumberKind.Total;
                }))
            .Order(StringComparer.Ordinal);

        Assert.Equal(["AVERAGE", "CONVERT", "COUNT", "MAX", "MIN", "ROUND", "SUM"], found);
    }

    /// <summary>What has to be unchanged since the approval so that a number of months may follow them.</summary>
    [Theory]
    [InlineData("one month", "", false, false)]
    [InlineData("two months and a typed value", "A", false, false)]
    [InlineData("a total and a typed value", "A", false, false)]
    [InlineData("two months and a number without a month", "H", false, false)]
    [InlineData("two months and a registry by its text", "", true, false)]
    [InlineData("two months and the header", "", false, false)]
    [InlineData("two months and another document", "", false, true)]
    public void A_number_of_months_names_what_else_it_is_made_of(string reads, string cells, bool registry, bool unknown)
    {
        var inputs = Kinds(reads).InputsOf(FormulaF);

        Assert.Equal(cells, string.Join(",", inputs.Cells.Select(c => c.ColumnDefId == A ? "A" : c.ColumnDefId == H ? "H" : "?")));
        Assert.Equal((registry, unknown), (inputs.RegistryFormulas.Contains(FormulaF), inputs.Unknown));
    }

    /// <summary>
    /// F reads a number of the second sheet. That one is calculated before F only if its sheet was submitted before: nobody can follow this through
    /// a number of the second sheet that reads the first one again, or a third.
    /// </summary>
    /// <param name="other">What the number of the second sheet reads.</param>
    /// <param name="sheets">The sheets that take part.</param>
    /// <param name="far">Whether the way is longer than one step.</param>
    [Theory]
    [InlineData(M1, new[] { 1, 2 }, false)]
    [InlineData(A, new[] { 1 }, false)]         // no month, so only its number is compared
    [InlineData(G, new[] { 1, 2 }, false)]      // a total follows the months at once
    [InlineData(J, new[] { 1, 2 }, true)]
    [InlineData(W, new[] { 1, 2, 3 }, true)]
    public void A_way_through_more_than_two_sheets_is_named(int other, int[] sheets, bool far)
    {
        var second = SheetWith(2, 30, "T2", (X, "X"));
        AddFormula(second.Tables[0], 1010, X, "1");
        var third = SheetWith(3, 40, "T3", (W, "W"));
        AddFormula(third.Tables[0], 1011, W, "1");
        var (version, dependencies) = Version("one month");
        var first = version.Sheets[0].Tables[0];
        AddColumns(first, [(J, "J")]);
        AddFormula(first, 1012, J, "[M1] * 2");
        var table = other == W ? 40 : Table;

        var inputs = SharedNumberKinds.Of(
            version with { Sheets = [version.Sheets[0], second, third] },
            [
                .. dependencies, FormulaDependency.ForFormula(FormulaF, 0, 30, null, X, null, null, 9), Cell(1012, M1),
                FormulaDependency.ForFormula(1010, 0, table, null, other, null, null, 1), FormulaDependency.ForFormula(1011, 0, Table, null, M1, null, null, 1),
            ]).InputsOf(FormulaF);

        Assert.Equal((far, false), (inputs.FarSheets, inputs.Unknown));
        Assert.Equal(sheets, inputs.Sheets.Order().ToArray());
    }

    /// <summary>A rollup goes by the list of the formulas: whatever its aggregate, it follows the months if it is made of nothing else.</summary>
    /// <param name="table">Source table.</param>
    /// <param name="column">Source column.</param>
    /// <param name="key">Rows are matched by a column.</param>
    /// <param name="follows">Whether it follows the open months.</param>
    [Theory]
    [InlineData(Table, "M1", false, true)]
    [InlineData(Table, "G", false, true)]       // a total of months
    [InlineData(Table, "A", false, false)]      // typed
    [InlineData(Table, "H", false, false)]      // calculated without a month
    [InlineData(Table, "M1", true, false)]      // a shared value chooses the rows
    [InlineData(Table, "NONE", false, false)]
    [InlineData(RowTable, "V", false, false)]   // one of its rows belongs to no month
    public void A_rollup_of_months_alone_follows_them(int table, string column, bool key, bool follows)
    {
        var kinds = Kinds("two months");

        Assert.All(Enum.GetValues<RollupAggregate>(), aggregate => Assert.Equal(
            follows,
            kinds.IsMadeOfMonths(new RollupRelation(
                "R", table, 99, new RelationMatchSpec(key ? [new RelationKey("B", "B")] : []), new RollupSpec(column, "X", aggregate), TargetScale: null))));
    }

    /// <summary>The snapshot and its dependencies are cached, and so is the answer; another snapshot over the same list gets its own.</summary>
    [Fact]
    public void The_kinds_of_a_version_are_worked_out_once()
    {
        var (version, dependencies) = Version("two months");

        Assert.Same(SharedNumberKinds.Of(version, dependencies), SharedNumberKinds.Of(version, dependencies));
        var (another, _) = Version("two months");
        Assert.NotSame(SharedNumberKinds.Of(version, dependencies), SharedNumberKinds.Of(another, dependencies));
    }

    /// <summary>A number is kept only where the owner did not allow it to change (22.12).</summary>
    [Theory]
    [InlineData("a typed value", "", 5, true)]
    [InlineData("two months", "", 5, false)]
    [InlineData("two months and a typed value", "", 5, false)]
    [InlineData("two months and a typed value", "R=A", 5, true)]
    [InlineData("two months and a typed value", "S=A", 5, false)]
    [InlineData("two months and a typed value", "unknown", 5, true)]
    [InlineData("two months and a typed value", "nobody asks", 5, true)]
    [InlineData("two months and a typed value", "kept before", 5, true)]
    [InlineData("two months and a typed value", "written now", 5, true)]
    [InlineData("a total and a typed value", "", 5, false)]
    [InlineData("a total and a typed value", "R=G", 5, true)]     // a person typed over the total, or took that back
    [InlineData("a total and a typed value", "S=G", 5, false)]
    [InlineData("two months and a registry by its text", "", 5, false)]
    [InlineData("two months and a registry by its text", "registry", 5, true)]
    [InlineData("two months and another document", "", 5, true)]
    [InlineData("two months and the header", "", 5, false)]
    [InlineData("a typed value", "", 50, false)]    // the row was added after the approval
    public async Task An_approved_number_stays_unless_only_the_months_changed(string reads, string changed, long rowId, bool kept)
    {
        var (version, dependencies) = Version(reads);
        var kinds = SharedNumberKinds.Of(version, dependencies);
        var changes = new Changes(changed switch
        {
            "R=A" => new SharedReadChanges(false, new HashSet<(string, int)> { ("R", A) }, new HashSet<int>()),
            "S=A" => new SharedReadChanges(false, new HashSet<(string, int)> { ("S", A) }, new HashSet<int>()),
            "R=G" => new SharedReadChanges(false, new HashSet<(string, int)> { ("R", G) }, new HashSet<int>()),
            "S=G" => new SharedReadChanges(false, new HashSet<(string, int)> { ("S", G) }, new HashSet<int>()),
            "registry" => new SharedReadChanges(false, new HashSet<(string, int)>(), new HashSet<int> { FormulaF }),
            "unknown" => new SharedReadChanges(true, new HashSet<(string, int)>(), new HashSet<int>()),
            _ => new SharedReadChanges(false, new HashSet<(string, int)>(), new HashSet<int>()),
        });
        var locks = await SharedNumberLocks.ReadAsync(
            kinds, States(Approved(3, January.AddDays(5)), Approved(1, January)), [(Sheet, FormulaF)], 7, 202601,
            changed == "nobody asks" ? null : changes, None, CancellationToken.None);

        var cell = new CellAddress(new PeriodKey(202601), rowId, F);
        var guard = SharedNumberGuard.For(
            locks, version.Sheets[0].Tables[0], FormulaF, _ => false, changed == "kept before" ? new HashSet<CellAddress> { cell } : [],
            read => changed == "written now" && read.ColumnDefId == A);

        Assert.Equal(kept, guard?.Keeps(cell, "R", isTemplateRow: false) ?? false);
        Assert.True(changes.Asked.Count <= 1, "One command for a sheet at the most.");
    }

    /// <summary>
    /// What is asked: the records of the calculation only for a number that is calculated without a month; the oldest approval; and the submission
    /// of the first month, always: a job of formulas can have been lost for any of them.
    /// </summary>
    [Theory]
    [InlineData("two months and a typed value", new[] { A }, new int[0], false)]
    [InlineData("two months and a number without a month", new int[0], new[] { H }, false)]
    [InlineData("a total and a typed value", new[] { A, G }, new int[0], false)]
    [InlineData("two months and a registry by its text", new int[0], new int[0], true)]
    public async Task What_changed_is_asked_once_for_everything_a_number_reads(string reads, int[] entered, int[] calculated, bool registry)
    {
        var (version, dependencies) = Version(reads);
        var changes = new Changes(new SharedReadChanges(false, new HashSet<(string, int)>(), new HashSet<int>()));

        await SharedNumberLocks.ReadAsync(
            SharedNumberKinds.Of(version, dependencies), States(Approved(3, January.AddDays(5)), Approved(1, January)), [(Sheet, FormulaF)], 7, 202601,
            changes, None, CancellationToken.None);

        var asked = Assert.Single(changes.Asked);
        Assert.Equal((7L, 202601, January), (asked.DocumentId, asked.FirstPeriodKey, asked.Since));
        Assert.Equal(entered, asked.EnteredColumns.Order());
        Assert.Equal(calculated, asked.CalculatedColumns.Order());
        Assert.Equal(registry ? [FormulaF] : [], asked.RegistryFormulas);
        Assert.Equal((Sheet, false), (asked.SheetDefId, asked.FarSheets));
        Assert.Equal([new SharedReadSheet(Sheet, January.AddHours(-1))], asked.Sheets);
    }

    /// <summary>Without an approved month nothing is kept and nobody is asked; a copy of the sheet has a number of its own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nothing_is_kept_without_an_approved_month_of_the_original(bool copy)
    {
        var (version, dependencies) = Version("two months and a typed value");
        var changes = new Changes(new SharedReadChanges(true, new HashSet<(string, int)>(), new HashSet<int>()));
        var locks = await SharedNumberLocks.ReadAsync(
            SharedNumberKinds.Of(version, dependencies), copy ? States(Approved(1, January, sheetCopyId: 77)) : States(), [(Sheet, FormulaF)], 7, 202601,
            changes, None, CancellationToken.None);

        Assert.False(locks.HasAny);
        Assert.Empty(changes.Asked);
        Assert.Null(SharedNumberGuard.For(locks, version.Sheets[0].Tables[0], FormulaF, _ => false, new HashSet<CellAddress>(), _ => true));
    }

    /// <summary>A number of the year that is kept EMPTY and can't be calculated today: neither its error nor anything else would say so.</summary>
    [Fact]
    public void A_kept_empty_number_that_can_not_be_calculated_today_has_a_mark()
    {
        var cell = new CellAddress(new PeriodKey(202601), 5, F);
        var rows = new ApprovedRows(new HashSet<(int, string)>());
        rows.OfYear.Add(cell);
        rows.WorkedOut.Fail(new CellKey(0, Table, "R", F), cell, Table, "R", FormulaF, "#DIV/0!", inputsJson: null);
        var marks = new ApprovedMonthMarks([], new Dictionary<CellAddress, FormulaCellOutcome>(), null, _ => false, _ => false, rows);

        Assert.True(marks.Touched);
        var (upserts, deletes) = marks.Change(
            7, new Dictionary<long, Dictionary<CellAddress, CellRecord>>(), (_, _) => false, [new TableInstanceRef(70, 7, Table, 2, 202601)], January);

        Assert.Equal((cell, FormulaError.YearApprovedCode), (Assert.Single(upserts).Address, upserts[0].ErrorCode));
        Assert.Empty(deletes);
    }

    /// <summary>A month that was approved without the column has no number that could stay; one that was approved with it keeps it.</summary>
    /// <param name="withoutColumn">The approved months from before the column.</param>
    /// <param name="kept">Whether the number stays.</param>
    [Theory]
    [InlineData(new[] { 202601, 202603 }, false)]
    [InlineData(new[] { 202601 }, true)]
    public async Task An_approval_from_before_the_column_keeps_nothing_of_it(int[] withoutColumn, bool kept)
    {
        var (version, dependencies) = Version("a typed value");
        var locks = await SharedNumberLocks.ReadAsync(
            SharedNumberKinds.Of(version, dependencies), States(Approved(3, January.AddDays(5)), Approved(1, January)), [(Sheet, FormulaF)], 7, 202601,
            changes: null, (_, _) => Task.FromResult<IReadOnlyList<LateColumnOfMonth>>(
                [.. withoutColumn.Select(m => new LateColumnOfMonth(m, Table, null, F, IsOncePerYear: true))]),
            CancellationToken.None);
        var guard = SharedNumberGuard.For(locks, version.Sheets[0].Tables[0], FormulaF, _ => false, new HashSet<CellAddress>(), _ => false);

        Assert.Equal(kept, guard!.Keeps(new CellAddress(new PeriodKey(202601), 5, F), "R", isTemplateRow: false));
    }

    private static Task<IReadOnlyList<LateColumnOfMonth>> None(IReadOnlyCollection<int> months, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<LateColumnOfMonth>>([]);

    /// <summary>The same rule for the move: a total may get another formula, a number of months may not even when all months are approved.</summary>
    [Theory]
    [InlineData("Total", true, false)]
    [InlineData("Total", false, false)]
    [InlineData("OfMonths", true, true)]
    [InlineData("OfMonths", false, true)]
    [InlineData("Shared", true, true)]
    [InlineData("Shared", false, false)]
    public void A_move_with_another_formula_is_refused_where_an_approved_number_would_change(string kind, bool writesYear, bool refused)
        => Assert.Equal(refused, SheetWriteRule.RefusesNewFormula(Enum.Parse<SharedNumberKind>(kind), writesYear));

    private static SharedNumberKinds Kinds(string reads)
    {
        var (version, dependencies) = Version(reads);
        return SharedNumberKinds.Of(version, dependencies);
    }

    private static (TemplateVersionSnapshot Version, IReadOnlyList<FormulaDependency> Dependencies) Version(string reads, string? text = null)
    {
        var (expression, dependencies) = Formulas[reads];
        var table = new TableDef(Sheet, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        SetId(table, Table);
        AddColumns(table, [(A, "A"), (B, "B"), (M1, "M1"), (M2, "M2"), (F, "F"), (G, "G"), (H, "H")]);
        table.Columns.Single(c => c.Id == M1).SetMonth(true, 1);
        table.Columns.Single(c => c.Id == M2).SetMonth(true, 2);
        AddFormula(table, FormulaF, F, text ?? (expression.Length > 0 ? expression : Sum(table, dependencies)));
        AddFormula(table, FormulaG, G, "[M1] + [M2]");
        table.Formulas.Single(f => f.Id == FormulaG).SetAllowManualOverride(reads == "a total and a typed value");
        AddFormula(table, FormulaH, H, "[B]");
        AddFormula(table, FormulaOfMonth, M1, "[A]");

        var months = new TableDef(Sheet, EcrCode.Create("MR"), Name("MR"), 2, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        SetId(months, RowTable);
        AddColumns(months, [(V, "V")]);
        var rows = new Dictionary<(int, string), RowDef>();
        foreach (var (key, month) in new (string, byte?)[] { ("R1", 1), ("R2", 2), ("REST", null) })
        {
            var row = new RowDef(RowTable, RowKey.Create(key), rows.Count, Name(key), RowKind.Item);
            row.SetMonthNumber(month);
            months.AddRow(row);
            rows[(RowTable, key)] = row;
        }

        var sheet = new SheetDef(2, EcrCode.Create("S"), Name("S"), 1);
        SetId(sheet, Sheet);
        sheet.AddTable(table);
        sheet.AddTable(months);
        return (
            new TemplateVersionSnapshot(2, PresentationRevision: 0, Sheets: [sheet], ColumnsById: new Dictionary<int, ColumnDef>(), RowsByKey: rows),
            [.. dependencies, Cell(FormulaG, M1), Cell(FormulaG, M2), Cell(FormulaH, B), Cell(FormulaOfMonth, A)]);
    }

    private static SheetDef SheetWith(int id, int tableId, string code, params (int Id, string Code)[] columns)
    {
        var table = new TableDef(id, EcrCode.Create(code), Name(code), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        SetId(table, tableId);
        AddColumns(table, columns);
        var sheet = new SheetDef(2, EcrCode.Create($"S{id}"), Name($"S{id}"), id);
        SetId(sheet, id);
        sheet.AddTable(table);
        return sheet;
    }

    private static string Sum(TableDef table, FormulaDependency[] reads)
        => reads.Length == 0
            ? "1"
            : string.Join(" + ", reads.Select(r => r.RowKey is { } row && r.TableDefId == RowTable ? $"[MR].[{row}].[V]"
                : table.Columns.FirstOrDefault(c => c.Id == r.ColumnDefId) is { } column ? $"[{column.Code}]" : "1"));

    private static Dictionary<int, IReadOnlyList<ApprovalState>> States(params ApprovalState[] states)
        => states.GroupBy(s => s.PeriodKey).ToDictionary(g => g.Key, g => (IReadOnlyList<ApprovalState>)[.. g]);

    private static ApprovalState Approved(int month, DateTime at, long? sheetCopyId = null)
    {
        var state = new ApprovalState(7, Sheet, 202600 + month, sheetCopyId);
        state.Submit(1, at.AddHours(-1));
        state.Approve(2, at);
        state.HoldApprovedContent(1, rowMark: 10);
        return state;
    }

    private static FormulaDependency Cell(int formula, int column)
        => FormulaDependency.ForFormula(formula, DependencyExtractor.KindCell, Table, rowKey: null, column, filterJson: null, periodOffset: null, sortOrder: 1);

    private static FormulaDependency RowCell(int formula, string rowKey)
        => FormulaDependency.ForFormula(formula, DependencyExtractor.KindCell, RowTable, rowKey, V, filterJson: null, periodOffset: null, sortOrder: 1);

    private static FormulaDependency Where(int formula, int column, string condition)
        => FormulaDependency.ForFormula(
            formula, DependencyExtractor.KindCell, Table, rowKey: null, column, $$"""{"where":"{{condition}}"}""", periodOffset: null, sortOrder: 1);

    private static FormulaDependency Of(int formula, byte kind)
        => FormulaDependency.ForFormula(formula, kind, tableDefId: null, "X", columnDefId: null, filterJson: null, periodOffset: null, sortOrder: 1);

    private static void AddColumns(TableDef table, IEnumerable<(int Id, string Code)> columns)
    {
        foreach (var (id, code) in columns)
        {
            var column = new ColumnDef(table.Id, EcrCode.Create(code), Name(code), id, CellDataType.Decimal);
            SetId(column, id);
            table.AddColumn(column);
        }
    }

    private static void AddFormula(TableDef table, int id, int columnId, string expression)
    {
        var formula = new FormulaDef(table.Id, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(columnId);
        SetId(formula, id);
        table.AddFormula(formula);
    }

    private static void SetId(object entity, int id) => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Like the real one it answers only for the columns it is asked for.</summary>
    private sealed class Changes(SharedReadChanges answer) : ISharedReadChanges
    {
        public List<SharedReadQuestion> Asked { get; } = [];

        public Task<SharedReadChanges> FindAsync(SharedReadQuestion question, CancellationToken ct)
        {
            Asked.Add(question);
            return Task.FromResult(answer with
            {
                Cells = answer.Cells.Where(c => question.EnteredColumns.Contains(c.ColumnDefId) || question.CalculatedColumns.Contains(c.ColumnDefId)).ToHashSet(),
            });
        }
    }
}
