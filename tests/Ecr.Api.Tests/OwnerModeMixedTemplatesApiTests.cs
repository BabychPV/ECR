// tests/Ecr.Api.Tests/OwnerModeMixedTemplatesApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// P-1201-VERIFY-LIVE: проєкт режиму власника з документами ДВОХ шаблонів (на live — HSE401, Land, HSE400) справжнім HTTP:
/// другий шаблон приєднано, документи створено, ролі видано через API. Перелік, фільтри й лічильники показують документ
/// другого шаблону тим, хто його бачить; схований аркуш лишається схованим; записи довідника доступні супервізору й
/// заступникові проєкту лише для документа цього проєкту.
/// </summary>
/// <remarks>
/// ⛔ МУТАЦІЇ («build OK» у виводі кожної): L1 <c>SampleDocumentPerSliceAsync</c> — один зразок на проєкт; L2
/// <c>DocumentSheetVisibility.ApplyAsync</c> — межі першого зрізу проєкту; L3 <c>HiddenFilterAsync</c> — сховане лише одного
/// зрізу (Deny другого шаблону стає оракулом); L4 зведення без шаблону в парі схованого; L5 «власник»/«застаріле» — проєктом,
/// а не зрізом; R1 <c>GetDocumentLookupTargetsHandler</c> без <c>MayChoose</c>; R2 без видимості документа; R3 записи через
/// документ без видимості; R4 без <c>MayChoose</c> в описі запису.
/// </remarks>
[Collection("SqlServer")]
public sealed class OwnerModeMixedTemplatesApiTests(SqlServerFixture sql) : IAsyncLifetime
{
    private const string Password = "Api-Mixed-Templates-2026!";

    private int maxProjectIdBefore;

    /// <summary>✎ b31: режим власника — ознака всієї спільної бази; знімок, щоб прибрати за собою (<see cref="OwnerModeTestCleanup"/>).</summary>
    public async Task InitializeAsync()
        => maxProjectIdBefore = await OwnerModeTestCleanup.CaptureAsync(sql.ConnectionString).ConfigureAwait(false);

    /// <summary>Повертає в <c>Legacy</c> усі проєкти, які цей тест перевів у режим власника.</summary>
    public async Task DisposeAsync()
        => await OwnerModeTestCleanup.ResetSinceAsync(sql.ConnectionString, maxProjectIdBefore).ConfigureAwait(false);

    private const int Period = 202601;

    [Theory]
    [InlineData("admin")]
    [InlineData("supervisor")]
    [InlineData("deputy")]
    [InlineData("owner")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-VERIFY-LIVE")]
    public async Task Документ_другого_шаблону_в_переліку_з_власником_станами_і_лічильниками(string reader)
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app).ConfigureAwait(true);
        using var client = await SignedInAsync(app, w.Reader(reader)).ConfigureAwait(true);

        var row = await RowAsync(app, client, w, w.DocB, string.Empty).ConfigureAwait(true);
        Assert.NotNull(row);
        Assert.Equal(w.Owner.UserName, row.Value.GetProperty("ownerDisplayName").GetString());
        Assert.Equal(w.Owner.Id, row.Value.GetProperty("ownerUserId").GetInt32());
        Assert.Equal(1, row.Value.GetProperty("sheetCount").GetInt32());

        row = await RowAsync(app, client, w, w.DocB, $"&periodKey={Num(Period)}").ConfigureAwait(true);
        Assert.Equal("Submitted", row!.Value.GetProperty("sheetStates").GetProperty(w.B.SheetCode).GetString());
        Assert.False(
            row.Value.TryGetProperty("resultsStaleUndetermined", out var hidden) && hidden.ValueKind != JsonValueKind.Null,
            "документ видно цілком — застарілість не прихована");

