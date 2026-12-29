// tests/Ecr.Application.Tests/Recalculation/ApprovedSheetsPassTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Recalculation;

/// <summary>
/// F241: what a pass writes reads the approved number of another sheet, also when the number goes through a relation between two tables, and when a
/// sheet is approved or returned to work while the pass calculates.
/// </summary>
/// <remarks>
/// Three sheets with one row each. Source: <c>F = [V] * 3</c>. Middle: the relation writes the sum of F into <c>R</c>, and <c>P = [R] + 1</c>.
/// Reader: <c>Q = [R] * 2</c>. The input is 20 now and was 10: R, P and Q are still 30, 31 and 60, today they would be 60, 61 and 120.
/// </remarks>
public sealed class ApprovedSheetsPassTests
{
    private const long DocumentId = 700;
    private const int Version = 1;
    private static readonly PeriodKey Period = new(202601);
    private static readonly DateTime Now = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();
    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IWorkflowStore _workflow = Substitute.For<IWorkflowStore>();
    private readonly ISheetEditGate _gate = Substitute.For<ISheetEditGate>();
    private readonly IFormulaErrorStore _errors = Substitute.For<IFormulaErrorStore>();

    private SheetDef _source = null!;
    private SheetDef _middle = null!;
    private SheetDef _reader = null!;

    /// <summary>
    /// The submission of the reader works out the relations of the whole document, so also the number the approved sheet would have today. The reader is
    /// written with the approved one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F241")]
    public async Task A_submission_reads_the_approved_number_that_a_relation_writes()
    {
        Arrange(storedF: 60m);
        ApprovedWhenRead(_middle);
        ApprovedWhenWritten(_middle);

        var errors = await Service().RecalculateSheetForSubmitAsync(DocumentId, _reader.Id, Period, CancellationToken.None);

        Assert.Empty(errors);
        Assert.Empty(Written());
    }

