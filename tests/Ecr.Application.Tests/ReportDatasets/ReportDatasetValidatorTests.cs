using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// Правила публікації редакції звітного набору (docs/design/report-datasets/PLAN.md, розд. 6.1).
/// </summary>
/// <remarks>
/// Опорний сценарій — той, заради якого набори зроблено: таблиця шаблону змінилась посеред року, стара діє до червня,
/// нова — з липня, а звіт має читати 12 місяців одним запитом.
/// </remarks>
public sealed class ReportDatasetValidatorTests
{
    private static readonly ReportDatasetLimits Limits = new();

    private static readonly DatasetSourceSchema OldTable = new(
        "v_Land_Water_WaterOld",
        Exists: true,
        [
            new DatasetSourceColumn("_PeriodKey", "int", ReportDatasetColumnKind.Number, IsService: true, IsCompanion: false),
            new DatasetSourceColumn("Vol", "decimal", ReportDatasetColumnKind.Number, false, false),
            new DatasetSourceColumn("Note", "nvarchar", ReportDatasetColumnKind.Text, false, false),
            new DatasetSourceColumn("Unit_Id", "int", ReportDatasetColumnKind.Key, false, true),
        ]);

    private static readonly DatasetSourceSchema NewTable = new(
        "v_Land_Water_WaterNew_m",
        Exists: true,
        [
            new DatasetSourceColumn("_PeriodKey", "int", ReportDatasetColumnKind.Number, true, false),
            new DatasetSourceColumn("Volume", "decimal", ReportDatasetColumnKind.Number, false, false),
            new DatasetSourceColumn("Comment", "nvarchar", ReportDatasetColumnKind.Text, false, false),
        ]);

    private static Dictionary<int, DatasetSourceSchema> Schemas => new() { [1] = OldTable, [2] = NewTable };

    private static ReportDatasetSpec TwoTables(
        int? oldTo = 202606,
        int? newFrom = 202607,
        ReportDatasetColumnKind volumeKind = ReportDatasetColumnKind.Number,
        string newVolumeColumn = "Volume")
        => new(
            ReportDatasetSpec.CurrentSchema,
            "WaterIntake",
            new Dictionary<string, string> { ["en"] = "Water intake" },
            null,
            "SSRS: Water report",
            [
                new DatasetColumnSpec("Volume", volumeKind),
                new DatasetColumnSpec("Note", ReportDatasetColumnKind.Text),
            ],
            [
                new DatasetSourceSpec(
                    "old", "Land", "Water", "WaterOld", ReportDatasetSourceShape.Wide, null, oldTo, null, null, null,
                    new Dictionary<string, DatasetMapSpec>
                    {
                        ["Volume"] = new(ReportDatasetMapKind.Column, Column: "Vol"),
                        ["Note"] = new(ReportDatasetMapKind.Column, Column: "Note"),
                    }),
                new DatasetSourceSpec(
                    "new", "Land", "Water", "WaterNew", ReportDatasetSourceShape.MonthRows, newFrom, null, null, Succeeds: 1, null,
                    new Dictionary<string, DatasetMapSpec>
                    {
                        ["Volume"] = new(ReportDatasetMapKind.Column, Column: newVolumeColumn),
                        ["Note"] = new(ReportDatasetMapKind.Column, Column: "Comment"),
                    }),
            ]);

    private static List<string> Errors(IReadOnlyList<DatasetDiagnostic> diagnostics)
        => [.. diagnostics.Where(d => d.Level == DatasetDiagnosticLevel.Error).Select(d => d.MessageKey)];

