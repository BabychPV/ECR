// tests/Ecr.Api.Tests/CalcSubjectStreamCloneApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// lane/fx-stream-clone-viewcolumns-422: cloning a configured stream through the same API a client uses
/// (<c>GET /calc-subjects/{id}/stream</c>, then <c>POST /calc-subjects/streams</c> with a new code) gives a valid new stream
/// with the same view columns. Real SQL Server and HTTP; only the PI view is faked (the test never reaches PI).
/// </summary>
/// <remarks>
/// Defect: the save validator required every view column's source name to be a column of the stream query, but only
/// <c>Input</c> columns read the query. <c>Output</c> names a methodology output, <c>Permit</c> and <c>Service</c> name
/// fixed fields of <c>rpt.usp_GenerateCalcSubjectViews</c> — so a stream with any of them was refused with
/// <c>422 viewColumns.sourceName</c> on clone (and on any re-save).
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcSubjectStreamCloneApiTests(SqlServerFixture sql)
{
    private const string Password = "Api-Stream-Clone-2026!";

    private static readonly string[] Writer = ["Integration.Manage", "Calculation.View", "Calculation.ManageSourceBinding"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stream-clone-viewcolumns-422")]
    public async Task Clone_of_a_stream_with_output_permit_and_service_columns_keeps_its_view_columns()
    {
        var s = await ArrangeAsync();
        var (sourceId, entityId) = await SourceAsync(s.Tag, "A");
        int methodologyId;
        await using (var db = Context())
        {
            var methodology = new Methodology(EcrCode.Create($"CLM_{s.Tag}"), Name("clone"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            methodologyId = methodology.Id;
        }

        var view = new FakeView();
        view.Columns[sourceId] = ["EventId", "StartTime", "Modified", "Field", "Volume"];
        var config = new CalcSubjectStreamDto(
            null, $"CLA_{s.Tag}", "Clone A", sourceId, entityId, ["EventId"], "StartTime", methodologyId, "Event", false, "EventId",
            "Modified", "StartTime", null, null, null, "None", null, null, false, null,
            [],
            [new CalcSubjectRuleDto("Field", "Equals", "North", methodologyId)],
            [],
            [
                new CalcSubjectViewColumnDto("Input", "EventId", "EventNo", "Text", true),
                new CalcSubjectViewColumnDto("Input", "Volume", "Volume", "Number", true),
                new CalcSubjectViewColumnDto("Output", "BURNED", "Burned", "Number", true),
                new CalcSubjectViewColumnDto("Permit", "PermitNumber", "Permit", "Text", true),
                new CalcSubjectViewColumnDto("Service", "PeriodKey", "Month", "Number", false),
            ],
            [new CalcSubjectProjectLinkDto(s.ProjectId, 0, 0, [])]);

        await AssertCloneAsync(s, view, config);
    }

    /// <summary>AC-U: another shape — own query, slots unpacked from several columns, no methodology, no projects.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-stream-clone-viewcolumns-422")]
    public async Task Clone_of_an_unpacking_reference_stream_with_own_query_keeps_its_view_columns()
    {
        var s = await ArrangeAsync();
        var (sourceId, entityId) = await SourceAsync(s.Tag, "B");
        var view = new FakeView();
        view.Columns[sourceId] = ["Tag", "StartTime", "Modified", "Flow1", "Flow2"];
        var config = new CalcSubjectStreamDto(
            null, $"CLB_{s.Tag}", "Clone B", sourceId, entityId, ["Tag"], null, null, "Event", false, "Tag",
            "Modified", "StartTime", null, null, null, "SplitSlots", "Flow*", "|", true, "Gas",
            [new CalcSubjectSlotDto("Gas", "Text"), new CalcSubjectSlotDto("Rate", "Number")],
            [],
            [],
            [
                new CalcSubjectViewColumnDto("Input", "Gas", "Gas", "Text", true),
                new CalcSubjectViewColumnDto("Input", "Rate", "Rate", "Number", true),
                new CalcSubjectViewColumnDto("Input", RowUnpacker.SourceColumnName, "Origin", "Text", true),
                new CalcSubjectViewColumnDto("Service", "RowDate", "Day", "Date", true),
                new CalcSubjectViewColumnDto("Service", "SubjectCode", "Stream", "Text", true),
                new CalcSubjectViewColumnDto("Permit", "PermitUnknown", "NoPermit", "Text", false),
            ],
            [],
            "SELECT Tag, StartTime, Modified, Flow1, Flow2 FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd");

        await AssertCloneAsync(s, view, config);
    }

    /// <summary>The configured stream is stored as an existing one (no save validation), then cloned as a client does.</summary>
    private async Task AssertCloneAsync(Scenario s, FakeView view, CalcSubjectStreamDto config)
    {
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services =>
            {
                services.RemoveAll<IExternalTableSource>();
                services.RemoveAll<IExternalEventIdSource>();
                services.AddSingleton<IExternalTableSource>(view);
                services.AddSingleton<IExternalEventIdSource>(view);
            },
        };

        int sourceStreamId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            sourceStreamId = await scope.ServiceProvider.GetRequiredService<ICalcSubjectStreamAdminStore>().SaveAsync(null, config, default);
        }

        var client = await SignInAsync(app, s.UserName);
        var original = await client.GetAsync(Stream(sourceStreamId));
        var originalBody = await original.Content.ReadAsStringAsync();
        Assert.True(original.StatusCode == HttpStatusCode.OK, $"{original.StatusCode}: {originalBody}");

        var clone = JsonNode.Parse(originalBody)!.AsObject();
        clone["id"] = null;
        clone["code"] = config.Code + "_C";
        clone["name"] = config.Name + " (copy)";
        using var content = new StringContent(clone.ToJsonString(), Encoding.UTF8, "application/json");
        var created = await client.PostAsync(new Uri("/api/v1/calc-subjects/streams", UriKind.Relative), content);
        var createdBody = await created.Content.ReadAsStringAsync();
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{(int)created.StatusCode}: {createdBody}\n{app.ErrorsText}");

        var cloneId = JsonDocument.Parse(createdBody).RootElement.GetProperty("id").GetInt32();
        Assert.NotEqual(sourceStreamId, cloneId);
        var stored = await client.GetFromJsonAsync<JsonElement>(Stream(cloneId));
        Assert.Equal(config.Code + "_C", stored.GetProperty("code").GetString());
        Assert.Equal(
            JsonDocument.Parse(originalBody).RootElement.GetProperty("viewColumns").GetRawText(),
            stored.GetProperty("viewColumns").GetRawText());
        Assert.Equal(config.ViewColumns.Count, stored.GetProperty("viewColumns").GetArrayLength());
    }

    private static Uri Stream(int id) => new($"/api/v1/calc-subjects/{id}/stream", UriKind.Relative);

    private async Task<(int SourceId, int EntityId)> SourceAsync(string tag, string prefix)
    {
        await using var db = Context();
        var source = new DataSource(
            EcrCode.Create($"CLS{prefix}_{tag}"), Name("clone source"), ExternalTransport.PiSqlClient, "pi://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"VIEW_{prefix}_{tag}", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        return (source.Id, entity.Id);
    }

    private async Task<Scenario> ArrangeAsync()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync();

        await using var db = Context();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var userName = $"cl_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"CL_{Guid.NewGuid():N}"[..24]), Name("Stream clone"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in Writer)
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Manage));
        await db.SaveChangesAsync();
        return new Scenario(doc.ProjectId, userName, tag);
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Sign-in: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Scenario(int ProjectId, string UserName, string Tag);

    /// <summary>PI view stand-in: the first rows of every source are just its column names (no rows).</summary>
    private sealed class FakeView : IExternalTableSource, IExternalEventIdSource
    {
        public Dictionary<int, string[]> Columns { get; } = [];

        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public string DefaultRangeColumn => "StartTime";

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
            => Task.FromResult(new ExternalTable([.. Columns[dataSourceId]], [], false));

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => "SELECT * FROM " + view;
    }
}