        // Картка й рядок не розходяться.
        var card = await JsonAsync(
            await client.GetAsync(new Uri($"/api/v1/documents/{Num(w.DocB)}?periodKey={Num(Period)}", UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal(card.GetProperty("ownerDisplayName").GetString(), row.Value.GetProperty("ownerDisplayName").GetString());
        Assert.Equal(
            card.GetProperty("modifiedAt").GetRawText(), row.Value.GetProperty("modifiedAt").GetRawText());
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("supervisor")]
    [InlineData("deputy")]
    [InlineData("owner")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-VERIFY-LIVE")]
    public async Task Фільтри_й_смуга_рахують_документ_другого_шаблону(string reader)
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app).ConfigureAwait(true);
        using var client = await SignedInAsync(app, w.Reader(reader)).ConfigureAwait(true);

        foreach (var filter in new[]
                 {
                     $"&ownerUserId={Num(w.Owner.Id)}", $"&periodKey={Num(Period)}&state=Submitted",
                     $"&periodKey={Num(Period)}&resultsStale=false", $"&periodKey={Num(Period)}&hasLateEdits=false",
                 })
        {
            Assert.True(
                await RowAsync(app, client, w, w.DocB, filter).ConfigureAwait(true) is not null,
                $"документ другого шаблону випав із фільтра {filter}");
        }

        var summary = await SummaryAsync(app, client, w).ConfigureAwait(true);
        Assert.Equal(1, summary.GetProperty("submitted").GetInt32());
        Assert.Equal(1, summary.GetProperty("draft").GetInt32());

        var owners = await GetAsync(app, client, $"/api/v1/documents/owners?projectId={Num(w.A.ProjectId)}").ConfigureAwait(true);
        Assert.Equal(
            2,
            owners.GetProperty("items").EnumerateArray()
                .Single(o => o.GetProperty("userId").GetInt32() == w.Owner.Id).GetProperty("documentCount").GetInt32());
    }

    /// <summary>
    /// Заборона аркуша ДРУГОГО шаблону: сам аркуш не показано, і ні фільтр стану, ні власник, ні смуга не кажуть про нього;
    /// документ першого шаблону видно цілком. Заборона аркуша першого — навпаки (N1-01, R-7, D-446).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-VERIFY-LIVE")]
    public async Task Заборона_аркуша_одного_шаблону_ховає_лише_його_документ(bool denySecond)
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app).ConfigureAwait(true);
        using var client = await SignedInAsync(app, denySecond ? w.DeniedB : w.DeniedA).ConfigureAwait(true);
        var (seen, seenSheet, hiddenDoc) = denySecond ? (w.DocA, w.A.SheetCode, w.DocB) : (w.DocB, w.B.SheetCode, w.DocA);
        var month = $"&periodKey={Num(Period)}";

        var whole = await RowAsync(app, client, w, seen, month).ConfigureAwait(true);
        Assert.Equal(1, whole!.Value.GetProperty("sheetCount").GetInt32());
        Assert.True(whole.Value.GetProperty("sheetStates").TryGetProperty(seenSheet, out _));
        Assert.Equal(w.Owner.UserName, whole.Value.GetProperty("ownerDisplayName").GetString());

        var closed = await RowAsync(app, client, w, hiddenDoc, month).ConfigureAwait(true);
        Assert.Equal(0, closed!.Value.GetProperty("sheetCount").GetInt32());
        Assert.Empty(closed.Value.GetProperty("sheetStates").EnumerateObject());
        Assert.Equal(JsonValueKind.Null, closed.Value.GetProperty("ownerDisplayName").ValueKind);
        Assert.Equal(JsonValueKind.Null, closed.Value.GetProperty("modifiedAt").ValueKind);

        foreach (var filter in new[] { $"&ownerUserId={Num(w.Owner.Id)}", $"{month}&resultsStale=false" })
        {
            Assert.NotNull(await RowAsync(app, client, w, seen, filter).ConfigureAwait(true));
            Assert.Null(await RowAsync(app, client, w, hiddenDoc, filter).ConfigureAwait(true));
        }