    [Fact]
    public void Дві_таблиці_з_межею_в_липні_проходять_без_помилок_і_попереджень()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(), null, Schemas, Limits);

        Assert.DoesNotContain(diagnostics, d => d.Level != DatasetDiagnosticLevel.Info);
    }

    [Fact]
    public void Перетин_меж_наступниці_є_помилкою_бо_рядок_потрапив_би_у_звіт_двічі()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(oldTo: 202607, newFrom: 202607), null, Schemas, Limits);

        Assert.Contains("rds.check.boundOverlap", Errors(diagnostics));
    }

    [Fact]
    public void Дірка_між_межами_є_попередженням_а_не_помилкою()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(oldTo: 202605, newFrom: 202607), null, Schemas, Limits);

        Assert.Empty(Errors(diagnostics));
        Assert.Contains(diagnostics, d => d is { Level: DatasetDiagnosticLevel.Warning, MessageKey: "rds.check.boundGap", SourceOrdinal: 2 });
    }

    [Fact]
    public void Межа_грудень_січень_не_є_діркою()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(oldTo: 202512, newFrom: 202601), null, Schemas, Limits);

        Assert.DoesNotContain(diagnostics, d => d.MessageKey is "rds.check.boundGap" or "rds.check.boundOverlap");
    }

    [Fact]
    public void Наступниця_без_меж_є_помилкою()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(oldTo: null), null, Schemas, Limits);

        Assert.Contains("rds.check.boundOpen", Errors(diagnostics));
    }

    [Fact]
    public void Колонки_якої_немає_в_джерелі_названо_з_номером_джерела_і_колонкою_набору()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(newVolumeColumn: "Gone"), null, Schemas, Limits);

        var error = Assert.Single(diagnostics, d => d.MessageKey == "rds.check.sourceColumnMissing");
        Assert.Equal(2, error.SourceOrdinal);
        Assert.Equal("Volume", error.ColumnCode);
    }

    [Fact]
    public void Текст_джерела_в_числову_колонку_набору_заборонено()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(newVolumeColumn: "Comment"), null, Schemas, Limits);

        Assert.Contains("rds.check.sourceColumnType", Errors(diagnostics));
    }

    [Fact]
    public void Число_джерела_в_текстову_колонку_набору_дозволено()
    {
        var diagnostics = ReportDatasetValidator.Validate(TwoTables(volumeKind: ReportDatasetColumnKind.Text), null, Schemas, Limits);

        Assert.Empty(Errors(diagnostics));
    }

    [Fact]
    public void Вʼюхи_джерела_немає_помилка_називає_вʼюху()
    {
        var schemas = Schemas;
        schemas[2] = new DatasetSourceSchema("v_Land_Water_WaterNew_m", Exists: false, []);

        var diagnostics = ReportDatasetValidator.Validate(TwoTables(), null, schemas, Limits);

        var error = Assert.Single(diagnostics, d => d.MessageKey == "rds.check.sourceViewMissing");
        Assert.Equal("v_Land_Water_WaterNew_m", error.MessageParams!["view"]);
    }

    [Fact]
    public void Колонку_діючої_редакції_не_можна_прибрати()
    {
        var published = TwoTables();
        var draft = published with { Columns = [published.Columns[0]] };

        var diagnostics = ReportDatasetValidator.Validate(draft, published, Schemas, Limits);

        var error = Assert.Single(diagnostics, d => d.MessageKey == "rds.check.columnRemoved");
        Assert.Equal("Note", error.ColumnCode);
    }

    [Fact]
    public void Колонку_діючої_редакції_не_можна_звузити_з_тексту_до_числа()
    {
        var published = TwoTables(volumeKind: ReportDatasetColumnKind.Text);

        var diagnostics = ReportDatasetValidator.Validate(TwoTables(), published, Schemas, Limits);

        Assert.Contains("rds.check.columnNarrowed", Errors(diagnostics));
    }

    [Fact]
    public void Колонку_діючої_редакції_можна_розширити_з_числа_до_тексту_і_додати_нову()
    {
        var published = TwoTables();
        var draft = TwoTables(volumeKind: ReportDatasetColumnKind.Text);
        draft = draft with { Columns = [.. draft.Columns, new DatasetColumnSpec("Extra", ReportDatasetColumnKind.Date)] };

        var diagnostics = ReportDatasetValidator.Validate(draft, published, Schemas, Limits);

        Assert.Empty(Errors(diagnostics));
    }

    [Theory]
    [InlineData("_Volume", "rds.check.columnCodeReserved")]
    [InlineData("Vol ume", "rds.check.columnCode")]
    [InlineData("Vol]; DROP VIEW x; --", "rds.check.columnCode")]
    public void Код_колонки_що_зламав_би_текст_вʼюхи_або_зіткнувся_зі_службовою_відхилено(string code, string expected)
    {
        var spec = TwoTables();
        spec = spec with { Columns = [.. spec.Columns, new DatasetColumnSpec(code, ReportDatasetColumnKind.Text)] };

        var diagnostics = ReportDatasetValidator.Validate(spec, null, Schemas, Limits);

        Assert.Contains(expected, Errors(diagnostics));
    }

    [Fact]
    public void Дубль_колонки_без_огляду_на_регістр_відхилено()
    {
        var spec = TwoTables();
        spec = spec with { Columns = [.. spec.Columns, new DatasetColumnSpec("volume", ReportDatasetColumnKind.Number)] };

        Assert.Contains("rds.check.columnDuplicate", Errors(ReportDatasetValidator.Validate(spec, null, Schemas, Limits)));
    }

    [Theory]
    [InlineData(ReportDatasetColumnKind.Number, "12.5", true)]
    [InlineData(ReportDatasetColumnKind.Number, "abc", false)]
    [InlineData(ReportDatasetColumnKind.Date, "2026-07-01", true)]
    [InlineData(ReportDatasetColumnKind.Date, "01.07.2026", false)]
    [InlineData(ReportDatasetColumnKind.Bool, "1", true)]
    [InlineData(ReportDatasetColumnKind.Bool, "yes", false)]
    [InlineData(ReportDatasetColumnKind.Text, "o'ld", true)]
    public void Константа_має_читатись_як_тип_колонки(ReportDatasetColumnKind kind, string value, bool fits)
    {
        var spec = TwoTables();
        var source = spec.Sources[0];
        spec = spec with
        {
            Columns = [.. spec.Columns, new DatasetColumnSpec("Const", kind)],
            Sources =
            [
                source with
                {
                    Map = new Dictionary<string, DatasetMapSpec>(source.Map) { ["Const"] = new(ReportDatasetMapKind.Constant, Value: value) },
                },
                spec.Sources[1],
            ],
        };

        var errors = Errors(ReportDatasetValidator.Validate(spec, null, Schemas, Limits));

        Assert.Equal(!fits, errors.Contains("rds.check.mapValueType"));
    }

    [Fact]
    public void Стеля_джерел_відмова_а_поріг_попередження()
    {
        var spec = TwoTables();
        var many = Enumerable.Repeat(spec.Sources[0] with { Succeeds = null }, 13).ToList();
        var schemas = Enumerable.Range(1, 13).ToDictionary(i => i, _ => OldTable);

        Assert.Contains(
            "rds.check.tooManySources",
            Errors(ReportDatasetValidator.Validate(spec with { Sources = many }, null, schemas, Limits)));
        Assert.Contains(
            ReportDatasetValidator.Validate(spec with { Sources = [.. many.Take(6)] }, null, schemas, Limits),
            d => d is { Level: DatasetDiagnosticLevel.Warning, MessageKey: "rds.check.manySources" });
    }

    [Fact]
    public void Аргументи_мапінгу_переживають_запис_і_читання()
    {
        DatasetMapSpec[] maps =
        [
            new(ReportDatasetMapKind.Column, Column: "Vol"),
            new(ReportDatasetMapKind.Constant, Value: "o'ld \"x\""),
            new(ReportDatasetMapKind.FirstNonEmpty, Columns: ["A", "B"]),
            new(ReportDatasetMapKind.Service, Service: "year"),
            new(ReportDatasetMapKind.Empty),
        ];

        foreach (var map in maps)
        {
            var back = DatasetMapSpec.FromArgsJson(map.Kind, map.ToArgsJson());

            Assert.Equal(map.Kind, back.Kind);
            Assert.Equal(map.Column, back.Column);
            Assert.Equal(map.Value, back.Value);
            Assert.Equal(map.Columns, back.Columns);
            Assert.Equal(map.Service, back.Service);
        }
    }
}
