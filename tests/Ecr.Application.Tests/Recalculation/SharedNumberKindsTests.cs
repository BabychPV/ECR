using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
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
    private const int V = 201;
    private const int FormulaF = 1001, FormulaG = 1002, FormulaH = 1003, FormulaOfMonth = 1004;
    private const string Registry = "REGCOUNT('X', 1 = 1)";
    private static readonly DateTime January = new(2026, 2, 3, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>What F reads, by the case of the test.</summary>
    private static readonly Dictionary<string, (string Expression, FormulaDependency[] Reads)> Formulas = new(StringComparer.Ordinal)
    {
        ["nothing"] = ("1", []),
        ["a typed value"] = ("1", [Cell(FormulaF, A)]),
        ["one month"] = ("1", [Cell(FormulaF, M1)]),
        ["two months"] = ("1", [Cell(FormulaF, M1), Cell(FormulaF, M2)]),
        ["two months and a typed value"] = ("1", [Cell(FormulaF, M1), Cell(FormulaF, M2), Cell(FormulaF, A)]),
        ["two months and a registry by its text"] = (Registry, [Cell(FormulaF, M1), Cell(FormulaF, M2)]),
        ["two months and a registry by its dependency"] = ("1", [Cell(FormulaF, M1), Cell(FormulaF, M2), Of(FormulaF, DependencyExtractor.KindRegistry)]),
        ["two months and the header"] = ("1", [Cell(FormulaF, M1), Cell(FormulaF, M2), Of(FormulaF, DependencyExtractor.KindHeader)]),
        ["two months and another document"] = ("1", [Cell(FormulaF, M1), Cell(FormulaF, M2), Of(FormulaF, DependencyExtractor.KindSourceDocument)]),
        ["two months where a typed value fits"] = ("1", [Where(FormulaF, M1, "[A] = 1"), Cell(FormulaF, M2)]),
        ["two months where a month fits"] = ("1", [Where(FormulaF, M1, "[M2] = 1"), Cell(FormulaF, M2)]),
        ["a total"] = ("1", [Cell(FormulaF, G)]),
        ["a total and a typed value"] = ("1", [Cell(FormulaF, G), Cell(FormulaF, A)]),
        ["a number without a month"] = ("1", [Cell(FormulaF, H)]),
        ["two months and a number without a month"] = ("1", [Cell(FormulaF, M1), Cell(FormulaF, M2), Cell(FormulaF, H)]),
        ["rows of two months"] = ("1", [RowCell(FormulaF, "R1"), RowCell(FormulaF, "R2")]),
        ["a row of one month"] = ("1", [RowCell(FormulaF, "R1")]),
        ["rows of a month and one without"] = ("1", [RowCell(FormulaF, "R1"), RowCell(FormulaF, "R2"), RowCell(FormulaF, "REST")]),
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
            "registry" => new SharedReadChanges(false, new HashSet<(string, int)>(), new HashSet<int> { FormulaF }),
            "unknown" => new SharedReadChanges(true, new HashSet<(string, int)>(), new HashSet<int>()),
            _ => new SharedReadChanges(false, new HashSet<(string, int)>(), new HashSet<int>()),
        });
        var locks = await SharedNumberLocks.ReadAsync(
            kinds, States(Approved(3, January.AddDays(5)), Approved(1, January)), [(Sheet, FormulaF)], 7, 202601,
            changed == "nobody asks" ? null : changes, CancellationToken.None);

        var cell = new CellAddress(new PeriodKey(202601), rowId, F);
        var guard = SharedNumberGuard.For(
            locks, version.Sheets[0].Tables[0], FormulaF, _ => false, changed == "kept before" ? new HashSet<CellAddress> { cell } : [],
            read => changed == "written now" && read.ColumnDefId == A);

        Assert.Equal(kept, guard?.Keeps(cell, "R", isTemplateRow: false) ?? false);
        Assert.True(changes.Asked.Count <= 1, "One command for a sheet at the most.");
    }

    /// <summary>
    /// The number an approved month shows is as old as its last calculation we know of, a submission of January, and not as the approval: an
    /// approver may confirm a number that is out of date. What changed between the two is not in it.
    /// </summary>
    [Theory]
    [InlineData(new[] { 1, 3 }, 2, true)]       // after the submission of January, before its approval
    [InlineData(new[] { 1, 3 }, -2, false)]     // before the submission: the number has it
    [InlineData(new[] { 3 }, -2, true)]         // January was never submitted: nobody knows
    public async Task A_change_before_the_approval_that_the_number_does_not_have_counts(int[] approved, int changedAfterHours, bool kept)
    {
        var (version, dependencies) = Version("two months and a typed value");
        var changes = new Changes(new SharedReadChanges(false, new HashSet<(string, int)> { ("R", A) }, new HashSet<int>()), January.AddHours(changedAfterHours));
        var locks = await SharedNumberLocks.ReadAsync(
            SharedNumberKinds.Of(version, dependencies),
            States([.. approved.Select(m => Approved(m, January.AddDays(m), submittedAt: m == 1 ? January : null))]), [(Sheet, FormulaF)], 7, 202601,
            changes, CancellationToken.None);

        var guard = SharedNumberGuard.For(
            locks, version.Sheets[0].Tables[0], FormulaF, _ => false, new HashSet<CellAddress>(), _ => false);
        Assert.Equal(kept, guard!.Keeps(new CellAddress(new PeriodKey(202601), 5, F), "R", isTemplateRow: false));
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
            changes, CancellationToken.None);

        Assert.False(locks.HasAny);
        Assert.Empty(changes.Asked);
        Assert.Null(SharedNumberGuard.For(locks, version.Sheets[0].Tables[0], FormulaF, _ => false, new HashSet<CellAddress>(), _ => true));
    }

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

    private static (TemplateVersionSnapshot Version, IReadOnlyList<FormulaDependency> Dependencies) Version(string reads)
    {
        var (expression, dependencies) = Formulas[reads];
        var table = new TableDef(Sheet, EcrCode.Create("T"), Name("T"), 1, TableLayoutKind.MonthsInColumns, TableRowMode.Dynamic);
        SetId(table, Table);
        AddColumns(table, [(A, "A"), (B, "B"), (M1, "M1"), (M2, "M2"), (F, "F"), (G, "G"), (H, "H")]);
        table.Columns.Single(c => c.Id == M1).SetMonth(true, 1);
        table.Columns.Single(c => c.Id == M2).SetMonth(true, 2);
        AddFormula(table, FormulaF, F, expression);
        AddFormula(table, FormulaG, G, "1");
        AddFormula(table, FormulaH, H, "1");
        AddFormula(table, FormulaOfMonth, M1, "1");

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

    private static Dictionary<int, IReadOnlyList<ApprovalState>> States(params ApprovalState[] states)
        => states.GroupBy(s => s.PeriodKey).ToDictionary(g => g.Key, g => (IReadOnlyList<ApprovalState>)[.. g]);

    private static ApprovalState Approved(int month, DateTime at, long? sheetCopyId = null, DateTime? submittedAt = null)
    {
        var state = new ApprovalState(7, Sheet, 202600 + month, sheetCopyId);
        state.Submit(1, submittedAt ?? at.AddHours(-1));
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

    /// <param name="answer">What changed.</param>
    /// <param name="at">When; <c>null</c> - after every moment asked for.</param>
    private sealed class Changes(SharedReadChanges answer, DateTime? at = null) : ISharedReadChanges
    {
        public List<DateTime> Asked { get; } = [];

        public Task<SharedReadChanges> FindAsync(
            long documentId, int firstPeriodKey, DateTime since, IReadOnlyCollection<int> columnDefIds, IReadOnlyCollection<int> formulaDefIds,
            CancellationToken ct)
        {
            Asked.Add(since);
            return Task.FromResult(
                at is null || since <= at ? answer : new SharedReadChanges(false, new HashSet<(string, int)>(), new HashSet<int>()));
        }
    }
}
