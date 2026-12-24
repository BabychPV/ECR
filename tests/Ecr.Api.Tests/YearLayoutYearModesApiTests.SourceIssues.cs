// tests/Ecr.Api.Tests/YearLayoutYearModesApiTests.SourceIssues.cs
using System.Text.Json;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class YearLayoutYearModesApiTests
{
    private static readonly string[] NothingShown = ["no row, 0", "no number, 0"];

    /// <summary>
    /// doc-list-source-issue-kinds: one number everywhere. The document reads a template that has no document in its project: one issue in
    /// each of the 12 months, and November has a finding of a check as well. The row of the list (the card on the board shows the same
    /// row), the counter above it and what the Issues panel reads agree, for a month and for the year, in both layouts.
    /// </summary>
    /// <remarks>
    /// A reader of January only, and one who does not see a table in November, get no number for the year or for the month they do not
    /// see, no «at least», and are not counted in «With issues»; a month they see whole has its number.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "doc-list-source-issue-kinds")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task List_counter_and_panel_count_the_same_issues_of_the_source_for_every_reader(bool yearLayout)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        try
        {
            var source = await s.Builder.BuildAsync(Jan).ConfigureAwait(true);
            await using (var db = s.Builder.CreateContext())
            {
                await DependencyGraphTestKit.MakeSourceTableAsync(db, source.TableDefId).ConfigureAwait(true);
                var code = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync().ConfigureAwait(true);
                await DependencyGraphTestKit.MakeConsumerAsync(db, s.Doc, code).ConfigureAwait(true);
                if (!yearLayout)
                {
                    await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]).ConfigureAwait(true);
                }

                db.ValidationResults.Add(new ValidationResult(
                    s.Doc.DocumentId, Nov, Now, 1, 0, 0,
                    JsonSerializer.Serialize(new[]
                    {
                        new ValidationMessage(ValidationSeverity.Error, "RULE-SRC", "synthetic", s.Doc.TableDefId, s.RowKey, null, false),
                    })));
                await db.SaveChangesAsync().ConfigureAwait(true);
            }

            var everything = await AddWholeReaderAsync(s).ConfigureAwait(true);
            var january = await AddUserAsync(s, Jan, Jan).ConfigureAwait(true);
            var denied = await AddPerMonthUserAsync(s, s.Doc.TableDefId).ConfigureAwait(true);

            using var app = CreateApp();
            using var whole = await SignInAsync(app, everything).ConfigureAwait(true);
            Assert.Equal("13, 1", await PlacesAsync(app, whole, s, "year=2099").ConfigureAwait(true));
            Assert.Equal("1, 1", await PlacesAsync(app, whole, s, $"periodKey={Jan}").ConfigureAwait(true));
            Assert.Equal("2, 1", await PlacesAsync(app, whole, s, $"periodKey={Nov}").ConfigureAwait(true));
            Assert.Equal((1, 2), (await PanelAsync(app, whole, s, Jan, year: false).ConfigureAwait(true), await PanelAsync(app, whole, s, Nov, year: false).ConfigureAwait(true)));
            if (yearLayout)
            {
                Assert.Equal(13, await PanelAsync(app, whole, s, Jan, year: true).ConfigureAwait(true));
            }

            using var one = await SignInAsync(app, january).ConfigureAwait(true);
            Assert.Equal("no number, 0", await PlacesAsync(app, one, s, "year=2099").ConfigureAwait(true));
            Assert.Equal("1, 1", await PlacesAsync(app, one, s, $"periodKey={Jan}").ConfigureAwait(true));
            Assert.Equal(1, await PanelAsync(app, one, s, Jan, yearLayout).ConfigureAwait(true));
            Assert.Contains(await PlacesAsync(app, one, s, $"periodKey={Nov}").ConfigureAwait(true), NothingShown);

            using var part = await SignInAsync(app, denied.Name, denied.Password).ConfigureAwait(true);
            Assert.Equal("no number, 0", await PlacesAsync(app, part, s, "year=2099").ConfigureAwait(true));
            Assert.Equal("1, 1", await PlacesAsync(app, part, s, $"periodKey={Jan}").ConfigureAwait(true));
            Assert.Equal("no number, 0", await PlacesAsync(app, part, s, $"periodKey={Nov}").ConfigureAwait(true));
        }
        finally
        {
            await CleanupAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>A reader of the whole project: no months, no denials.</summary>
    private static async Task<string> AddWholeReaderAsync(Scenario s)
    {
        var userName = $"l6w_{Guid.NewGuid():N}"[..20];
        await using var db = s.Builder.CreateContext();
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"L6W{Guid.NewGuid():N}"[..14]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "L6 whole reader" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Read));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return userName;
    }

    /// <summary>The number of the row («+» — at least) and the counter «With issues» of the project.</summary>
    private static async Task<string> PlacesAsync(EcrApiFactory app, HttpClient client, Scenario s, string when)
    {
        var rows = (await GetJsonAsync(app, client, $"/api/v1/documents?limit=200&projectId={s.Doc.ProjectId}&{when}").ConfigureAwait(false))
            .GetProperty("items").EnumerateArray().Where(d => d.GetProperty("id").GetInt64() == s.Doc.DocumentId).ToList();
        var counter = (await GetJsonAsync(app, client, $"/api/v1/documents/summary?projectId={s.Doc.ProjectId}&{when}").ConfigureAwait(false))
            .GetProperty("withIssues").GetInt32();
        var shown = rows.Count == 0
            ? "no row"
            : (Number(rows[0], "errorCount") is { } errors ? $"{errors + (Number(rows[0], "warningCount") ?? 0)}" : "no number")
              + (rows[0].TryGetProperty("issuesAtLeast", out var atLeast) && atLeast.ValueKind == JsonValueKind.True ? "+" : string.Empty);
        return $"{shown}, {counter}";
    }

    /// <summary>What the panel counts here: months with an issue of the source, and findings of the check that are not about the source.</summary>
    private static async Task<int> PanelAsync(EcrApiFactory app, HttpClient client, Scenario s, int month, bool year)
    {
        var issues = await GetJsonAsync(
            app, client, $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={month}{(year ? "&year=true" : string.Empty)}").ConfigureAwait(false);
        Assert.Empty(issues.GetProperty("items").EnumerateArray());
        using var answer = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/validation?periodKey={month}{(year ? "&year=true" : string.Empty)}", UriKind.Relative)).ConfigureAwait(false);
        var check = answer.IsSuccessStatusCode ? await answer.Content.ReadAsStringAsync().ConfigureAwait(false) : string.Empty;
        var findings = check.Length > 0 && JsonDocument.Parse(check).RootElement is { ValueKind: JsonValueKind.Object } result
            ? result.GetProperty("messages").EnumerateArray().Count(m => m.GetProperty("ruleCode").GetString() == "RULE-SRC")
            : 0;
        return issues.GetProperty("sourceIssues").EnumerateArray()
            .Select(i => (i.GetProperty("kind").GetString(), i.GetProperty("monthNumber").GetInt32())).Distinct().Count() + findings;
    }

    private static int? Number(JsonElement row, string name)
        => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
}
