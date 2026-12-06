using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// Межа колонок звітного набору (integ-rds-max-columns): типово 1024 (було 250 — таблиця на 532 колонки не публікувалась),
/// налаштовується ключем <c>ReportDatasets:MaxColumns</c>; діагностика називає діючу межу.
/// </summary>
public sealed class ReportDatasetColumnLimitTests
{
    private static ReportDatasetSpec Spec(int columns)
    {
        var cols = Enumerable.Range(1, columns).Select(i => new DatasetColumnSpec($"C{i:0000}", ReportDatasetColumnKind.Number)).ToList();
        var map = cols.ToDictionary(c => c.Code, c => new DatasetMapSpec(ReportDatasetMapKind.Column, Column: c.Code));
        return new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, "Wide", new Dictionary<string, string> { ["en"] = "Wide" }, null, null, cols,
            [new DatasetSourceSpec(null, "T", "S", "Wide", ReportDatasetSourceShape.Wide, null, null, null, null, null, map)]);
    }

    private static DatasetSourceSchema SchemaOf(ReportDatasetSpec spec) => new(
        "v_T_S_Wide", true,
        [.. spec.Columns.Select(c => new DatasetSourceColumn(c.Code, "decimal", ReportDatasetColumnKind.Number, false, false))]);

    private static IReadOnlyList<DatasetDiagnostic> Check(ReportDatasetSpec spec, ReportDatasetLimits limits)
        => ReportDatasetValidator.Validate(spec, null, new Dictionary<int, DatasetSourceSchema> { [1] = SchemaOf(spec) }, limits);

    /// <summary>AC-0 (без бази): набір на 532 колонки з типовими межами не дає діагностики про кількість колонок.</summary>
    [Fact]
    public void Типово_532_колонки_проходять()
    {
        Assert.Equal(1024, new ReportDatasetLimits().MaxColumns);
        Assert.DoesNotContain(Check(Spec(532), new ReportDatasetLimits()), d => d.MessageKey == "rds.check.tooManyColumns");
    }

    /// <summary>AC-1: більше за межу — та сама діагностика з числами (кількість і діюча межа).</summary>
    [Fact]
    public void Понад_межу_діагностика_називає_кількість_і_межу()
    {
        var limits = new ReportDatasetLimits(MaxColumns: 600);

        var diagnostic = Assert.Single(Check(Spec(601), limits), d => d.MessageKey == "rds.check.tooManyColumns");

        Assert.Equal(DatasetDiagnosticLevel.Error, diagnostic.Level);
        Assert.Equal("601", diagnostic.MessageParams!["count"]);
        Assert.Equal("600", diagnostic.MessageParams["max"]);
        Assert.Contains("limit is 600", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Check(Spec(600), limits), d => d.MessageKey == "rds.check.tooManyColumns");
    }

    /// <summary>1025 колонок за типових меж — діагностика; число в ній — діюча межа (вʼюха SQL Server ≤ 1024 разом зі службовими).</summary>
    [Fact]
    public void Тисяча_двадцять_п_ять_колонок_за_типових_меж_відхиляються_з_діючою_межею()
    {
        var diagnostic = Assert.Single(Check(Spec(1025), new ReportDatasetLimits()), d => d.MessageKey == "rds.check.tooManyColumns");

        var effective = new ReportDatasetLimits().EffectiveMaxColumns;
        Assert.Equal("1025", diagnostic.MessageParams!["count"]);
        Assert.Equal(effective.ToString(System.Globalization.CultureInfo.InvariantCulture), diagnostic.MessageParams["max"]);
        Assert.Equal(1024 - ReportDatasetLimits.ServiceColumnReserve, effective);
    }

    [Theory]
    [InlineData(null, 1024)]
    [InlineData("", 1024)]
    [InlineData("600", 600)]
    [InlineData("1", 1)]
    [InlineData("4000", 4000)]
    [InlineData("0", 1024)]
    [InlineData("4001", 1024)]
    [InlineData("abc", 1024)]
    public void Межа_читається_з_конфігурації(string? raw, int expected)
        => Assert.Equal(expected, ReportDatasetLimits.From(raw).MaxColumns);
}
