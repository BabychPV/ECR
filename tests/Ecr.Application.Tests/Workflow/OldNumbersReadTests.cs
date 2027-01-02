// tests/Ecr.Application.Tests/Workflow/OldNumbersReadTests.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Workflow;

/// <summary>
/// Which months have to be recalculated before a sheet holds no old number: sheet A reads a registry, B reads A, C reads B. Each test says
/// how the months are read.
/// </summary>
[Trait("Requirement", "F59")]
public sealed class OldNumbersReadTests
{
    private const int Version = 1;
    private const long Document = 7;
    private const int March = 202603;
    private const byte Cell = 0;
    private const byte Header = 1;
    private static readonly DateTime Found = new(2026, 3, 5, 10, 0, 0, DateTimeKind.Utc);
    private const byte CrossPeriod = 3;
    private const byte NumberedMonth = 5;

    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IWorkflowStore _workflow = Substitute.For<IWorkflowStore>();
    private readonly Dictionary<(int SheetDefId, int PeriodKey), SubmissionMoments> _submitted = [];
    private readonly Dictionary<int, CalculationFreshness> _months = [];
    private readonly List<FormulaDependency> _reads = [];
    private readonly TemplateVersionSnapshot _snapshot;
    private readonly (int Sheet, int Table, int Column, int Formula) _a;
    private readonly (int Sheet, int Table, int Column, int Formula) _b;
    private readonly (int Sheet, int Table, int Column, int Formula) _c;
    private readonly (int Sheet, int Table, int Column, int Formula) _d;
    private readonly (int Sheet, int Table, int Column, int Formula) _named;

    public OldNumbersReadTests()
    {
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        (_a, _b, _c, _d) = (Sheet("A"), Sheet("B"), Sheet("C"), Sheet("D"));
        _named = Sheet("N", "IF(SHEETNAME() = 'X', 2, 1)");
        _snapshot = builder.Build();
        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(_ => [.. _reads]);
        _versions.ListFormulasReadingRegistriesAsync(Version, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DateTime> { [_a.Formula] = Found });
        _workflow.GetSubmissionMomentsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>(), Arg.Any<long?>()).Returns(_ => _submitted);
        _methodologies.GetCalculationFreshnessAsync(Document, March, null, Arg.Any<CancellationToken>())
            .Returns(_ => _months.GetValueOrDefault(March) ?? Fresh());
        _methodologies.GetCalculationFreshnessManyAsync(
                Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Is<IReadOnlyCollection<int>?>(t => t == null), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<IReadOnlyCollection<int>>(1).ToDictionary(m => m, m => _months.GetValueOrDefault(m) ?? Fresh()));
        Closed();

        (int, int, int, int) Sheet(string code, string expression = "1")
        {
            var sheet = builder.Sheet(code);
            var table = builder.Table(sheet, "T" + code, TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
            var column = builder.Column(table, "OUT", CellDataType.Formula);
            return (sheet.Id, table.Id, column.Id, builder.Formula(table, expression, FormulaScope.Column, column).Id);
        }
    }

    [Fact]
    public async Task Old_number_two_sheets_away_is_found()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Changed();