    /// <summary>
    /// The middle sheet is approved after the pass read the month: its cells are not written any more, and the reader was calculated with the numbers it
    /// does not get. Nothing is written; the job runs again, knows the approval and ends. No command is spent on it before some sheet is approved.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F241")]
    public async Task A_sheet_approved_while_the_pass_calculates_starts_it_again()
    {
        Arrange(storedF: 60m);
        ApprovedWhenRead();
        ApprovedWhenWritten(_middle);

        var refused = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None));

        Assert.Equal("err.ECR-CALC-0409.recalcStateChanged", refused.Details?["messageKey"]);
        Assert.Empty(Written());
        await _workflow.DidNotReceive().GetSheetsAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>());

        ApprovedWhenRead(_middle);
        await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None);

        Assert.Empty(Written());
    }

    /// <summary>
    /// F243: the same while the reader is being submitted or approved. Nobody starts that again by itself, so the refusal has a text of its own: nothing was
    /// saved, repeat the action. The repeated one knows the state and writes nothing it should not.
    /// </summary>
    /// <param name="returned">The middle sheet is returned to work meanwhile; otherwise it is approved.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F243")]
    public async Task A_submission_during_which_another_sheet_changes_its_state_tells_the_person_to_repeat_it(bool returned)
    {
        Arrange(storedF: 60m);
        SheetDef[] before = returned ? [_middle] : [];
        SheetDef[] after = returned ? [] : [_middle];
        ApprovedWhenRead(before);
        ApprovedWhenWritten(after);

        var refused = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Service().RecalculateSheetForSubmitAsync(DocumentId, _reader.Id, Period, CancellationToken.None));

        Assert.Equal("ECR-CALC-0409", refused.ErrorCode);
        Assert.Equal("err.ECR-CALC-0409.sheetsChangedMeanwhile", refused.Details?["messageKey"]);

        // The answer goes to a person whose role may have other sheets and months: it tells the document of the request only.
        Assert.Equal(["documentId", "messageKey"], refused.Details!.Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Period.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), refused.Message, StringComparison.Ordinal);
        Assert.Empty(Written());

        ApprovedWhenRead(after);
        await Service().RecalculateSheetForSubmitAsync(DocumentId, _reader.Id, Period, CancellationToken.None);

        Assert.Equal(returned, Written().Contains("Q=120"));
    }

    /// <summary>
    /// A relation takes its numbers from an approved sheet: a sheet that is written gets the sum of the approved numbers. An approved one keeps its own, and
    /// its mark is worked out from what the source would be today.
    /// </summary>
    /// <param name="middleApproved">The sheet the relation writes into is approved too.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F241")]
    public async Task A_relation_sums_the_approved_numbers_of_its_source(bool middleApproved)
    {
        Arrange(storedF: 30m);
        SheetDef[] approved = middleApproved ? [_source, _middle] : [_source];
        ApprovedWhenRead(approved);
        ApprovedWhenWritten(approved);

        await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None);

        Assert.Empty(Written());
        Assert.Equal(middleApproved ? "F, P, R" : "F", Marked());
    }

    /// <summary>
    /// A07: the sum of a relation in an approved sheet, which no formula writes and none reads: the sheet kept its number, so the mark says "another number
    /// today" and not "never calculated". As for a formula, the number of today is worked out from what the approved source would be today.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "A07")]
    public async Task The_sum_of_a_relation_in_an_approved_sheet_is_marked_although_no_formula_reads_it()
    {
        Arrange(storedF: 30m, withReaders: false);
        ApprovedWhenRead(_source, _middle);
        ApprovedWhenWritten(_source, _middle);

        await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None);

        Assert.Empty(Written());
        Assert.Equal("F, R", Marked());
        Assert.Empty(Unmarked());
    }

    /// <summary>
    /// The marked sum goes with its mark as soon as the numbers agree. An edit of another cell works out the relations too, but not the approved source: what
    /// it finds then is the approved number, and that says nothing about today, so the mark stays.
    /// </summary>
    /// <param name="edit">An edit of a cell that nothing reads; otherwise the calculation of the whole month.</param>
    /// <param name="storedF">The approved number of the source; today it is 60.</param>
    /// <param name="gone">The mark goes.</param>
    [Theory]
    [InlineData(false, 60, true)]
    [InlineData(true, 60, true)]
    [InlineData(true, 30, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "A07")]
    public async Task The_mark_of_a_sum_goes_only_when_the_number_of_today_is_known_to_agree(bool edit, int storedF, bool gone)
    {
        Arrange(storedF, withReaders: false, storedR: storedF, markedSum: true, markedSource: storedF == 30);
        ApprovedWhenRead(_source, _middle);
        ApprovedWhenWritten(_source, _middle);

        if (edit)
        {
            var dirty = new DirtySet();
            dirty.Add(new CellAddress(Period, 1003, _reader.Tables.Single().Columns.Single().Id));
            await Service().RecalculateAsync(503, dirty, CancellationToken.None);
        }
        else
        {
            await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None);
        }

        Assert.Empty(Written());
        Assert.Equal(gone ? "R" : string.Empty, string.Join(", ", Unmarked()));
    }

    /// <summary>
    /// The approved source is returned to work while the pass calculates: now its number is written, and what reads it was calculated with the old one.
    /// Nothing is written; the job runs again and writes all of them from the same number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F241")]
    public async Task A_sheet_returned_to_work_while_the_pass_calculates_starts_it_again()
    {
        Arrange(storedF: 30m);
        ApprovedWhenRead(_source);
        ApprovedWhenWritten();

        var refused = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None));

        Assert.Equal("ECR-CALC-0409", refused.ErrorCode);
        Assert.Equal("err.ECR-CALC-0409.recalcStateChanged", refused.Details?["messageKey"]);
        Assert.Empty(Written());
        Assert.Equal(string.Empty, Marked());

        ApprovedWhenRead();
        await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None);

        Assert.Equal(["F=60", "P=61", "Q=120", "R=60"], Written());
    }

    /// <summary>Sheets approved when the pass reads the month.</summary>
    private void ApprovedWhenRead(params SheetDef[] sheets)
    {
        _periods.FindEvaluationStateAsync(DocumentId, Period.Value, Arg.Any<CancellationToken>())
            .Returns(new PeriodEvaluationState(PeriodState.Open, AwaitingOpen: false, HasApprovedSheet: sheets.Length > 0));
        IReadOnlyList<ApprovalState> states =
        [
            .. sheets.Select(sheet =>
            {
                var state = new ApprovalState(DocumentId, sheet.Id, Period.Value);
                state.Submit(userId: 5, Now);
                state.Approve(userId: 6, Now);
                return state;
            }),
        ];
        _workflow.GetSheetsAsync(DocumentId, Period, Arg.Any<CancellationToken>()).Returns(states);
    }

    /// <summary>Sheets approved when the pass has their locks; the others are drafts.</summary>
    private void ApprovedWhenWritten(params SheetDef[] sheets)
    {
        foreach (var sheet in new[] { _source, _middle, _reader })
        {
            var status = sheets.Contains(sheet) ? DocumentStatus.Approved : DocumentStatus.Draft;
            _gate.EnterEditAsync(DocumentId, sheet.Id, Period, Arg.Any<CancellationToken>()).Returns(status);
            _gate.EnterEditNoWaitAsync(DocumentId, sheet.Id, Period, Arg.Any<CancellationToken>()).Returns(status);
        }
    }

    /// <summary>What was written: the code of the column and the number.</summary>
    private List<string> Written()
    {
        var codes = new[] { _source, _middle, _reader }.SelectMany(s => s.Tables).SelectMany(t => t.Columns).ToDictionary(c => c.Id, c => c.Code);
        return [.. _cells.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICellStore.ApplyBatchAsync))
            .SelectMany(c => (IReadOnlyCollection<CellChangeSet>)c.GetArguments()[0]!)
            .SelectMany(c => c.Upserts)
            .Select(c => FormattableString.Invariant($"{codes[c.Address.ColumnDefId]}={c.Value.ValueNumeric:0.##}"))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>The columns that got the mark "would be another number today".</summary>
    private string Marked()
    {
        var codes = new[] { _source, _middle, _reader }.SelectMany(s => s.Tables).SelectMany(t => t.Columns).ToDictionary(c => c.Id, c => c.Code);
        return string.Join(", ", _errors.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IFormulaErrorStore.ApplyAsync))
            .SelectMany(c => (IReadOnlyCollection<FormulaErrorRow>)c.GetArguments()[0]!)
            .Where(e => e.ErrorCode == FormulaError.ApprovedCode)
            .Select(e => codes[e.ColumnDefId])
            .Order(StringComparer.Ordinal));
    }

    /// <summary>The columns whose mark was removed.</summary>
    private List<string> Unmarked()
    {
        var codes = new[] { _source, _middle, _reader }.SelectMany(s => s.Tables).SelectMany(t => t.Columns).ToDictionary(c => c.Id, c => c.Code);
        return [.. _errors.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IFormulaErrorStore.ApplyAsync))
            .SelectMany(c => (IReadOnlyCollection<CellAddress>)c.GetArguments()[1]!)
            .Select(a => codes[a.ColumnDefId])
            .Order(StringComparer.Ordinal)];
    }

    private RecalculationService Service()
    {
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ExpressionValue>());
        var uow = Substitute.For<IUnitOfWork>();
        uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        return new(
            _cells, _rows, _periods, _metadata, _versions, new RealFormulaEngine(), units, Substitute.For<IRegistryStore>(), headers,
            Substitute.For<IAuditWriter>(), new TestClock(Now), uow, _gate, new RelationRecalculator(_versions, _cells),
            formulaErrors: _errors, workflow: _workflow);
    }

    /// <param name="storedF">The stored number of the source.</param>
    /// <param name="withReaders">P and Q have their formulas; otherwise no formula reads R.</param>
    /// <param name="storedR">The stored sum.</param>
    /// <param name="markedSum">R has the mark "another number today", without a formula of its own.</param>
    /// <param name="markedSource">F has it.</param>
    private void Arrange(decimal storedF, bool withReaders = true, decimal storedR = 30m, bool markedSum = false, bool markedSource = false)
    {
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        _source = builder.Sheet("SRC");
        var ofSource = builder.Table(_source, "TS", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        var v = builder.Column(ofSource, "V");
        var f = builder.Column(ofSource, "F", CellDataType.Formula);
        builder.Row(ofSource, "S1", 1);
        _middle = builder.Sheet("MID");
        var ofMiddle = builder.Table(_middle, "TM", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        var r = builder.Column(ofMiddle, "R", CellDataType.Formula);
        var p = builder.Column(ofMiddle, "P", CellDataType.Formula);
        builder.Row(ofMiddle, "M1", 1);
        _reader = builder.Sheet("RDR");
        var ofReader = builder.Table(_reader, "TR", TableRowMode.Fixed, TableLayoutKind.PerPeriodInstance);
        var q = builder.Column(ofReader, "Q", CellDataType.Formula);
        builder.Row(ofReader, "R1", 1);

        var formulaF = builder.Formula(ofSource, "[V] * 3", FormulaScope.Column, f);
        formulaF.SetEvaluationOrder(0);
        var formulaP = withReaders ? builder.Formula(ofMiddle, "[R] + 1", FormulaScope.Column, p) : null;
        formulaP?.SetEvaluationOrder(1);
        var formulaQ = withReaders ? builder.Formula(ofReader, "[MID].[TM].[M1].[R] * 2", FormulaScope.Column, q) : null;
        formulaQ?.SetEvaluationOrder(2);
        _metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(builder.Build() with { HasActiveRollupOrCheck = true });
        IReadOnlyList<FormulaDependency> dependencies =
        [
            FormulaDependency.ForFormula(formulaF.Id, 0, ofSource.Id, "S1", v.Id, null, null, 0),
            .. formulaP is null || formulaQ is null
                ? Array.Empty<FormulaDependency>()
                :
                [
                    FormulaDependency.ForFormula(formulaP.Id, 0, ofMiddle.Id, "M1", r.Id, null, null, 1),
                    FormulaDependency.ForFormula(formulaQ.Id, 0, ofMiddle.Id, "M1", r.Id, null, null, 2),
                ],
        ];
        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(dependencies);

        var relation = new TableRelationDef(EcrCode.Create("REL1"), ofSource.Id, ofMiddle.Id, TableRelationKind.Rollup, """{"keys":[]}""");
        relation.Update(
            ofSource.Id, ofMiddle.Id, TableRelationKind.Rollup, relation.MatchJson,
            """{"sourceColumn":"F","targetColumn":"R","aggregate":"sum"}""", TableRelationDef.OnSourceChangeRecalc, isActive: true);
        IReadOnlyList<TableRelationDef> relations = [relation];
        _versions.ListTableRelationsAsync(Version, Arg.Any<CancellationToken>()).Returns(relations);

        // Instance, table, row; then the stored numbers by column.
        (long Instance, int Table, string RowKey, long Row, (int Column, decimal Number, bool Calculated)[] Numbers)[] tables =
        [
            (501, ofSource.Id, "S1", 1001, [(v.Id, 20m, false), (f.Id, storedF, true)]),
            (502, ofMiddle.Id, "M1", 1002, [(r.Id, storedR, true), (p.Id, 31m, true)]),
            (503, ofReader.Id, "R1", 1003, [(q.Id, 60m, true)]),
        ];
        IReadOnlyList<TableInstanceRef> instances =
        [
            .. tables.Select(t => new TableInstanceRef(
                t.Instance, DocumentId, t.Table, Version, Period.Value,
                HasFormulaErrors: (markedSource && t.Instance == 501) || (markedSum && t.Instance == 502))),
        ];
        List<FormulaErrorRow> marks = [];
        if (markedSource)
        {
            marks.Add(Mark(501, ofSource.Id, 1001, "S1", f.Id, formulaF.Id));
        }

        if (markedSum)
        {
            marks.Add(Mark(502, ofMiddle.Id, 1002, "M1", r.Id, formulaDefId: 0));
        }

        _errors.ReadInstancesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyList<FormulaErrorRow>)
                [.. marks.Where(m => call.ArgAt<IReadOnlyCollection<long>>(0).Contains(m.TableInstanceId))]);
        _rows.ResolveTableInstanceAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => instances.Single(i => i.TableInstanceId == call.ArgAt<long>(0)));
        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(instances);
        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(tables.ToDictionary(
                t => t.Instance, t => (IReadOnlyDictionary<string, long>)new Dictionary<string, long> { [t.RowKey] = t.Row }));
        IReadOnlyList<LateColumn> noLateColumns = [];
        _rows.GetLateColumnsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<PeriodKey>(), Arg.Any<LateRowsOf>(), Arg.Any<CancellationToken>())
            .Returns(noLateColumns);
        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => tables.Where(t => call.ArgAt<IReadOnlyList<long>>(0).Contains(t.Instance)).ToDictionary(
                t => t.Instance,
                t => (IReadOnlyList<CellRecord>)[.. t.Numbers.Select(n => new CellRecord(
                    new CellAddress(Period, t.Row, n.Column), t.Table, new CellValueData { ValueNumeric = n.Number, IsCalculated = n.Calculated }))]));
        _periods.FindPeriodBoundsAsync(DocumentId, Period.Value, Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
    }

    private static FormulaErrorRow Mark(long instanceId, int tableDefId, long rowId, string rowKey, int columnDefId, int formulaDefId)
        => new(
            DocumentId, Period.Value, instanceId, tableDefId, SheetCopyId: null, rowId, rowKey, columnDefId, formulaDefId, FormulaError.BlockedKind,
            FormulaError.ApprovedCode, InputsJson: null, SourcePeriodKey: null, SourceTableDefId: null, SourceRowKey: null, SourceColumnDefId: null, Now);
}
