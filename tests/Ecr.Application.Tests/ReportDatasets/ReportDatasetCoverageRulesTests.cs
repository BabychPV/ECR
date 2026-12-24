// tests/Ecr.Application.Tests/ReportDatasets/ReportDatasetCoverageRulesTests.cs
using System.Globalization;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// Покриття набору при зміні шаблону (docs/design/report-datasets/PLAN.md, 6.2): таблиця зникла, колонка зникла, конфлікт
/// типів у версіях, нові колонки — на синтетичній історії версій.
/// </summary>
[Trait("Requirement", "RDS")]
public sealed class ReportDatasetCoverageRulesTests
{
    private static readonly DatasetTableKey Table = new("Land", "S", "T");

    [Fact]
    public void Незмінна_таблиця_зауважень_не_дає()
    {
        var items = Evaluate(
            [Source(("Volume", "Vol"), ("Note", "Note"))],
            History(
                Version("1", ("Vol", CellDataType.Decimal), ("Note", CellDataType.String)),
                Version("2", ("Vol", CellDataType.Decimal), ("Note", CellDataType.String))));

        Assert.Empty(items);
    }

    [Fact]
    public void Таблиці_немає_в_жодній_версії_попередження()
    {
        var unknown = Evaluate([Source(("Volume", "Vol"))]);
        var never = Evaluate([Source(("Volume", "Vol"))], History(Gone("1"), Gone("2")));

        Assert.Equal(["rds.coverage.tableUnknown"], unknown.Select(d => d.MessageKey).ToList());
        Assert.Equal(["rds.coverage.tableUnknown"], never.Select(d => d.MessageKey).ToList());
        Assert.Equal(DatasetDiagnosticLevel.Warning, unknown[0].Level);
        Assert.Equal(1, unknown[0].SourceOrdinal);
    }

    [Fact]
    public void Таблиця_зникла_в_останній_версії_попередження_лише_без_наступниці_й_без_закритої_межі()
    {
        var history = History(Version("1", ("Vol", CellDataType.Decimal)), Gone("2"));

        var open = Evaluate([Source(("Volume", "Vol"))], history);
        var closed = Evaluate([Source(("Volume", "Vol")) with { ToYearMonth = 202606 }], history);
        var succeeded = Evaluate(
            [Source(("Volume", "Vol")), Source(("Volume", "Vol")) with { TableCode = "T2", Succeeds = 1, FromYearMonth = 202607 }],
            history,
            new TemplateTableHistory(new DatasetTableKey("Land", "S", "T2"), [Gone("1"), Version("2", ("Vol", CellDataType.Decimal))], []));

        var item = Assert.Single(open);
        Assert.Equal(("rds.coverage.tableGone", DatasetDiagnosticLevel.Warning, "2"), (item.MessageKey, item.Level, item.MessageParams!["version"]));
        Assert.Empty(closed);
        Assert.Empty(succeeded);
    }

    [Fact]
    public void Факт_за_дозволом_не_звіряє_свої_колонки_з_колонками_шаблону()
    {
        TemplateTableVersion[] versions =
        [
            Version("1", ("Vol", CellDataType.Decimal)),
            Version("2", ("Vol", CellDataType.Decimal), ("Extra", CellDataType.Decimal)),
        ];
        var fact = Source(("Value", "Value"), ("Permit", "PermitCode")) with { Shape = ReportDatasetSourceShape.PermitFact };

        // Value й PermitCode — колонки вʼюхи факту, не таблиці шаблону: ні «колонка зникла», ні «нові колонки».
        Assert.Empty(Evaluate([fact], new TemplateTableHistory(Table, versions, [])));
    }

