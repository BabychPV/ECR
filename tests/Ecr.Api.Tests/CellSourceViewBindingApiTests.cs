// tests/Ecr.Api.Tests/CellSourceViewBindingApiTests.cs
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Ecr.Api.Tests.PiRawDataStand;

namespace Ecr.Api.Tests;

/// <summary>
/// <c>D-603</c> крок 6: «Звідки це значення» для комірки, прив'язаної до PI (<c>ext.CellSourceBinding</c>), — вікно
/// ПРИВ'ЯЗКИ замість календарного місяця, блок <c>binding</c> (значення PI, позначка ручного значення) і довільний
/// діапазон <c>from</c>/<c>to</c> лише з правом інтеграції.
/// </summary>
/// <remarks>
/// Мутації (локально): (1) у <c>CellSourceHandler.ResolveAsync</c> не підміняти вікно прив'язкою — червоніє «вікно
/// 26.12–26.01»; (2) прибрати перевірку права в <c>Range</c> — червоніє «без права — 404»; (3) перевіряти межі ДО права —
/// червоніє «задовгий діапазон без права — теж 404».
/// </remarks>
[Collection("SqlServer")]
public sealed class CellSourceViewBindingApiTests(SqlServerFixture sql)
{
    /// <summary>Вікно M1 «з 26-го попереднього місяця по 25-те» у поясі Asia/Atyrau (+05:00).</summary>
    private static readonly DateTime WindowFrom = new(2025, 12, 25, 19, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime WindowTo = new(2026, 1, 25, 19, 0, 0, DateTimeKind.Utc);

    /// <summary>Перша точка ряду: щодня о 00:00Z, значення — номер дня від цієї дати.</summary>
    private static readonly DateTime Day0 = new(2025, 12, 20, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Прив_язана_комірка_вікно_прив_язки_значення_PI_і_ручне_значення()
    {
        var b = await ArrangeBoundAsync();
        var userName = await UserAsync(sql, ["Document.View"], [b.Stand.Doc.ProjectId]);
        await AddOverrideAsync(b, await UserIdAsync(userName), 700m);

        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, userName);

        var view = await GetJsonAsync(client, b.Url());

        // Вікно — прив'язки (26.12 — 26.01 місцевого, кінець виключно), а не січень.
        Assert.Equal(WindowFrom, view.GetProperty("periodFromUtc").GetDateTime().ToUniversalTime());
        Assert.Equal(WindowTo, view.GetProperty("periodToUtc").GetDateTime().ToUniversalTime());
        Assert.False(view.GetProperty("rangeIsCustom").GetBoolean());
        Assert.Equal(WindowFrom, view.GetProperty("rangeFromUtc").GetDateTime().ToUniversalTime());

        var binding = view.GetProperty("binding");
        Assert.Equal(b.BindingId, binding.GetProperty("bindingId").GetInt32());
        Assert.Equal("Sum", binding.GetProperty("aggregation").GetString());
        Assert.Equal("Custom", binding.GetProperty("window").GetProperty("kind").GetString());
        Assert.Equal(-1, binding.GetProperty("window").GetProperty("startMonthOffset").GetInt32());
        Assert.Equal(26, binding.GetProperty("window").GetProperty("startDay").GetInt32());
        Assert.Equal("2025-12-26T00:00", binding.GetProperty("localFrom").GetString());
        Assert.Equal("2026-01-26T00:00", binding.GetProperty("localTo").GetString());
        Assert.True(binding.GetProperty("allowManualOverride").GetBoolean());
        Assert.Equal(650m, Dec(binding.GetProperty("piValue")));
        Assert.Equal(31, binding.GetProperty("pointCount").GetInt32());
        Assert.Equal(700m, Dec(binding.GetProperty("cellValue")));

        var manual = binding.GetProperty("override");
        Assert.Equal("Лічильник замінено", manual.GetProperty("reason").GetString());
        Assert.Equal(userName, manual.GetProperty("setBy").GetString());
        Assert.Equal(700m, Dec(manual.GetProperty("value")));

        // Джерело — мапінг-якір зі згорткою прив'язки; точки й значення за правилом — за вікном прив'язки:
        // 26.12..25.01 = дні 6..36 від 20.12 → 31 точка, сума 651.
        var source = view.GetProperty("sources")[0];
        Assert.Equal(b.Stand.MapId, source.GetProperty("mapId").GetInt32());
        Assert.Equal(31, source.GetProperty("pointCount").GetInt64());
        Assert.Equal(651m, Dec(source.GetProperty("fold").GetProperty("value")));

        // Точки мапінгу-якоря — через комірку (mapId прив'язки — не «чужий»), лише вікна.
        var points = await GetJsonAsync(client, PointsUrl(b.Url(), b.Stand.MapId));
        Assert.Equal(31, points.GetProperty("items").GetArrayLength());

        // Комірка без прив'язки (M2) — блоку немає.
        var plain = await GetJsonAsync(client, b.Stand.CellSourceUrl(columnId: b.Stand.Doc.MonthColumnDefIds[1]));
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("binding").ValueKind);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Довільний_діапазон_без_права_інтеграції_та_сама_404_без_витоку()
    {
        var b = await ArrangeBoundAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, await UserAsync(sql, ["Document.View"], [b.Stand.Doc.ProjectId]));

        // Без параметрів — як і раніше.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, b.Url())).Status);

        var range = Range(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var tooLong = Range(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var invisible = await GetAsync(client, b.Stand.CellSourceUrl(rowKey: "NO_SUCH_ROW"));
        Assert.Equal(HttpStatusCode.NotFound, invisible.Status);

        // ⛔ Названий діапазон без права — РІВНО та сама відповідь, що невидима комірка, і для задовгого діапазону теж
        // (не 422: перевірка меж не відбувається до перевірки права).
        foreach (var url in new[]
                 {
                     b.Url() + range,
                     b.Url() + tooLong,
                     b.Url() + "&from=2025-01-01T00:00:00Z",
                     PointsUrl(b.Url(), b.Stand.MapId) + range,
                     SeriesUrl(b.Url(), b.Stand.MapId) + range,
                 })
        {
            var response = await GetAsync(client, url);
            Assert.Equal(HttpStatusCode.NotFound, response.Status);
            Assert.Equal(ErrorCode(invisible.Body), ErrorCode(response.Body));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Довільний_діапазон_з_Integration_View_точки_поза_вікном_і_стеля_366_діб()
    {
        var b = await ArrangeBoundAsync();
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(
            app, await UserAsync(sql, ["Document.View", "Integration.View"], [b.Stand.Doc.ProjectId]));

        // 20.12 .. 30.12 — 10 точок, із них 6 ДО вікна прив'язки.
        var from = Day0;
        var to = Day0.AddDays(10);
        var view = await GetJsonAsync(client, b.Url() + Range(from, to));
        Assert.True(view.GetProperty("rangeIsCustom").GetBoolean());
        Assert.Equal(from, view.GetProperty("rangeFromUtc").GetDateTime().ToUniversalTime());
        Assert.Equal(to, view.GetProperty("rangeToUtc").GetDateTime().ToUniversalTime());

        // Вікно комірки й значення за правилом — ті самі: діапазон змінює лише перегляд точок.
        Assert.Equal(WindowFrom, view.GetProperty("periodFromUtc").GetDateTime().ToUniversalTime());
        var source = view.GetProperty("sources")[0];
        Assert.Equal(10, source.GetProperty("pointCount").GetInt64());
        Assert.Equal(651m, Dec(source.GetProperty("fold").GetProperty("value")));

        var points = await GetJsonAsync(client, PointsUrl(b.Url(), b.Stand.MapId) + Range(from, to));
        var stamps = points.GetProperty("items").EnumerateArray()
            .Select(p => p.GetProperty("timestamp").GetDateTime().ToUniversalTime()).ToList();
        Assert.Equal(10, stamps.Count);
        Assert.Contains(Day0, stamps);

        var series = await GetJsonAsync(client, SeriesUrl(b.Url(), b.Stand.MapId) + Range(from, to));
        Assert.Equal(10, series.GetProperty("totalPoints").GetInt64());

        // Стеля 366 діб і неповний діапазон — 422 (людині з правом).
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity,
            (await GetAsync(client, b.Url() + Range(from, from.AddDays(367)))).Status);
        Assert.Equal(
            HttpStatusCode.OK,
            (await GetAsync(client, b.Url() + Range(from, from.AddDays(366)))).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await GetAsync(client, b.Url() + "&to=2026-01-01T00:00:00Z")).Status);
    }

    private static string Range(DateTime from, DateTime to) => $"&from={Escape(Iso(from))}&to={Escape(Iso(to))}";

    private static string PointsUrl(string summaryUrl, int mapId)
        => summaryUrl.Replace("/cell-source?", "/cell-source/points?", StringComparison.Ordinal)
           + $"&mapId={mapId.ToString(CultureInfo.InvariantCulture)}&limit=500";

    private static string SeriesUrl(string summaryUrl, int mapId)
        => summaryUrl.Replace("/cell-source?", "/cell-source/series?", StringComparison.Ordinal)
           + $"&mapId={mapId.ToString(CultureInfo.InvariantCulture)}";

    private static decimal Dec(JsonElement e)
        => e.ValueKind == JsonValueKind.String ? decimal.Parse(e.GetString()!, CultureInfo.InvariantCulture) : e.GetDecimal();

    private static string? ErrorCode(string body)
        => JsonDocument.Parse(body).RootElement.TryGetProperty("errorCode", out var code) ? code.GetString() : null;

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(new Uri(url, UriKind.Relative));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
    {
        var (status, body) = await GetAsync(client, url);
        Assert.True(status == HttpStatusCode.OK, $"{url}: {status} {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private EcrDbContext Db() => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private async Task<int> UserIdAsync(string userName)
    {
        await using var db = Db();
        return await db.Users.Where(u => u.UserName == userName).Select(u => u.Id).SingleAsync();
    }

    /// <summary>
    /// Стенд D-463 (мапінг на звичайну колонку — якір збору) + M1..M3; прив'язка M1 рядка R1 до тега якоря з вікном
    /// (−1, 26, 0) → (0, 26, 0), значення PI 650 і ряд точок щодня з 20.12.2025.
    /// </summary>
    private async Task<Bound> ArrangeBoundAsync()
    {
        var s = await ArrangeAsync(sql, columnCount: 3, monthColumns: 3, mappedColumn: 1);
        await InsertPointsAsync(sql, s.EntityId, s.Field, s.RunId, Day0, TimeSpan.FromDays(1), 45);

        var m1 = s.Doc.MonthColumnDefIds[0];
        await using var db = Db();
        var creator = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var binding = CellSourceBinding.Create(
            s.MapId, s.Doc.TableDefId, m1, s.RowKey, AggregationKind.Sum, isStep: false,
            CellWindowSpec.Custom(-1, 26, 0, 0, 26, 0), allowManualOverride: true, creator, WindowTo);
        db.CellSourceBindings.Add(binding);
        await db.SaveChangesAsync();

        db.CellSourceValues.Add(new CellSourceValue(
            binding.Id, s.Doc.TableInstanceId, s.Doc.PeriodKey.Value, 650m, 100m, 31, WindowFrom, WindowTo, WindowTo));
        await db.SaveChangesAsync();

        return new Bound(s, binding.Id, m1);
    }

    /// <summary>Ручне значення замість PI: число в комірці й позначка з видом PI.</summary>
    private async Task AddOverrideAsync(Bound b, int userId, decimal value)
    {
        await using var db = Db();
        var address = new CellAddress(b.Stand.Doc.PeriodKey, b.Stand.Doc.RowIds[0], b.ColumnId);
        db.CellValues.Add(new CellValue(address, b.Stand.Doc.TableDefId, new CellValueData { ValueNumeric = value }));
        db.CellFormulaOverrides.Add(CellFormulaOverride.ReplacingPi(
            address, b.Stand.Doc.TableInstanceId, b.BindingId, "Лічильник замінено", userId, WindowTo));
        await db.SaveChangesAsync();
    }

    private sealed record Bound(Stand Stand, int BindingId, int ColumnId)
    {
        public string Url() => Stand.CellSourceUrl(columnId: ColumnId);
    }
}
