// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.SubmittedRecheck.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ b27 (P-1201-SUBMIT-LOCK, AC-0): МІСЯЧНА комірка (не річне рішення) теж повторює рішення під замком аркуша свого
/// періоду. Подання, що вклинилось МІЖ рішенням про комірку і комітом, не дає писати в уже поданий місяць: частини
/// без суми (jh3) і додавання/скасування дозволу рядка не йдуть через PATCH, тож без цього їх не зупиняло ніщо.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ (локально): прибрати у <c>AnnualDecisionRecheck.EnsureAsync</c> гілку власного місяця (<c>ownPeriod</c>) →
/// усі три тести червоні (200 замість 403); прибрати <c>Submitted</c> з switch власного місяця → «Частини_без_суми…» і
/// «Скасування…» червоні; прибрати <c>Approved</c> → <c>Затверджений_місяць…</c> червоний; прибрати виклик із
/// <c>SaveCellSplitsHandler</c> → «Частини_без_суми…» червоний; з <c>PermitHistoryRow.EnsureStillEditableAsync</c> →
/// «Додавання…» і «Скасування…» червоні.
/// </remarks>
public sealed partial class DocumentPermitHistoryTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-SUBMIT-LOCK")]
    public async Task Місячна_комірка_частини_без_суми_місяць_подано_між_рішенням_і_записом_відмова()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        var sheetDefId = await SheetDefIdAsync(s).ConfigureAwait(true);
        var race = new DecisionRace();
        using var app = new EcrApiFactory(sql);
        using var racing = RacingDecision(app, race);
        using var client = await SignedInAsync(racing, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);

        race.AfterDecision = () => SetJanuaryStateAsync(s, sheetDefId, approve: false);
        var split = await SplitAsync(client, s, 5m, null).ConfigureAwait(true);
        var body = await split.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(race.Fired, "обгортка служби доступу не вклинилась");
        Assert.True(split.StatusCode == HttpStatusCode.Forbidden, $"{split.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("DocumentSubmitted", JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
        Assert.Equal(0, await PartCountAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-SUBMIT-LOCK")]
    public async Task Місячна_комірка_частини_без_суми_місяць_затверджено_між_рішенням_і_записом_відмова()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        var sheetDefId = await SheetDefIdAsync(s).ConfigureAwait(true);
        var race = new DecisionRace();
        using var app = new EcrApiFactory(sql);
        using var racing = RacingDecision(app, race);
        using var client = await SignedInAsync(racing, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);

        race.AfterDecision = () => SetJanuaryStateAsync(s, sheetDefId, approve: true);
        var split = await SplitAsync(client, s, 5m, null).ConfigureAwait(true);
        var body = await split.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(race.Fired, "обгортка служби доступу не вклинилась");
        Assert.True(split.StatusCode == HttpStatusCode.Forbidden, $"{split.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("DocumentApproved", JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
        Assert.Equal(0, await PartCountAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-SUBMIT-LOCK")]
    public async Task Місячна_комірка_додавання_дозволу_рядка_місяць_подано_між_рішенням_і_записом_відмова()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        var sheetDefId = await SheetDefIdAsync(s).ConfigureAwait(true);
        var race = new DecisionRace { AfterDecision = () => SetJanuaryStateAsync(s, sheetDefId, approve: false) };
        using var app = new EcrApiFactory(sql);
        using var racing = RacingDecision(app, race);
        using var client = await SignedInAsync(racing, s.UserName).ConfigureAwait(true);

        var response = await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(race.Fired, "обгортка служби доступу не вклинилась");
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("DocumentSubmitted", JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
        Assert.Equal(0, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-SUBMIT-LOCK")]
    public async Task Місячна_комірка_скасування_дозволу_рядка_місяць_подано_між_рішенням_і_записом_відмова()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        var sheetDefId = await SheetDefIdAsync(s).ConfigureAwait(true);
        var race = new DecisionRace();
        using var app = new EcrApiFactory(sql);
        using var racing = RacingDecision(app, race);
        using var client = await SignedInAsync(racing, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);

        race.AfterDecision = () => SetJanuaryStateAsync(s, sheetDefId, approve: false);
        var undo = await client.PostAsJsonAsync(
            new Uri($"{Base(s)}/rows/undo", UriKind.Relative),
            new { tableInstanceId = s.TableInstanceId, rowKey = s.RowKey, columnCode = s.PermitColumnCode }).ConfigureAwait(true);
        var body = await undo.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(race.Fired, "обгортка служби доступу не вклинилась");
        Assert.True(undo.StatusCode == HttpStatusCode.Forbidden, $"{undo.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal("DocumentSubmitted", JsonDocument.Parse(body).RootElement.GetProperty("reason").GetString());
        Assert.Equal(1, await SegmentCountAsync(s).ConfigureAwait(true));
    }

    /// <summary>Контроль: місяць не подано між рішенням і записом — частини без суми зберігаються.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-SUBMIT-LOCK")]
    public async Task Місячна_комірка_частини_без_суми_місяць_не_подано_проходять()
    {
        var s = await ArrangeAsync(rowBase: "year").ConfigureAwait(true);
        var race = new DecisionRace();
        using var app = new EcrApiFactory(sql);
        using var racing = RacingDecision(app, race);
        using var client = await SignedInAsync(racing, s.UserName).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await AddRowAsync(client, s, s.MidJanId, "2026-01-15").ConfigureAwait(true)).StatusCode);

        var split = await SplitAsync(client, s, 5m, null).ConfigureAwait(true);
        var body = await split.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(split.StatusCode == HttpStatusCode.OK, $"{split.StatusCode}: {body}\n{app.ErrorsText}");
        Assert.Equal(2, await PartCountAsync(s).ConfigureAwait(true));
    }

    private async Task<int> SheetDefIdAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var tableDefId = await db.TableInstances.AsNoTracking()
            .Where(i => i.Id == s.TableInstanceId).Select(i => i.TableDefId).SingleAsync().ConfigureAwait(false);
        return await db.TableDefs.AsNoTracking()
            .Where(t => t.Id == tableDefId).Select(t => t.SheetDefId).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>«Інший користувач» подає (або й затверджує) аркуш січня — окремим з'єднанням, у точці після рішення.</summary>
    private async Task SetJanuaryStateAsync(Scenario s, int sheetDefId, bool approve)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var state = new ApprovalState(s.DocumentId, sheetDefId, January);
        state.Submit(s.UserId, DateTime.UtcNow.AddMinutes(-2));
        if (approve)
        {
            state.Approve(s.UserId, DateTime.UtcNow.AddMinutes(-1));
        }

        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
