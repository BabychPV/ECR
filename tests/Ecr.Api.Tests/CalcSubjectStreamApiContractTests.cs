// tests/Ecr.Api.Tests/CalcSubjectStreamApiContractTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// ✎ integ-calc-pi-1 AC-1 / AC-6 / AC-7 крізь справжній HTTP (PI-вʼюха підмінена): конфігурація потоку створюється через
/// <c>POST /calc-subjects/streams</c> з валідацією (колонки є, cron розбирається, код унікальний), читається через
/// <c>GET /calc-subjects</c>, <c>GET …/{id}/stream</c>, <c>…/sync-state</c>, <c>…/pipeline</c>; зв'язок із проєктом несе
/// зсуви й фільтр обʼєкта, а діапазон синку — обʼєднання періодів проєктів, зсунуте цими зсувами.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не в коміті): (1) у <c>CalcSubjectStreamService.ValidateAsync</c> прибрати перевірку cron
/// (<c>jobs.IsValidCron</c>) → <c>Невірний_cron_чи_відсутня_колонка_чи_зайнятий_код_відмовляють</c> червоний (201 замість 422);
/// (2) прибрати <c>CodeTakenAsync</c> → той самий тест (201 замість 409); (3) у <c>SyncRange.Of</c> не додавати
/// <c>OffsetAfterDays</c> / не віднімати <c>OffsetBeforeDays</c> → <c>Зсуви_звʼязку_із_проєктом_зсувають_діапазон_синку</c> червоний;
/// (4) у сховищі не писати <c>CalcSubjectProjectFilter</c> / слоти → <c>Конфігурація_потоку_читається_так_як_збережена</c> /
/// <c>Слоти_й_розпакування_потоку_читаються_так_як_збережені</c> червоні; (5) прибрати <c>HasIndex(Code).IsUnique()</c> →
/// <c>Таблиці_конфігурації_потоку_є_з_унікальними_індексами</c> червоний.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcSubjectStreamApiContractTests(SqlServerFixture sql)
{
    private const string Password = "Api-Stream-Contract-2026!";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-calc-pi-1-AC-6")]
    public async Task Конфігурація_потоку_читається_так_як_збережена()
    {
        var s = await ArrangeAsync();
        var (sourceId, entityId, methodologyId) = await SourceAsync(s.Tag, "A");
        using var app = AppWith(new FakeView { Columns = { [sourceId] = ["EventId", "StartTime", "Modified", "Field", "Volume"] } });
        var client = await SignInAsync(app, s.UserName);

        var created = await PostStreamAsync(client, Config(s, sourceId, entityId, methodologyId, $"CTA_{s.Tag}", 3, 5));
        var id = created.GetProperty("id").GetInt32();

        // GET …/stream — те, що збережено: код, колонки, правила методології, колонки вигляду, звʼязок із проєктом.
        var stream = await client.GetFromJsonAsync<JsonElement>(Api($"{id}/stream"));
        Assert.Equal($"CTA_{s.Tag}", stream.GetProperty("code").GetString());
        Assert.Equal("EventId", stream.GetProperty("eventIdColumn").GetString());
        Assert.Equal(["EventId"], stream.GetProperty("keyColumns").EnumerateArray().Select(k => k.GetString()));
        Assert.Equal(methodologyId, stream.GetProperty("methodologyId").GetInt32());
        var rule = Assert.Single(stream.GetProperty("rowMethodologies").EnumerateArray());
        Assert.Equal("Field", rule.GetProperty("column").GetString());
        Assert.Equal("Equals", rule.GetProperty("op").GetString());
        Assert.Equal("North", rule.GetProperty("value").GetString());
        Assert.Equal(methodologyId, rule.GetProperty("methodologyId").GetInt32());
        Assert.Equal(
            ["EventNo:Input", "Volume:Input", "Burned:Output", "Permit:Permit", "Month:Service"],
            stream.GetProperty("viewColumns").EnumerateArray().Select(c => $"{c.GetProperty("columnName").GetString()}:{c.GetProperty("kind").GetString()}"));

        // AC-7: звʼязок із проєктом — зсуви й фільтр обʼєкта.
        var link = Assert.Single(stream.GetProperty("projects").EnumerateArray());
        Assert.Equal(s.ProjectId, link.GetProperty("projectId").GetInt32());
        Assert.Equal(3, link.GetProperty("offsetBeforeDays").GetInt32());
        Assert.Equal(5, link.GetProperty("offsetAfterDays").GetInt32());
        var filter = Assert.Single(link.GetProperty("filter").EnumerateArray());
        Assert.Equal("Field", filter.GetProperty("column").GetString());
        Assert.Equal("Equals", filter.GetProperty("op").GetString());
        Assert.Equal("North", filter.GetProperty("value").GetString());

        // GET /calc-subjects — потік у переліку.
        var list = await client.GetFromJsonAsync<JsonElement>(new Uri("/api/v1/calc-subjects", UriKind.Relative));
        var item = Assert.Single(list.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetInt32() == id);
        Assert.Equal($"CTA_{s.Tag}", item.GetProperty("code").GetString());
        Assert.False(item.GetProperty("isActive").GetBoolean()); // Config() creates the stream inactive

        // GET …/sync-state — ще не синхронізований: «Never», діапазон із проєкту (один інтервал), рядків немає.
        var state = await client.GetFromJsonAsync<JsonElement>(Api($"{id}/sync-state"));
        Assert.Equal("Never", state.GetProperty("lastStatus").GetString());
        Assert.Equal(0, state.GetProperty("sourceRows").GetInt32());
        var range = Assert.Single(state.GetProperty("range").EnumerateArray());
        Assert.True(range.GetProperty("toUtc").GetDateTime() > range.GetProperty("fromUtc").GetDateTime());

        // GET …/pipeline — кроки «джерело», «збережено», «проєкт» (по звʼязку).
        var pipeline = await client.GetFromJsonAsync<JsonElement>(Api($"{id}/pipeline"));
        var steps = pipeline.GetProperty("steps").EnumerateArray().Select(x => x.GetProperty("step").GetString()).ToList();
        Assert.Contains("source", steps);
        Assert.Contains("stored", steps);
        Assert.Single(steps, x => x == "project");
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-calc-pi-1-AC-7")]
    public async Task Зсуви_звʼязку_із_проєктом_зсувають_діапазон_синку()
    {
        var s = await ArrangeAsync();
        var (sourceId, entityId, methodologyId) = await SourceAsync(s.Tag, "B");
        using var app = AppWith(new FakeView { Columns = { [sourceId] = ["EventId", "StartTime", "Modified", "Field", "Volume"] } });
        var client = await SignInAsync(app, s.UserName);
        var code = $"CTB_{s.Tag}";

        var created = await PostStreamAsync(client, Config(s, sourceId, entityId, methodologyId, code, 0, 0));
        var id = created.GetProperty("id").GetInt32();
        var (fromPlain, toPlain) = await RangeAsync(client, id);

        // Діапазон проєкту перераховується на кожному читанні: інші зсуви — інший діапазон без жодних ручних правок.
        using var put = await client.PutAsJsonAsync(Api($"{id}/stream"), Config(s, sourceId, entityId, methodologyId, code, 3, 5) with { Id = id });
        Assert.True(put.StatusCode == HttpStatusCode.OK, $"{(int)put.StatusCode}: {await put.Content.ReadAsStringAsync()}");
        var (fromShifted, toShifted) = await RangeAsync(client, id);

        // 3 дні до початку і 5 днів після кінця (±1 год на перехід поясу проєкту на літній час).
        Assert.InRange((fromPlain - fromShifted).TotalHours, 72 - 1, 72 + 1);
        Assert.InRange((toShifted - toPlain).TotalHours, 120 - 1, 120 + 1);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-calc-pi-1-AC-1")]
    public async Task Слоти_й_розпакування_потоку_читаються_так_як_збережені()
    {
        var s = await ArrangeAsync();
        var (sourceId, entityId, _) = await SourceAsync(s.Tag, "C");
        using var app = AppWith(new FakeView { Columns = { [sourceId] = ["Tag", "StartTime", "Modified", "Flow1", "Flow2"] } });
        var client = await SignInAsync(app, s.UserName);
        var config = new CalcSubjectStreamDto(
            null, $"CTC_{s.Tag}", "Contract C", sourceId, entityId, ["Tag"], null, null, "Event", false, "Tag",
            "Modified", "StartTime", null, null, null, "SplitSlots", "Flow*", "|", true, "Gas",
            [new CalcSubjectSlotDto("Gas", "Text"), new CalcSubjectSlotDto("Rate", "Number")],
            [],
            [],
            [
                new CalcSubjectViewColumnDto("Input", "Gas", "Gas", "Text", true),
                new CalcSubjectViewColumnDto("Input", "Rate", "Rate", "Number", true),
            ],
            [],
            "SELECT Tag, StartTime, Modified, Flow1, Flow2 FROM V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd");

        var created = await PostStreamAsync(client, config);
        var stream = await client.GetFromJsonAsync<JsonElement>(Api($"{created.GetProperty("id").GetInt32()}/stream"));

        Assert.Equal("SplitSlots", stream.GetProperty("unpackKind").GetString());
        Assert.Equal("Flow*", stream.GetProperty("unpackColumnPattern").GetString());
        Assert.Equal("|", stream.GetProperty("unpackSeparator").GetString());
        Assert.True(stream.GetProperty("unpackDropWithoutSeparator").GetBoolean());
        Assert.Equal("Gas", stream.GetProperty("unpackKeySlots").GetString());
        Assert.Equal(
            ["Gas:Text", "Rate:Number"],
            stream.GetProperty("slots").EnumerateArray().Select(x => $"{x.GetProperty("name").GetString()}:{x.GetProperty("dataType").GetString()}"));
        Assert.Contains("@PeriodStart", stream.GetProperty("query").GetString(), StringComparison.Ordinal);
        Assert.Empty(stream.GetProperty("projects").EnumerateArray());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-calc-pi-1-AC-6")]
    public async Task Невірний_cron_чи_відсутня_колонка_чи_зайнятий_код_відмовляють()
    {
        var s = await ArrangeAsync();
        var (sourceId, entityId, methodologyId) = await SourceAsync(s.Tag, "D");
        using var app = AppWith(new FakeView { Columns = { [sourceId] = ["EventId", "StartTime", "Modified", "Field", "Volume"] } });
        var client = await SignInAsync(app, s.UserName);
        var code = $"CTD_{s.Tag}";
        var good = Config(s, sourceId, entityId, methodologyId, code, 0, 0);

        // cron не розбирається → 422.
        using var cron = await client.PostAsJsonAsync(Api("streams"), good with { Code = code + "_X", ScheduleCron = "not a cron" });
        await AssertProblemAsync(cron, HttpStatusCode.UnprocessableEntity, CalcSubjectStreamService.InvalidKey);

        // Колонки ID події немає у вʼюхи → 422.
        using var column = await client.PostAsJsonAsync(Api("streams"), good with { Code = code + "_Y", EventIdColumn = "NoSuchColumn" });
        await AssertProblemAsync(column, HttpStatusCode.UnprocessableEntity, CalcSubjectStreamService.InvalidKey);

        // Нічого з відмов не збережено; правильна конфігурація створюється, її код вдруге — 409.
        await PostStreamAsync(client, good);
        using var again = await client.PostAsJsonAsync(Api("streams"), good);
        await AssertProblemAsync(again, HttpStatusCode.Conflict, CalcSubjectStreamService.CodeTakenKey);
        await using var db = Context();
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM calc.CalcSubject WHERE Code LIKE {code + "%"}").SingleAsync());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-calc-pi-1-AC-1")]
    public async Task Таблиці_конфігурації_потоку_є_з_унікальними_індексами()
    {
        await using var db = Context();
        foreach (var table in new[]
                 {
                     "CalcSubject", "CalcSubjectSlot", "CalcSubjectMethodologyRule", "CalcSubjectPermitRule", "CalcSubjectViewColumn",
                     "CalcSubjectSourceRow", "CalcSubjectSyncState", "CalcSubjectProject", "CalcSubjectProjectFilter",
                 })
        {
            var found = await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = N'calc' AND t.name = {table}")
                .SingleAsync();
            Assert.True(found == 1, $"calc.{table} відсутня");
        }

        // Код потоку й імʼя колонки вигляду в потоці — унікальні; ключ звʼязку «потік × проєкт» і рядка «потік × ключ» — складений.
        foreach (var unique in new[] { "UX_CalcSubject_Code", "UX_CalcSubjectViewColumn_Name", "PK_CalcSubjectProject", "PK_CalcSubjectSourceRow", "PK_CalcSubjectSyncState" })
        {
            var isUnique = await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.indexes WHERE name = {unique} AND is_unique = 1")
                .SingleAsync();
            Assert.True(isUnique >= 1, $"{unique} не унікальний або відсутній");
        }
    }

    // ───── допоміжне (за зразком CalcSubjectStreamCloneApiTests) ─────

    private static CalcSubjectStreamDto Config(
        Scenario s, int sourceId, int entityId, int methodologyId, string code, short offsetBefore, short offsetAfter)
        => new(
            null, code, "Contract " + code, sourceId, entityId, ["EventId"], "StartTime", methodologyId, "Event", false, "EventId",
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
            [new CalcSubjectProjectLinkDto(s.ProjectId, offsetBefore, offsetAfter, [new CalcSubjectRuleDto("Field", "Equals", "North")])]);

    private static Uri Api(string path) => new($"/api/v1/calc-subjects/{path}", UriKind.Relative);

    private static async Task<JsonElement> PostStreamAsync(HttpClient client, CalcSubjectStreamDto config)
    {
        using var response = await client.PostAsJsonAsync(Api("streams"), config);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string messageKey)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode}: {text}");
        Assert.Contains(messageKey, text, StringComparison.Ordinal);
    }

    private static async Task<(DateTime From, DateTime To)> RangeAsync(HttpClient client, int id)
    {
        var state = await client.GetFromJsonAsync<JsonElement>(Api($"{id}/sync-state"));
        var range = Assert.Single(state.GetProperty("range").EnumerateArray());
        return (range.GetProperty("fromUtc").GetDateTime(), range.GetProperty("toUtc").GetDateTime());
    }

    private EcrApiFactory AppWith(FakeView view)
        => new(sql)
        {
            ExtraServices = services =>
            {
                services.RemoveAll<IExternalTableSource>();
                services.RemoveAll<IExternalEventIdSource>();
                services.AddSingleton<IExternalTableSource>(view);
                services.AddSingleton<IExternalEventIdSource>(view);
            },
        };

    private async Task<(int SourceId, int EntityId, int MethodologyId)> SourceAsync(string tag, string prefix)
    {
        await using var db = Context();
        var source = new DataSource(
            EcrCode.Create($"CTS{prefix}_{tag}"), Name("contract source"), ExternalTransport.PiSqlClient, "pi://test", "secret-" + tag);
        var methodology = new Methodology(EcrCode.Create($"CTM{prefix}_{tag}"), Name("contract"));
        db.AddRange(source, methodology);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"VIEW_{prefix}_{tag}", RegistrySourceKind.External, SourceEntityKind.TemplateView);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        return (source.Id, entity.Id, methodology.Id);
    }

    private async Task<Scenario> ArrangeAsync()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();

        await using var db = Context();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var userName = $"ct_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"CT_{Guid.NewGuid():N}"[..24]), Name("Stream contract"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        foreach (var permission in new[] { "Integration.Manage", "Calculation.View", "Calculation.ManageSourceBinding" })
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
