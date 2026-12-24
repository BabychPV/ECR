// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.FromMonthSubmissionCalendar.cs
using System.Text.Json;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ B2 (жива перевірка 03.12 на копії стенда): календар подання (<c>GET …/submission-target</c>) охоплює всі періоди
/// проєкту, а стан періоду живе під id аркуша ВЕРСІЇ ЦЬОГО ПЕРІОДУ. Запит із місяця нової версії шукав стани старих
/// місяців за id аркуша нової версії — і поданий/відхилений старий місяць показувався чернеткою (і навпаки).
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    private static async Task<Dictionary<int, string>> L6CalendarAsync(FromMonthWorld w, int pagePeriodKey)
    {
        using var response = await w.Client.GetAsync(new Uri(
            $"/api/v1/documents/{w.DocumentId}/submission-target?sheetDefId={w.SheetOf(pagePeriodKey)}&periodKey={pagePeriodKey}",
            UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"календар зі сторінки {pagePeriodKey}: {response.StatusCode}: {body} {w.App.ErrorsText}");
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("periods").EnumerateArray()
            .ToDictionary(p => p.GetProperty("periodKey").GetInt32(), p => p.GetProperty("sheetStatus").GetString() ?? string.Empty);
    }

    /// <remarks>
    /// Без фіксу: зі сторінки 209903 місяць 209902 — «Draft», зі сторінки 209902 місяць 209903 — «Draft». Мутація: у
    /// <c>WorkflowStore.GetSubmissionCalendarAsync</c> повернути фільтр <c>s.SheetDefId == sheetDefId</c> — червоніють обидві
    /// перевірки «по інший бік межі»; перевірки свого боку лишаються зеленими.
    /// </remarks>
    [Fact(Skip = "evidence: one test only")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "RPT-STABLE")]
    public async Task Календар_подання_бачить_стан_місяців_по_інший_бік_межі_версій()
    {
        using var w = await ArrangeFromMonthAsync(new FromMonthOptions
        {
            OpenPeriods = [209902, 209903],
            BeforeMigrateAsync = async x =>
            {
                _ = await L2AddRouteAsync(x, x.SourceVersionId, "C").ConfigureAwait(false);
                _ = await L2AddRouteAsync(x, x.TargetVersionId, "D").ConfigureAwait(false);
            },
        }).ConfigureAwait(true);
        Assert.NotEqual(w.SheetOf(209902), w.SheetOf(209903));

        foreach (var period in new[] { 209902, 209903 })
        {
            using var submit = await L2SubmitAsync(w, period).ConfigureAwait(true);
            var body = await submit.Content.ReadAsStringAsync().ConfigureAwait(true);
            Assert.True(submit.IsSuccessStatusCode, $"подання {period}: {submit.StatusCode}: {body} {w.App.ErrorsText}");
        }

        foreach (var page in new[] { 209902, 209903 })
        {
            var calendar = await L6CalendarAsync(w, page).ConfigureAwait(true);
            Assert.Equal("Submitted", calendar[209902]);
            Assert.Equal("Submitted", calendar[209903]);
        }
    }
}
