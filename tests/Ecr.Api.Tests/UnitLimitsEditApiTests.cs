// tests/Ecr.Api.Tests/UnitLimitsEditApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Units;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F82: the least and the greatest number of a unit in the catalogue, and a template row that has the unit.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F82")]
public sealed class UnitLimitsEditApiTests(SqlServerFixture sql)
{
    private const string Password = "Unit-Limits-Edit-F82!";

    /// <summary>The limits change no number, so also a unit in use gets them; a caller that does not know them keeps them.</summary>
    [Fact]
    public async Task A_unit_in_use_gets_limits_and_keeps_them_when_they_are_left_out()
    {
        var unit = await UnitOnARowAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app).ConfigureAwait(true);

        var saved = await PutAsync(client, unit, new { min = (decimal?)0m, max = (decimal?)99.5m }, HttpStatusCode.OK).ConfigureAwait(true);
        Assert.Equal((0m, 99.5m), LimitsOf(saved));

        var kept = await PutAsync(client, unit, limits: null, HttpStatusCode.OK).ConfigureAwait(true);
        Assert.Equal((0m, 99.5m), LimitsOf(kept));

        // The version of the answer is the one of the next read, or the next save would be refused.
        var read = await ReadAsync(client, $"/api/v1/units/{unit}").ConfigureAwait(true);
        Assert.Equal(kept.GetProperty("rowVersion").GetString(), read.GetProperty("rowVersion").GetString());

        var none = await PutAsync(client, unit, new { min = (decimal?)null, max = (decimal?)null }, HttpStatusCode.OK).ConfigureAwait(true);
        Assert.Equal((null, null), LimitsOf(none));

        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var written = await db.Database.SqlQuery<string>(
                $"SELECT DetailsJson AS [Value] FROM aud.SecurityEvent WHERE EventType = 'UnitUpdated' AND JSON_VALUE(DetailsJson, '$.id') = {unit.ToString(System.Globalization.CultureInfo.InvariantCulture)} ORDER BY Id")
            .ToListAsync().ConfigureAwait(true);
        Assert.Equal(3, written.Count);
        Assert.Contains("99.5", written[0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("100", "0")]
    [InlineData("5", "5")]
    [InlineData("0", "0.00000000000000001")]
    [InlineData("0", "1000000000000000000")]
    public async Task Limits_in_the_wrong_order_or_too_long_are_refused_in_words(string min, string max)
    {
        var unit = await UnitOnARowAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app).ConfigureAwait(true);

        var problem = await PutAsync(client, unit, new { min = Number(min), max = Number(max) }, HttpStatusCode.UnprocessableEntity).ConfigureAwait(true);

        Assert.Equal("err.ECR-UOM-0422.limits", problem.GetProperty("messageKey").GetString());
        Assert.Equal("The limits are not saved", problem.GetProperty("title").GetString());
        var text = problem.GetProperty("detail").GetString()!;
        Assert.Contains("below", text, StringComparison.Ordinal);
        Assert.DoesNotContain("{", text, StringComparison.Ordinal);
        Assert.Equal((null, null), LimitsOf(await ReadAsync(client, $"/api/v1/units/{unit}").ConfigureAwait(true)));
    }

    /// <summary>The unit of a row is a use like the unit of a column: it is listed, counted, and the unit is not deleted.</summary>
    [Fact]
    public async Task A_template_row_is_a_use_of_its_unit()
    {
        var unit = await UnitOnARowAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app).ConfigureAwait(true);

        var usage = await ReadAsync(client, $"/api/v1/units/{unit}/usage").ConfigureAwait(true);
        Assert.Equal("templateRow", Assert.Single(usage.GetProperty("items").EnumerateArray()).GetProperty("kind").GetString());

        var listed = (await ReadAsync(client, "/api/v1/units").ConfigureAwait(true)).EnumerateArray().Single(u => u.GetProperty("id").GetInt32() == unit);
        Assert.Equal(1, listed.GetProperty("usedIn").GetInt32());

        using var refused = await client.DeleteAsync(new Uri($"/api/v1/units/{unit}", UriKind.Relative)).ConfigureAwait(true);
        Assert.True(
            refused.StatusCode == HttpStatusCode.Conflict,
            $"{refused.StatusCode}: {await refused.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");
    }

    private static decimal Number(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    private static (decimal? Min, decimal? Max) LimitsOf(JsonElement unit)
    {
        var limits = unit.GetProperty("limits");
        return (Of("min"), Of("max"));

        // A number goes as text, so that no digit is lost on the way.
        decimal? Of(string name) => !limits.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null
            ? null
            : value.ValueKind == JsonValueKind.String ? Number(value.GetString()!) : value.GetDecimal();
    }

    /// <summary>A new unit that one row of a template has.</summary>
    private async Task<int> UnitOnARowAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(rowCount: 1).ConfigureAwait(false);
        await using var db = builder.CreateContext();
        var dimension = await db.Dimensions.OrderBy(d => d.Id).Select(d => d.Id).FirstAsync().ConfigureAwait(false);
        var unit = new Unit(EcrCode.Create($"ul{Guid.NewGuid():N}"[..12]), Name("ul"), Name("Limits"), dimension, isBase: false, 2.5m, 0m);
        db.Units.Add(unit);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var rowId = doc.RowDefIds[0];
        await db.RowDefs.Where(r => r.Id == rowId).ExecuteUpdateAsync(u => u.SetProperty(r => r.UnitId, unit.Id)).ConfigureAwait(false);
        return unit.Id;
    }

    private static async Task<JsonElement> PutAsync(HttpClient client, int unit, object? limits, HttpStatusCode expected)
    {
        var before = await ReadAsync(client, $"/api/v1/units/{unit}").ConfigureAwait(false);
        var body = new Dictionary<string, object?>
        {
            ["symbolL10n"] = new { en = "ul" }, ["nameL10n"] = new { en = "Limits" }, ["factorToBase"] = 2.5m, ["offsetToBase"] = 0m,
        };
        if (limits is not null)
        {
            body["limits"] = limits;
        }

        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/units/{unit}", UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{before.GetProperty("rowVersion").GetString()}\"");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app)
    {
        var userName = $"ule_{Guid.NewGuid():N}"[..20];
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(EcrCode.Create($"UE{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("Unit limits"));
            db.AddRange(user, role);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.RolePermissions.Add(new RolePermission(role.Id, "Uom.EditCatalog"));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