    [Fact]
    public void Замаплена_колонка_зникла_попередження_а_перейменована_ні()
    {
        TemplateTableVersion[] versions =
        [
            Version("1", ("Vol", CellDataType.Decimal), ("Note", CellDataType.String)),
            Version("2", ("Volume_m3", CellDataType.Decimal)),
        ];

        var gone = Evaluate([Source(("Volume", "Vol"), ("Note", "Note"))], new TemplateTableHistory(Table, versions, []));
        var renamed = Evaluate([Source(("Volume", "Vol"))], new TemplateTableHistory(Table, versions, [new("Vol", "Volume_m3")]));

        Assert.Equal(
            ["rds.coverage.columnGone|Volume|Vol", "rds.coverage.columnGone|Note|Note", "rds.coverage.newColumns||"],
            gone.Select(d => $"{d.MessageKey}|{d.ColumnCode}|{d.MessageParams!.GetValueOrDefault("column")}").ToList());
        Assert.DoesNotContain(renamed, d => d.MessageKey == "rds.coverage.columnGone");

        // Перейменована колонка — не «нова»: набір її вже читає під старим кодом.
        Assert.DoesNotContain(renamed, d => d.MessageKey == "rds.coverage.newColumns");
    }

    [Fact]
    public void Колонка_відбору_рядків_і_перша_непорожня_теж_перевіряються()
    {
        var source = Source(("Volume", "Vol")) with
        {
            RowFilter = [new DatasetRowFilterSpec("Kind", "eq", ["A"])],
            Map = new Dictionary<string, DatasetMapSpec>
            {
                ["Volume"] = new(ReportDatasetMapKind.FirstNonEmpty, Columns: ["Vol", "VolOld"]),
            },
        };

        var items = Evaluate(
            [source],
            History(
                Version("1", ("Vol", CellDataType.Decimal), ("VolOld", CellDataType.Decimal), ("Kind", CellDataType.String)),
                Version("2", ("Vol", CellDataType.Decimal))));

        Assert.Equal(
            ["VolOld|Volume", "Kind|"],
            items.Where(d => d.MessageKey == "rds.coverage.columnGone").Select(d => $"{d.MessageParams!["column"]}|{d.ColumnCode}").ToList());
    }

    [Fact]
    public void Різні_родини_типу_у_версіях_помилка_а_ціле_й_дробове_ні()
    {
        var conflict = Evaluate(
            [Source(("Volume", "Vol"))],
            History(Version("1", ("Vol", CellDataType.String)), Version("2", ("Vol", CellDataType.Decimal))));
        var numeric = Evaluate(
            [Source(("Volume", "Vol"))],
            History(Version("1", ("Vol", CellDataType.Int)), Version("2", ("Vol", CellDataType.Decimal)), Version("3", ("Vol", CellDataType.Formula))));

        var item = Assert.Single(conflict);
        Assert.Equal(("rds.coverage.typeConflict", DatasetDiagnosticLevel.Error, "Volume"), (item.MessageKey, item.Level, item.ColumnCode));
        Assert.Equal("text (1); number (2)", item.MessageParams!["types"]);
        Assert.Empty(numeric);
    }

    [Fact]
    public void Нові_колонки_довідка_а_незамаплені_з_першої_версії_ні()
    {
        var items = Evaluate(
            [Source(("Volume", "Vol"))],
            History(
                Version("1", ("Vol", CellDataType.Decimal), ("Skipped", CellDataType.String)),
                Version(
                    "2",
                    ("Vol", CellDataType.Decimal),
                    ("Skipped", CellDataType.String),
                    ("Density", CellDataType.Decimal),
                    ("Site", CellDataType.String))));

        var item = Assert.Single(items);
        Assert.Equal(("rds.coverage.newColumns", DatasetDiagnosticLevel.Info), (item.MessageKey, item.Level));
        Assert.Equal(("Density, Site", "2"), (item.MessageParams!["columns"], item.MessageParams["count"]));
    }

    [Fact]
    public void Службові_й_супутні_колонки_вʼюхи_не_вважаються_зниклими()
    {
        // _RowKey — службова; Site_Text — супутник довідника Site; Phantom — колонки з таким кодом не було ніколи.
        var items = Evaluate(
            [Source(("Key", "_RowKey"), ("Site", "Site_Text"), ("Odd", "Phantom"))],
            History(Version("1", ("Site", CellDataType.Lookup)), Version("2", ("Site", CellDataType.Lookup))));
        var companionGone = Evaluate(
            [Source(("Site", "Site_Text"))],
            History(Version("1", ("Site", CellDataType.Lookup)), Version("2", ("Other", CellDataType.String))));

        Assert.Empty(items);
        Assert.Contains(companionGone, d => d.MessageKey == "rds.coverage.columnGone" && d.MessageParams!["column"] == "Site");
    }

