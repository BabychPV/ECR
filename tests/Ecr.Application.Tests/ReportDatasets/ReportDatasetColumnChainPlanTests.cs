// tests/Ecr.Application.Tests/ReportDatasets/ReportDatasetColumnChainPlanTests.cs
using Ecr.Application.Ports;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// PI-FLOW-B (<c>D-600</c>): план «Показати ланцюг» — по кожному джерелу набору, звідки воно бере колонку: колонки таблиці
/// шаблону (одна чи «перша непорожня»), стале чи службове значення, приєднана таблиця того самого шаблону (адреса — її
/// таблиця) чи довідкове приєднання (без колонок шаблону).
/// </summary>
/// <remarks>
/// Мутації в <c>ReportDatasetColumnChainHandler.Plan</c>: ігнорувати <c>Join</c> (адреса — таблиця джерела) - червоні тести
/// приєднань; <c>FirstNonEmpty</c> → лише перша колонка - червоний тест «перша непорожня».
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait("Requirement", "D-600")]
public sealed class ReportDatasetColumnChainPlanTests
{
    private static DatasetSourceSpec Source(string table, IReadOnlyDictionary<string, DatasetMapSpec> map, IReadOnlyList<DatasetJoinSpec>? joins = null)
        => new("src " + table, "HSE400", "S1", table, ReportDatasetSourceShape.Wide, null, null, null, null, null, map, joins);

    private static ReportDatasetSpec Spec(params DatasetSourceSpec[] sources)
        => new(1, "DS", new Dictionary<string, string> { ["en"] = "ds" }, null, null, [new DatasetColumnSpec("Volume", ReportDatasetColumnKind.Number)], sources);

    [Fact]
    public void Колонка_і_перша_непорожня_дають_адреси_таблиці_джерела_а_стале_значення_без_адрес()
    {
        var plan = ReportDatasetColumnChainHandler.Plan(
            Spec(
                Source("T_OLD", new Dictionary<string, DatasetMapSpec> { ["volume"] = new(ReportDatasetMapKind.Column, Column: "Vol") }),
                Source("T_NEW", new Dictionary<string, DatasetMapSpec> { ["Volume"] = new(ReportDatasetMapKind.FirstNonEmpty, Columns: ["A", " ", "B"]) }),
                Source("T_C", new Dictionary<string, DatasetMapSpec> { ["Volume"] = new(ReportDatasetMapKind.Constant, Value: "0") }),
                Source("T_E", new Dictionary<string, DatasetMapSpec>())),
            "Volume");

        Assert.Equal([1, 2, 3, 4], plan.Select(p => p.Branch.SourceOrdinal));
        Assert.Equal([new LineageColumnAddress("HSE400", "S1", "T_OLD", "Vol")], plan[0].Addresses);
        Assert.Equal("column", plan[0].Branch.MapKind);
        Assert.Equal(["A", "B"], plan[1].Addresses.Select(a => a.ColumnCode));
        Assert.Equal("firstNonEmpty", plan[1].Branch.MapKind);
        Assert.Equal(("constant", "0"), (plan[2].Branch.MapKind, plan[2].Branch.Value));
        Assert.Empty(plan[2].Addresses);
        Assert.Equal("empty", plan[3].Branch.MapKind);
        Assert.Empty(plan[3].Addresses);
    }

    [Fact]
    public void Приєднана_таблиця_шаблону_веде_адресу_в_неї_а_довідкове_приєднання_дає_лише_вид()
    {
        DatasetJoinSpec[] joins =
        [
            new("own", ReportDatasetJoinKind.TemplateTable, new DatasetJoinTarget(Table: "T_SIDE", Sheet: "S2"), []),
            new("reg", ReportDatasetJoinKind.Registry, new DatasetJoinTarget(Registry: "Flares"), []),
        ];
        var plan = ReportDatasetColumnChainHandler.Plan(
            Spec(
                Source("T1", new Dictionary<string, DatasetMapSpec> { ["Volume"] = new(ReportDatasetMapKind.Column, Column: "V", Join: "own") }, joins),
                Source("T1", new Dictionary<string, DatasetMapSpec> { ["Volume"] = new(ReportDatasetMapKind.Column, Column: "V", Join: "reg") }, joins)),
            "Volume");

        Assert.Equal([new LineageColumnAddress("HSE400", "S2", "T_SIDE", "V")], plan[0].Addresses);
        Assert.Null(plan[0].Branch.JoinKind);
        Assert.Equal("T_SIDE", plan[0].Branch.TableCode);

        Assert.Empty(plan[1].Addresses);
        Assert.Equal("Registry", plan[1].Branch.JoinKind);
        Assert.Equal("T1", plan[1].Branch.TableCode);
    }
}
