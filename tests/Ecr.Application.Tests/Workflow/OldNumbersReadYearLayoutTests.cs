// tests/Ecr.Application.Tests/Workflow/OldNumbersReadYearLayoutTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// A document of a year: a month column is kept and calculated in its own month, every other column in the first month of the year. Sheets A and B have
/// the numbers M01-M03, M05 and SUM each; formulas of B read A. The sheet is submitted for March unless a test says otherwise.
/// </summary>
[Trait("Requirement", "fx-old-number-year-layout")]
public sealed class OldNumbersReadYearLayoutTests
{
    private const int Version = 1;
    private const long Document = 7;
    private const int January = 202601;
    private const int February = 202602;
    private const int March = 202603;
    private const int May = 202605;
    private static readonly DateTime Found = new(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc);

    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IWorkflowStore _workflow = Substitute.For<IWorkflowStore>();
    private readonly Dictionary<(int SheetDefId, int PeriodKey), SubmissionMoments> _submitted = [];
    private readonly Dictionary<int, CalculationFreshness> _months = [];
    private readonly List<FormulaDependency> _reads = [];
    private readonly TemplateVersionSnapshot _snapshot;
    private readonly SheetOfYear _a;
    private readonly SheetOfYear _b;
    private readonly SheetOfYear _d;
    private readonly (int Sheet, int Table) _rows;
    private int _firstMonth = January;

    public OldNumbersReadYearLayoutTests()
    {
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        (_a, _b) = (Sheet("A"), Sheet("B"));
        _rows = SheetOfRows("C");
        _d = Sheet("D");
        _snapshot = builder.Build();
        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(_ => [.. _reads]);
        _versions.ListFormulasReadingRegistriesAsync(Version, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DateTime> { [_a.Sum.Formula] = Found });
        _workflow.GetSubmissionMomentsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>(), Arg.Any<long?>())
            .Returns(call => SubmissionsOf(call.Arg<IReadOnlyCollection<int>>()));
        _methodologies.GetCalculationFreshnessManyAsync(
                Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Is<IReadOnlyCollection<int>?>(t => t == null), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(1).ToDictionary(m => m, m => _months.GetValueOrDefault(m) ?? Fresh()));

