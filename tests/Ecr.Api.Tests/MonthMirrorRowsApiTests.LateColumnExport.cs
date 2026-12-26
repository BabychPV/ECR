// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.LateColumnExport.cs
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-common-column-added-mid-year: a file of the year holds the value of the open months, so it says which approved months don't have the
/// column, as the page does. Neither names a month the reader has no right to.
/// </summary>
public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>January and October are approved without the column; one reader sees the year, the other one January to September.</summary>
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    [InlineData("xlsx")]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task A_file_of_the_year_names_the_approved_months_without_the_column(string format)
    {
        var limited = string.Empty;
        await OnYearlyPageAsync(
            [1, 10],
            async (s, app, client, _) =>
            {
                await PutAsync(s, Jan, s.RowKey, "PLAIN", 4m).ConfigureAwait(true);
                var before = await ExportedAsync(app, client, s, format).ConfigureAwait(true);
                Assert.DoesNotContain(Month(10), before, StringComparison.Ordinal);

                await MarkLateAsync(s, "PLAIN", 1, 10).ConfigureAwait(true);

                var whole = await ExportedAsync(app, client, s, format).ConfigureAwait(true);
                Assert.Contains(Month(1), whole, StringComparison.Ordinal);
                Assert.Contains(Month(10), whole, StringComparison.Ordinal);

                using var reader = await SignedInAsync(app, limited).ConfigureAwait(true);
                var part = await ExportedAsync(app, reader, s, format).ConfigureAwait(true);
                Assert.Contains(Month(1), part, StringComparison.Ordinal);
                Assert.DoesNotContain(Month(10), part, StringComparison.Ordinal);
            },
            beforeStart: async s => limited = await AddReaderOfMonthsAsync(s, Jan, Jan + 8).ConfigureAwait(false)).ConfigureAwait(true);

        string Month(int month) => format == "json" ? $"\"approvedMonthsWithout\":" + (month == 1 ? "[202601" : "[202601,202610]") : $"2026-{month:00}";
    }

    /// <summary>The page of the year: the same reader isn't told about October.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-common-column-added-mid-year")]
    public async Task The_page_names_only_the_months_the_reader_may_see()
    {
        var limited = string.Empty;
        await OnYearlyPageAsync(
            [1, 10],
            async (s, app, client, page) =>
            {
                await MarkLateAsync(s, "PLAIN", 1, 10).ConfigureAwait(true);
                var (plain, table) = (s.ColumnCodes["PLAIN"], $"{Tables(s)}/{page.TableInstanceId}");
                using (var whole = await TableRowsPagingApiTests.GetAsync(client, table).ConfigureAwait(true))
                {
                    Assert.Equal((false, "202601,202610"), LateHead(whole.RootElement, plain));
                }

                using var reader = await SignedInAsync(app, limited).ConfigureAwait(true);
                using var part = await TableRowsPagingApiTests.GetAsync(reader, table).ConfigureAwait(true);
                Assert.Equal((false, "202601"), LateHead(part.RootElement, plain));
            },
            beforeStart: async s => limited = await AddReaderOfMonthsAsync(s, Jan, Jan + 8).ConfigureAwait(false)).ConfigureAwait(true);
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        await ExpectAsync(
            app, HttpStatusCode.OK,
            client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password })).ConfigureAwait(false);
        return client;
    }

    /// <summary>Lets the user of the scenario export, and adds one who may read and export some months only.</summary>
    private static async Task<string> AddReaderOfMonthsAsync(Scenario s, int from, int to)
    {
        await using var db = s.Builder.CreateContext();
        var whole = await db.RoleAssignments
            .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
            .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        var userName = $"rm_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        var role = new Role(
            EcrCode.Create($"RM{Guid.NewGuid():N}"[..14]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Reads some months" }));
        db.AddRange(user, role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.AddRange(
            new RolePermission(whole, "Document.Export"), new RolePermission(role.Id, "Document.View"), new RolePermission(role.Id, "Document.Export"));
        var assignment = new RoleAssignment(role.Id, user.Id, null);
        assignment.SetScope(RoleAssignmentScope.Create([s.Doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
        db.RoleAssignments.Add(assignment);
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Read));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return userName;
    }

    /// <summary>The file of January as text: a zip as the texts of its parts, without the properties of the workbook, which hold a date.</summary>
    private static async Task<string> ExportedAsync(EcrApiFactory app, HttpClient client, Scenario s, string format)
    {
        var export = $"/api/v1/documents/{s.Doc.DocumentId}/export";
        var started = await ExpectAsync(
            app, HttpStatusCode.Accepted,
            client.PostAsJsonAsync(
                new Uri(export, UriKind.Relative), new { includeFormulas = false, includeStyles = false, language = "en", periodKey = Jan, format }))
            .ConfigureAwait(false);
        var job = $"/api/v1/jobs/{Uri.EscapeDataString(JsonDocument.Parse(started).RootElement.GetProperty("jobId").GetString()!)}";
        JsonElement state = default;
        await UntilAsync(async () =>
        {
            state = JsonDocument.Parse(await ReadAsync(client, job).ConfigureAwait(false)).RootElement;
            return state.GetProperty("state").GetString() is not ("Queued" or "Running");
        }).ConfigureAwait(false);
        Assert.True(state.GetProperty("state").GetString() == "Succeeded", $"{state}\n{app.ErrorsText}");

        var bytes = await client.GetByteArrayAsync(new Uri($"{export}/{state.GetProperty("message").GetString()}", UriKind.Relative)).ConfigureAwait(false);
        if (format == "json")
        {
            using var parsed = JsonDocument.Parse(bytes);
            return JsonSerializer.Serialize(parsed.RootElement);
        }

        using var zip = new ZipArchive(new MemoryStream(bytes));
        var text = new System.Text.StringBuilder();
        foreach (var entry in zip.Entries.Where(e => !e.FullName.StartsWith("docProps", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(entry.Open());
            text.AppendLine(entry.FullName).AppendLine(await reader.ReadToEndAsync().ConfigureAwait(false));
        }

        return text.ToString();
    }
}
