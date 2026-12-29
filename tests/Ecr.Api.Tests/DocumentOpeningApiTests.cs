// tests/Ecr.Api.Tests/DocumentOpeningApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>C06: <c>GET /documents/{id}/opening</c> gives in one read what a page asked for by four when a link names no month.</summary>
/// <remarks>
/// Mutations: <c>known: null</c> for any part - <see cref="PageOpenCommandsTests"/>; <c>OpensOnAsync</c> returns the current month - the case
/// "year"; <c>RequireVisibleAsync</c> removed - the document of another project is no longer 404; another profile than the reader's for a part -
/// the parts of the narrowed roles.
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentOpeningApiTests(SqlServerFixture sql)
{
    private const string Password = "Document-Opening-C06!";
    private const int Current = 202603;

    /// <summary>Every part is, letter for letter, the answer of its single read to the same person; what is hidden there is hidden here.</summary>
    [Theory]
    [InlineData("whole", 1)]
    [InlineData("other sheet", 0)]
    [InlineData("other months", 0)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C06")]
    public async Task The_parts_are_the_answers_of_the_single_reads(string reader, int tables)
    {
        var b = await ArrangeAsync(Current).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, b.ProjectId, reader switch
        {
            "other sheet" => RoleAssignmentScope.Create([b.ProjectId], ["NOSUCHSHEET"], null, null),
            "other months" => RoleAssignmentScope.Create([b.ProjectId], null, null, new PeriodKey(202602)),
            _ => null,
        }).ConfigureAwait(true);

        var opening = await OpenAsync(app, client, b.DocumentId).ConfigureAwait(true);

        Assert.Equal(Current, opening.GetProperty("periodKey").GetInt32());
        Assert.Equal(await TextAsync(client, $"projects/{b.ProjectId}/periods").ConfigureAwait(true), opening.GetProperty("calendar").GetRawText());
        Assert.Equal(await TextAsync(client, $"documents/{b.DocumentId}?periodKey={Current}").ConfigureAwait(true), opening.GetProperty("document").GetRawText());
        Assert.Equal(await TextAsync(client, $"documents/{b.DocumentId}/tables?periodKey={Current}").ConfigureAwait(true), opening.GetProperty("tables").GetRawText());
        Assert.Equal(tables, opening.GetProperty("tables").GetArrayLength());
    }

    /// <summary>A year document opens on the first month of the year; in a project of quarters every period has its own copy (F250).</summary>
    [Theory]
    [InlineData(PeriodKind.Monthly, 202601)]
    [InlineData(PeriodKind.Quarterly, Current)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C06")]
    public async Task A_document_of_the_year_layout_opens_where_its_copy_is(PeriodKind kind, int expected)
    {
        var b = await ArrangeAsync(Current).ConfigureAwait(true);
        await using (var db = sql.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET PeriodKind = {(byte)kind} WHERE Id = {b.ProjectId}").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql) { LayoutRegistry = new YearVersion(b.TemplateVersionId) };
        using var client = await SignInAsync(app, b.ProjectId, scope: null).ConfigureAwait(true);

        var opening = await OpenAsync(app, client, b.DocumentId).ConfigureAwait(true);

        Assert.Equal(expected, opening.GetProperty("periodKey").GetInt32());
    }

    /// <summary>Without a current month the calendar is told, and no month is chosen for the reader.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C06")]
    public async Task A_project_without_a_current_month_names_none()
    {
        var b = await ArrangeAsync(current: null).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, b.ProjectId, scope: null).ConfigureAwait(true);

        var opening = await OpenAsync(app, client, b.DocumentId).ConfigureAwait(true);

        Assert.Equal(JsonValueKind.Null, opening.GetProperty("periodKey").ValueKind);
        Assert.Equal(JsonValueKind.Null, opening.GetProperty("document").ValueKind);
        Assert.Equal(0, opening.GetProperty("tables").GetArrayLength());
        Assert.Equal(b.ProjectId, opening.GetProperty("calendar").GetProperty("projectId").GetInt32());
    }

    /// <summary>A document of a project the reader has no part in is not there, as in every other read of it.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C06")]
    public async Task A_document_the_reader_does_not_see_is_not_found()
    {
        var own = await ArrangeAsync(Current).ConfigureAwait(true);
        var other = await ArrangeAsync(Current).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, own.ProjectId, scope: null).ConfigureAwait(true);

        using var response = await client.GetAsync(new Uri($"/api/v1/documents/{other.DocumentId}/opening", UriKind.Relative)).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>A document with values in January and the months January to March; <paramref name="current"/> is marked as the current one.</summary>
    private async Task<TestDocument> ArrangeAsync(int? current)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var b = await builder.BuildAsync().ConfigureAwait(false);
        await builder.AddPeriodAsync(b, new PeriodKey(202602)).ConfigureAwait(false);
        await builder.AddPeriodInstanceAsync(b, new PeriodKey(Current)).ConfigureAwait(false);
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE doc.Project
               SET CurrentPeriodId = (SELECT p.Id FROM doc.Period AS p WHERE p.ProjectId = {b.ProjectId} AND p.PeriodKey = {current})
             WHERE Id = {b.ProjectId}
            """).ConfigureAwait(false);

        return b;
    }

    private static async Task<JsonElement> OpenAsync(EcrApiFactory app, HttpClient client, long documentId)
    {
        using var response = await client.GetAsync(new Uri($"/api/v1/documents/{documentId}/opening", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}\n{body}\n{app.ErrorsText}");
        using var parsed = JsonDocument.Parse(body);

        return parsed.RootElement.Clone();
    }

    private static async Task<string> TextAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri($"/api/v1/{path}", UriKind.Relative)).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private async Task<HttpClient> SignInAsync(EcrApiFactory app, int project, RoleAssignmentScope? scope)
    {
        var name = $"opn_{Guid.NewGuid():N}"[..18];
        await using (var db = sql.CreateContext())
        {
            var role = new Role(
                EcrCode.Create($"O{Guid.NewGuid():N}"[..12].ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "Opening" }));
            db.Roles.Add(role);
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, project, GrantLevel.Read));
            var assignment = new RoleAssignment(role.Id, user.Id, principalSid: null);
            assignment.SetScope(scope);
            db.RoleAssignments.Add(assignment);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return client;
    }

    /// <summary>One version of the year layout.</summary>
    private sealed class YearVersion(int version) : ITemplateLayoutRegistry
    {
        public bool HasAny => true;

        public bool IsYearVersion(int templateVersionId) => templateVersionId == version;

        public bool IsYearSheet(int sheetDefId) => false;

        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
