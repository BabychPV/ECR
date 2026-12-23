// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.MonthColumnRecheck.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ b27 (P-1201-SUBMIT-LOCK, огляд R3): частини без суми в МІСЯЧНІЙ колонці таблиці «місяці в колонках» (Land) підлягають
/// стану періоду КОЛОНКИ (<c>EditDecision.ColumnPeriod</c>), а не періоду екземпляра таблиці (якоря). Повторна перевірка
/// під замком бере й читає саме період колонки — як PATCH (<c>CheckLockedColumnPeriods</c>).
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЯ (локально): у <c>AnnualDecisionRecheck.GoverningPeriod</c> повернути період екземпляра замість
/// <c>ColumnPeriod</c> → обидва тести червоні: (a) 200 замість 403 (частини записано в поданий вересень), (b) 403
/// <c>DocumentSubmitted</c> замість 200 (замкнено поданий січень-якір, хоча рішення про вересень дозволене).
/// </remarks>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>(a) Якір-січень — чернетка; вересень подано між рішенням про колонку M9 і комітом → відмова, частин немає.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-SUBMIT-LOCK")]
    public async Task Місячна_колонка_вересень_подано_між_рішенням_і_записом_частини_не_пишуться()
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            var (sheetDefId, userId) = await YearSheetAndUserAsync(s).ConfigureAwait(true);
            var race = new DecisionRace();
            using var app = new EcrApiFactory(sql);
            using var racing = RacingDecision(app, race);
            using var client = await SignedInAsync(racing, s.UserName).ConfigureAwait(true);
            await AddSeptemberPermitAsync(client, app, s).ConfigureAwait(true);

            race.AfterDecision = () => SetYearSheetSubmittedAsync(s.DocumentId, sheetDefId, YearSeptember, userId);
            var split = await SplitSeptemberWithoutTotalAsync(app, client, s).ConfigureAwait(true);
            var body = await split.Content.ReadAsStringAsync().ConfigureAwait(true);

            Assert.True(race.Fired, "обгортка служби доступу не вклинилась");
            Assert.True(split.StatusCode == HttpStatusCode.Forbidden, $"{split.StatusCode}: {body}\n{app.ErrorsText}");
            Assert.Equal("DocumentSubmitted", JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
            Assert.Equal(0, await YearPartCountAsync(s).ConfigureAwait(true));
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>(b) Якір-січень подано, вересень відкритий: рішення про M9 дозволене — повторна перевірка не відмовляє.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-SUBMIT-LOCK")]
    public async Task Місячна_колонка_якір_подано_вересень_відкритий_частини_пишуться()
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            var (sheetDefId, userId) = await YearSheetAndUserAsync(s).ConfigureAwait(true);
            var race = new DecisionRace();
            using var app = new EcrApiFactory(sql);
            using var racing = RacingDecision(app, race);
            using var client = await SignedInAsync(racing, s.UserName).ConfigureAwait(true);
            await AddSeptemberPermitAsync(client, app, s).ConfigureAwait(true);
            await SetYearSheetSubmittedAsync(s.DocumentId, sheetDefId, YearAnchor, userId).ConfigureAwait(true);

            var split = await SplitSeptemberWithoutTotalAsync(app, client, s).ConfigureAwait(true);
            var body = await split.Content.ReadAsStringAsync().ConfigureAwait(true);

            Assert.True(split.StatusCode == HttpStatusCode.OK, $"{split.StatusCode}: {body}\n{app.ErrorsText}");
            Assert.Equal(2, await YearPartCountAsync(s).ConfigureAwait(true));
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>Дозвіл B з 15.09 — щоб вересень ділився між двома дозволами.</summary>
    private static async Task AddSeptemberPermitAsync(HttpClient client, EcrApiFactory app, YearScenario s)
    {
        var add = await client.PostAsJsonAsync(
            new Uri($"{Base(s.DocumentId)}/rows", UriKind.Relative),
            new
            {
                tableInstanceId = s.AnchorInstanceId,
                rowKey = s.RowKey,
                columnCode = s.PermitColumnCode,
                registryEntryId = s.PermitBId,
                validFrom = "2099-09-15",
            }).ConfigureAwait(false);
        Assert.True(
            add.StatusCode == HttpStatusCode.OK,
            $"add: {add.StatusCode}: {await add.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    /// <summary>Поділ колонки M9 з якоря; друга частина порожня — суми немає, PATCH не йде.</summary>
    private static async Task<HttpResponseMessage> SplitSeptemberWithoutTotalAsync(EcrApiFactory app, HttpClient client, YearScenario s)
    {
        var row = await SliceRowAsync(app, client, s, s.AnchorInstanceId).ConfigureAwait(false);
        return await client.PutAsJsonAsync(
            new Uri($"{Base(s.DocumentId)}/splits", UriKind.Relative),
            new
            {
                periodKey = YearAnchor,
                items = new[]
                {
                    new
                    {
                        tableInstanceId = s.AnchorInstanceId,
                        rowKey = s.RowKey,
                        columnCode = s.SepColumnCode,
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        parts = new decimal?[] { 5m, null },
                        expectedParts = new decimal?[] { null, null },
                    },
                },
            }).ConfigureAwait(false);
    }

    private async Task<(int SheetDefId, int UserId)> YearSheetAndUserAsync(YearScenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tableDefId = await db.TableInstances.AsNoTracking()
            .Where(i => i.PeriodKeyValue == YearAnchor && i.Id == s.AnchorInstanceId)
            .Select(i => i.TableDefId).SingleAsync().ConfigureAwait(false);
        var sheetDefId = await db.TableDefs.AsNoTracking()
            .Where(t => t.Id == tableDefId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(false);
        var userId = await db.Users.AsNoTracking()
            .Where(u => u.UserName == s.UserName).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        return (sheetDefId, userId);
    }

    /// <summary>«Інший користувач» подає аркуш періоду <paramref name="periodKey"/> — окремим з'єднанням.</summary>
    private async Task SetYearSheetSubmittedAsync(long documentId, int sheetDefId, int periodKey, int userId)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var state = new ApprovalState(documentId, sheetDefId, periodKey);
        state.Submit(userId, DateTime.UtcNow.AddMinutes(-1));
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<int> YearPartCountAsync(YearScenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.CellPermitParts.AsNoTracking()
            .CountAsync(p => p.DocumentId == s.DocumentId && p.ColumnDefId == s.SepColumnId).ConfigureAwait(false);
    }

    private async Task ResetYearAsync(YearScenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await YearLayoutCleanup.ResetAsync(db, [s.TemplateVersionId]).ConfigureAwait(false);
    }
}
