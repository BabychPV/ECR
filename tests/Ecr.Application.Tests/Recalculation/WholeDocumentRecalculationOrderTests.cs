// tests/Ecr.Application.Tests/Recalculation/WholeDocumentRecalculationOrderTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Recalculation;

/// <summary>
/// b29 recalc-whole-doc (AC-1): перерахунок УСЬОГО документа рахує формули в порядку графа залежностей (порядок публікації
/// шаблону, <c>FormulaDef.EvaluationOrder</c>), а не за Id аркуша чи формули: аркуш B, що читає обчислене число аркуша A,
/// рахується ПІСЛЯ A і бачить свіже значення одним прогоном — так само, як два послідовні ручні перерахунки A, потім B.
/// </summary>
/// <remarks>
/// Аркуш B (його таблиця й формула) створено ПЕРШИМ — менші Id, тож порядок «за Id» поставив би B перед A, і B прочитав би
/// застаріле число A (7 → 8 замість 51).
/// ⛔ Мутаційний доказ (локально, не комітиться): у <c>RecalculationPlan.AllFormulas</c> сортувати за Id формули
/// (<c>OrderBy(pair =&gt; pair.Key)</c>) замість порядку обчислення — червоніє
/// <see cref="Аркуш_що_читає_інший_аркуш_рахується_після_джерела_одним_прогоном"/> (Y = 8).
/// </remarks>
public sealed class WholeDocumentRecalculationOrderTests
{
    private const long DocumentId = 701;
    private const int Version = 1;
    private const long InstanceB = 11;
    private const long InstanceA = 12;
    private static readonly PeriodKey Period = new(202603);

    private readonly ICellStore _cells = Substitute.For<ICellStore>();
    private readonly IRowStore _rows = Substitute.For<IRowStore>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly ITemplateVersionStore _versions = Substitute.For<ITemplateVersionStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IUnitCatalog _units = Substitute.For<IUnitCatalog>();
    private readonly ISheetEditGate _gate = Substitute.For<ISheetEditGate>();
    private readonly Dictionary<(long Instance, int Column), decimal> _stored = [];

