using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The page of a yearly document and a person whose role is limited to months: a column of a month they do not see answers the same
/// whatever the state of that month is.
/// </summary>
public sealed partial class MonthMirrorRowsApiTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-hidden-months")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)] // the month is open: the answer the others have to give too
    public Task Yearly_page_has_one_answer_for_a_month_outside_the_role(bool approved, bool newRow)
        => OnYearlyPageAsync(approved ? [11] : [], async (s, app, _, page) =>
        {
            using var client = await SignInLimitedAsync(app, s, Jan, Jan).ConfigureAwait(true);
            var row = await FirstRowAsync(client, page).ConfigureAwait(true);

            var body = await ExpectAsync(
                app,
                HttpStatusCode.Forbidden,
                newRow
                    ? page.PatchNewRowAsync(client, "TYPED", ("PLAIN", "4"), ("M11", "5"))
                    : page.PatchRowAsync(
                        client, row.GetProperty("rowKey").GetString()!, row.GetProperty("rowVersion").GetString(), ("M11", "5")))
                .ConfigureAwait(true);

            Assert.All(["11.2026", "202611", "November"], name => Assert.DoesNotContain(name, body, StringComparison.Ordinal));
            Assert.Equal(nameof(EditDenyReason.NoGrant), ReasonOf(body));
            Assert.Empty(await LiveRowsAsync(s, "TYPED").ConfigureAwait(true));
        });
}

public abstract partial class MonthMirrorTestsBase
{
    /// <summary>Signs in a person with the same grant as the user of the scenario, but only in the months given.</summary>
    private protected static async Task<HttpClient> SignInLimitedAsync(EcrApiFactory app, Scenario s, int from, int to)
    {
        var userName = $"q17l_{Guid.NewGuid():N}"[..20];
        await using (var db = s.Builder.CreateContext())
        {
            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            var role = new Role(
                EcrCode.Create($"Q17L{Guid.NewGuid():N}"[..14]),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "Some months" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            var assignment = new RoleAssignment(role.Id, user.Id, null);
            assignment.SetScope(RoleAssignmentScope.Create(
                [s.Doc.ProjectId], periodFrom: new PeriodKey(from), periodTo: new PeriodKey(to)));
            db.RoleAssignments.Add(assignment);
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Submit));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }
}

public sealed partial class MonthMirrorRowsApiTests
{
    private static async Task<JsonElement> FirstRowAsync(HttpClient client, YearlyPage page)
    {
        var slice = await ReadAsync(
            client, $"/api/v1/documents/{page.S.Doc.DocumentId}/tables/{page.TableInstanceId}?periodKey={Jan}").ConfigureAwait(false);
        return JsonDocument.Parse(slice).RootElement.GetProperty("rows").EnumerateArray().First().Clone();
    }
}