        // As the store answers: true while no month has anything that makes a number of a formula old.
        _methodologies.NoFormulaIsBehindAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(1).All(m => _months.GetValueOrDefault(m) is not { } state
                || (state.FormulaRegistries.Count == 0 && state.RegistriesBeforeSheetRun.Count == 0 && state.LostFormulaTables.Count == 0
                    && state.HeaderChangedAt is null && state.RenamedSheetTables.Count == 0)));
        _periods.FindPeriodStatesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>()
                .ToDictionary(m => m, m => m >= _firstMonth ? PeriodState.Open : (PeriodState?)null));
        _periods.FindRecalculationWindowAsync(Document, Arg.Any<CancellationToken>()).Returns(RecalculationWindowState.Open);

        // The formula of its row names no column: it fills M03 in March and SUM in the first month.
        (int Sheet, int Table) SheetOfRows(string code)
        {
            var sheet = builder.Sheet(code);
            var table = builder.Table(sheet, "T" + code);
            foreach (var month in new[] { "M01", "M02", "M03" })
            {
                builder.Column(table, month, isMonthColumn: true);
            }

            builder.Column(table, "SUM");
            builder.Formula(table, "1", FormulaScope.Row, row: builder.Row(table, "TOTAL"));
            return (sheet.Id, table.Id);
        }

        SheetOfYear Sheet(string code)
        {
            var sheet = builder.Sheet(code);
            var table = builder.Table(sheet, "T" + code);
            return new SheetOfYear(sheet.Id, Column("M01"), Column("M02"), Column("M03"), Column("SUM"), Column("M05"));

            // The builder numbers a month column by its place, so the fifth column is the one of May.
            Number Column(string name)
            {
                var column = builder.Column(table, name, CellDataType.Formula, isMonthColumn: name != "SUM");
                return new Number(table.Id, column.Id, builder.Formula(table, "1", FormulaScope.Column, column).Id);
            }
        }
    }

    /// <summary>The job that works out SUM of A was lost: the mark stands in January, where SUM is kept. The March number of B reads it.</summary>
    [Fact]
    public async Task A_lost_number_of_the_year_is_found_from_the_month_that_reads_it()
    {
        Reads(_b.M03, _a.Sum);
        _months[January] = Lost(_a);

        Assert.Equal([January], await BehindAsync(_b.Sheet, March));
        Assert.Equal((_a.Sheet, January, Found), Assert.Single((await CausesAsync(_b.Sheet, March)).Lost));

        // Submitted for January afterwards, A holds a new SUM, and the submission of B calculates the March number anew.
        _submitted[(_a.Sheet, January)] = new(Found.AddMinutes(1), Found.AddMinutes(1));
        Assert.Empty(await BehindAsync(_b.Sheet, March));
    }

    /// <summary>Every month of the sheet shows its own SUM, and only the submission for the first month calculates it.</summary>
    [Fact]
    public async Task A_lost_number_of_the_year_of_the_sheet_itself_is_found_from_every_month_but_its_own()
    {
        Reads(_b.Sum, _b.M01);
        _months[January] = Lost(_b);

        Assert.Equal([January], await BehindAsync(_b.Sheet, March));
        Assert.Equal((_b.Sheet, January, Found), Assert.Single((await CausesAsync(_b.Sheet, March)).Lost));
        Assert.Empty(await BehindAsync(_b.Sheet, January));
    }

    /// <summary>The number of the year is filled by the formula of a row, which names no column: from March it is the one of January all the same.</summary>
    [Fact]
    public async Task A_lost_number_of_the_year_made_by_the_formula_of_a_row_is_found_from_every_month_but_its_own()
    {
        _months[January] = LostTable(_rows.Table);

        Assert.Equal([January], await BehindAsync(_rows.Sheet, March));
        Assert.Equal((_rows.Sheet, January, Found), Assert.Single((await CausesAsync(_rows.Sheet, March)).Lost));
        Assert.Empty(await BehindAsync(_rows.Sheet, January));

        // What is lost in February is a number of February alone.
        _months[January] = Fresh();
        _months[February] = LostTable(_rows.Table);
        Assert.Empty(await BehindAsync(_rows.Sheet, March));
    }

    /// <summary>A column of a month is asked about in its month, whatever month is submitted.</summary>
    [Fact]
    public async Task A_month_column_is_asked_about_in_its_own_month()
    {
        Reads(_b.M03, _a.M02);
        _months[February] = Lost(_a);
        Assert.Equal([February], await BehindAsync(_b.Sheet, March));

        // Neither January nor March holds a number of A that the March number of B reads.
        _months[February] = Fresh();
        _months[January] = Lost(_a);
        _months[March] = Lost(_a);
        Assert.Empty(await BehindAsync(_b.Sheet, March));
    }

    /// <summary>SUM of A reads a registry. It was calculated in January since the change; that March was not calculated says nothing about it.</summary>
    [Fact]
    public async Task A_registry_of_a_number_of_the_year_counts_in_the_first_month_only()
    {
        Reads(_b.M03, _a.Sum);
        _months[March] = Changed(_a);
        Assert.Empty(await BehindAsync(_b.Sheet, March));

        _months[January] = Changed(_a);
        Assert.Equal([January], await BehindAsync(_b.Sheet, March));
    }

    /// <summary>The old number comes through a number of the year: A.M02 is lost, B.SUM reads it, B.M03 reads B.SUM.</summary>
    [Fact]
    public async Task An_old_month_is_followed_through_a_number_of_the_year()
    {
        Reads(_b.Sum, _a.M02);
        Reads(_b.M03, _b.Sum);
        _months[February] = Lost(_a);

        Assert.Equal([February], await BehindAsync(_b.Sheet, March));
        Assert.Equal([February], await BehindAsync(_b.Sheet, January)); // SUM is calculated with January and reads February.
    }

    /// <summary>
    /// Approved in January, A keeps its SUM as long as it is made of no month: nothing in an open month is a reason to change it. The same goes for a
    /// registry it reads, whatever else it is made of: an approved number doesn't follow a registry.
    /// </summary>
    [Fact]
    public async Task A_number_of_the_year_of_an_approved_first_month_holds_nobody()
    {
        Reads(_b.M03, _a.Sum);
        _months[January] = Lost(_a) with { ApprovedSheets = [_a.Sheet] };
        Assert.Empty(await BehindAsync(_b.Sheet, March));

        Reads(_a.Sum, _a.M02);
        _months[January] = Changed(_a) with { ApprovedSheets = [_a.Sheet] };
        Assert.Empty(await BehindAsync(_b.Sheet, March));
    }

    /// <summary>
    /// SUM of A is made of months, so it follows the open ones although January, which keeps it, is approved: a recalculation makes it new. In a year
    /// that is approved as a whole nothing does.
    /// </summary>
    [Fact]
    public async Task A_lost_total_of_an_approved_first_month_is_old_while_a_month_is_open()
    {
        Reads(_a.Sum, _a.M02);
        Reads(_b.M03, _a.Sum);
        _months[January] = Lost(_a) with { ApprovedSheets = [_a.Sheet] };

        Assert.Equal([January], await BehindAsync(_b.Sheet, March));
        Assert.Equal([January], await BehindAsync(_a.Sheet, March));
        Assert.Equal((_a.Sheet, January, Found), Assert.Single((await CausesAsync(_b.Sheet, March)).Lost));

        foreach (var month in Enumerable.Range(February, 11))
        {
            _months[month] = Fresh() with { ApprovedSheets = [_a.Sheet] };
        }

        Assert.Empty(await BehindAsync(_b.Sheet, March));
    }

    /// <summary>
    /// The number of February is new since the submission of A, and the total that January keeps was calculated before it. The run of January left the
    /// approved sheet out and wrote the total all the same; without that record the sheet would be refused after every recalculation.
    /// </summary>
    [Fact]
    public async Task A_run_that_wrote_the_total_of_an_approved_first_month_makes_it_new()
    {
        Reads(_a.Sum, _a.M02);
        Reads(_b.M03, _a.Sum);
        _months[February] = Lost(_a);
        _submitted[(_a.Sheet, February)] = new(Found.AddMinutes(1), Found.AddMinutes(1));
        _months[January] = AfterRun(Found.AddMinutes(-1));
        Assert.Equal([January], await BehindAsync(_b.Sheet, March));

        _months[January] = AfterRun(Found.AddMinutes(2));
        Assert.Empty(await BehindAsync(_b.Sheet, March));

        CalculationFreshness AfterRun(DateTime startedAt) => Fresh() with
        {
            ApprovedSheets = [_a.Sheet],
            RunStartedAt = startedAt,
            RunOfDocument = true,
            NumbersSince = NumbersSince.AfterDocument(previous: null, startedAt, [_a.Sheet]),
        };
    }

    /// <summary>
    /// The original of B is approved in January, and a run wrote its total after the number of February had become new. The copy of B has a total of its
    /// own, which that run did not write: submitted before, it still holds the old number, and the approval of the copy is told so.
    /// </summary>
    /// <remarks>Mutation: <c>FollowsOpenMonths</c> takes the sheet of the copy for its original - the copy is approved with the old total.</remarks>
    [Fact]
    public async Task A_total_written_for_the_approved_original_is_not_the_one_of_its_copy()
    {
        Reads(_b.Sum, _a.M02);
        _months[February] = Lost(_a);
        _submitted[(_a.Sheet, February)] = new(Found.AddMinutes(1), Found.AddMinutes(1));
        _submitted[(_b.Sheet, January)] = new(Found.AddMinutes(-1), Found.AddMinutes(-1));
        _months[January] = Fresh() with
        {
            ApprovedSheets = [_b.Sheet],
            RunStartedAt = Found.AddMinutes(2),
            RunOfDocument = true,
            NumbersSince = NumbersSince.AfterDocument(previous: null, Found.AddMinutes(2), [_b.Sheet]),
        };

        Assert.Same(OldNumbersRead.Causes.None, await CausesAsync(_b.Sheet, January));

        var ofCopy = await new OldNumbersRead(
                _methodologies, _versions, _snapshot, Version, Document, January, _periods, yearLayout: true, asked: _months[January],
                workflow: _workflow, readerCopy: (_b.Sheet, 7))
            .CausesAsync(_b.Sheet, CancellationToken.None);
        Assert.Equal((_a.Sheet, February, Found), Assert.Single(ofCopy.Lost));
    }

    /// <summary>The project begins in February: the numbers of the year are kept there.</summary>
    [Fact]
    public async Task The_first_month_is_the_first_one_of_the_project()
    {
        _firstMonth = February;
        Reads(_b.M03, _a.Sum);
        _months[February] = Lost(_a);

        Assert.Equal([February], await BehindAsync(_b.Sheet, March));
    }

    /// <summary>
    /// The price of an up-to-date year: which months there are and whether a formula is behind in any of them, one command each, however many sheets are asked.
    /// </summary>
    [Fact]
    public async Task An_up_to_date_year_costs_two_commands_for_all_sheets()
    {
        Reads(_b.M03, _a.Sum);
        Reads(_a.M03, _b.M02);
        var question = Question(March);

        Assert.Empty(await question.MonthsBehindAsync(_b.Sheet, CancellationToken.None));
        Assert.Empty(await question.MonthsBehindAsync(_a.Sheet, CancellationToken.None));

        Assert.Single(_methodologies.ReceivedCalls());
        await _methodologies.Received(1).NoFormulaIsBehindAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
        Assert.Single(_periods.ReceivedCalls());
        Assert.Empty(_workflow.ReceivedCalls());
        await _versions.DidNotReceiveWithAnyArgs().ListFormulasReadingRegistriesAsync(default, default!, default);
    }

    /// <summary>The Issues of a year ask month by month: the state of the months, read once for all of them, is not read again for each.</summary>
    [Fact]
    public async Task The_state_of_the_months_that_the_caller_has_is_not_read_again()
    {
        Reads(_b.M03, _a.Sum);
        var known = Enumerable.Range(January, 12).ToDictionary(m => m, m => m == January ? Lost(_a) : Fresh());
        var question = new OldNumbersRead(
            _methodologies, _versions, _snapshot, Version, Document, March, _periods, yearLayout: true, workflow: _workflow, known: known);

        Assert.Equal([January], await question.MonthsBehindAsync(_b.Sheet, CancellationToken.None));
        Assert.Empty(_methodologies.ReceivedCalls());
    }

    /// <summary>
    /// After a registry has changed every month of the year is behind. Only those that keep a number the sheets of the asked month hold, or one it is made
    /// of, can make it old: the state of the others is not read.
    /// </summary>
    /// <param name="month">The month that is asked.</param>
    /// <param name="asked">The months whose state is read; empty - the caller has the only one.</param>
    /// <remarks>Mutation: all months of the year are asked again - both cases red.</remarks>
    [Theory]
    [InlineData(March, new[] { January, February, March })]
    [InlineData(January, new int[0])]
    [Trait("Requirement", "F186")]
    public async Task Only_the_months_whose_numbers_are_read_are_asked(int month, int[] asked)
    {
        Reads(_b.M03, _a.M02);
        Reads(_b.Sum, _a.Sum);
        foreach (var changed in Enumerable.Range(January, 12))
        {
            _months[changed] = Changed(_a);
        }

        Assert.Equal([January], await BehindAsync(_b.Sheet, month));

        var read = _methodologies.ReceivedCalls().Select(c => c.GetArguments()[1]).Cast<IReadOnlyCollection<int>>().ToList();
        Assert.Equal(asked.Length == 0 ? 0 : 2, read.Count);
        Assert.All(read, months => Assert.Equal(asked, months.Order()));
    }

    /// <summary>
    /// The total that January keeps on sheet A is made of May of sheet B, and that of February of sheet D. Only February changed: it is found through the two
    /// other months and sheets, from every month that shows the total, and it is the only cause that is named.
    /// </summary>
    /// <param name="month">The month that is asked.</param>
    /// <remarks>Mutation: only what the numbers of the month read themselves is asked, not what that is made of - both cases red.</remarks>
    [Theory]
    [InlineData(January)]
    [InlineData(March)]
    [Trait("Requirement", "F186")]
    public async Task An_old_number_is_found_through_two_other_months_and_sheets(int month)
    {
        Reads(_a.Sum, _b.M05);
        Reads(_b.M05, _d.M02);
        _months[February] = Lost(_d);

        Assert.Equal([February], await BehindAsync(_a.Sheet, month));
        Assert.Equal((_d.Sheet, February, Found), Assert.Single((await CausesAsync(_a.Sheet, month)).Lost));

        int[] read = month == January ? [January, February, May] : [January, February, March, May];
        var asked = _methodologies.ReceivedCalls().Select(c => c.GetArguments()[1]).Cast<IReadOnlyCollection<int>>().ToList();
        Assert.All(asked, months => Assert.Equal(read, months.Order()));
        Assert.NotEmpty(asked);
    }

    /// <summary>
    /// Small random years: the months that are left out make no difference. The answer is worked out here a second time, over all numbers of the year and
    /// all its months: those lost numbers count that a number of the sheet is made of, step by step.
    /// </summary>
    /// <remarks>
    /// Numbers read only numbers that come before them in a random order, so none is made of itself. Mutations, each red: months are not followed past the
    /// first number that is read; the first month is left out of what February to December ask.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "F186")]
    public async Task The_months_that_are_not_asked_make_no_difference()
    {
        SheetOfYear[] sheets = [_a, _b, _d];
        var numbers = sheets.SelectMany(s => s.Numbers.Select(n => (Sheet: s, n.Number, n.Month))).ToList();
        var answers = new HashSet<int>();
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            _reads.Clear();
            _months.Clear();
            var order = numbers.OrderBy(_ => random.Next()).ToList();
            var reads = Enumerable.Range(0, 18).Select(_ => (Reader: random.Next(1, order.Count), Read: random.Next(order.Count)))
                .Where(r => r.Read < r.Reader)
                .Distinct()
                .Select(r => (Reader: order[r.Reader], Read: order[r.Read]))
                .ToList();
            foreach (var (reader, read) in reads)
            {
                Reads(reader.Number, read.Number);
            }

            var lost = new HashSet<(SheetOfYear Sheet, int Month)>();
            for (var i = random.Next(1, 3); i > 0; i--)
            {
                var (sheet, _, month) = numbers[random.Next(numbers.Count)];
                lost.RemoveWhere(l => l.Month == month);
                lost.Add((sheet, month));
                _months[month] = Lost(sheet);
            }

            foreach (var asked in new[] { January, February, March, May })
            {
                foreach (var sheet in sheets)
                {
                    var expected = Expected(sheet, asked).Order().ToList();
                    answers.UnionWith(expected);
                    var behind = await BehindAsync(sheet.Sheet, asked);
                    Assert.True(
                        expected.SequenceEqual(behind),
                        $"graph {seed}, sheet {sheet.Sheet} in {asked}: expected {string.Join(", ", expected)}, found {string.Join(", ", behind)}");
                }
            }

            // The submission calculates the numbers of the sheet that this month keeps; everything else is read as it is stored.
            HashSet<int> Expected(SheetOfYear sheet, int asked)
            {
                var own = numbers.Where(n => n.Sheet == sheet && (n.Month == asked || n.Number == sheet.Sum)).ToList();
                var next = new Queue<(SheetOfYear Sheet, Number Number, int Month)>(
                    own.Where(n => n.Month == asked).SelectMany(n => ReadOf(n.Number)).Concat(own).Where(n => n.Sheet != sheet || n.Month != asked));
                var seen = new HashSet<Number>();
                var months = new HashSet<int>();
                while (next.TryDequeue(out var number))
                {
                    if (!seen.Add(number.Number))
                    {
                        continue;
                    }

                    if (lost.Contains((number.Sheet, number.Month)))
                    {
                        months.Add(number.Month);
                    }

                    foreach (var read in ReadOf(number.Number))
                    {
                        next.Enqueue(read);
                    }
                }

                return months;
            }

            IEnumerable<(SheetOfYear Sheet, Number Number, int Month)> ReadOf(Number number)
                => reads.Where(r => r.Reader.Number == number).Select(r => r.Read);
        }

        Assert.Equal([January, February, March, May], answers.Order());
    }

    /// <summary>
    /// SUM of A is made of February and kept by the approved January. That January and February are approved does not end it while a later month is open:
    /// the other months are asked then, and only then.
    /// </summary>
    /// <param name="approved">The last approved month of the sheet.</param>
    /// <param name="old">Whether the total is old.</param>
    /// <remarks>Mutation: the months that were not asked count as open - the second case red; as approved - the first one.</remarks>
    [Theory]
    [InlineData(202611, true)]
    [InlineData(202612, false)]
    [Trait("Requirement", "F186")]
    public async Task A_total_of_an_approved_first_month_asks_whether_any_other_month_is_open(int approved, bool old)
    {
        Reads(_a.Sum, _a.M02);
        Reads(_b.M01, _a.Sum);
        foreach (var month in Enumerable.Range(January, approved - January + 1))
        {
            _months[month] = (month == January ? Lost(_a) : Fresh()) with { ApprovedSheets = [_a.Sheet] };
        }

        int[] behind = old ? [January] : [];
        Assert.Equal(behind, await BehindAsync(_b.Sheet, January));
    }

    /// <summary>
    /// L1 of F186: January has approved sheets for most of the year. What the other months are asked for then is whether they are approved, together with
    /// the submissions that are read anyway, and only if an approved sheet of January holds a number made of months.
    /// </summary>
    /// <param name="madeOfMonths">SUM of the approved sheet is made of months.</param>
    /// <remarks>Mutations: the freshness of the other months is asked - both cases red; the kind of the numbers isn't looked at - the first one.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "F186")]
    public async Task An_approved_sheet_of_the_first_month_does_not_ask_how_fresh_the_other_months_are(bool madeOfMonths)
    {
        Reads(_b.M03, _a.Sum);
        Reads(_a.Sum, madeOfMonths ? _a.M02 : _b.Sum);
        foreach (var changed in Enumerable.Range(January, 12))
        {
            _months[changed] = Changed(_a);
        }

        _months[January] = _months[January] with { ApprovedSheets = [_a.Sheet] };
        await BehindAsync(_b.Sheet, March);

        int[] read = madeOfMonths ? [January, February, March] : [January, March];
        var asked = _methodologies.ReceivedCalls().Select(c => c.GetArguments()[1]).Cast<IReadOnlyCollection<int>>().ToList();
        Assert.Equal(2, asked.Count);
        Assert.All(asked, months => Assert.Equal(read, months.Order()));
        var submissions = Assert.IsAssignableFrom<IReadOnlyCollection<int>>(Assert.Single(_workflow.ReceivedCalls()).GetArguments()[1]);
        Assert.Equal(madeOfMonths ? Enumerable.Range(January, 12) : read, submissions.Order());
    }

    /// <summary>The submissions of the test, and one long ago for each sheet that is approved in <see cref="_months"/>: nobody approves what was not submitted.</summary>
    private Dictionary<(int SheetDefId, int PeriodKey), SubmissionMoments> SubmissionsOf(IReadOnlyCollection<int> months)
    {
        var all = new Dictionary<(int SheetDefId, int PeriodKey), SubmissionMoments>(_submitted);
        foreach (var (month, state) in _months)
        {
            foreach (var sheet in state.ApprovedSheets)
            {
                all.TryAdd((sheet, month), new(Found.AddDays(-30), Found.AddDays(-30), Approved: true));
            }
        }

        return all.Where(s => months.Contains(s.Key.PeriodKey)).ToDictionary();
    }

    private static CalculationFreshness Fresh() => new(null, null);

    private static CalculationFreshness Lost(SheetOfYear sheet) => LostTable(sheet.Sum.Table);

    private static CalculationFreshness LostTable(int table)
        => Fresh() with { LostFormulaTables = new Dictionary<int, DateTime> { [table] = Found } };

    private static CalculationFreshness Changed(SheetOfYear sheet)
        => new(null, null, ["R1"]) { FormulaRegistries = [new ChangedFormulaRegistry("R1", sheet.Sum.Table)] };

    private OldNumbersRead Question(int month)
        => new(
            _methodologies, _versions, _snapshot, Version, Document, month, _periods, yearLayout: true,
            asked: _months.GetValueOrDefault(month) ?? Fresh(), workflow: _workflow);

    private Task<IReadOnlyList<int>> BehindAsync(int sheet, int month) => Question(month).MonthsBehindAsync(sheet, CancellationToken.None);

    private Task<OldNumbersRead.Causes> CausesAsync(int sheet, int month) => Question(month).CausesAsync(sheet, CancellationToken.None);

    /// <summary>A formula reads a cell of its own month as it is written: which month keeps it, the column says.</summary>
    private void Reads(Number reader, Number read)
        => _reads.Add(FormulaDependency.ForFormula(
            reader.Formula, dependsOnKind: 0, read.Table, rowKey: null, read.Column, filterJson: null, periodOffset: null, _reads.Count));

    private sealed record Number(int Table, int Column, int Formula);

    private sealed record SheetOfYear(int Sheet, Number M01, Number M02, Number M03, Number Sum, Number M05)
    {
        /// <summary>Every number and the month that keeps it.</summary>
        public IReadOnlyList<(Number Number, int Month)> Numbers => [(M01, January), (M02, February), (M03, March), (M05, May), (Sum, January)];
    }
}
