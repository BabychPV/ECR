using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Reporting;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ campaign-attention: <c>GET /api/v1/campaign/documents</c> — кампанія по документах наскрізно (право, Q15-07 з
/// розширенням B2, B4, форма проводу).
/// </summary>
[Collection("SqlServer")]
public sealed class CampaignDocumentsTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "campaign-attention")]
    public async Task Без_права_Report_ViewCampaign_403_з_кодом_права()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SystemHealthControllerTests.SignedInAsync(sql, app, "Report.ViewRegulatory", "Document.View");

        var response = await GetAsync(client, "periodKey=202601");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(GetCampaignDocumentsHandler.Permission, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "campaign-attention")]
    public async Task Документ_проєкту_без_гранту_видно_з_іменами_хто_діє_і_без_права_відкрити()
    {
        // ⛔ Q15-07 + B2 (рішення власника 16.12): лише право кампанії, жодного гранту — документ є, ім'я того, хто
        // має виправити відхилений аркуш, є, а «відкрити» — ні (B4: інакше перехід вів би на 403).
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        string author;
        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(chain.DocumentId, chain.SheetDefId));
            var state = new ApprovalState(chain.DocumentId, chain.SheetDefId, chain.PeriodKey.Value);
            state.Submit(1, Now);
            state.Reject(1, "campaign", Now);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync(CancellationToken.None);
            author = db.Users.Where(u => u.Id == 1).Select(u => u.DisplayName).Single();
        }

        using var app = new EcrApiFactory(sql);
        using var client = await SystemHealthControllerTests.SignedInAsync(sql, app, GetCampaignDocumentsHandler.Permission);

        var response = await GetAsync(
            client,
            $"periodKey={chain.PeriodKey.Value.ToString(CultureInfo.InvariantCulture)}&filter=All&limit=100&projectId={chain.ProjectId.ToString(CultureInfo.InvariantCulture)}");
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {app.ErrorsText}");

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var row = body.GetProperty("items").EnumerateArray()
            .Single(r => r.GetProperty("documentId").GetInt64() == chain.DocumentId);

        Assert.Equal("Rejected", row.GetProperty("state").GetString());
        Assert.Equal("Rework", row.GetProperty("attention").GetString());
        Assert.False(row.GetProperty("canOpen").GetBoolean());
        Assert.Equal("DataEntry", row.GetProperty("nextStep").GetProperty("actor").GetString());
        Assert.Contains(author, row.GetProperty("nextStep").GetProperty("names").EnumerateArray().Select(n => n.GetString()));

        // Форма проводу: підсумки, проєкти, поріг, сторінка.
        Assert.True(body.GetProperty("totals").GetProperty("documents").GetInt32() >= 1);
        Assert.True(body.GetProperty("filterApplied").GetBoolean());
        Assert.Equal(3, body.GetProperty("atRiskDays").GetInt32());
        Assert.Contains(
            body.GetProperty("projects").EnumerateArray(),
            p => p.GetProperty("projectId").GetInt32() == chain.ProjectId);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "campaign-attention")]
    public async Task Період_нуль_дає_422_а_не_порожню_кампанію()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SystemHealthControllerTests.SignedInAsync(sql, app, GetCampaignDocumentsHandler.Permission);

        var response = await GetAsync(client, "periodKey=0");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "campaign-attention")]
    public async Task Розмір_сторінки_понад_максимум_відхиляється()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SystemHealthControllerTests.SignedInAsync(sql, app, GetCampaignDocumentsHandler.Permission);

        var response = await GetAsync(client, "periodKey=202601&limit=101");

        Assert.False(response.IsSuccessStatusCode);
        Assert.InRange((int)response.StatusCode, 400, 422);
    }

    private static Task<HttpResponseMessage> GetAsync(HttpClient client, string query)
        => client.GetAsync(new Uri($"/api/v1/campaign/documents?{query}", UriKind.Relative));
}