        Assert.Equal([March], await BehindAsync(_c.Sheet));
        Assert.Empty(await BehindAsync(_a.Sheet)); // Its own submission calculates it.
    }

    /// <summary>The number of A was kept for an approved later month: no recalculation renews it, so it holds none of its readers.</summary>
    /// <param name="kept">Otherwise the table was not calculated since the registry changed.</param>
    /// <param name="behind">The month has to be calculated first.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Requirement", "F419")]
    public async Task A_number_kept_for_an_approved_month_holds_no_reader(bool kept, bool behind)
    {
        Reads(_b, _a, Cell);
        _months[March] = Since(new ChangedFormulaRegistry("R1", _a.Table, IsKept: kept));

        Assert.Equal(behind ? [March] : [], await BehindAsync(_b.Sheet));
    }

    /// <summary>
    /// The change of the header marks the month, not a sheet: only what reads the header is old, and what reads that, step by step. Sheet D reads
    /// a number of C that has nothing to do with the header.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F122")]
    public async Task After_a_change_of_the_header_only_the_readers_of_the_header_and_what_reads_them_are_old()
    {
        ReadsHeader(_a);
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Fresh() with { HeaderChangedAt = Found };
        Assert.Equal([March], await BehindAsync(_b.Sheet));
        Assert.Equal([March], await BehindAsync(_c.Sheet));
        Assert.Empty(await BehindAsync(_a.Sheet)); // Its own submission calculates it.

        var causes = await Question().CausesAsync(_c.Sheet, CancellationToken.None);
        Assert.Equal((_a.Sheet, March, Found, CellChangeOrigins.HeaderChanged), Assert.Single(causes.Changed));
        Assert.Empty(causes.Lost);
        Assert.Empty(causes.Formulas);

        _reads.Clear();
        ReadsHeader(_a);
        Reads(_d, _c, Cell);
        Assert.Empty(await BehindAsync(_d.Sheet));
        Assert.Equal(OldNumbersRead.Causes.None, await Question().CausesAsync(_d.Sheet, CancellationToken.None));
    }

    /// <summary>Sheet N shows its name and is renamed: only what reads it is old. A sheet with such a formula that was not renamed is not a cause.</summary>
    [Fact]
    [Trait("Requirement", "sweep-B1")]
    public async Task After_a_sheet_is_renamed_only_the_readers_of_its_name_are_old()
    {
        Reads(_b, _named, Cell);
        Reads(_c, _b, Cell);
        Reads(_d, _a, Cell);
        _months[March] = Fresh() with { RenamedSheetTables = new Dictionary<int, DateTime> { [_named.Table] = Found } };
        Assert.Equal([March], await BehindAsync(_c.Sheet));
        Assert.Empty(await BehindAsync(_d.Sheet));
        Assert.Empty(await BehindAsync(_named.Sheet)); // Its own submission calculates it.
        var causes = await Question().CausesAsync(_c.Sheet, CancellationToken.None);
        Assert.Equal((_named.Sheet, March, Found, CellChangeOrigins.SheetNameChanged), Assert.Single(causes.Changed));

        _submitted[(_named.Sheet, March)] = At(Found.AddMinutes(1));
        Assert.Empty(await BehindAsync(_b.Sheet));
        Assert.Equal([March], await BehindAsync(_c.Sheet)); // B still has the number of before.

        _submitted.Clear();
        _months[March] = Fresh() with { RenamedSheetTables = new Dictionary<int, DateTime> { [_a.Table] = Found } };
        Assert.Empty(await BehindAsync(_b.Sheet));
        Assert.Empty(await BehindAsync(_d.Sheet));
    }

    /// <summary>Sheet A was submitted after the change of the header: its number is new. B, submitted after that, has read it; before, it has not.</summary>
    [Fact]
    [Trait("Requirement", "F122")]
    public async Task A_sheet_submitted_after_the_change_of_the_header_holds_nobody()
    {
        ReadsHeader(_a);
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Fresh() with { HeaderChangedAt = Found };
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(1));
        Assert.Empty(await BehindAsync(_b.Sheet));
        Assert.Equal([March], await BehindAsync(_c.Sheet)); // B still has the number of before.

        _submitted[(_b.Sheet, March)] = At(Found.AddMinutes(2));
        Assert.Empty(await BehindAsync(_c.Sheet));
    }

    [Fact]
    public async Task Approved_sheet_keeps_its_number_and_hides_what_is_behind_it()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Changed() with { ApprovedSheets = [_b.Sheet] };
        Assert.Empty(await BehindAsync(_c.Sheet));

        _months[March] = Changed() with { ApprovedSheets = [_a.Sheet] };
        Assert.Empty(await BehindAsync(_c.Sheet));

        _months[March] = Changed() with { IncludedSheets = [_b.Sheet, _c.Sheet] };
        Assert.Empty(await BehindAsync(_c.Sheet));
    }

    [Fact]
    public async Task The_months_to_recalculate_are_those_with_the_old_number_not_those_it_came_through()
    {
        // B sums up from month to month: its March reads its February, that one January, where A is old.
        Reads(_b, _a, Cell);
        Reads(_b, _b, CrossPeriod, -1);
        _months[202601] = Changed();

        Assert.Equal([202601], await BehindAsync(_b.Sheet));

        _months[202602] = Fresh() with { LostFormulaTables = new Dictionary<int, DateTime> { [_a.Table] = Found } };
        Assert.Equal([202601, 202602], await BehindAsync(_b.Sheet));
        var causes = await Question().CausesAsync(_b.Sheet, CancellationToken.None);
        Assert.Equal((_a.Sheet, 202602, Found), Assert.Single(causes.Lost));
        Assert.Equal([_a.Formula], causes.Formulas);
        Assert.Equal(["R1"], causes.Codes);

        // The number of an approved month stays, whatever is behind it.
        _months[202602] = Fresh() with { ApprovedSheets = [_b.Sheet] };
        Assert.Empty(await BehindAsync(_b.Sheet));
    }

    [Fact]
    public async Task Month_named_by_its_number_is_found_and_one_nobody_may_recalculate_is_not()
    {
        Reads(_b, _a, NumberedMonth, 1);
        _months[202601] = Changed();
        Assert.Equal([202601], await BehindAsync(_b.Sheet));

        Closed(202601);
        Assert.Equal([202601], await BehindAsync(_b.Sheet));

        Closed(202601, windowEnded: true);
        Assert.Empty(await BehindAsync(_b.Sheet));
    }

    [Fact]
    public async Task Year_layout_follows_no_read_of_another_month()
    {
        Reads(_b, _a, CrossPeriod, -1);
        _months[202602] = Changed();

        Assert.Equal([202602], await BehindAsync(_b.Sheet));
        Assert.Empty(await new OldNumbersRead(_methodologies, _versions, _snapshot, Version, Document, March, _periods, yearLayout: true)
            .MonthsBehindAsync(_b.Sheet, CancellationToken.None));
    }

    /// <summary>
    /// The price: nothing without a read elsewhere, one small command when nothing made a formula old, whatever the number of sheets and months. The state
    /// of the months is not read then: after an edit it was, for the whole year.
    /// </summary>
    [Fact]
    public async Task Up_to_date_document_costs_one_command_for_all_sheets()
    {
        Reads(_b, _b, Cell);
        Assert.Empty(await BehindAsync(_b.Sheet));
        Assert.Empty(_methodologies.ReceivedCalls());

        Reads(_b, _a, CrossPeriod, -1);
        Reads(_c, _b, CrossPeriod, -1);
        _methodologies.NoFormulaIsBehindAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(true);
        _methodologies.ClearReceivedCalls();
        var question = Question();
        Assert.Empty(await question.MonthsBehindAsync(_b.Sheet, CancellationToken.None));
        Assert.Empty(await question.MonthsBehindAsync(_c.Sheet, CancellationToken.None));

        Assert.Single(_methodologies.ReceivedCalls());
        await _methodologies.Received(1).NoFormulaIsBehindAsync(
            Document, Arg.Is<IReadOnlyCollection<int>>(m => m.SequenceEqual(new[] { 202601, 202602, March })), Arg.Any<CancellationToken>());
        await _versions.DidNotReceiveWithAnyArgs().ListFormulasReadingRegistriesAsync(default, default!, default);
        await _periods.DidNotReceiveWithAnyArgs().FindPeriodStatesAsync(default, default!, default);
        await _workflow.DidNotReceiveWithAnyArgs().GetSubmissionMomentsAsync(default, default!, default, default);
    }

    /// <summary>C reads B, B reads A, the registry of A changes at <see cref="Found"/>. A submission calculates only its own sheet.</summary>
    [Fact]
    public async Task A_sheet_submitted_after_the_change_is_new_and_what_read_it_before_is_old()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Changed();

        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(-1));
        Assert.Equal([March], await BehindAsync(_b.Sheet));

        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(5));
        Assert.Empty(await BehindAsync(_b.Sheet));
        Assert.Equal([March], await BehindAsync(_c.Sheet));

        // B was submitted between the change and the submission of A: it holds the old number of A.
        _submitted[(_b.Sheet, March)] = At(Found.AddMinutes(4));
        Assert.Equal([March], await BehindAsync(_c.Sheet));
        var causes = await Question().CausesAsync(_b.Sheet, CancellationToken.None);
        Assert.Equal([_a.Formula], causes.Formulas);

        _submitted[(_b.Sheet, March)] = At(Found.AddMinutes(6));
        Assert.Empty(await BehindAsync(_c.Sheet));
        Assert.Same(OldNumbersRead.Causes.None, await Question().CausesAsync(_b.Sheet, CancellationToken.None));
    }

    /// <summary>The registry of A changes while A is being submitted: the submission is later than the change, its numbers are not.</summary>
    [Fact]
    public async Task A_change_during_the_submission_leaves_its_numbers_old()
    {
        Reads(_b, _a, Cell);
        _months[March] = Changed();

        _submitted[(_a.Sheet, March)] = new(Found.AddMinutes(-1), Found.AddMinutes(1));
        Assert.Equal([March], await BehindAsync(_b.Sheet));
    }

    /// <summary>A began to calculate after the change and was done at +5; B began in between and could read only the old number of A.</summary>
    [Fact]
    public async Task What_was_calculated_during_the_submission_of_its_source_is_old()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Changed();

        _submitted[(_a.Sheet, March)] = new(Found.AddMinutes(1), Found.AddMinutes(5));
        _submitted[(_b.Sheet, March)] = new(Found.AddMinutes(3), Found.AddMinutes(6));
        Assert.Equal([March], await BehindAsync(_c.Sheet));
        Assert.Equal([_a.Formula], (await Question().CausesAsync(_b.Sheet, CancellationToken.None)).Formulas);
    }

    /// <summary>
    /// A formula of a sheet reads another one of the same sheet, which reads the registry. The submission began to calculate after the change, was done a minute
    /// later, and calculated both: what reads the second one elsewhere is held by nobody.
    /// </summary>
    [Fact]
    public async Task Formulas_of_one_sheet_that_read_each_other_are_new_with_its_submission()
    {
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = builder.Sheet("READ");
        var source = builder.Table(sheet, "T1", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        ColumnDef[] columns = [builder.Column(source, "X", CellDataType.Formula), builder.Column(source, "Y", CellDataType.Formula)];
        var ofRegistry = builder.Formula(source, "1", FormulaScope.Column, columns[0]);
        var ofFormula = builder.Formula(source, "1", FormulaScope.Column, columns[1]);
        var readerSheet = builder.Sheet("READER");
        var table = builder.Table(readerSheet, "T2", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        var reader = builder.Formula(table, "1", FormulaScope.Column, builder.Column(table, "OUT", CellDataType.Formula));
        _reads.Add(FormulaDependency.ForFormula(ofFormula.Id, Cell, source.Id, rowKey: null, columns[0].Id, filterJson: null, periodOffset: null, 0));
        _reads.Add(FormulaDependency.ForFormula(reader.Id, Cell, source.Id, rowKey: null, columns[1].Id, filterJson: null, periodOffset: null, 1));
        _versions.ListFormulasReadingRegistriesAsync(Version, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DateTime> { [ofRegistry.Id] = Found });
        _months[March] = Changed();
        _submitted[(sheet.Id, March)] = new(Found.AddMinutes(1), Found.AddMinutes(2));

        Assert.Empty(await new OldNumbersRead(_methodologies, _versions, builder.Build(), Version, Document, March, _periods, workflow: _workflow)
            .MonthsBehindAsync(readerSheet.Id, CancellationToken.None));
    }

    /// <summary>
    /// The registry has two readers, A and an approved sheet. The run after the change has calculated A; the approved sheet keeps its number, so the
    /// month stays marked for ever. That mark holds nobody.
    /// </summary>
    [Fact]
    public async Task A_change_that_only_an_approved_sheet_has_not_seen_holds_nobody()
    {
        Reads(_b, _a, Cell);
        _months[March] = Since(new ChangedFormulaRegistry("R1", _c.Table)) with { ApprovedSheets = [_c.Sheet] };

        Assert.Empty(await BehindAsync(_b.Sheet));
        Assert.Same(OldNumbersRead.Causes.None, await Question().CausesAsync(_b.Sheet, CancellationToken.None));
    }

    /// <summary>The number that is read has not been calculated since the change, whoever else reads the registry: refused as before.</summary>
    /// <remarks><paramref name="approved"/>: another reader is approved; <paramref name="ofMethodology"/>: a methodology has not seen another registry.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_source_not_calculated_since_the_change_holds_its_reader(bool approved, bool ofMethodology)
    {
        Reads(_b, _a, Cell);
        ChangedFormulaRegistry[] left = approved ? [new("R1", _a.Table), new("R1", _c.Table)] : [new("R1", _a.Table)];
        string[] codes = ofMethodology ? ["R1", "R2"] : ["R1"];
        _months[March] = new CalculationFreshness(null, null, codes)
        {
            RunStartedAt = Found.AddMinutes(1), FormulaRegistries = left, ApprovedSheets = approved ? [_c.Sheet] : [],
        };

        Assert.Equal([March], await BehindAsync(_b.Sheet));
        Assert.Equal([_a.Formula], (await Question().CausesAsync(_b.Sheet, CancellationToken.None)).Formulas);
    }

    /// <summary>
    /// The run took over the results of a methodology that reads the registry (its inputs are older than the run), but calculated every formula: the
    /// change is not seen by the methodology only, and a formula is not old for that.
    /// </summary>
    [Fact]
    public async Task A_registry_that_only_a_methodology_has_not_seen_makes_no_formula_old()
    {
        Reads(_b, _a, Cell);
        _months[March] = new CalculationFreshness(null, null, ["R1"]) { RunStartedAt = Found.AddMinutes(1) };

        Assert.Empty(await BehindAsync(_b.Sheet));
    }

    /// <summary>
    /// February is of an older template version: it names a table of that version. Which formula of this version stands for it is not known here, so any
    /// that reads the registry may be old there.
    /// </summary>
    [Fact]
    public async Task A_table_of_another_template_version_counts_for_the_whole_month()
    {
        const int tableOfOldVersion = 9001;
        Reads(_b, _a, CrossPeriod, -1);
        _months[202602] = Since(new ChangedFormulaRegistry("R1", tableOfOldVersion, SheetDefId: 9000));
        Assert.Equal([202602], await BehindAsync(_b.Sheet));

        // The sheet of that table is approved in February: no recalculation takes the mark away, and it must hold nobody.
        _months[202602] = _months[202602] with { ApprovedSheets = [9000] };
        Assert.Empty(await BehindAsync(_b.Sheet));
    }

    /// <summary>
    /// February is of an older template version, and after the change only one of its sheets was recalculated. The table that was left out is one of an
    /// approved sheet, which says nothing about the open ones. Once nothing is open there the run is not told any more, and February holds nobody.
    /// </summary>
    [Fact]
    public async Task A_run_of_one_sheet_in_an_open_month_of_another_template_version_holds_what_reads_the_month()
    {
        Reads(_b, _a, CrossPeriod, -1);
        var approvedD = Since(new ChangedFormulaRegistry("R1", 9001, SheetDefId: 9000)) with { ApprovedSheets = [9000] };
        _months[202602] = approvedD with { RegistriesBeforeSheetRun = ["R1"] };
        Assert.Equal([202602], await BehindAsync(_b.Sheet));

        _months[202602] = approvedD;
        Assert.Empty(await BehindAsync(_b.Sheet));
    }

    /// <summary>
    /// Only A reads the registry, and A was recalculated alone: no table is left out, yet B still holds what it read before, so C is held. Approved
    /// sheets keep their numbers, and nobody waits for them.
    /// </summary>
    [Fact]
    public async Task A_run_of_the_only_sheet_that_reads_the_registry_leaves_its_readers_old()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Fresh() with { RegistriesBeforeSheetRun = ["R1"] };
        Assert.Equal([March], await BehindAsync(_c.Sheet));
        Assert.Empty(await BehindAsync(_a.Sheet)); // Its own submission calculates it.
        Assert.Equal(["R1"], (await Question().CausesAsync(_c.Sheet, CancellationToken.None)).Codes);

        _months[March] = _months[March] with { ApprovedSheets = [_b.Sheet] };
        Assert.Empty(await BehindAsync(_c.Sheet));
    }

    /// <summary>The submissions in the order of the reads make the numbers new after a run of one sheet too: no refusal for good.</summary>
    [Fact]
    public async Task Submissions_one_after_the_other_end_the_refusal_after_a_run_of_one_sheet()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Fresh() with { RegistriesBeforeSheetRun = ["R1"] };
        Assert.Equal([March], await BehindAsync(_b.Sheet));

        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(5));
        Assert.Empty(await BehindAsync(_b.Sheet));
        Assert.Equal([March], await BehindAsync(_c.Sheet));

        _submitted[(_b.Sheet, March)] = At(Found.AddMinutes(6));
        Assert.Empty(await BehindAsync(_c.Sheet));
    }

    /// <summary>
    /// C reads B, B reads A. A is calculated anew by its submission after the change and then approved: B still holds what it read before, although B is
    /// open. The submission of B ends the refusal, and so does a run of the document: the month goes on naming A, which that run left out.
    /// </summary>
    /// <param name="afterRunOfOneSheet">A run of one sheet stands between the change and the submissions, so which sheets are old is not known.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_approved_source_submitted_after_the_change_leaves_its_readers_old(bool afterRunOfOneSheet)
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Since(new ChangedFormulaRegistry("R1", _a.Table)) with
        {
            ApprovedSheets = [_a.Sheet], RegistriesBeforeSheetRun = afterRunOfOneSheet ? ["R1"] : [],
        };
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(5));
        Assert.Equal([March], await BehindAsync(_c.Sheet));
        Assert.Equal([_a.Formula], (await Question().CausesAsync(_c.Sheet, CancellationToken.None)).Formulas);
        Assert.Empty(await BehindAsync(_b.Sheet)); // Its own submission takes the number of A.

        _submitted[(_b.Sheet, March)] = At(Found.AddMinutes(6));
        Assert.Empty(await BehindAsync(_c.Sheet));

        _submitted.Remove((_b.Sheet, March));
        _months[March] = _months[March] with { RunStartedAt = Found.AddMinutes(10), RegistriesBeforeSheetRun = [] };
        Assert.Empty(await BehindAsync(_c.Sheet));
    }

    /// <summary>
    /// A was submitted after the change while some registry was being saved, so nobody can tell whether the change is in its numbers, and then approved.
    /// B may hold the number of before, and nothing but B itself can still be calculated: C is held until that is done, and not longer. A change after
    /// the submission is in no number of A.
    /// </summary>
    [Fact]
    public async Task An_approved_source_submitted_while_a_registry_was_being_saved_leaves_its_readers_old()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Since(new ChangedFormulaRegistry("R1", _a.Table)) with { ApprovedSheets = [_a.Sheet] };
        _submitted[(_a.Sheet, March)] = new(SubmissionReadAt.BeforeAnyChange, Found.AddMinutes(5), Approved: true);
        Assert.Equal([March], await BehindAsync(_c.Sheet));
        Assert.Empty(await BehindAsync(_b.Sheet)); // Its own submission takes the number of A.

        _submitted[(_b.Sheet, March)] = At(Found.AddMinutes(6));
        Assert.Empty(await BehindAsync(_c.Sheet));

        _submitted.Remove((_b.Sheet, March));
        _months[March] = _months[March] with { RunStartedAt = Found.AddMinutes(10) };
        Assert.Empty(await BehindAsync(_c.Sheet));

        _months[March] = Since(new ChangedFormulaRegistry("R1", _a.Table)) with { ApprovedSheets = [_a.Sheet] };
        _submitted[(_a.Sheet, March)] = new(SubmissionReadAt.BeforeAnyChange, Found.AddMinutes(-5), Approved: true);
        Assert.Empty(await BehindAsync(_c.Sheet));
    }

    /// <summary>
    /// A was submitted before the change, recalculated alone after it, and approved: B holds the old number of A. A run of the document that calculated
    /// both ends it, and the next run of one sheet, after which nobody can tell what the one before it did, brings no refusal back.
    /// </summary>
    [Fact]
    public async Task An_approved_source_recalculated_alone_leaves_its_readers_old()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(-5));
        _months[March] = Fresh() with
        {
            ApprovedSheets = [_a.Sheet], RegistriesBeforeSheetRun = ["R1"], RunStartedAt = Found.AddMinutes(1), Sheets = Calculated(a: 1, b: -60),
        };
        Assert.Equal([March], await BehindAsync(_c.Sheet));

        _months[March] = Since(new ChangedFormulaRegistry("R1", _a.Table)) with
        {
            ApprovedSheets = [_a.Sheet], RunStartedAt = Found.AddMinutes(10), Sheets = Calculated(a: 1, b: 10),
        };
        Assert.Empty(await BehindAsync(_c.Sheet));

        _months[March] = _months[March] with { RunStartedAt = Found.AddMinutes(20), RegistriesBeforeSheetRun = ["R1"] };
        Assert.Empty(await BehindAsync(_c.Sheet));

        // The run of the document calculated A and B after the change, and only then A was submitted: the submission changed nothing.
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(12));
        _months[March] = _months[March] with { Sheets = Calculated(a: 10, b: 10) };
        Assert.Empty(await BehindAsync(_c.Sheet));

        SheetMoments? Calculated(int a, int b) => SheetMoments.ReadEntries($$"""{"{{_a.Sheet}}":"{{Text(a)}}","{{_b.Sheet}}":"{{Text(b)}}"}""");
    }

    /// <summary>
    /// B of March reads A of February, C reads B. The document was calculated at +4, A of February was submitted at +5, and at +10 only another sheet of March
    /// was calculated. That run says nothing about B, which holds the old number of A until a run of the document at +10.
    /// </summary>
    /// <param name="document">Minute of the last run of the document in March.</param>
    /// <param name="held">Whether C is held.</param>
    [Theory]
    [InlineData(4, true)]
    [InlineData(10, false)]
    public async Task A_run_of_another_sheet_does_not_make_the_reader_of_a_submitted_source_new(int document, bool held)
    {
        Reads(_b, _a, CrossPeriod, -1);
        Reads(_c, _b, Cell);
        _months[202602] = Since(new ChangedFormulaRegistry("R1", _a.Table));
        _submitted[(_a.Sheet, 202602)] = At(Found.AddMinutes(5));
        _months[March] = AfterRunOfAnotherSheet(at: 10, document);

        int[] expected = held ? [March] : [];
        Assert.Equal(expected, await BehindAsync(_c.Sheet));
        Assert.Empty(await BehindAsync(_b.Sheet)); // Its own submission takes the number of A.
    }

    /// <summary>
    /// A is submitted at +5 and approved, the run of the document at +10 gives B its number. A registry changes at +15 and another sheet is calculated alone at
    /// +20: whether B is new is known from the run before.
    /// </summary>
    [Fact]
    public async Task A_run_of_another_sheet_does_not_make_a_reader_old_that_the_document_has_calculated()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(5));
        _months[March] = AfterRunOfAnotherSheet(at: 20, document: 10) with { ApprovedSheets = [_a.Sheet], RegistriesBeforeSheetRun = ["R2"] };

        Assert.Empty(await BehindAsync(_c.Sheet));
    }

    /// <summary>
    /// A is approved after its submission at +5. The run at +10 is from before runs recorded since when every sheet holds its numbers, and tells only of a
    /// sheet with methodologies. One of the document calculated B all the same; one of another sheet says nothing about B.
    /// </summary>
    /// <param name="ofDocument">What the run was asked for.</param>
    /// <param name="approved">B is approved: the run may have left it out, but its number stays anyway.</param>
    /// <param name="held">Whether C is held.</param>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(null, false, true)]
    [InlineData(true, true, false)]
    public async Task A_run_of_the_document_from_before_the_record_has_calculated_every_open_sheet(bool? ofDocument, bool approved, bool held)
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(5));
        _months[March] = Since(new ChangedFormulaRegistry("R1", _a.Table)) with
        {
            ApprovedSheets = approved ? [_a.Sheet, _b.Sheet] : [_a.Sheet], RunStartedAt = Found.AddMinutes(10), RunOfDocument = ofDocument,
            Sheets = SheetMoments.ReadEntries($$"""{"9000":"{{Text(10)}}"}"""),
        };

        int[] expected = held ? [March] : [];
        Assert.Equal(expected, await BehindAsync(_c.Sheet));
    }

    /// <summary>A and then B were calculated alone after the change. Both are new, although the month as a whole is not.</summary>
    [Fact]
    public async Task What_runs_of_one_sheet_have_calculated_in_the_order_of_the_reads_is_not_old()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _months[March] = Fresh() with { RegistriesBeforeSheetRun = ["R1"], RunStartedAt = Found.AddMinutes(1), NumbersSince = Runs(a: 1, b: -60) };
        Assert.Empty(await BehindAsync(_b.Sheet));
        Assert.Equal([March], await BehindAsync(_c.Sheet));

        _months[March] = _months[March] with { RunStartedAt = Found.AddMinutes(2), NumbersSince = Runs(a: 1, b: 2) };
        Assert.Empty(await BehindAsync(_c.Sheet));
    }

    /// <summary>
    /// D reads C, C reads B, B reads A. A and then B were calculated alone after the change, so C holds the number B had before: D is held, and the person who
    /// approves C is told. A run of the document gives all of them their numbers at once.
    /// </summary>
    [Fact]
    public async Task What_reads_a_sheet_calculated_anew_holds_its_number_of_before()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        Reads(_d, _c, Cell);
        _submitted[(_c.Sheet, March)] = At(Found.AddMinutes(-3));
        _months[March] = Fresh() with { RegistriesBeforeSheetRun = ["R1"], RunStartedAt = Found.AddMinutes(2), NumbersSince = Runs(a: 1, b: 2) };
        Assert.Equal([March], await BehindAsync(_d.Sheet));
        Assert.Equal([_a.Formula], (await Question().CausesAsync(_c.Sheet, CancellationToken.None)).Formulas);

        _months[March] = AfterRunOfAnotherSheet(at: 20, document: 10) with { RegistriesBeforeSheetRun = ["R2"] };
        Assert.Empty(await BehindAsync(_d.Sheet));
        Assert.Same(OldNumbersRead.Causes.None, await Question().CausesAsync(_c.Sheet, CancellationToken.None));
    }

    /// <summary>
    /// The document was calculated after the change, and then B alone once more. B got its new number with the document, as C did: the second calculation of B
    /// makes nobody old.
    /// </summary>
    [Fact]
    public async Task A_sheet_calculated_once_more_alone_does_not_make_its_readers_old()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        Reads(_d, _c, Cell);
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(5));
        _months[March] = Fresh() with
        {
            ApprovedSheets = [_a.Sheet], RegistriesBeforeSheetRun = ["R2"], RunStartedAt = Found.AddMinutes(20),
            NumbersSince = NumbersSince.ReadEntries($$"""{"document":"{{Text(10)}}","whole":"{{Text(10)}}","{{_b.Sheet}}":"{{Text(20)}}"}"""),
        };

        Assert.Empty(await BehindAsync(_d.Sheet));
    }

    private NumbersSince? Runs(int a, int b)
        => NumbersSince.ReadEntries($$"""{"document":"{{Text(-60)}}","whole":"{{Text(-60)}}","{{_a.Sheet}}":"{{Text(a)}}","{{_b.Sheet}}":"{{Text(b)}}"}""");

    /// <summary>
    /// A and B are submitted, the registry changes, then A is calculated alone and approved. B was submitted after A, but before A got its new number: the
    /// person who approves B is told. The approval of A may also have no submission that is known.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_approval_is_told_of_a_source_recalculated_after_the_submission(bool submissionKnown)
    {
        Reads(_b, _a, Cell);
        _submitted[(_b.Sheet, March)] = At(Found.AddMinutes(-3));
        if (submissionKnown)
        {
            _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(-5));
        }

        _months[March] = Fresh() with
        {
            ApprovedSheets = [_a.Sheet], RegistriesBeforeSheetRun = ["R1"], RunStartedAt = Found.AddMinutes(1),
            Sheets = SheetMoments.ReadEntries($$"""{"{{_a.Sheet}}":"{{Text(1)}}","{{_b.Sheet}}":"{{Text(-60)}}"}"""),
        };

        Assert.Equal([_a.Formula], (await Question().CausesAsync(_b.Sheet, CancellationToken.None)).Formulas);
    }

    /// <summary>
    /// A of February has its new number since it was submitted and is approved, B and C are of March and read it one after the other. Nothing is to be done in
    /// February: the month to recalculate is the one in which the old number is.
    /// </summary>
    [Fact]
    public async Task The_month_to_recalculate_is_the_one_of_the_reader_when_its_source_is_new()
    {
        Reads(_b, _a, CrossPeriod, -1);
        Reads(_c, _b, Cell);
        _months[202602] = Since(new ChangedFormulaRegistry("R1", _a.Table)) with { ApprovedSheets = [_a.Sheet] };
        _submitted[(_a.Sheet, 202602)] = At(Found.AddMinutes(5));

        Assert.Equal([March], await BehindAsync(_c.Sheet));
    }

    /// <summary>
    /// A got its number twice: from a run at +1, after the change of the registry, and from its submission at +8, after a lost job was found at +7. B was
    /// calculated in between, so it has seen the first one only.
    /// </summary>
    [Fact]
    public async Task A_source_that_became_new_twice_leaves_a_reader_from_in_between_old()
    {
        Reads(_b, _a, Cell);
        Reads(_c, _b, Cell);
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(8));
        _months[March] = Fresh() with
        {
            ApprovedSheets = [_a.Sheet], RegistriesBeforeSheetRun = ["R1"], RunStartedAt = Found.AddMinutes(2),
            LostFormulaTables = new Dictionary<int, DateTime> { [_a.Table] = Found.AddMinutes(7) },
            Sheets = SheetMoments.ReadEntries($$"""{"{{_a.Sheet}}":"{{Text(1)}}","{{_b.Sheet}}":"{{Text(2)}}"}"""),
        };

        Assert.Equal([March], await BehindAsync(_c.Sheet));
    }

    /// <summary>
    /// B reads A and C, C reads B, A reads B: every sheet waits for another one, so no order of submissions makes the numbers new. All are held until
    /// the month is recalculated, and then none, also when an approved sheet keeps the month marked.
    /// </summary>
    [Fact]
    public async Task Sheets_that_read_each_other_are_held_until_a_recalculation_and_not_longer()
    {
        Reads(_b, _a, Cell);
        Reads(_b, _c, Cell);
        Reads(_c, _b, Cell);
        Reads(_a, _b, Cell);
        int[] all = [_a.Sheet, _b.Sheet, _c.Sheet];
        await ExpectAsync(March, Changed());
        await ExpectAsync(March, Fresh() with { RegistriesBeforeSheetRun = ["R1"] });
        await ExpectAsync(March, Since(new ChangedFormulaRegistry("R1", _a.Table)));

        // A and B were calculated by their submissions, one after the other: B still took the number of C, made from the old one of B.
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(5));
        _submitted[(_b.Sheet, March)] = At(Found.AddMinutes(6));
        await ExpectAsync(March, Since(new ChangedFormulaRegistry("R1", _a.Table)));

        const int approvedElsewhere = 9000;
        await ExpectAsync(null, Fresh());
        await ExpectAsync(null, Since(new ChangedFormulaRegistry("R1", 9001, SheetDefId: approvedElsewhere)) with { ApprovedSheets = [approvedElsewhere] });

        async Task ExpectAsync(int? behind, CalculationFreshness month)
        {
            _months[March] = month;
            int[] expected = behind is null ? [] : [behind.Value];
            foreach (var sheet in all)
            {
                Assert.Equal(expected, await BehindAsync(sheet));
            }
        }
    }

    /// <summary>A sheet reads the original of another sheet: a copy that was left out says nothing about that number.</summary>
    [Fact]
    public async Task A_change_that_only_a_copy_of_the_source_has_not_seen_holds_nobody()
    {
        Reads(_b, _a, Cell);
        _months[March] = Since(new ChangedFormulaRegistry("R1", _a.Table, SheetCopyId: 7));
        Assert.Empty(await BehindAsync(_b.Sheet));

        _months[March] = Since(new ChangedFormulaRegistry("R1", _a.Table));
        Assert.Equal([March], await BehindAsync(_b.Sheet));
    }

    [Fact]
    public async Task Approved_reader_holds_no_old_number()
    {
        Reads(_b, _a, Cell);
        _months[March] = Changed() with { ApprovedSheets = [_b.Sheet] };

        Assert.Empty(await BehindAsync(_b.Sheet));
    }

    /// <summary>The original is approved, its copy is not: the copy is still asked about the numbers it reads.</summary>
    [Fact]
    public async Task Approved_original_does_not_speak_for_its_copy()
    {
        Reads(_b, _a, Cell);
        _months[March] = Changed() with { ApprovedSheets = [_b.Sheet] };

        Assert.Equal([March], await new OldNumbersRead(
                _methodologies, _versions, _snapshot, Version, Document, March, _periods, workflow: _workflow, readerCopy: (_b.Sheet, 7))
            .MonthsBehindAsync(_b.Sheet, CancellationToken.None));
        await _workflow.Received(1).GetSubmissionMomentsAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>(), 7);
    }

    /// <summary>
    /// The copy reads its own number of the month before. Nobody can make an approved number new, so it holds nobody; the approval of the original says
    /// nothing about the copy. The other way round, the approved copy does not speak for the original.
    /// </summary>
    /// <param name="copyApproved">The copy is approved in the month before.</param>
    /// <param name="originalApproved">The original is.</param>
    /// <param name="named">The month names the table of the copy; otherwise only the copy, and any formula that reads the registry may be old.</param>
    /// <param name="held">Whether the later month of the copy is held.</param>
    [Theory]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, true)]
    public async Task Approval_of_the_copy_itself_decides_whether_its_old_number_holds_its_later_month(
        bool copyApproved, bool originalApproved, bool named, bool held)
    {
        const int before = 202602;
        Reads(_a, _a, CrossPeriod, -1);
        _months[before] = Since(named ? new ChangedFormulaRegistry("R1", _a.Table, SheetCopyId: 7) : new ChangedFormulaRegistry("R1", TableDefId: null, SheetCopyId: 7, _a.Sheet))
            with { ApprovedSheets = originalApproved ? [_a.Sheet] : [] };
        _submitted[(_a.Sheet, before)] = At(Found.AddMinutes(-1)) with { Approved = copyApproved };

        int[] expected = held ? [before] : [];
        Assert.Equal(expected, await new OldNumbersRead(
                _methodologies, _versions, _snapshot, Version, Document, March, _periods, workflow: _workflow, readerCopy: (_a.Sheet, 7))
            .MonthsBehindAsync(_a.Sheet, CancellationToken.None));
    }

    [Fact]
    public async Task Job_lost_after_the_submission_of_the_sheet_itself_is_a_cause_for_the_approval_only()
    {
        _months[March] = Fresh() with { LostFormulaTables = new Dictionary<int, DateTime> { [_a.Table] = Found } };
        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(-1));
        Assert.Equal((_a.Sheet, March, Found), Assert.Single((await OwnCausesAsync()).Lost));
        Assert.Empty(await BehindAsync(_a.Sheet));

        _submitted[(_a.Sheet, March)] = At(Found.AddMinutes(1));
        Assert.Same(OldNumbersRead.Causes.None, await OwnCausesAsync());

        Task<OldNumbersRead.Causes> OwnCausesAsync()
            => new OldNumbersRead(_methodologies, _versions, _snapshot, Version, Document, March, _periods, asked: _months[March], workflow: _workflow)
                .CausesAsync(_a.Sheet, CancellationToken.None);
    }

    /// <summary>
    /// After a move "from month" February stands on another version of the template, and its lost job names a table of that version. The number of A that B
    /// reads there may be old. A table of an unknown sheet may be of any; a recalculation of the month takes the mark away.
    /// </summary>
    [Fact]
    public async Task A_lost_job_of_a_month_on_another_template_version_is_a_cause()
    {
        const int february = 202602;
        const int ofAnotherVersion = 9000;
        Reads(_b, _a, CrossPeriod, -1);
        _months[february] = Fresh() with { LostFormulaTables = new Dictionary<int, DateTime> { [ofAnotherVersion] = Found } };
        Assert.Equal([february], await BehindAsync(_b.Sheet));

        _submitted[(_a.Sheet, february)] = At(Found.AddMinutes(1));
        Assert.Empty(await BehindAsync(_b.Sheet));
    }

    /// <summary>
    /// A sheet was renamed, and the month before stands on another version of the template: its mark names a table that the version of the reader does not
    /// have. What reads the number made from the name there is old; a sheet without such a formula holds nobody.
    /// </summary>
    /// <remarks>Mutation: the tables of <c>RenamedSheetTables</c> that this version does not have are passed over - B is submitted with the old number.</remarks>
    [Fact]
    [Trait("Finding", "B23-54")]
    public async Task A_sheet_renamed_in_a_month_on_another_template_version_is_a_cause()
    {
        const int february = 202602;
        const int ofAnotherVersion = 9000;
        Reads(_b, _named, CrossPeriod, -1);
        Reads(_d, _a, CrossPeriod, -1);
        _months[february] = Fresh() with { RenamedSheetTables = new Dictionary<int, DateTime> { [ofAnotherVersion] = Found } };
        Assert.Equal([february], await BehindAsync(_b.Sheet));
        Assert.Empty(await BehindAsync(_d.Sheet));
        var causes = await Question().CausesAsync(_b.Sheet, CancellationToken.None);
        Assert.Equal((_named.Sheet, february, Found, CellChangeOrigins.SheetNameChanged), Assert.Single(causes.Changed));

        _submitted[(_named.Sheet, february)] = At(Found.AddMinutes(1));
        Assert.Empty(await BehindAsync(_b.Sheet));
    }

    /// <summary>
    /// The same with the list of the sheets the document has. Every month names them by the ids of its own version, so the list of the month that is read has
    /// none of the sheets of the reader, and they are in the document all the same. Which of them it does not have, the month of the reader says.
    /// </summary>
    /// <param name="readerIsMoved">
    /// The reader stands on the new version and the month it reads on the old one; otherwise the other way round.
    /// </param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lost_job_on_another_template_version_is_a_cause_with_the_list_of_the_sheets_too(bool readerIsMoved)
    {
        const int ofAnotherVersion = 9000;
        var read = readerIsMoved ? March - 1 : March + 1;
        Reads(_b, _a, CrossPeriod, readerIsMoved ? (short)-1 : (short)1);
        _months[March] = Fresh() with { IncludedSheets = [_a.Sheet, _b.Sheet] };
        _months[read] = Fresh() with
        {
            IncludedSheets = [9001, 9002],
            LostFormulaTables = new Dictionary<int, DateTime> { [ofAnotherVersion] = Found },
        };

        Assert.Equal([read], await BehindAsync(_b.Sheet));

        _months[March] = Fresh() with { IncludedSheets = [_b.Sheet] };
        Assert.Empty(await BehindAsync(_b.Sheet));
    }

    /// <summary>
    /// The month on the other template version is approved as a whole: nothing in it may be calculated any more, so its numbers stay and nobody is told to
    /// recalculate it. With one open sheet a recalculation takes the mark away, and until then the number may be old.
    /// </summary>
    /// <param name="approved">The approved sheets of the month, by the ids of its version.</param>
    /// <param name="held">Whether the reader is held until that month is recalculated.</param>
    [Theory]
    [InlineData(new[] { 9001, 9002 }, false)]
    [InlineData(new[] { 9001 }, true)]
    public async Task A_lost_job_on_another_template_version_holds_nobody_once_its_month_is_approved_as_a_whole(int[] approved, bool held)
    {
        const int february = 202602;
        const int ofAnotherVersion = 9000;
        Reads(_b, _a, CrossPeriod, -1);
        _months[March] = Fresh() with { IncludedSheets = [_a.Sheet, _b.Sheet] };
        _months[february] = Fresh() with
        {
            IncludedSheets = [9001, 9002],
            ApprovedSheets = approved,
            LostFormulaTables = new Dictionary<int, DateTime> { [ofAnotherVersion] = Found },
        };

        int[] behind = held ? [february] : [];
        Assert.Equal(behind, await BehindAsync(_b.Sheet));
    }

    /// <summary>
    /// A table with a formula in each row, each reading the column of the table and another sheet: twice the rows cost twice the steps, not four times.
    /// Asked by the submission with nothing old, by the submission after a lost job, and by the approval after a lost job.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Cost_grows_with_the_rows_not_with_their_square(bool lost, bool approval)
    {
        var small = await StepsOfRowsAsync(100, lost, approval, readsTheMonthBefore: false);
        var large = await StepsOfRowsAsync(200, lost, approval, readsTheMonthBefore: false);

        Assert.InRange(small, 100, 1000);
        Assert.InRange(large, small + 1, 2 * small);
    }

    /// <summary>With nothing old the other eleven months cost one command, no steps for each of them.</summary>
    [Fact]
    public async Task Months_that_may_be_read_cost_no_steps_while_nothing_is_old()
    {
        var one = await StepsOfRowsAsync(100, lost: false, approval: false, readsTheMonthBefore: false);
        var all = await StepsOfRowsAsync(100, lost: false, approval: false, readsTheMonthBefore: true);

        Assert.InRange(all, one, one + 100); // The rows of the month before are read too: once, as those of this month.
    }

    /// <summary>
    /// A formula of a whole row writes to every column, and a read without a column takes every formula of the table; two named columns have to be the same.
    /// </summary>
    /// <param name="ofRow">The formula that is read belongs to a row, not to a column.</param>
    /// <param name="column">The column that is read: 0 - none is named, 1 - that of the formula, 2 - another one.</param>
    /// <param name="held">Whether the reader holds the old number.</param>
    [Theory]
    [InlineData(false, 0, true)]
    [InlineData(false, 1, true)]
    [InlineData(false, 2, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, true)]
    [InlineData(true, 2, true)]
    public async Task What_is_read_is_found_by_the_column(bool ofRow, int column, bool held)
    {
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        var source = builder.Table(builder.Sheet("READ"), "T1", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        ColumnDef[] columns = [builder.Column(source, "X", CellDataType.Formula), builder.Column(source, "Y", CellDataType.Formula)];
        var read = ofRow
            ? builder.Formula(source, "1", FormulaScope.Row, row: builder.Row(source, "R1"))
            : builder.Formula(source, "1", FormulaScope.Column, columns[0]);
        var sheet = builder.Sheet("READER");
        var table = builder.Table(sheet, "T2", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        var reader = builder.Formula(table, "1", FormulaScope.Column, builder.Column(table, "OUT", CellDataType.Formula));
        _reads.Add(FormulaDependency.ForFormula(
            reader.Id, Cell, source.Id, rowKey: null, column == 0 ? null : columns[column - 1].Id, filterJson: null, periodOffset: null, 0));
        _versions.ListFormulasReadingRegistriesAsync(Version, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, DateTime> { [read.Id] = Found });
        _months[March] = Changed();
        var question = new OldNumbersRead(_methodologies, _versions, builder.Build(), Version, Document, March, _periods, workflow: _workflow);

        int[] behind = held ? [March] : [];
        Assert.Equal(behind, await question.MonthsBehindAsync(sheet.Id, CancellationToken.None));
        int[] causes = held ? [read.Id] : [];
        Assert.Equal(causes, (await question.CausesAsync(sheet.Id, CancellationToken.None)).Formulas);
    }

    private async Task<long> StepsOfRowsAsync(int rows, bool lost, bool approval, bool readsTheMonthBefore)
    {
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        var (read, large) = (builder.Sheet("READ"), builder.Sheet("LARGE"));
        var (readTable, table) = (Table(read, "T1"), Table(large, "T2"));
        var (readColumn, column) = (builder.Column(readTable, "OUT", CellDataType.Formula), builder.Column(table, "OUT", CellDataType.Formula));
        builder.Formula(readTable, "1", FormulaScope.Column, readColumn);
        _reads.Clear();
        for (var row = 0; row < rows; row++)
        {
            var id = builder.Formula(table, "1", FormulaScope.Column, column).Id;
            Read(id, Cell, readTable.Id, readColumn.Id, row, null);
            Read(id, Cell, table.Id, column.Id, row, null);
            if (readsTheMonthBefore)
            {
                Read(id, CrossPeriod, table.Id, column.Id, row, -1);
            }
        }

        _months[March] = lost ? Fresh() with { LostFormulaTables = new Dictionary<int, DateTime> { [table.Id] = Found } } : Fresh();
        var question = new OldNumbersRead(
            _methodologies, _versions, builder.Build(), Version, Document, March, _periods, asked: _months[March], workflow: _workflow);
        if (approval)
        {
            Assert.Single((await question.CausesAsync(large.Id, CancellationToken.None)).Lost);
        }
        else
        {
            Assert.Empty(await question.MonthsBehindAsync(large.Id, CancellationToken.None));
        }

        return question.Steps;

        TableDef Table(SheetDef sheet, string code) => builder.Table(sheet, code, TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        void Read(int reader, byte kind, int tableId, int columnId, int row, short? month)
            => _reads.Add(FormulaDependency.ForFormula(reader, kind, tableId, $"r{row}", columnId, filterJson: null, month, _reads.Count));
    }

    /// <summary>The last run calculated one sheet that has methodologies; what the others hold is of the last run of the document.</summary>
    private static CalculationFreshness AfterRunOfAnotherSheet(int at, int document)
        => Fresh() with
        {
            RunStartedAt = Found.AddMinutes(at),
            Sheets = SheetMoments.ReadEntries($$"""{"9000":"{{Text(at)}}"}"""),
            NumbersSince = NumbersSince.ReadEntries($$"""{"document":"{{Text(document)}}","whole":"{{Text(document)}}","9000":"{{Text(at)}}"}"""),
        };

    private static string Text(int minutes) => Found.AddMinutes(minutes).ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static SubmissionMoments At(DateTime at) => new(at, at);

    private static CalculationFreshness Fresh() => new(null, null);

    /// <summary>The registry changed in a month without a run: any formula that reads it may be old.</summary>
    private static CalculationFreshness Changed() => Since(new ChangedFormulaRegistry("R1"));

    /// <summary>The registry changed, and only these tables have not been calculated since.</summary>
    private static CalculationFreshness Since(params ChangedFormulaRegistry[] left)
        => new(null, null, ["R1"]) { RunStartedAt = left.Any(l => l.TableDefId is not null) ? Found.AddMinutes(1) : null, FormulaRegistries = left };

    private OldNumbersRead Question() => new(_methodologies, _versions, _snapshot, Version, Document, March, _periods, workflow: _workflow);

    private Task<IReadOnlyList<int>> BehindAsync(int sheet) => Question().MonthsBehindAsync(sheet, CancellationToken.None);

    private void Reads(
        (int Sheet, int Table, int Column, int Formula) reader, (int Sheet, int Table, int Column, int Formula) read, byte kind, short? month = null)
        => _reads.Add(FormulaDependency.ForFormula(reader.Formula, kind, read.Table, rowKey: null, read.Column, filterJson: null, month, _reads.Count));

    private void ReadsHeader((int Sheet, int Table, int Column, int Formula) reader)
        => _reads.Add(FormulaDependency.ForFormula(reader.Formula, Header, null, rowKey: null, null, filterJson: null, null, _reads.Count));

    private void Closed(int? month = null, bool windowEnded = false)
    {
        _periods.FindPeriodStatesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<int>>()
                .ToDictionary(m => m, m => (PeriodState?)(m == month ? PeriodState.Closed : PeriodState.Open)));
        _periods.FindRecalculationWindowAsync(Document, Arg.Any<CancellationToken>())
            .Returns(windowEnded ? RecalculationWindowState.Ended : RecalculationWindowState.Open);
    }
}