    private int _sheetA;
    private int _sheetB;
    private int _a;
    private int _out;
    private int _y;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "P-1202-RECALC-FULL-DOC")]
    public async Task Аркуш_що_читає_інший_аркуш_рахується_після_джерела_одним_прогоном()
    {
        Arrange();

        var written = await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None);

        var applied = Applied();
        Assert.Equal(2, written);
        Assert.Equal(50m, ValueAt(applied, InstanceA, _out));   // A: Out = A × 10 = 50 (було застаріле 7)
        Assert.Equal(51m, ValueAt(applied, InstanceB, _y));     // B читає свіже Out аркуша A: 50 + 1, а не 7 + 1
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "P-1202-RECALC-FULL-DOC")]
    public async Task Результат_одного_прогону_дорівнює_двом_ручним_перерахункам_у_правильному_порядку()
    {
        Arrange();

        // Еталон: «перерахувати аркуш A», потім «перерахувати аркуш B» — входи B уже свіжі.
        await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None, sheetDefId: SheetOf(_out));
        var manualA = ValueAt(Applied(), InstanceA, _out);
        _stored[(InstanceA, _out)] = manualA!.Value;
        _cells.ClearReceivedCalls();
        await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None, sheetDefId: _sheetB);
        var manualB = ValueAt(Applied(), InstanceB, _y);

        // Один прогін усього документа від того самого застарілого стану.
        _stored[(InstanceA, _out)] = 7m;
        _cells.ClearReceivedCalls();
        await Service().RecalculateAllAsync(DocumentId, Period, CancellationToken.None);
        var whole = Applied();

        Assert.Equal(manualA, ValueAt(whole, InstanceA, _out));
        Assert.Equal(manualB, ValueAt(whole, InstanceB, _y));
    }

    private int SheetOf(int column) => column == _out || column == _a ? _sheetA : _sheetB;

    private static decimal? ValueAt(IReadOnlyList<CellRecord> applied, long instance, int column)
        => applied.Single(c => c.Address.TableRowId == RowOf(instance) && c.Address.ColumnDefId == column)
            .Value.ValueNumeric;

    private static long RowOf(long instance) => instance * 10;

    private IReadOnlyList<CellRecord> Applied()
        => [.. _cells.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICellStore.ApplyBatchAsync))
            .SelectMany(c => (IReadOnlyCollection<CellChangeSet>)c.GetArguments()[0]!)
            .SelectMany(set => set.Upserts)];

    private RecalculationService Service()
    {
        _units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(DocumentId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new PeriodBounds(new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31)));

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));

        return new(
            _cells, _rows, periods, _metadata, _versions, new RealFormulaEngine(), _units,
            Substitute.For<IRegistryStore>(), headers, Substitute.For<IAuditWriter>(),
            new TestClock(new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc)), _uow, _gate);
    }

    /// <summary>
    /// Аркуш SB (створено першим — менші Id): TB.Y = [SA].[TA].[R1].[Out] + 1. Аркуш SA: TA.Out = [A] × 10, A = 5, збережене
    /// (застаріле) Out = 7. Порядок публікації: Out — 0, Y — 1.
    /// </summary>
    private void Arrange()
    {
        var builder = new TemplateBuilder { TemplateVersionId = Version };
        var sb = builder.Sheet("SB");
        _sheetB = sb.Id;
        var tb = builder.Table(sb, "TB");
        _y = builder.Column(tb, "Y").Id;
        builder.Row(tb, "R1", 1);
        var formulaY = builder.Formula(tb, "[SA].[TA].[R1].[Out] + 1", column: tb.Columns.Single(c => c.Id == _y));
        formulaY.SetEvaluationOrder(1);

        var sa = builder.Sheet("SA");
        _sheetA = sa.Id;
        var ta = builder.Table(sa, "TA");
        _a = builder.Column(ta, "A").Id;
        _out = builder.Column(ta, "Out").Id;
        builder.Row(ta, "R1", 1);
        var formulaOut = builder.Formula(ta, "[A] * 10", column: ta.Columns.Single(c => c.Id == _out));
        formulaOut.SetEvaluationOrder(0);

        Assert.True(formulaY.Id < formulaOut.Id, "передумова: формула читача має менший Id, ніж джерело");
        Assert.True(_sheetB < _sheetA, "передумова: аркуш читача має менший Id, ніж аркуш-джерело");

        _metadata.GetAsync(Version, Arg.Any<CancellationToken>()).Returns(builder.Build());
        _versions.ListFormulaDependenciesAsync(Version, Arg.Any<CancellationToken>()).Returns(
        [
            FormulaDependency.ForFormula(formulaOut.Id, 0, ta.Id, "R1", _a, null, null, 0),
            FormulaDependency.ForFormula(formulaY.Id, 0, ta.Id, "R1", _out, null, null, 0),
        ]);

        _stored[(InstanceA, _a)] = 5m;
        _stored[(InstanceA, _out)] = 7m;
        var tables = new Dictionary<long, int> { [InstanceB] = tb.Id, [InstanceA] = ta.Id };

        _rows.ResolveTableInstanceAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => new TableInstanceRef(
                call.ArgAt<long>(0), DocumentId, tables[call.ArgAt<long>(0)], Version, Period.Value));
        _rows.GetTableInstancesAsync(DocumentId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<TableInstanceRef>)
            [
                new TableInstanceRef(InstanceB, DocumentId, tb.Id, Version, Period.Value),
                new TableInstanceRef(InstanceA, DocumentId, ta.Id, Version, Period.Value),
            ]);
        _rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>)
                call.ArgAt<IReadOnlyList<long>>(0).ToDictionary(
                    id => id, id => (IReadOnlyDictionary<string, long>)new Dictionary<string, long> { ["R1"] = RowOf(id) }));

        _cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var result = new Dictionary<long, IReadOnlyList<CellRecord>>();
                foreach (var id in call.ArgAt<IReadOnlyList<long>>(0))
                {
                    result[id] = [.. _stored
                        .Where(s => s.Key.Instance == id)
                        .Select(s => new CellRecord(
                            new CellAddress(Period, RowOf(id), s.Key.Column), tables[id],
                            new CellValueData { ValueNumeric = s.Value, IsCalculated = s.Key.Column == _out }))];
                }

                return result;
            });
    }
}
