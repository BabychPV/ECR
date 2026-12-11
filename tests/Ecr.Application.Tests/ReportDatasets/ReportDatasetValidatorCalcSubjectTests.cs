using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// Джерело звітного набору «Зовнішній розрахунок» (<see cref="ReportDatasetSourceShape.CalcSubject"/>, integ-calc-pi-3):
/// читає вʼюху потоку <c>rpt.cs_&lt;Код&gt;</c> рядок за рядком, дозвіл — за <c>_PermitId</c> рядка, без шапки документа.
/// </summary>
public sealed class ReportDatasetValidatorCalcSubjectTests
{
    private static readonly ReportDatasetLimits Limits = new();

    private static readonly DatasetSourceSchema StreamView = new(
        "cs_FLARE",
        Exists: true,
        [
            // Колонки й типи генератора PR-2b: _PeriodStatus — текст, числа — decimal(38,12) («широке число»).
            new DatasetSourceColumn("_RowKey", "nvarchar", ReportDatasetColumnKind.Text, IsService: true, IsCompanion: false),
            new DatasetSourceColumn("_PeriodKey", "int", ReportDatasetColumnKind.Number, true, false),
            new DatasetSourceColumn("_PeriodStatus", "nvarchar", ReportDatasetColumnKind.Text, true, false),
            new DatasetSourceColumn("_PermitId", "int", ReportDatasetColumnKind.Number, true, false),
            new DatasetSourceColumn("ProjectId", "int", ReportDatasetColumnKind.Number, false, false),
            new DatasetSourceColumn("ProjectCode", "nvarchar", ReportDatasetColumnKind.Text, false, false),
            new DatasetSourceColumn("Source", "nvarchar", ReportDatasetColumnKind.Text, false, false),
            new DatasetSourceColumn("CO2", "decimal", ReportDatasetColumnKind.WideNumber, false, false),
        ]);

    private static readonly DatasetSourceSchema PermitView = new(
        "pt_AIR",
        Exists: true,
        [
            new DatasetSourceColumn("_EntryId", "int", ReportDatasetColumnKind.Number, true, false),
            new DatasetSourceColumn("Permit_Number", "nvarchar", ReportDatasetColumnKind.Text, false, false),
        ]);

    private static readonly DatasetJoinSpec PermitJoin = new(
        "permit", ReportDatasetJoinKind.PermitHeader, new DatasetJoinTarget(PermitType: "AIR"), [new("_PermitId", "_EntryId")]);

