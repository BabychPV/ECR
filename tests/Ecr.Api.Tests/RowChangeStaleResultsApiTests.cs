// tests/Ecr.Api.Tests/RowChangeStaleResultsApiTests.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-stale-on-row-delete (AC-1), end to end through the real row handlers: <c>POST .../rows</c> and
/// <c>DELETE .../rows/{rowKey}</c> make the current results of the document x period stale at once - in the card and in the
/// (cached) list - and the next successful recalculation makes them current again.
/// </summary>
/// <remarks>
/// The recalculation is a new Current run that starts after the change (the same shape the recalculation job leaves); the
/// test does not wait for a background job, so "at once" means the very next request after the 2xx.
/// </remarks>
[Collection("SqlServer")]
public sealed class RowChangeStaleResultsApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Row-Stale-2026!";

    private static readonly TimeZoneInfo SiteZone = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stale-on-row-delete")]
    public async Task Inserting_or_deleting_a_row_makes_results_stale_at_once_and_recalculation_makes_them_current()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        try
        {
            await RecalculatedAsync(s, DateTime.UtcNow.AddHours(-1)).ConfigureAwait(true);

            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

            // Current results: neither the card nor the list (which warms the cached stale map here) shows them stale.
            Assert.False(await CardStaleAsync(client, s).ConfigureAwait(true));
            Assert.False(await ListStaleAsync(client, s).ConfigureAwait(true));

            // Insert a row.
            var rowKey = $"X{Guid.NewGuid():N}"[..12];
            using (var created = await client.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{Num(s.DocumentId)}/rows", UriKind.Relative),
                new { tableInstanceId = s.TableInstanceId, rowKey }).ConfigureAwait(true))
            {
                Assert.True(created.IsSuccessStatusCode, $"{created.StatusCode}: {await created.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");
            }

            Assert.True(await CardStaleAsync(client, s).ConfigureAwait(true));
            Assert.True(await ListStaleAsync(client, s).ConfigureAwait(true));

            await Task.Delay(20).ConfigureAwait(true);
            await RecalculatedAsync(s, DateTime.UtcNow).ConfigureAwait(true);
            Assert.False(await CardStaleAsync(client, s).ConfigureAwait(true));
            await Task.Delay(20).ConfigureAwait(true);

            // Delete the row: the numbers it fed are not current any more.
            using (var deleted = await client.DeleteAsync(new Uri(
                $"/api/v1/documents/{Num(s.DocumentId)}/tables/{Num(s.TableInstanceId)}/rows/{rowKey}", UriKind.Relative)).ConfigureAwait(true))
            {
                Assert.True(deleted.IsSuccessStatusCode, $"{deleted.StatusCode}: {await deleted.Content.ReadAsStringAsync().ConfigureAwait(true)}");
            }

            Assert.True(await CardStaleAsync(client, s).ConfigureAwait(true));
            Assert.True(await ListStaleAsync(client, s).ConfigureAwait(true));

            await Task.Delay(20).ConfigureAwait(true);
            await RecalculatedAsync(s, DateTime.UtcNow).ConfigureAwait(true);
            Assert.False(await CardStaleAsync(client, s).ConfigureAwait(true));
            Assert.False(await ListStaleAsync(client, s).ConfigureAwait(true));
        }
        finally
        {
            await using var db = s.Builder.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {s.ProjectId} AND Status = N'Current';")
                .ConfigureAwait(true);
        }
    }

    private static async Task<bool> CardStaleAsync(HttpClient client, Scenario s)
    {
        var card = await client.GetFromJsonAsync<JsonElement>(new Uri(
            $"/api/v1/documents/{Num(s.DocumentId)}?periodKey={Num(s.Period)}", UriKind.Relative)).ConfigureAwait(false);
        return card.GetProperty("resultsStale").GetBoolean();
    }

    private static async Task<bool> ListStaleAsync(HttpClient client, Scenario s)
    {
        var body = await client.GetStringAsync(new Uri(
            $"/api/v1/documents?limit=200&projectId={Num(s.ProjectId)}&periodKey={Num(s.Period)}", UriKind.Relative)).ConfigureAwait(false);
        return JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()
            .Single(d => d.GetProperty("id").GetInt64() == s.DocumentId)
            .GetProperty("resultsStale").GetBoolean();
    }

    /// <summary>A successful recalculation that started at <paramref name="startedAt"/>: the previous Current run is superseded.</summary>
    private async Task RecalculatedAsync(Scenario s, DateTime startedAt)
    {
        await using var db = s.Builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE ProjectId = {s.ProjectId} AND PeriodKey = {s.Period} AND Status = N'Current';")
            .ConfigureAwait(false);

        var run = new CalculationRun(s.ProjectId, s.Period, triggeredByUserId: null, startedAt, s.DocumentId);
        run.Complete("Succeeded", startedAt.AddSeconds(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {s.VersionId},
                    {s.Period}, {s.DocumentId}, N'row-1', N'E_CO2', CAST(1 AS decimal(34,16)), {unitId})
            """).ConfigureAwait(false);
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Login {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>A document of the current site month (open period, active project) with a dynamic-row table and one writer.</summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var siteToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SiteZone));
        var periodKey = (siteToday.Year * 100) + siteToday.Month;
        var document = await builder.BuildAsync(periodKey, columnCount: 2, rowCount: 2, rowMode: TableRowMode.Mixed).ConfigureAwait(false);

        await using var db = builder.CreateContext();
        var now = DateTime.UtcNow;
        var project = await db.Projects.FirstAsync(p => p.Id == document.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods.FirstAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey).ConfigureAwait(false);
        period.RecomputeBoundaries(policy, SiteZone);
        period.AdvanceTo(PeriodState.Open, now);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var methodology = new Methodology(EcrCode.Create($"RS_{tag}"), Name("m"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, now);
        db.MethodologyVersions.Add(version);

        var userName = $"rst_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"RST_{tag}"), Name("Row stale test"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Write));
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Scenario(builder, document.ProjectId, periodKey, document.DocumentId, document.TableInstanceId, version.Id, userName);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed record Scenario(
        TestDocumentBuilder Builder, int ProjectId, int Period, long DocumentId, long TableInstanceId, int VersionId, string UserName);
}
