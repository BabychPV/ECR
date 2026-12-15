using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ fx-lifecycle-not-submitted-grouped (тестер b75 MED-3: «Not submitted» — ~330 плоских рядків, обрізаних першими 200, свого
/// документа в переліку не знайти). Правило: для будь-якої кількості документів проєкту (до 200 і більше) не подане групується
/// за документом — кожен документ присутній, у ньому аркуші з переліком місяців; обрізання переліку рядків групи не зачіпає.
/// </summary>
public sealed class ArchiveReadinessGroupingTests
{
    private static SheetPeriodStatus Row(long document, string name, long sheet, string code, int period, short copy = 1)
        => new(document, name, sheet, code, new LocalizedText(new Dictionary<string, string> { ["en"] = code + " name" }), copy, period, 0, false, false);

    [Fact]
    public void Групи_за_документом_аркуш_із_місяцями_по_зростанню()
    {
        var groups = ArchiveReadinessHandlers.GroupByDocument(
        [
            Row(2, "DOC-B", 20, "F1", 202603),
            Row(1, "DOC-A", 10, "F2", 202602),
            Row(1, "DOC-A", 11, "F1", 202602),
            Row(1, "DOC-A", 10, "F2", 202601),
            Row(1, "DOC-A", 12, "F1", 202601, copy: 2),
        ]);

        Assert.Equal(["DOC-A", "DOC-B"], groups.Select(g => g.DocumentName));
        var a = groups[0];
        Assert.Equal(1, a.DocumentId);
        Assert.Equal(4, a.Count);
        Assert.Equal(["F1#1", "F1#2", "F2#1"], a.Sheets.Select(s => $"{s.SheetCode}#{s.CopyOrdinal}"));
        Assert.Equal([202601, 202602], a.Sheets.Single(s => s.DocumentSheetId == 10).PeriodKeys);
        Assert.Equal("F2 name", a.Sheets.Single(s => s.DocumentSheetId == 10).SheetName["en"]);
        Assert.Equal(1, groups[1].Count);
    }

    [Fact]
    public void Двісті_документів_по_двадцять_аркушемісяців_усі_присутні_понад_межу_переліку()
    {
        var rows = Enumerable.Range(1, 200)
            .SelectMany(d => Enumerable.Range(1, 20).Select(i => Row(d, $"DOC-{d:D3}", d * 100 + (i % 2), "F" + (i % 2), 202600 + ((i - 1) / 2) + 1)))
            .ToList();

        var groups = ArchiveReadinessHandlers.GroupByDocument(rows);

        Assert.True(rows.Count > ArchiveReadinessHandlers.MaxListed);
        Assert.Equal(200, groups.Count);
        Assert.All(groups, g => Assert.Equal(20, g.Count));
        Assert.All(groups, g => Assert.Equal(2, g.Sheets.Count));
        Assert.Equal(rows.Count, groups.Sum(g => g.Sheets.Sum(s => s.PeriodKeys.Count)));
    }
}