    private static readonly Dictionary<string, DatasetCalcSubject> Subjects = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FLARE"] = new("FLARE", "Flaring", IsActive: true, "AIR", 7, "FLR"),
        ["OLD"] = new("OLD", "Old stream", IsActive: false, null, 7, "FLR"),
    };

    private static DatasetSourceSpec Stream(
        string code = "FLARE",
        IReadOnlyList<DatasetJoinSpec>? joins = null,
        Dictionary<string, DatasetMapSpec>? map = null)
        => new(
            null, string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.CalcSubject, 202601, null, null, null, null,
            map ?? new Dictionary<string, DatasetMapSpec>
            {
                ["Emission"] = new(ReportDatasetMapKind.Column, Column: "CO2"),
                ["Permit"] = new(ReportDatasetMapKind.Column, Column: "Permit_Number", Join: "permit"),
            },
            joins ?? [PermitJoin],
            CalcSubjectCode: code);

    private static ReportDatasetSpec Spec(DatasetSourceSpec source)
        => new(
            ReportDatasetSpec.CurrentSchema,
            "FlaringReport",
            new Dictionary<string, string> { ["en"] = "Flaring" },
            null,
            "SSRS: Flaring",
            [
                new DatasetColumnSpec("Emission", ReportDatasetColumnKind.Number),
                new DatasetColumnSpec("Permit", ReportDatasetColumnKind.Text),
            ],
            [source]);

    private static List<string> Errors(DatasetSourceSpec source, DatasetSourceSchema? schema = null, bool withSubjects = true)
    {
        var diagnostics = ReportDatasetValidator.Validate(
            Spec(source),
            null,
            new Dictionary<int, DatasetSourceSchema> { [1] = schema ?? StreamView },
            Limits,
            new Dictionary<(int Ordinal, string Alias), DatasetSourceSchema> { [(1, "permit")] = PermitView },
            withSubjects ? Subjects : null);
        return [.. diagnostics.Where(d => d.Level == DatasetDiagnosticLevel.Error).Select(d => d.MessageKey)];
    }

    [Fact]
    public void Потік_із_дозволом_за_PermitId_рядка_проходить()
        => Assert.Empty(Errors(Stream()));

    [Fact]
    public void Потік_без_коду_потоку_не_проходить()
        => Assert.Equal(["rds.check.calcSubjectSource"], Errors(Stream(code: " ")));

    [Fact]
    public void Потік_із_таблицею_шаблону_не_проходить()
        => Assert.Equal(["rds.check.calcSubjectSource"], Errors(Stream() with { TemplateCode = "Land", SheetCode = "Air", TableCode = "Flare" }));

    [Fact]
    public void Таблиця_шаблону_з_кодом_потоку_не_проходить()
    {
        var table = Stream() with { Shape = ReportDatasetSourceShape.Wide, TemplateCode = "Land", SheetCode = "Air", TableCode = "Flare" };

        Assert.Contains("rds.check.calcSubjectSource", Errors(table));
    }

    [Fact]
    public void Невідомий_потік_не_проходить()
        => Assert.Equal(["rds.check.calcSubjectUnknown"], Errors(Stream(code: "NOPE")));

    [Fact]
    public void Вимкнений_потік_не_проходить()
        => Assert.Contains("rds.check.calcSubjectInactive", Errors(Stream(code: "OLD")));

    [Fact]
    public void Без_переліку_потоків_код_не_звіряється()
        => Assert.Empty(Errors(Stream(code: "NOPE"), withSubjects: false));

    [Fact]
    public void Версії_шаблону_в_потоку_не_проходять()
        => Assert.Contains("rds.check.calcSubjectVersions", Errors(Stream() with { TemplateVersions = ["1"] }));

    [Fact]
    public void Відсутня_вʼюха_потоку_дає_власне_зауваження()
    {
        var missing = StreamView with { Exists = false, Columns = [] };

        var errors = Errors(Stream(), missing);

        Assert.Contains("rds.check.calcSubjectViewMissing", errors);
        Assert.DoesNotContain("rds.check.sourceViewMissing", errors);
    }

    [Fact]
    public void Інша_таблиця_документа_до_потоку_не_приєднується()
    {
        var sibling = new DatasetJoinSpec(
            "sib", ReportDatasetJoinKind.TemplateTable, new DatasetJoinTarget(Sheet: "Air", Table: "Other"), [new("Source", "Source")]);

        Assert.Contains("rds.check.calcSubjectJoin", Errors(Stream(joins: [PermitJoin, sibling])));
    }

    [Fact]
    public void Дозвіл_на_кінець_місяця_для_потоку_вимкнено()
    {
        var asOf = PermitJoin with { Keys = [new("_PermitId", "_EntryId", AsOf: DatasetJoinKey.AsOfPeriodEnd)] };

        Assert.Contains("rds.check.calcSubjectJoin", Errors(Stream(joins: [asOf])));
    }

    [Fact]
    public void Ключ_із_шапки_документа_для_потоку_не_проходить()
    {
        var fromHeader = PermitJoin with { Keys = [new("Permit", "_EntryId", DatasetJoinSpec.HeaderAlias)] };

        Assert.NotEmpty(Errors(Stream(joins: [fromHeader])));
    }

    [Theory]
    [InlineData("projectCode")]
    [InlineData("templateVersion")]
    [InlineData("rowKey")]
    public void Службові_значення_документа_для_потоку_недоступні(string service)
    {
        var map = new Dictionary<string, DatasetMapSpec>
        {
            ["Emission"] = new(ReportDatasetMapKind.Column, Column: "CO2"),
            ["Permit"] = new(ReportDatasetMapKind.Service, Service: service),
        };

        Assert.Contains("rds.check.calcSubjectService", Errors(Stream(map: map)));
    }

    [Theory]
    [InlineData("periodKey")]
    [InlineData("year")]
    [InlineData("month")]
    public void Період_потоку_доступний_як_службове_значення(string service)
    {
        var map = new Dictionary<string, DatasetMapSpec>
        {
            ["Emission"] = new(ReportDatasetMapKind.Column, Column: "CO2"),
            ["Permit"] = new(ReportDatasetMapKind.Service, Service: service),
        };

        Assert.DoesNotContain("rds.check.calcSubjectService", Errors(Stream(map: map)));
    }

    [Fact]
    public void Код_потоку_з_пробілами_довкола_знаходить_той_самий_потік()
        => Assert.Empty(Errors(Stream(code: " FLARE ")));

    [Fact]
    public void Широке_число_потоку_в_колонці_число_попереджає_а_в_широкому_числі_ні()
    {
        static List<DatasetDiagnostic> Validate(ReportDatasetColumnKind emissionKind)
            => [.. ReportDatasetValidator.Validate(
                new ReportDatasetSpec(
                    ReportDatasetSpec.CurrentSchema, "FlaringReport", new Dictionary<string, string> { ["en"] = "Flaring" }, null, "SSRS",
                    [new DatasetColumnSpec("Emission", emissionKind), new DatasetColumnSpec("Permit", ReportDatasetColumnKind.Text)],
                    [Stream()]),
                null,
                new Dictionary<int, DatasetSourceSchema> { [1] = StreamView },
                Limits,
                new Dictionary<(int Ordinal, string Alias), DatasetSourceSchema> { [(1, "permit")] = PermitView },
                Subjects)];

        var narrowed = Validate(ReportDatasetColumnKind.Number);
        var warning = Assert.Single(narrowed, d => d.MessageKey == "rds.check.numberNarrowed");
        Assert.Equal((DatasetDiagnosticLevel.Warning, 1, "Emission"), (warning.Level, warning.SourceOrdinal, warning.ColumnCode));
        Assert.DoesNotContain(narrowed, d => d.Level == DatasetDiagnosticLevel.Error);

        var wide = Validate(ReportDatasetColumnKind.WideNumber);
        Assert.DoesNotContain(wide, d => d.MessageKey == "rds.check.numberNarrowed" || d.Level == DatasetDiagnosticLevel.Error);

        // Ключ із дробового числа — та сама помилка типу, що й для таблиць.
        Assert.Contains(Validate(ReportDatasetColumnKind.Key), d => d.MessageKey == "rds.check.sourceColumnType");
    }

    [Theory]
    [InlineData(ReportDatasetColumnKind.Number, ReportDatasetColumnKind.WideNumber, true)]
    [InlineData(ReportDatasetColumnKind.Key, ReportDatasetColumnKind.WideNumber, true)]
    [InlineData(ReportDatasetColumnKind.WideNumber, ReportDatasetColumnKind.Number, false)]
    [InlineData(ReportDatasetColumnKind.WideNumber, ReportDatasetColumnKind.Text, true)]
    public void Широке_число_ширше_за_число_і_ключ(ReportDatasetColumnKind from, ReportDatasetColumnKind to, bool widening)
        => Assert.Equal(widening, ReportDatasetValidator.IsWidening(from, to));
}