    [Fact]
    public void Місячна_родина_у_джерелі_місяць_рядок_не_вважається_зниклою_колонкою()
    {
        // Land_RunningHoursMonthly зник як окрема колонка, але родина _M01.._M12 є: вʼюха «місяць — рядок» віддає її однією колонкою.
        var history = History(
            Version("1", ("Hours", CellDataType.Decimal), ("Hours_M01", CellDataType.Decimal)),
            Version("2") with
            {
                Columns = [new TemplateTableColumn("Hours_M01", CellDataType.Decimal, 1, ["Hours"]), new TemplateTableColumn("Hours_M12", CellDataType.Decimal, 12, ["Hours"])],
            });
        var monthRows = Source(("Volume", "Hours")) with { Shape = ReportDatasetSourceShape.MonthRows };
        var wide = Source(("Volume", "Hours"));

        Assert.DoesNotContain(Evaluate([monthRows], history), d => d.MessageKey == "rds.coverage.columnGone");
        // Широка вʼюха родини не складає: там колонки <Код> справді немає.
        Assert.Contains(Evaluate([wide], history), d => d.MessageKey == "rds.coverage.columnGone");
        // Без жодного місяця родини колонка зникла й для «місяць — рядок».
        var noFamily = History(Version("1", ("Hours", CellDataType.Decimal)), Version("2", ("Other", CellDataType.Decimal)));
        Assert.Contains(Evaluate([monthRows], noFamily), d => d.MessageKey == "rds.coverage.columnGone");
    }

    [Fact]
    public void Кандидат_рахується_останньою_версією()
    {
        var items = Evaluate(
            [Source(("Volume", "Vol"))],
            History(
                Version("1", ("Vol", CellDataType.Decimal)),
                new TemplateTableVersion(30, "3-draft", IsCandidate: true, HasTable: true, [new("Other", CellDataType.Decimal)])));

        Assert.Contains(items, d => d.MessageKey == "rds.coverage.columnGone" && d.MessageParams!["version"] == "3-draft");
    }

    [Fact]
    public void Таблиці_опису_без_повторів_і_без_порожніх()
    {
        var spec = Spec(
        [
            Source(("Volume", "Vol")),
            Source(("Volume", "Vol")) with { SheetCode = "s" },
            Source(("Volume", "Vol")) with { TableCode = " " },
        ]);

        Assert.Equal([Table], ReportDatasetCoverageRules.Tables(spec));
    }

    private static IReadOnlyList<DatasetDiagnostic> Evaluate(IReadOnlyList<DatasetSourceSpec> sources, params TemplateTableHistory[] histories)
        => ReportDatasetCoverageRules.Evaluate(Spec(sources), histories);

    private static ReportDatasetSpec Spec(IReadOnlyList<DatasetSourceSpec> sources) => new(
        ReportDatasetSpec.CurrentSchema,
        "Water",
        new Dictionary<string, string> { ["en"] = "Water" },
        null,
        null,
        [new("Volume", ReportDatasetColumnKind.Number), new("Note", ReportDatasetColumnKind.Text)],
        sources);

    private static DatasetSourceSpec Source(params (string Column, string Source)[] map) => new(
        null,
        Table.TemplateCode,
        Table.SheetCode,
        Table.TableCode,
        ReportDatasetSourceShape.Wide,
        null,
        null,
        null,
        null,
        null,
        map.ToDictionary(m => m.Column, m => new DatasetMapSpec(ReportDatasetMapKind.Column, Column: m.Source)));

    private static TemplateTableHistory History(params TemplateTableVersion[] versions) => new(Table, versions, []);

    private static TemplateTableVersion Version(string number, params (string Code, CellDataType Type)[] columns)
        => new(int.Parse(number, CultureInfo.InvariantCulture), number, false, true, [.. columns.Select(c => new TemplateTableColumn(c.Code, c.Type))]);

    private static TemplateTableVersion Gone(string number) => new(int.Parse(number, CultureInfo.InvariantCulture), number, false, false, []);
}
