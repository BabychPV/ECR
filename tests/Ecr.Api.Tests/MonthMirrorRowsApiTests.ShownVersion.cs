// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.ShownVersion.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// F381: in a table with the months as columns the page says the version of the table on the screen, while a number belongs to the month of its
/// column. A page read after the move must be able to save every month.
/// </summary>
[Collection("SqlServer")]
public sealed class MonthMirrorShownVersionTests(SqlServerFixture sql, ITestOutputHelper output) : MonthMirrorTestsBase(sql, output)
{
    private const string FromMonthVariable = "ECR_Documents__VersionMigration__FromMonthEnabled";

    /// <summary>
    /// A move «from April» takes such a table from January on, so its months never part: they are all on one version, and every month saves with
    /// the version the page shows. The former page is refused in every month as well.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F381")]
    public async Task Every_month_saves_with_the_version_of_the_table_after_a_move_from_april()
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                [],
                async (s, app, client, page) =>
                {
                    var former = await ShownAsync(client, page).ConfigureAwait(true);
                    Assert.Equal(s.Doc.TemplateVersionId, former);
                    await MoveFromAprilAsync(app, user, s, target).ConfigureAwait(true);
                    await AfterTheMoveAsync(client, page).ConfigureAwait(true);

                    Assert.Equal([target], await VersionsOfMonthsAsync(s).ConfigureAwait(true));
                    var shown = await ShownAsync(client, page).ConfigureAwait(true);
                    Assert.Equal(target, shown);
                    await EveryMonthAsync(app, client, page, former, shown).ConfigureAwait(true);
                },
                beforeStart: async s =>
                {
                    Environment.SetEnvironmentVariable(FromMonthVariable, "true");
                    (target, user) = await NextVersionAsync(s, "PLAIN", "500", "600", 500m).ConfigureAwait(false);
                }).ConfigureAwait(true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(FromMonthVariable, null);
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The product does not make this state; it is made in the database. October is still on the former version and the table of the page on the
    /// next one: the comparison is with the table of the page, so October is not refused because of its own version.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F381")]
    public async Task A_month_left_on_another_version_is_not_refused_because_of_it()
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                [],
                async (s, app, client, page) =>
                {
                    var former = await ShownAsync(client, page).ConfigureAwait(true);
                    using (var move = await MoveToAsync(app, user, s, target, dryRun: false).ConfigureAwait(true))
                    {
                        Assert.True(move.StatusCode == HttpStatusCode.OK, $"{move.StatusCode}: {app.ErrorsText}");
                    }

                    await AfterTheMoveAsync(client, page).ConfigureAwait(true);
                    await using (var db = s.Builder.CreateContext())
                    {
                        var left = await db.Database.ExecuteSqlAsync(
                            $"UPDATE doc.TableInstance SET TableDefId = {s.Doc.TableDefId} WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {Oct}")
                            .ConfigureAwait(true);
                        Assert.True(left > 0, "October has no table of its own: the state this test is about is not there.");
                    }

                    Assert.Equal(new[] { former, target }.Order(), await VersionsOfMonthsAsync(s).ConfigureAwait(true));
                    var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                    using var saved = await SaveAsync(client, page, row, "M10", "7", await ShownAsync(client, page).ConfigureAwait(true)).ConfigureAwait(true);
                    var body = await saved.Content.ReadAsStringAsync().ConfigureAwait(true);
                    Assert.True(saved.StatusCode == HttpStatusCode.OK, $"{(int)saved.StatusCode}: {body} {app.ErrorsText}");
                },
                beforeStart: async s => (target, user) = await NextVersionAsync(s, "PLAIN", "500", "600", 500m).ConfigureAwait(false)).ConfigureAwait(true);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(true);
        }
    }

    private static async Task EveryMonthAsync(EcrApiFactory app, HttpClient client, YearlyPage page, int former, int shown)
    {
        foreach (var month in new[] { "M1", "M10", "M11" })
        {
            var row = await RowOnPageAsync(client, page, page.S.RowKey).ConfigureAwait(false);
            using var refused = await SaveAsync(client, page, row, month, "7", former).ConfigureAwait(false);
            var why = await refused.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.True(refused.StatusCode == HttpStatusCode.Conflict, $"{month}: {(int)refused.StatusCode}: {why}");
            Assert.Equal(DocumentStructure.StructureChangedKey, JsonDocument.Parse(why).RootElement.GetProperty("messageKey").GetString());

            using var saved = await SaveAsync(client, page, row, month, "7", shown).ConfigureAwait(false);
            var body = await saved.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.True(saved.StatusCode == HttpStatusCode.OK, $"{month}: {(int)saved.StatusCode}: {body} {app.ErrorsText}");
        }
    }

    private static Task<HttpResponseMessage> SaveAsync(HttpClient client, YearlyPage page, JsonElement row, string month, string value, int shown)
        => client.PatchAsJsonAsync(new Uri($"/api/v1/documents/{page.S.Doc.DocumentId}/cells", UriKind.Relative), new
        {
            tableInstanceId = page.TableInstanceId,
            periodKey = Jan,
            origin = "UserEdit",
            rows = new[]
            {
                new
                {
                    rowKey = row.GetProperty("rowKey").GetString(),
                    baseVersion = row.GetProperty("rowVersion").GetString(),
                    cells = new[]
                    {
                        new { columnCode = page.S.ColumnCodes[month], value, expected = SeenCell.Of(row, page.S.ColumnCodes[month]) },
                    },
                },
            },
            templateVersionId = shown,
        });

    private static async Task<int> ShownAsync(HttpClient client, YearlyPage page)
        => JsonDocument.Parse(await ReadAsync(
                client,
                string.Create(CultureInfo.InvariantCulture, $"/api/v1/documents/{page.S.Doc.DocumentId}/tables/{page.TableInstanceId}?periodKey={Jan}"))
            .ConfigureAwait(false)).RootElement.GetProperty("templateVersionId").GetInt32();

    private static async Task<List<int>> VersionsOfMonthsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await (
            from i in db.TableInstances
            join t in db.TableDefs on i.TableDefId equals t.Id
            join x in db.SheetDefs on t.SheetDefId equals x.Id
            where i.DocumentId == s.Doc.DocumentId
            select x.TemplateVersionId).Distinct().OrderBy(v => v).ToListAsync().ConfigureAwait(false);
    }

    private static async Task MoveFromAprilAsync(EcrApiFactory app, string userName, Scenario s, int targetVersionId)
    {
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        using var move = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/migrate-version", UriKind.Relative),
            new { targetVersionId, mode = "Safe", dryRun = false, range = "FromMonth", fromPeriodKey = 202604 }).ConfigureAwait(false);
        Assert.True(move.StatusCode == HttpStatusCode.OK, $"{move.StatusCode}: {await move.Content.ReadAsStringAsync().ConfigureAwait(false)}");
    }
}
