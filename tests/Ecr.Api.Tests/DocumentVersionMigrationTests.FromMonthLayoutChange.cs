// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthLayoutChange.cs
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 L1 (знахідка 3): зміна розкладки «по місяцях → рік» разом із переносом «з січня наступного року». Минулий рік
/// відкривається у СВОЇЙ розкладці (<c>PerMonthCopies</c>), а не в розкладці чинної версії (<c>YearWithMonthColumns</c>):
/// картка й перелік беруть розкладку версії ПЕРІОДУ запиту (<c>TemplateVersionOf(d.ProjectId, d.TemplateId, період)</c>),
/// без періоду — типової версії, як доти. Клієнт нічого не міняє: <c>DocumentPage.tsx</c> бере <c>isYearLayout(templateLayout)</c>
/// із картки ЦЬОГО періоду (<c>?periodKey=…</c>), тож перекидання на якір-січень вмикається лише для року на новій версії.
/// </summary>
/// <remarks>
/// Світ — два роки (209812, 209901, 209902), перенос «з 209901»; розкладка v2 ставиться прямим <c>UPDATE</c>
/// (цільова версія світу опублікована, структурно заморожена; для читання розкладки структура таблиць неважлива).
/// Картку року на новій версії не читаємо: її шлях (<c>StaleResultsYearCardAsync</c>) очікує справжньої річної структури таблиць.
/// Мутаційний доказ: у <c>DocumentStore.FindAsync</c> замінити <c>document.PeriodLayout ?? …</c> на
/// <c>document.VersionFacts?.Layout</c> — червоніє картка 209812; у <c>ProjectRows</c> прибрати вираз за <c>layoutKey</c> — червоніє перелік.
/// </remarks>
public sealed partial class DocumentVersionMigrationTests
{
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task З_місяця_зі_зміною_розкладки_минулий_рік_відкривається_у_своїй_розкладці()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            Periods = [209812, 209901, 209902],
            FromPeriodKey = 209901,
        }).ConfigureAwait(true);

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var layout = (byte)TemplateLayout.YearWithMonthColumns;
            var target = w.TargetVersionId;
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = {layout} WHERE Id = {target}").ConfigureAwait(true);
        }

        var perMonth = nameof(TemplateLayout.PerMonthCopies);
        var year = nameof(TemplateLayout.YearWithMonthColumns);

        // Перелік за період: версія періоду — розкладка періоду.
        foreach (var (period, expected) in new[] { (209812, perMonth), (209901, year), (209902, year) })
        {
            var row = await ListedAsync(w, $"periodKey={Inv(period)}").ConfigureAwait(true);
            Assert.True(row is not null, $"документа немає в переліку за {period}");
            Assert.Equal(expected, row.Value.GetProperty("templateLayout").GetString());
        }

        // Перелік за рік (без періоду): розкладка версії на кінець року.
        var rowOfLastYear = await ListedAsync(w, "year=2098").ConfigureAwait(true);
        Assert.Equal(perMonth, rowOfLastYear!.Value.GetProperty("templateLayout").GetString());
        var rowOfYear = await ListedAsync(w, "year=2099").ConfigureAwait(true);
        Assert.Equal(year, rowOfYear!.Value.GetProperty("templateLayout").GetString());

        // Без періоду й року — типова (чинна) версія, як доти.
        var rowOfDefault = await ListedAsync(w, string.Empty).ConfigureAwait(true);
        Assert.Equal(year, rowOfDefault!.Value.GetProperty("templateLayout").GetString());

        // Картка минулого року — «по місяцях» (без періоду — типова версія).
        var card = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}?periodKey=209812").ConfigureAwait(true);
        Assert.Equal(perMonth, card.GetProperty("templateLayout").GetString());
        var cardOfDefault = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}").ConfigureAwait(true);
        Assert.Equal(year, cardOfDefault.GetProperty("templateLayout").GetString());
    }

    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Без_зміни_розкладки_перенос_з_місяця_не_міняє_розкладку_картки_й_переліку()
    {
        using var w = await ArrangeFromMonthAsync().ConfigureAwait(true);
        var perMonth = nameof(TemplateLayout.PerMonthCopies);

        foreach (var period in new[] { 209901, 209903 })
        {
            var row = await ListedAsync(w, $"periodKey={Inv(period)}").ConfigureAwait(true);
            Assert.Equal(perMonth, row!.Value.GetProperty("templateLayout").GetString());
            var card = await WorldJsonAsync(w, $"/api/v1/documents/{Inv(w.DocumentId)}?periodKey={Inv(period)}").ConfigureAwait(true);
            Assert.Equal(perMonth, card.GetProperty("templateLayout").GetString());
        }
    }
}
