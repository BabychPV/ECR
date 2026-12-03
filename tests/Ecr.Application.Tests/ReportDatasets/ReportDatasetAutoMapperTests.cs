// tests/Ecr.Application.Tests/ReportDatasets/ReportDatasetAutoMapperTests.cs
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// Автомапінг нового джерела набору (docs/design/report-datasets/PLAN.md, 7.4): однаковий код → перейменування → схожість;
/// лише колонки даних сумісного типу; двозначну схожість не пропонує.
/// </summary>
[Trait("Requirement", "RDS")]
public sealed class ReportDatasetAutoMapperTests
{
    private static readonly IReadOnlyList<DatasetColumnRename> NoRenames = [];

    [Fact]
    public void Однаковий_код_виграє_без_огляду_на_регістр()
    {
        var proposals = Propose(
            [Number("Volume"), Text("Note")],
            [Data("VOLUME", ReportDatasetColumnKind.Number), Data("Note", ReportDatasetColumnKind.Text), Data("Volume_Total", ReportDatasetColumnKind.Number)]);

        Assert.Equal(
            [("Volume", "VOLUME", DatasetMapConfidence.Exact), ("Note", "Note", DatasetMapConfidence.Exact)],
            proposals.Select(p => (p.ColumnCode, p.SourceColumn!, p.Confidence)).ToList());
    }

    [Fact]
    public void Перейменування_веде_ланцюжком_у_будь_який_бік()
    {
        // Набір названо старим кодом Vol; у новій версії таблиці колонка — Volume_m3 (Vol → Volume → Volume_m3).
        var forward = Propose(
            [Number("Vol")],
            [Data("Volume_m3", ReportDatasetColumnKind.Number), Data("Other", ReportDatasetColumnKind.Number)],
            [new("Vol", "Volume"), new("Volume", "Volume_m3")]);
        // І навпаки: набір названо новим кодом, а джерело — стара версія таблиці.
        var backward = Propose(
            [Number("Volume_m3")],
            [Data("Vol", ReportDatasetColumnKind.Number)],
            [new("Vol", "Volume"), new("Volume", "Volume_m3")]);

        Assert.Equal(("Volume_m3", DatasetMapConfidence.Renamed), (forward[0].SourceColumn, forward[0].Confidence));
        Assert.Equal(("Vol", DatasetMapConfidence.Renamed), (backward[0].SourceColumn, backward[0].Confidence));
    }

    [Fact]
    public void Циклічні_перейменування_не_зависають()
    {
        var proposals = Propose(
            [Number("Alpha")],
            [Data("Omega", ReportDatasetColumnKind.Number)],
            [new("Alpha", "Beta"), new("Beta", "Alpha")]);

        Assert.Equal(DatasetMapConfidence.None, proposals[0].Confidence);
    }

    [Theory]
    [InlineData("WaterVolume", "Water_Volume")]     // ті самі літери
    [InlineData("Volume", "Volume_m3")]             // одна назва містить іншу
    [InlineData("Discharge", "Discharg")]           // різниця в один знак
    public void Схожа_назва_пропонується_з_позначкою_схожості(string column, string source)
    {
        var proposals = Propose([Number(column)], [Data(source, ReportDatasetColumnKind.Number), Data("Unrelated", ReportDatasetColumnKind.Number)]);

        Assert.Equal((source, DatasetMapConfidence.Similar), (proposals[0].SourceColumn, proposals[0].Confidence));
    }

    [Fact]
    public void Двозначну_схожість_не_пропонує()
    {
        // Два кандидати на одну колонку набору.
        var twoSources = Propose(
            [Number("Volume")],
            [Data("Volume_In", ReportDatasetColumnKind.Number), Data("Volume_Out", ReportDatasetColumnKind.Number)]);
        // Одна колонка джерела схожа на дві колонки набору.
        var twoColumns = Propose(
            [Number("Volume_In"), Number("Volume_Out")],
            [Data("Volume", ReportDatasetColumnKind.Number)]);

        Assert.All(twoSources.Concat(twoColumns), p => Assert.Equal(DatasetMapConfidence.None, p.Confidence));
        Assert.All(twoSources.Concat(twoColumns), p => Assert.Null(p.SourceColumn));
    }

    [Fact]
    public void Короткі_назви_за_схожістю_не_зводить()
    {
        var proposals = Propose([Number("Qty")], [Data("Qt", ReportDatasetColumnKind.Number)]);

        Assert.Equal(DatasetMapConfidence.None, proposals[0].Confidence);
    }

    [Fact]
    public void Несумісний_тип_службові_й_супутні_колонки_не_пропонує()
    {
        var proposals = Propose(
            [Number("Volume"), Text("_RowKey"), Text("Formula_Text")],
            [
                Data("Volume", ReportDatasetColumnKind.Text),                                           // текст у число — не можна
                new DatasetSourceColumn("_RowKey", "nvarchar", ReportDatasetColumnKind.Text, IsService: true, IsCompanion: false),
                new DatasetSourceColumn("Formula_Text", "nvarchar", ReportDatasetColumnKind.Text, IsService: false, IsCompanion: true),
            ]);

        Assert.All(proposals, p => Assert.Equal(DatasetMapConfidence.None, p.Confidence));
    }

    [Fact]
    public void Ширший_тип_набору_приймає_вужче_джерело()
    {
        // Число й дата в текстову колонку — сумісно; колонка джерела, вже взята точним збігом, удруге не йде.
        var proposals = Propose(
            [Text("Volume"), Text("Volume_Note")],
            [Data("Volume", ReportDatasetColumnKind.Number)]);

        Assert.Equal(("Volume", DatasetMapConfidence.Exact), (proposals[0].SourceColumn, proposals[0].Confidence));
        Assert.Equal(DatasetMapConfidence.None, proposals[1].Confidence);
    }

    [Fact]
    public void Пропозиція_є_на_кожну_колонку_набору_в_її_порядку()
    {
        var proposals = Propose([Number("B"), Number("A"), Number("C")], [Data("A", ReportDatasetColumnKind.Number)]);

        Assert.Equal(["B", "A", "C"], proposals.Select(p => p.ColumnCode).ToList());
        Assert.Equal([null, "A", null], proposals.Select(p => p.SourceColumn).ToList());
    }

    private static IReadOnlyList<DatasetMapProposal> Propose(
        IReadOnlyList<DatasetColumnSpec> columns, IReadOnlyList<DatasetSourceColumn> source, IReadOnlyList<DatasetColumnRename>? renames = null)
        => ReportDatasetAutoMapper.Propose(columns, new DatasetSourceSchema("rpt.v_T_S_T", true, source), renames ?? NoRenames);

    private static DatasetColumnSpec Number(string code) => new(code, ReportDatasetColumnKind.Number);

    private static DatasetColumnSpec Text(string code) => new(code, ReportDatasetColumnKind.Text);

    private static DatasetSourceColumn Data(string name, ReportDatasetColumnKind kind)
        => new(name, kind == ReportDatasetColumnKind.Text ? "nvarchar" : "decimal", kind, IsService: false, IsCompanion: false);
}
