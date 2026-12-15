using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ fx-lifecycle-not-submitted-grouped (тестер b75 MED-3: «Not submitted» — ~330 плоских рядків, обрізаних першими 200, свого
/// документа в переліку не знайти). Правило: для будь-якої кількості документів проєкту (до 200 і більше) не подане групується
/// за документом — кожен документ присутній рядком із лічильником; аркуші з переліком місяців (відхилені окремо) приходять для
/// відкритої групи; обрізання плоского переліку групи не зачіпає. Відповідь панелі й відповідь групи — до 300 КБ на масштабі
/// LAND_UI (огляд #1257).
/// </summary>
public sealed class ArchiveReadinessGroupingTests
{
    private const int PayloadLimit = 300 * 1024;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static SheetPeriodStatus Row(long document, string name, long sheet, string code, int period, short copy = 1, int status = 0)
        => new(document, name, sheet, code, new LocalizedText(new Dictionary<string, string> { ["en"] = code + " name" }), copy, period, status, false, false);

    [Fact]
    public void Рядок_на_документ_із_лічильником_і_відхиленими_за_номером()
    {
        var documents = ArchiveReadinessHandlers.SummarizeByDocument(
        [
            Row(2, "DOC-B", 20, "F1", 202603),
            Row(1, "DOC-A", 10, "F2", 202602, status: SheetPeriodStatus.RejectedStatus),
            Row(1, "DOC-A", 11, "F1", 202602),
            Row(1, "DOC-A", 10, "F2", 202601),
        ]);

        Assert.Equal(["DOC-A", "DOC-B"], documents.Select(d => d.DocumentName));
        Assert.Equal((1L, 3, 1), (documents[0].DocumentId, documents[0].Count, documents[0].RejectedCount));
        Assert.Equal((2L, 1, 0), (documents[1].DocumentId, documents[1].Count, documents[1].RejectedCount));
    }

    [Fact]
    public void Аркуші_документа_з_місяцями_по_зростанню_і_відхиленими_окремо()
    {
        var sheets = ArchiveReadinessHandlers.SheetsOf(1,
        [
            Row(2, "DOC-B", 20, "F1", 202603),
            Row(1, "DOC-A", 10, "F2", 202602, status: SheetPeriodStatus.RejectedStatus),
            Row(1, "DOC-A", 11, "F1", 202602),
            Row(1, "DOC-A", 10, "F2", 202601),
            Row(1, "DOC-A", 12, "F1", 202601, copy: 2),
        ]);

        Assert.Equal("DOC-A", sheets.DocumentName);
        Assert.Equal(["F1#1", "F1#2", "F2#1"], sheets.Sheets.Select(s => $"{s.SheetCode}#{s.CopyOrdinal}"));
        var f2 = sheets.Sheets.Single(s => s.DocumentSheetId == 10);
        Assert.Equal([202601, 202602], f2.PeriodKeys);
        Assert.Equal([202602], f2.RejectedPeriodKeys);
        Assert.Equal("F2 name", f2.SheetName["en"]);
        Assert.Empty(sheets.Sheets.Single(s => s.DocumentSheetId == 11).RejectedPeriodKeys);
        Assert.Empty(ArchiveReadinessHandlers.SheetsOf(99, [Row(1, "DOC-A", 10, "F2", 202601)]).Sheets);
    }

    [Fact]
    public void Двісті_документів_по_двадцять_аркушемісяців_усі_присутні_понад_межу_переліку()
    {
        var rows = Enumerable.Range(1, 200)
            .SelectMany(d => Enumerable.Range(1, 20).Select(i => Row(d, $"DOC-{d:D3}", (d * 100) + (i % 2), "F" + (i % 2), 202600 + ((i - 1) / 2) + 1)))
            .ToList();

        var documents = ArchiveReadinessHandlers.SummarizeByDocument(rows);

        Assert.True(rows.Count > ArchiveReadinessHandlers.MaxListed);
        Assert.Equal(200, documents.Count);
        Assert.All(documents, d => Assert.Equal(20, d.Count));
        Assert.Equal(rows.Count, documents.Sum(d => ArchiveReadinessHandlers.SheetsOf(d.DocumentId, rows).Sheets.Sum(s => s.PeriodKeys.Count)));
    }

    /// <summary>
    /// Огляд #1257: аркуші всіх документів в одній відповіді. Масштаб LAND_UI — 200 документів × 60 аркушів × 12 місяців, назви
    /// en/ru/kz довжиною копії b75 (у середньому 27 символів; кирилицю серіалізатор API екранує). Усі групи з аркушами важать
    /// мегабайти — тому панель несе рядок на документ, а аркуші приходять для відкритої групи.
    /// </summary>
    [Fact]
    public void Двісті_документів_по_шістдесят_аркушів_відповіді_до_300_КБ()
    {
        static LocalizedText Name(int i) => new(new Dictionary<string, string>
        {
            ["en"] = $"Emission source sheet {i:D2} totals",
            ["ru"] = $"Лист источника выбросов {i:D2} итог",
            ["kz"] = $"Шығарынды көзінің парағы {i:D2} жиыны",
        });
        var rows = Enumerable.Range(1, 200)
            .SelectMany(d => Enumerable.Range(1, 60).SelectMany(i => Enumerable.Range(1, 12).Select(m =>
                new SheetPeriodStatus(d, $"DOC-{d:D3}", (d * 1000) + i, $"S{i:D2}", Name(i), 1, 202600 + m, m % 4 == 0 ? 3 : 0, false, false))))
            .ToList();

        var panel = JsonSerializer.SerializeToUtf8Bytes(ArchiveReadinessHandlers.SummarizeByDocument(rows), Web).Length;
        var group = JsonSerializer.SerializeToUtf8Bytes(ArchiveReadinessHandlers.SheetsOf(1, rows), Web).Length;
        var allGroups = Enumerable.Range(1, 200).Sum(d => (long)JsonSerializer.SerializeToUtf8Bytes(ArchiveReadinessHandlers.SheetsOf(d, rows), Web).Length);

        Assert.True(panel < PayloadLimit, $"панель {panel} Б");
        Assert.True(group < PayloadLimit, $"група {group} Б");
        Assert.True(allGroups > 10L * PayloadLimit, $"усі групи разом {allGroups} Б — саме тому не в одній відповіді");
        Console.WriteLine($"MEASURE panel {panel} B, one group {group} B, all groups in one response would be {allGroups} B");
    }
}
