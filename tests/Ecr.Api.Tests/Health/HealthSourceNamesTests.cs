using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// "Collection entities with a coverage gap: 4" named none of the four. The card now gets the names, and only a reader who may open the
/// sources gets them in the answer.
/// </summary>
public sealed class HealthSourceNamesTests
{
    private const string NamesKey = "problemSources";

    private const string EntityName = "Pump station A";

    private const int UserId = 5;

    private static readonly HealthCheckContext Check = new()
    {
        Registration = new HealthCheckRegistration("sources", Substitute.For<IHealthCheck>(), null, null),
    };

    private static readonly DateTime GapFrom = new(2026, 3, 4, 5, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task The_card_names_every_entity_that_needs_attention_and_says_why()
    {
        var result = await RunCheckAsync(
            Entity(1, "E1", "Tank farm", null, Run("Succeeded")),
            Entity(2, "E2", EntityName, GapFrom, Run("Succeeded")),
            Entity(3, "E3", null, null, null),
            Entity(4, "E4", "Boiler", null, Run("Failed")));

        Assert.True(result.Data.ContainsKey(NamesKey), "The data of the check does not name the entities.");
        var named = Json(result.Data[NamesKey]);
        Assert.Equal(3, named.GetProperty("total").GetInt32());
        Assert.Equal(
            "4 Boiler PLANT Failed|2 Pump station A PLANT Gap|3 E3 PLANT NeverCollected",
            string.Join('|', named.GetProperty("items").EnumerateArray().Select(Line)));

        // The moment is in UTC and says so, otherwise the browser reads it as local time.
        Assert.Equal("2026-03-04T05:00:00Z", named.GetProperty("items")[1].GetProperty("gapFromUtc").GetString());
        Assert.DoesNotContain(EntityName, result.Description, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_long_list_is_cut_and_the_total_says_so()
    {
        var entities = Enumerable.Range(1, 30)
            .Select(id => Entity(id, "E" + id.ToString("00", CultureInfo.InvariantCulture), null, null, null))
            .ToArray();

        var result = await RunCheckAsync(entities);

        Assert.True(result.Data.ContainsKey(NamesKey), "The data of the check does not name the entities.");
        var named = Json(result.Data[NamesKey]);
        Assert.Equal(30, named.GetProperty("total").GetInt32());
        Assert.Equal(20, named.GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Nothing_is_named_when_every_entity_is_collected()
    {
        var result = await RunCheckAsync(Entity(1, "E1", "Tank farm", null, Run("Succeeded")));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.False(result.Data.ContainsKey(NamesKey));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData("Integration.View")]
    [InlineData("Integration.Manage")]
    public async Task A_reader_who_may_open_the_sources_gets_the_names(string permission)
    {
        var data = await AnswerAsync(SignedIn(AccessOf(permission)));

        Assert.Equal(EntityName, data.GetProperty(NamesKey).GetProperty("items")[0].GetProperty("name").GetString());
        Assert.Equal(1, data.GetProperty("sourcesWithGaps").GetInt32());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_reader_without_the_right_gets_the_number_only()
        => AssertNumberOnly(await AnswerAsync(SignedIn(AccessOf("System.ViewHealth"))));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_script_on_the_server_that_did_not_sign_in_gets_the_number_only()
        => AssertNumberOnly(await AnswerAsync(Request("127.0.0.1")));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task When_the_rights_cannot_be_read_the_answer_still_comes_with_the_number_only()
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("no database"));

        AssertNumberOnly(await AnswerAsync(SignedIn(access)));
    }

    private static void AssertNumberOnly(JsonElement data)
    {
        Assert.False(data.TryGetProperty(NamesKey, out _), "The answer names the sources to a reader without the right.");
        Assert.Equal(1, data.GetProperty("sourcesWithGaps").GetInt32());
    }

    private static string Line(JsonElement item)
        => string.Join(
            ' ', item.GetProperty("id").GetInt32().ToString(CultureInfo.InvariantCulture), item.GetProperty("name").GetString(),
            item.GetProperty("connection").GetString(), item.GetProperty("reason").GetString());

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    private static CollectionRunStatus Run(string status) => new(GapFrom, status, 1);

    private static SourceEntityStatus Entity(int id, string code, string? name, DateTime? oldestGap, CollectionRunStatus? lastRun)
        => new(
            Id: id, Code: code, DisplayName: name, EntityPath: null, Transport: "PiSqlClient", IsActive: true,
            LastRun: lastRun, OldestGap: oldestGap, DataSourceId: 7, DataSourceCode: "PLANT",
            OnMissingInSource: RegistryMissingPolicy.MarkOrphaned,
            ValidFromAttribute: null, ValidToAttribute: null, ValidToInclusive: false);

    private static async Task<HealthCheckResult> RunCheckAsync(params SourceEntityStatus[] entities)
    {
        var user = Substitute.For<ICurrentUser>();
        user.Language.Returns("en");
        var store = Substitute.For<ICollectionStore>();
        store.ListSourceEntitiesAsync(Arg.Any<CancellationToken>()).Returns(entities);
        return await new SourcesHealthCheck(store, new FakeUiStringCatalog(), user).CheckHealthAsync(Check, CancellationToken.None);
    }

    private static IAccessDecisionService AccessOf(string permission)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission(permission).Build());
        return access;
    }

    private static DefaultHttpContext Request(string remote)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Connection.LocalIpAddress = IPAddress.Parse("127.0.0.1");
        return context;
    }

    private static DefaultHttpContext SignedIn(IAccessDecisionService access)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var context = Request("10.1.2.3");
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "reader")], "Cookies"));
        context.RequestServices = new ServiceCollection().AddSingleton(user).AddSingleton(access).BuildServiceProvider();
        return context;
    }

    /// <summary>The <c>data</c> of the card in the answer of <c>/health/ready</c>.</summary>
    private static async Task<JsonElement> AnswerAsync(HttpContext context)
    {
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["sourcesWithGaps"] = 1,
            [NamesKey] = new { total = 1, items = new[] { new { id = 2, name = EntityName } } },
        };
        var report = new HealthReport(
            new Dictionary<string, HealthReportEntry>(StringComparer.Ordinal)
            {
                ["sources"] = new(HealthStatus.Degraded, "One entity.", TimeSpan.FromMilliseconds(1), exception: null, data),
            },
            TimeSpan.FromMilliseconds(1));
        using var stream = new MemoryStream();
        context.Response.Body = stream;

        await HealthResponse.WriteReadyForCallerAsync(context, report);

        using var answer = JsonDocument.Parse(stream.ToArray());
        return answer.RootElement.GetProperty("checks")[0].GetProperty("data").Clone();
    }
}
