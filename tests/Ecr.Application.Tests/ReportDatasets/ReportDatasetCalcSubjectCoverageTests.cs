using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// Джерело «Зовнішній розрахунок» (integ-calc-pi-3) у покритті набору й у «Показати ланцюг»: потік — не таблиця шаблону,
/// історії версій немає; звіряються колонки вʼюхи потоку з конфігурацією потоку, ланцюг іде через потік і його методологію.
/// </summary>
[Trait("Requirement", "RDS")]
public sealed class ReportDatasetCalcSubjectCoverageTests
{
    private static readonly DatasetCalcSubjectDetail Flare = new(
        new DatasetCalcSubject("FLARE", "Flaring", IsActive: true, "AIR", 7, "FLR"),
        [
            new DatasetCalcSubjectColumn("CO2", "Output", "co2_t"),
            new DatasetCalcSubjectColumn("Source", "Input", "Source"),
        ]);

    private static DatasetSourceSpec Stream(string code, Dictionary<string, DatasetMapSpec> map, IReadOnlyList<DatasetJoinSpec>? joins = null)
        => new(null, string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.CalcSubject, null, null, null, null, null, map, joins, code);

    private static ReportDatasetSpec Spec(params DatasetSourceSpec[] sources)
        => new(1, "DS", new Dictionary<string, string> { ["en"] = "ds" }, null, null, [new DatasetColumnSpec("Emission", ReportDatasetColumnKind.Number)], sources);

    private static readonly Dictionary<string, DatasetMapSpec> Co2 = new() { ["Emission"] = new(ReportDatasetMapKind.Column, Column: "CO2") };

    [Fact]
    public void Колонки_потоку_на_місці_зауважень_немає()
        => Assert.Empty(ReportDatasetCoverageRules.Evaluate(Spec(Stream("FLARE", Co2)), [], [Flare]));

    [Fact]
    public void Потік_не_є_таблицею_шаблону_для_історії_версій()
    {
        var spec = Spec(Stream("FLARE", Co2));

        Assert.Empty(ReportDatasetCoverageRules.Tables(spec));
        Assert.Equal(["FLARE"], ReportDatasetCoverageRules.CalcSubjects(spec));
        Assert.DoesNotContain(ReportDatasetCoverageRules.Evaluate(spec, []), d => d.MessageKey == "rds.coverage.tableUnknown");
    }

    [Fact]
    public void Невідомий_потік_попередження()
    {
        var item = Assert.Single(ReportDatasetCoverageRules.Evaluate(Spec(Stream("NOPE", Co2)), [], [Flare]));

        Assert.Equal(("rds.coverage.calcSubjectUnknown", DatasetDiagnosticLevel.Warning, "NOPE"), (item.MessageKey, item.Level, item.MessageParams!["subject"]));
    }

    [Fact]
    public void Вимкнений_потік_попередження()
    {
        var off = Flare with { Subject = Flare.Subject with { IsActive = false } };

        var item = Assert.Single(ReportDatasetCoverageRules.Evaluate(Spec(Stream("FLARE", Co2)), [], [off]));

        Assert.Equal("rds.coverage.calcSubjectInactive", item.MessageKey);
    }

    [Fact]
    public void Колонки_немає_серед_колонок_потоку_попередження_а_службові_й_приєднання_не_звіряються()
    {
        var map = new Dictionary<string, DatasetMapSpec>
        {
            ["Emission"] = new(ReportDatasetMapKind.Column, Column: "CH4"),
            ["Permit"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit"),
            ["Project"] = new(ReportDatasetMapKind.Column, Column: "ProjectId"),
        };
        var joins = new[] { new DatasetJoinSpec("permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget("AIR"), [new("_PermitId", "_EntryId")]) };

        var item = Assert.Single(ReportDatasetCoverageRules.Evaluate(Spec(Stream("FLARE", map, joins)), [], [Flare]));

        Assert.Equal(("rds.coverage.calcColumnGone", "CH4", "Emission"), (item.MessageKey, item.MessageParams!["column"], item.ColumnCode));
    }

    [Fact]
    public void Ланцюг_потоку_без_адрес_шаблону_з_колонкою_вʼюхи()
    {
        var plan = ReportDatasetColumnChainHandler.Plan(Spec(Stream("FLARE", Co2)), "Emission");

        var branch = Assert.Single(plan);
        Assert.Empty(branch.Addresses);
        Assert.Equal(("FLARE", "CO2", "column"), (branch.Branch.CalcSubject!.Code, branch.Branch.CalcSubject.ColumnName, branch.Branch.MapKind));
        Assert.Equal((string.Empty, string.Empty, string.Empty), (branch.Branch.TemplateCode, branch.Branch.SheetCode, branch.Branch.TableCode));
    }

    [Fact]
    public void Ланцюг_потоку_через_приєднання_дозволу_дає_вид_без_колонки_потоку()
    {
        var map = new Dictionary<string, DatasetMapSpec> { ["Emission"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit") };
        var joins = new[] { new DatasetJoinSpec("permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget("AIR"), [new("_PermitId", "_EntryId")]) };

        var branch = Assert.Single(ReportDatasetColumnChainHandler.Plan(Spec(Stream("FLARE", map, joins)), "Emission")).Branch;

        Assert.Equal(("PermitHeader", (string?)null), (branch.JoinKind, branch.CalcSubject!.ColumnName));
    }
}
