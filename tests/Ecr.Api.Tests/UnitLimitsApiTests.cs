using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// F82: a number that the unit of its cell makes impossible (more than 100 vol%, a negative density) is found by the check of the
/// document. The template of these tests is a plain one: units on columns, no rule and no required column. Invented data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F82")]
public sealed partial class UnitLimitsApiTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string Password = "Unit-Limits-F82!";
    private const string RuleCode = "UNIT-LIMIT";
    private const int January = 202601;
    private static readonly DateTime Now = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The fault: both numbers were accepted and the check said that there is nothing to correct.</summary>
    [Fact]
    public async Task A_component_of_1000_percent_and_a_negative_density_are_found()
    {
        var s = await ArrangeAsync(share: 1000m, density: -0.8m).ConfigureAwait(true);
        await using var session = await OpenAsync(s).ConfigureAwait(true);

        using var answer = await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = January }).ConfigureAwait(true);
        var messages = answer.RootElement.GetProperty("messages").EnumerateArray().ToList();

        Assert.True(messages.Count == 2, $"1000 vol% and a density of -0.8 give {messages.Count} findings: {answer.RootElement.GetRawText()}");
        Assert.All(messages, m => Assert.Equal(RuleCode, m.GetProperty("ruleCode").GetString()));
        Assert.All(messages, m => Assert.Equal(s.RowKey, m.GetProperty("rowKey").GetString()));
        Assert.Equal(
            new[] { s.ShareCode, s.DensityCode }.Order(StringComparer.Ordinal),
            messages.Select(m => m.GetProperty("columnCode").GetString()!).Order(StringComparer.Ordinal));

        // The number beside the document in the list comes from the stored check.
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var stored = await db.ValidationResults.AsNoTracking().Where(v => v.DocumentId == s.Doc.DocumentId)
            .OrderByDescending(v => v.Id).Select(v => v.ErrorCount + v.WarningCount).FirstAsync().ConfigureAwait(true);
        Assert.Equal(2, stored);
    }

    /// <summary>The limits themselves and everything between them are possible.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 1)]
    [InlineData(42, 870)]
    public async Task Possible_numbers_are_not_found(int share, int density)
    {
        var s = await ArrangeAsync(share, density).ConfigureAwait(true);
        await using var session = await OpenAsync(s).ConfigureAwait(true);

        using var answer = await session.PostAsync(HttpStatusCode.OK, "validate", new { periodKey = January }).ConfigureAwait(true);

        Assert.Equal(0, answer.RootElement.GetProperty("messages").GetArrayLength());
    }

    private async Task<Session> OpenAsync(Scenario s) => await OpenAsync(s.Doc.DocumentId, s.User).ConfigureAwait(false);

    private async Task<Session> OpenAsync(long documentId, string userName)
    {
        var app = new EcrApiFactory(sql, revisionWindow: RequestCommands.TemplateWindow);
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return new Session(app, client, documentId);
    }

    /// <summary>One document of a new template: a text column, a share in vol% and a density in kg/m3.</summary>
    /// <param name="share">Share in the first row.</param>
    /// <param name="density">Density in the first row.</param>
    /// <param name="units">The two columns have their units.</param>
    /// <param name="required">The share is required, so the check reads the cells of the table anyway.</param>
    /// <param name="rowCount">Rows of the table.</param>
    private async Task<Scenario> ArrangeAsync(
        decimal share, decimal density, bool units = true, bool required = false, int rowCount = 2)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(January, columnCount: 3, rowCount: rowCount).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        var period = await db.Periods.SingleAsync(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == January).ConfigureAwait(false);
        period.AdvanceTo(PeriodState.Open, Now);

        var (shareId, densityId) = (doc.ColumnDefIds[1], doc.ColumnDefIds[2]);
        var columns = await db.ColumnDefs.Where(c => c.Id == shareId || c.Id == densityId).ToDictionaryAsync(c => c.Id).ConfigureAwait(false);
        if (units)
        {
            columns[shareId].SetUnit(await UnitIdAsync(db, "pct_vol").ConfigureAwait(false));
            columns[densityId].SetUnit(await UnitIdAsync(db, "kg_per_m3").ConfigureAwait(false));
        }

        void Cell(int columnId, decimal value)
            => db.CellValues.Add(new CellValue(
                new CellAddress(doc.PeriodKey, doc.RowIds[0], columnId), doc.TableDefId, new CellValueData { ValueNumeric = value }));
        Cell(shareId, share);
        Cell(densityId, density);
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (required)
        {
            await db.ColumnDefs.Where(c => c.Id == shareId).ExecuteUpdateAsync(u => u.SetProperty(c => c.IsRequired, true)).ConfigureAwait(false);
        }

        var rowId = doc.RowIds[0];
        var rowKey = await db.TableRows.Where(r => r.PeriodKeyValue == January && r.Id == rowId).Select(r => r.RowKeyValue)
            .SingleAsync().ConfigureAwait(false);
        return new Scenario(
            doc, rowKey, columns[shareId].Code, columns[densityId].Code, await UserAsync(builder, doc.ProjectId).ConfigureAwait(false));
    }

    private static Task<int> UnitIdAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, string code)
        => db.Units.Where(u => u.Code == code).Select(u => u.Id).SingleAsync();

    private static async Task<string> UserAsync(TestDocumentBuilder builder, int projectId)
    {
        var name = $"ul_{Guid.NewGuid():N}"[..20];
        await using var db = builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"UL{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("Unit limits"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(RoleAssignmentScope.Create([projectId]));
        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Approve));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Scenario(TestDocument Doc, string RowKey, string ShareCode, string DensityCode, string User);

    private sealed class Session(EcrApiFactory app, HttpClient client, long documentId) : IAsyncDisposable
    {
        public async Task<JsonDocument> PostAsync(HttpStatusCode expected, string path, object body, string language = "en")
        {
            using var request = Post(path, body);
            return await SendAsync(expected, request, language).ConfigureAwait(false);
        }

        public async Task<JsonDocument> GetAsync(string path, string language)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Address(path));
            return await SendAsync(HttpStatusCode.OK, request, language).ConfigureAwait(false);
        }

        public HttpRequestMessage Post(string path, object body)
            => new(HttpMethod.Post, Address(path)) { Content = JsonContent.Create(body, body.GetType()) };

        public async Task<JsonDocument> SendAsync(HttpStatusCode expected, HttpRequestMessage request, string language = "en")
        {
            request.Headers.AcceptLanguage.ParseAdd(language);
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}\n{app.ErrorsText}");
            return JsonDocument.Parse(text.Length == 0 ? "{}" : text);
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
        }

        private Uri Address(string path) => new($"/api/v1/documents/{documentId}/{path}", UriKind.Relative);
    }
}