        // Поданий аркуш другого шаблону: під забороною — ні фільтром, ні смугою; без заборони — так.
        Assert.Equal(!denySecond, await RowAsync(app, client, w, w.DocB, $"{month}&state=Submitted").ConfigureAwait(true) is not null);
        Assert.Equal(
            denySecond ? 0 : 1,
            (await SummaryAsync(app, client, w).ConfigureAwait(true)).GetProperty("submitted").GetInt32());
    }

    /// <summary>Виконавець передачі бачить лише свій документ, сторонній автор — жодного.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-VERIFY-LIVE")]
    public async Task Виконавець_і_сторонній_чужого_документа_не_бачать()
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, w.Owner).ConfigureAwait(true);
        await JsonAsync(
            await owner.PostAsJsonAsync(
                new Uri($"/api/v1/documents/{Num(w.DocA)}/edit-assignments", UriKind.Relative),
                new { slice = new { sheetCode = w.A.SheetCode }, recipientUserIds = new[] { w.Executor.Id }, isExclusive = false })
                .ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);

        using var executor = await SignedInAsync(app, w.Executor).ConfigureAwait(true);
        Assert.NotNull(await RowAsync(app, executor, w, w.DocA, string.Empty).ConfigureAwait(true));
        Assert.Null(await RowAsync(app, executor, w, w.DocB, string.Empty).ConfigureAwait(true));

        using var stranger = await SignedInAsync(app, w.Stranger).ConfigureAwait(true);
        Assert.Null(await RowAsync(app, stranger, w, w.DocA, string.Empty).ConfigureAwait(true));
        Assert.Null(await RowAsync(app, stranger, w, w.DocB, string.Empty).ConfigureAwait(true));
        Assert.Equal(0, (await SummaryAsync(app, stranger, w).ConfigureAwait(true)).GetProperty("submitted").GetInt32());

        // Переліку довідників виконавець, як і доти, не читає; чужий документ для обох не існує — і цілей його теж.
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await executor.GetAsync(new Uri("/api/v1/registries?includePermitHeaders=true", UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await executor.GetAsync(Targets(w.DocB)).ConfigureAwait(true)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(Targets(w.DocB)).ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-VERIFY-LIVE")]
    public async Task Супервізор_з_однією_вбудованою_роллю_читає_довідники()
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app).ConfigureAwait(true);
        using var client = await SignedInAsync(app, w.Supervisor).ConfigureAwait(true);

        var targets = await GetAsync(app, client, "/api/v1/registries?includePermitHeaders=true").ConfigureAwait(true);
        Assert.Contains(targets.EnumerateArray(), r => r.GetProperty("id").GetInt32() == w.RegistryId);
        var entries = await GetAsync(app, client, $"/api/v1/registries/{w.RegistryCode}/entries?asOf=2026-01-31").ConfigureAwait(true);
        Assert.Equal("Running", Assert.Single(entries.EnumerateArray()).GetProperty("display").GetString());

        // Лише перегляд: опис і записи не правляться.
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync(
                new Uri("/api/v1/registries", UriKind.Relative),
                new { code = "NOPE", nameL10n = new Dictionary<string, string> { ["en"] = "No" }, isTemporal = false })
                .ConfigureAwait(true)).StatusCode);
    }

    /// <summary>
    /// Заступник з роллю лише на проєкт: цілі Lookup і записи — для документа СВОГО проєкту; розділ «Довідники», чужий
    /// проєкт, довідник поза документом і значення полів запису — ні.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1201-VERIFY-LIVE")]
    public async Task Заступник_проєкту_обирає_записи_довідника_лише_для_документа_свого_проєкту()
    {
        using var app = new EcrApiFactory(sql);
        var w = await ArrangeAsync(app).ConfigureAwait(true);
        var foreign = await ArrangeAsync(app).ConfigureAwait(true);
        using var client = await SignedInAsync(app, w.Deputy).ConfigureAwait(true);

        // Цілі — лише довідник колонки цього документа, без описів полів.
        var targets = await JsonAsync(await client.GetAsync(Targets(w.DocB)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        var target = Assert.Single(targets.EnumerateArray());
        Assert.Equal(w.RegistryId, target.GetProperty("id").GetInt32());
        Assert.Equal(w.RegistryCode, target.GetProperty("code").GetString());
        Assert.True(target.GetProperty("isTemporal").GetBoolean());
        Assert.Empty(target.GetProperty("fields").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, target.GetProperty("entryCount").ValueKind);

        // Документ без Lookup — порожньо, не відмова.
        Assert.Empty((await JsonAsync(
            await client.GetAsync(Targets(w.DocA)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true)).EnumerateArray());

        // Записи комірки — на дату кінця періоду (закритий запис не пропонується), підпис закритого — окремо, без полів.
        var entriesUrl = $"/api/v1/registries/{w.RegistryCode}/entries?asOf=2026-01-31&accessDocumentId=";
        var entries = await GetAsync(app, client, entriesUrl + Num(w.DocB)).ConfigureAwait(true);
        Assert.Equal(w.EntryId, Assert.Single(entries.EnumerateArray()).GetProperty("id").GetInt64());
        var closed = await GetAsync(
            app, client, $"/api/v1/registries/{w.RegistryCode}/entries/{Num(w.ClosedEntryId)}?accessDocumentId={Num(w.DocB)}")
            .ConfigureAwait(true);
        Assert.Equal("Retired", closed.GetProperty("displayL10n").GetProperty("values").GetProperty("en").GetString());
        Assert.Empty(closed.GetProperty("values").EnumerateObject());

        // The names of many entries at once, closed ones too, without values; an entry that is not there is left out.
        var names = await GetAsync(
                app, client,
                $"/api/v1/registries/{w.RegistryCode}/entries/names?ids={Num(w.EntryId)}&ids={Num(w.ClosedEntryId)}&ids=999999999&accessDocumentId={Num(w.DocB)}")
            .ConfigureAwait(true);
        Assert.Equal(
            new[] { w.EntryId, w.ClosedEntryId }.Order(),
            names.EnumerateArray().Select(n => n.GetProperty("id").GetInt64()).Order());
        Assert.All(names.EnumerateArray(), n => Assert.False(n.TryGetProperty("values", out _)));

        var tooMany = await client.GetAsync(new Uri(
            $"/api/v1/registries/{w.RegistryCode}/entries/names?accessDocumentId={Num(w.DocB)}"
            + string.Concat(Enumerable.Range(1, 201).Select(id => $"&ids={Num(id)}")), UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooMany.StatusCode);

        // Розділ «Довідники» й записи без документа — закриті, як були.
        foreach (var url in new[]
                 {
                     "/api/v1/registries", "/api/v1/registries?includePermitHeaders=true",
                     $"/api/v1/registries/{w.RegistryCode}/definition",
                     $"/api/v1/registries/{w.RegistryCode}/entries?asOf=2026-01-31",
                     $"/api/v1/registries/{w.RegistryCode}/entries/{Num(w.EntryId)}",
                     $"/api/v1/registries/{w.RegistryCode}/entries/names?ids={Num(w.EntryId)}",
                 })
        {
            Assert.Equal(
                HttpStatusCode.Forbidden, (await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        }

        // Чужий проєкт: документа немає — ні цілей, ні записів (навіть свого довідника), ні підпису.
        foreach (var url in new[]
                 {
                     Targets(foreign.DocB).ToString(), entriesUrl + Num(foreign.DocB),
                     $"/api/v1/registries/{w.RegistryCode}/entries/{Num(w.EntryId)}?accessDocumentId={Num(foreign.DocB)}",
                     $"/api/v1/registries/{w.RegistryCode}/entries/names?ids={Num(w.EntryId)}&accessDocumentId={Num(foreign.DocB)}",
                 })
        {
            Assert.Equal(
                HttpStatusCode.NotFound, (await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        }

        // Роль на проєкт із View, але документ чужий (режим власника, без ViewAll) — документа немає, записів теж.
        using var blind = await SignedInAsync(app, w.Blind).ConfigureAwait(true);
        foreach (var url in new[]
                 {
                     Targets(w.DocB).ToString(), entriesUrl + Num(w.DocB),
                     $"/api/v1/registries/{w.RegistryCode}/entries/{Num(w.EntryId)}?accessDocumentId={Num(w.DocB)}",
                     $"/api/v1/registries/{w.RegistryCode}/entries/names?ids={Num(w.EntryId)}&accessDocumentId={Num(w.DocB)}",
                 })
        {
            Assert.Equal(
                HttpStatusCode.NotFound, (await blind.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        }

        // Неіснуючий довідник — та сама 404, що й заборонений.
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync(new Uri(
                $"/api/v1/registries/NO_SUCH_REG/entries?asOf=2026-01-31&accessDocumentId={Num(w.DocB)}", UriKind.Relative))
                .ConfigureAwait(true)).StatusCode);

        // Заборона довідника в тому самому проєкті сильніша за View ролі заступника.
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            var role = await NewRoleAsync(db).ConfigureAwait(true);
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Registry, w.RegistryId, GrantLevel.None, isDeny: true));
            var assignment = new RoleAssignment(role.Id, w.Deputy.Id, null);
            assignment.SetScope(RoleAssignmentScope.Create([w.A.ProjectId]));
            db.RoleAssignments.Add(assignment);
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        using var denied = await SignedInAsync(app, w.Deputy).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(Targets(w.DocB)).ConfigureAwait(true)).StatusCode);
        foreach (var url in new[]
                 {
                     entriesUrl + Num(w.DocB),
                     $"/api/v1/registries/{w.RegistryCode}/entries/{Num(w.EntryId)}?accessDocumentId={Num(w.DocB)}",
                     $"/api/v1/registries/{w.RegistryCode}/entries/names?ids={Num(w.EntryId)}&accessDocumentId={Num(w.DocB)}",
                 })
        {
            Assert.Equal(
                HttpStatusCode.NotFound, (await denied.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(true)).StatusCode);
        }
    }

    // ── спільне ─────────────────────────────────────────────────────────────────────

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static Uri Targets(long documentId)
        => new($"/api/v1/registries?includePermitHeaders=true&documentId={Num(documentId)}", UriKind.Relative);

    private static async Task<JsonElement?> RowAsync(EcrApiFactory app, HttpClient client, World w, long documentId, string query)
    {
        var page = await GetAsync(app, client, $"/api/v1/documents?limit=50&projectId={Num(w.A.ProjectId)}{query}").ConfigureAwait(false);
        var found = page.GetProperty("items").EnumerateArray().Where(d => d.GetProperty("id").GetInt64() == documentId).ToList();
        return found.Count == 0 ? null : found[0];
    }

    private static Task<JsonElement> SummaryAsync(EcrApiFactory app, HttpClient client, World w)
        => GetAsync(app, client, $"/api/v1/documents/summary?projectId={Num(w.A.ProjectId)}&periodKey={Num(Period)}");

    private static async Task<JsonElement> GetAsync(EcrApiFactory app, HttpClient client, string url)
        => await JsonAsync(
            await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false), HttpStatusCode.OK, app).ConfigureAwait(false);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status, EcrApiFactory app)
    {
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(
            response.StatusCode == status, $"{response.RequestMessage?.RequestUri}: {response.StatusCode}: {body}\n{app.ErrorsText}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<HttpClient> SignedInAsync(EcrApiFactory app, Person person)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = person.UserName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {person.UserName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static async Task<Role> NewRoleAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, params string[] permissions)
    {
        var role = new Role(EcrCode.Create($"MT_{Guid.NewGuid():N}"), Text("Mixed templates test"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role.Id, p)));
        return role;
    }

    private async Task<World> ArrangeAsync(EcrApiFactory app)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a = await builder.BuildAsync(Period, columnCount: 2, rowCount: 1).ConfigureAwait(false);
        var b = await builder.BuildAsync(Period, columnCount: 2, rowCount: 1).ConfigureAwait(false);
        await builder.OpenPeriodAsync(a).ConfigureAwait(false);
        await using var db = builder.CreateContext();

        // Довідник колонки шаблону B: чинний запис і закритий до січня.
        var registry = new RegistryDef(EcrCode.Create($"MTR_{Guid.NewGuid():N}"[..20]), Text("Equipment status"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var secret = new RegistryFieldDef(registry.Id, EcrCode.Create("SECRET"), Text("Secret"), CellDataType.String, 1);
        db.RegistryFieldDefs.Add(secret);
        var running = new RegistryEntry(registry.Id, EcrCode.Create("RUN"), Text("Running"));
        running.SetValidity(new DateOnly(2025, 1, 1), new DateOnly(2030, 12, 31));
        var retired = new RegistryEntry(registry.Id, EcrCode.Create("RET"), Text("Retired"));
        retired.SetValidity(new DateOnly(2020, 1, 1), new DateOnly(2025, 6, 30));
        db.RegistryEntries.AddRange(running, retired);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var secretValue = new RegistryValue(retired.Id, secret.Id);
        secretValue.Set(CellDataType.String, "not for a project role", null);
        db.RegistryValues.Add(secretValue);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var column = await db.ColumnDefs.SingleAsync(c => c.Id == b.ColumnDefIds[1]).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.ColumnDef SET DataType = {(int)CellDataType.Lookup}, LookupRegistryDefId = {registry.Id} WHERE Id = {column.Id}")
            .ConfigureAwait(false);

        async Task<Person> NewUserAsync(string prefix, Role? role, GrantLevel? level = null, int? denySheet = null)
        {
            var userName = $"{prefix}_{Guid.NewGuid():N}"[..20];
            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);
            if (role is not null)
            {
                db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
                if (level is { } l)
                {
                    db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, a.ProjectId, l));
                }

                if (denySheet is { } sheet)
                {
                    db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Sheet, sheet, GrantLevel.None, isDeny: true));
                }

                await db.SaveChangesAsync().ConfigureAwait(false);
            }

            return new Person(user.Id, userName);
        }

        var ownerPerson = await NewUserAsync(
            "mto", await NewRoleAsync(db, "Document.View", "Document.Create", "Document.Submit").ConfigureAwait(false), GrantLevel.Submit)
            .ConfigureAwait(false);
        var strangerPerson = await NewUserAsync(
            "mts", await NewRoleAsync(db, "Document.View", "Document.Create").ConfigureAwait(false), GrantLevel.Submit).ConfigureAwait(false);
        var admin = await NewUserAsync(
            "mtx",
            await NewRoleAsync(
                db, "Document.View", "Project.Manage", "Security.ManageRoles", "Security.ManageUsers", "Document.ViewAll",
                "Document.AdministerAll").ConfigureAwait(false),
            GrantLevel.Manage).ConfigureAwait(false);
        var supervisor = await NewUserAsync("mtv", null).ConfigureAwait(false);
        var deputy = await NewUserAsync("mtd", null).ConfigureAwait(false);
        var executor = await NewUserAsync("mte", null).ConfigureAwait(false);
        var deniedA = await NewUserAsync(
            "mta", await NewRoleAsync(db, "Document.View", "Document.ViewAll").ConfigureAwait(false), GrantLevel.Read, a.SheetDefId)
            .ConfigureAwait(false);
        var deniedB = await NewUserAsync(
            "mtb", await NewRoleAsync(db, "Document.View", "Document.ViewAll").ConfigureAwait(false), GrantLevel.Read, b.SheetDefId)
            .ConfigureAwait(false);

        var blind = await NewUserAsync("mtn", null).ConfigureAwait(false);
        var blindRole = await NewRoleAsync(db, "Document.View", "Registry.View").ConfigureAwait(false);
        db.ResourceGrants.Add(new ResourceGrant(blindRole.Id, ResourceKind.Project, a.ProjectId, GrantLevel.Write));
        var blindAssignment = new RoleAssignment(blindRole.Id, blind.Id, null);
        blindAssignment.SetScope(RoleAssignmentScope.Create([a.ProjectId]));
        db.RoleAssignments.Add(blindAssignment);
        await db.SaveChangesAsync().ConfigureAwait(false);

        // Справжній код продукту: шаблон, режим, ролі, документи, подання.
        using var asAdmin = await SignedInAsync(app, admin).ConfigureAwait(false);
        await JsonAsync(
            await asAdmin.PutAsJsonAsync(
                new Uri($"/api/v1/projects/{Num(a.ProjectId)}/document-access-mode", UriKind.Relative), new { mode = "OwnerScoped" })
                .ConfigureAwait(false), HttpStatusCode.OK, app).ConfigureAwait(false);
        // Основний шаблон A: пару дає ремонт сіду на старті застосунку або (проєкт створено після старту) саме приєднання.
        foreach (var version in new[] { a.TemplateVersionId, b.TemplateVersionId })
        {
            using var attach = await asAdmin.PostAsJsonAsync(
                new Uri($"/api/v1/projects/{Num(a.ProjectId)}/templates", UriKind.Relative), new { templateVersionId = version })
                .ConfigureAwait(false);
            Assert.True(
                attach.IsSuccessStatusCode || (version == a.TemplateVersionId && attach.StatusCode == HttpStatusCode.Conflict),
                $"{attach.StatusCode}: {await attach.Content.ReadAsStringAsync().ConfigureAwait(false)}");
        }

        await RolesAsync(app, asAdmin, supervisor, new { roleCodes = new List<string> { "DocumentSupervisor" } }).ConfigureAwait(false);
        await RolesAsync(app, asAdmin, deputy, new
        {
            roleCodes = new List<string> { "DocumentDeputy" },
            scopes = new Dictionary<string, object> { ["DocumentDeputy"] = new { projects = new[] { a.ProjectId } } },
        }).ConfigureAwait(false);

        using var asOwner = await SignedInAsync(app, ownerPerson).ConfigureAwait(false);
        async Task<long> CreateAsync(TestDocument template)
            => (await JsonAsync(
                await asOwner.PostAsJsonAsync(
                    new Uri("/api/v1/documents", UriKind.Relative),
                    new { projectId = a.ProjectId, templateId = template.TemplateId, sheetDefIds = new[] { template.SheetDefId } })
                    .ConfigureAwait(false), HttpStatusCode.Created, app).ConfigureAwait(false)).GetProperty("documentId").GetInt64();

        // Зразок меж проєкту до виправлення — найменший Id: документ шаблону A.
        var docA = await CreateAsync(a).ConfigureAwait(false);
        var docB = await CreateAsync(b).ConfigureAwait(false);
        using var submit = await asOwner.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(docB)}/submit", UriKind.Relative),
            new { sheetDefId = b.SheetDefId, periodKey = Period }).ConfigureAwait(false);
        Assert.True(
            submit.StatusCode == HttpStatusCode.NoContent,
            $"{submit.StatusCode}: {await submit.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");

        // Документ будівника (ланцюг A) до тесту не належить: рахуємо лише створене через API.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM doc.TableRow WHERE TableInstanceId = {a.TableInstanceId}; DELETE FROM doc.TableInstance WHERE Id = {a.TableInstanceId}; DELETE FROM doc.Document WHERE Id = {a.DocumentId};")
            .ConfigureAwait(false);

        return new World(
            a, b, docA, docB, registry.Id, registry.Code, running.Id, retired.Id, ownerPerson, strangerPerson, admin, supervisor, deputy,
            executor, deniedA, deniedB, blind);
    }

    private static async Task RolesAsync(EcrApiFactory app, HttpClient admin, Person person, object body)
        => await JsonAsync(
            await admin.PutAsJsonAsync(new Uri($"/api/v1/users/{Num(person.Id)}/roles", UriKind.Relative), body).ConfigureAwait(false),
            HttpStatusCode.OK, app).ConfigureAwait(false);

    private sealed record Person(int Id, string UserName);

    private sealed record World(
        TestDocument A, TestDocument B, long DocA, long DocB, int RegistryId, string RegistryCode, long EntryId, long ClosedEntryId,
        Person Owner, Person Stranger, Person Admin, Person Supervisor, Person Deputy, Person Executor, Person DeniedA, Person DeniedB, Person Blind)
    {
        public Person Reader(string name) => name switch
        {
            "admin" => Admin,
            "supervisor" => Supervisor,
            "deputy" => Deputy,
            _ => Owner,
        };
    }
}
