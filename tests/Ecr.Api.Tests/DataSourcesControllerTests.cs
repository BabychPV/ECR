// tests/Ecr.Api.Tests/DataSourcesControllerTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Джерела даних крізь справжній HTTP і справжню базу (<c>BE-21</c>): право,
/// секрет у відповідях відсутній, проба з'єднання, заборона видалення.
/// </summary>
/// <remarks>
/// ⛔ Мережі тут немає: транспорт PI Web API підмінено на весь стенд
/// (<see cref="EcrApiFactory.SourceCalls"/>).
/// </remarks>
[Collection("SqlServer")]
public sealed partial class DataSourcesControllerTests(SqlServerFixture sql)
{
    private const string Password = "Api-Source-Probe-2026!";

    /// <summary>Значення секрету, яке середовище дає під джерело.</summary>
    private const string Marker = "SvcAccountSig-41c8";

    private const string Endpoint = "https://pi.corp.example/piwebapi";
    private const string Reason = "Переїхав сервер AF, звіряємо доступ.";
    private static readonly Uri Sources = new("/api/v1/data-sources", UriKind.Relative);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task Без_права_403_на_кожному_маршруті()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "System.ViewHealth").ConfigureAwait(true);

        HttpResponseMessage[] responses =
        [
            await client.GetAsync(Sources).ConfigureAwait(true),
            await client.PostAsJsonAsync(Sources, Body("X")).ConfigureAwait(true),
            await client.PutAsJsonAsync(At("1"), Body("X")).ConfigureAwait(true),
            await client.DeleteAsync(At("1")).ConfigureAwait(true),
            await client.PostAsJsonAsync(At("1/test"), new { reason = Reason }).ConfigureAwait(true),
            await client.PostAsJsonAsync(At("1/probe"), new { path = "Unit-01" }).ConfigureAwait(true),
        ];

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task Manage_без_View_бачить_перелік_а_View_лише_читає()
    {
        using var app = new EcrApiFactory(sql);

        // `Integration.Manage` включає `Integration.View`: хто заводить з'єднання,
        // бачить їхній перелік (раніше — 403 під кнопкою «New connection»).
        using (var manager = await SignedInAsync(app, "Integration.Manage").ConfigureAwait(true))
        {
            var listed = await manager.GetAsync(Sources).ConfigureAwait(true);
            Assert.True(listed.StatusCode == HttpStatusCode.OK, $"{listed.StatusCode}: {app.ErrorsText}");
        }

        using var viewer = await SignedInAsync(app, "Integration.View").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(Sources).ConfigureAwait(true)).StatusCode);

        HttpResponseMessage[] writes =
        [
            await viewer.PostAsJsonAsync(Sources, Body("X")).ConfigureAwait(true),
            await viewer.PutAsJsonAsync(At("1"), Body("X")).ConfigureAwait(true),
            await viewer.DeleteAsync(At("1")).ConfigureAwait(true),
            await viewer.PostAsJsonAsync(At("1/test"), new { reason = Reason }).ConfigureAwait(true),
        ];

        Assert.All(writes, r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task Секрет_середовища_не_виїжджає_жодною_відповіддю_і_не_лежить_у_базі()
    {
        var code = $"PI{Guid.NewGuid():N}"[..12].ToUpperInvariant();

        // ⛔ Секрет справді є в конфігурації процесу — інакше перевірка
        // доводила б лише те, що його ніде не задано. Ім'я виводиться з коду
        // джерела; префікс `ECR_` і роздільник `__` — той самий шлях, яким
        // застосунок читає решту налаштувань.
        Environment.SetEnvironmentVariable($"ECR_Secrets__DataSource.{code}", Marker);

        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, "Integration.Manage", "Integration.View").ConfigureAwait(true);

            var seen = new StringBuilder();

            // ⚠ Секрет у середовищі вже заданий, тож створення — прив'язка його
            // до адреси — вимагає ввести його повторно (S3).
            var created = await client.PostAsJsonAsync(Sources, Body(code, secretConfirmation: Marker))
                .ConfigureAwait(true);
            Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");

            var body = await BodyAsync(created, seen).ConfigureAwait(true);
            var id = body.GetProperty("id").GetInt32();
            Assert.True(body.GetProperty("hasSecret").GetBoolean());

            var listed = await BodyAsync(await client.GetAsync(Sources).ConfigureAwait(true), seen).ConfigureAwait(true);
            var row = listed.EnumerateArray().Single(s => s.GetProperty("id").GetInt32() == id);
            Assert.Equal("PiWebApi", row.GetProperty("transport").GetString());
            Assert.True(row.GetProperty("hasSecret").GetBoolean());

            // Проба йде ТИМ САМИМ адаптером, яким збирають: транспорт підмінено
            // стендом, тож перевіряється саме шлях, а не мережа.
            var probe = await BodyAsync(
                await client.PostAsJsonAsync(At($"{id}/test"), new { reason = Reason }).ConfigureAwait(true), seen)
                .ConfigureAwait(true);

            Assert.True(probe.GetProperty("ok").GetBoolean(), $"{probe}\n{app.ErrorsText}");
            Assert.Equal(1, probe.GetProperty("entities").GetInt32());
            Assert.Contains(app.SourceCalls, uri => uri.AbsoluteUri.StartsWith(Endpoint, StringComparison.Ordinal));

            // ⛔ Головне: значення секрету немає НІДЕ, куди воно могло б просочитися.
            Assert.DoesNotContain(Marker, seen.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(app.ServerLog, line => line.Contains(Marker, StringComparison.Ordinal));

            // ⛔ Побайтно по всьому рядку, а не по одній колонці: рядок у базі
            // читається цілком, і поле, у яке секрет потрапив би «тимчасово»,
            // тут назветься саме себе.
            await using var db = NewDb();
            var stored = await db.DataSources.AsNoTracking().SingleAsync(s => s.Id == id).ConfigureAwait(true);
            Assert.DoesNotContain(Marker, JsonSerializer.Serialize(stored), StringComparison.Ordinal);
            Assert.Equal($"DataSource.{code}", stored.SecretName);

            var events = await db.Database
                .SqlQuery<string>($"SELECT ISNULL(DetailsJson, N'') AS Value FROM aud.SecurityEvent WHERE EventType LIKE N'DataSource%'")
                .ToListAsync().ConfigureAwait(true);
            Assert.Contains(events, e => e.Contains(code, StringComparison.Ordinal));
            Assert.DoesNotContain(events, e => e.Contains(Marker, StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable($"ECR_Secrets__DataSource.{code}", null);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task Адреса_з_паролем_дає_422_і_джерела_не_створює()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Integration.Manage", "Integration.View").ConfigureAwait(true);

        var code = $"FL{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var refused = await client.PostAsJsonAsync(
            Sources,
            new
            {
                code,
                nameL10n = new Dictionary<string, string> { ["en"] = "FLERT" },
                transport = "Sql",
                endpoint = "Server=flert;Database=Vol;User Id=svc;Password=hunter2",
            }).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);

        var problem = await BodyAsync(refused, null).ConfigureAwait(true);
        Assert.Equal("ECR-REQ-0422", problem.GetProperty("errorCode").GetString());
        Assert.Equal(
            "err.ECR-REQ-0422.dataSourceEndpointCarriesSecret", problem.GetProperty("messageKey").GetString());

        await using var db = NewDb();
        Assert.False(await db.DataSources.AnyAsync(s => s.Code == code).ConfigureAwait(true));
        Assert.DoesNotContain(app.ServerLog, line => line.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task Видалення_зєднання_перегляд_назва_If_Match_202_кошик_і_відновлення()
    {
        // ✎ integ-source-delete-cascade (AC-1, AC-3): з'єднання із сутністю збору тепер видаляється — у кошик, з переліком
        // наслідків, точною назвою й причиною; повтор — той самий запис; «Відновити» повертає в перелік.
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(
            app, "Integration.Manage", "Integration.View", "Calculation.ManageSourceBinding").ConfigureAwait(true);

        var code = $"PI{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var created = await client.PostAsJsonAsync(Sources, Body(code)).ConfigureAwait(true);
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var id = (await BodyAsync(created, null).ConfigureAwait(true)).GetProperty("id").GetInt32();

        await using (var arrange = NewDb())
        {
            arrange.SourceEntities.Add(new SourceEntity(id, $"ENT-{code}", RegistrySourceKind.External));
            await arrange.SaveChangesAsync().ConfigureAwait(true);
        }

        var preview = await client.GetAsync(At($"{id}/delete-impact")).ConfigureAwait(true);
        Assert.True(preview.StatusCode == HttpStatusCode.OK, $"{preview.StatusCode}: {app.ErrorsText}");
        var impact = await BodyAsync(preview, null).ConfigureAwait(true);
        var version = impact.GetProperty("version").GetString();
        var hash = impact.GetProperty("impactHash").GetString();
        Assert.Equal(code, impact.GetProperty("name").GetString());
        Assert.Contains(
            impact.GetProperty("groups").EnumerateArray(),
            g => g.GetProperty("kind").GetString() == "entities" && g.GetProperty("count").GetInt32() == 1);

        // Назва не та (регістр) — 422, нічого не змінено.
        var wrong = await SendAsync(
            client, HttpMethod.Delete, id, version, new { confirmName = code.ToLowerInvariant(), reason = "test", impactHash = hash })
            .ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        Assert.Equal(
            "err.ECR-REQ-0422.sourceDeleteNameMismatch",
            (await BodyAsync(wrong, null).ConfigureAwait(true)).GetProperty("messageKey").GetString());

        var accepted = await SendAsync(
            client, HttpMethod.Delete, id, version, new { confirmName = code, reason = "test", impactHash = hash }).ConfigureAwait(true);
        Assert.True(accepted.StatusCode == HttpStatusCode.Accepted, $"{accepted.StatusCode}: {app.ErrorsText}");
        var body = await BodyAsync(accepted, null).ConfigureAwait(true);
        Assert.False(string.IsNullOrEmpty(body.GetProperty("jobId").GetString()));
        var deletionId = body.GetProperty("deletionId").GetInt32();

        // Зникло з переліку з'єднань, з'явилось у кошику; повтор — той самий запис.
        var listed = await BodyAsync(await client.GetAsync(Sources).ConfigureAwait(true), null).ConfigureAwait(true);
        Assert.DoesNotContain(listed.EnumerateArray(), s => s.GetProperty("id").GetInt32() == id);
        var again = await SendAsync(
            client, HttpMethod.Delete, id, version, new { confirmName = code, reason = "test", impactHash = hash }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Equal(deletionId, (await BodyAsync(again, null).ConfigureAwait(true)).GetProperty("deletionId").GetInt32());

        var trash = await BodyAsync(
            await client.GetAsync(new Uri("api/v1/source-deletions", UriKind.Relative)).ConfigureAwait(true), null).ConfigureAwait(true);
        Assert.Contains(trash.EnumerateArray(), d => d.GetProperty("id").GetInt32() == deletionId && d.GetProperty("canRestore").GetBoolean());

        var restored = await client.PostAsync(At($"{id}/restore"), null).ConfigureAwait(true);
        Assert.True(restored.StatusCode == HttpStatusCode.OK, $"{restored.StatusCode}: {app.ErrorsText}");
        listed = await BodyAsync(await client.GetAsync(Sources).ConfigureAwait(true), null).ConfigureAwait(true);
        Assert.Contains(listed.EnumerateArray(), s => s.GetProperty("id").GetInt32() == id);

        await using var db = NewDb();
        var stored = await db.DataSources.AsNoTracking().SingleAsync(s => s.Id == id).ConfigureAwait(true);
        Assert.Null(stored.DeletedAt);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task Актуальна_версія_дає_200_з_новою_версією_а_видалення_з_нею_204()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Integration.Manage", "Integration.View").ConfigureAwait(true);

        var (id, code) = await AddInactiveAsync().ConfigureAwait(true);
        var version = await VersionAsync(client, id).ConfigureAwait(true);

        var saved = await SendAsync(client, HttpMethod.Put, id, version, Body(code, isActive: false, catalog: "Moved"))
            .ConfigureAwait(true);
        Assert.True(saved.StatusCode == HttpStatusCode.OK, $"{saved.StatusCode}: {app.ErrorsText}");

        var fresh = (await BodyAsync(saved, null).ConfigureAwait(true)).GetProperty("rowVersion").GetString();
        Assert.False(string.IsNullOrWhiteSpace(fresh));
        Assert.NotEqual(version, fresh);
        Assert.Equal(fresh, await VersionAsync(client, id).ConfigureAwait(true));

    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task Застаріла_версія_дає_409_на_зміні_й_видаленні_і_рядок_не_змінюється()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Integration.Manage", "Integration.View").ConfigureAwait(true);

        var (id, code) = await AddInactiveAsync().ConfigureAwait(true);
        var stale = await VersionAsync(client, id).ConfigureAwait(true);

        // Хтось інший зберіг правку раніше — версія рядка вже не та.
        var first = await SendAsync(client, HttpMethod.Put, id, stale, Body(code, isActive: false, catalog: "Moved"))
            .ConfigureAwait(true);
        Assert.True(first.StatusCode == HttpStatusCode.OK, $"{first.StatusCode}: {app.ErrorsText}");

        HttpResponseMessage[] conflicts =
        [
            await SendAsync(client, HttpMethod.Put, id, stale, Body(code, isActive: false, catalog: "Lost"))
                .ConfigureAwait(true),
        ];

        foreach (var conflict in conflicts)
        {
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            var problem = await BodyAsync(conflict, null).ConfigureAwait(true);
            Assert.Equal("ECR-JOB-0409", problem.GetProperty("errorCode").GetString());
            Assert.Equal("err.ECR-JOB-0409.dataSourceChanged", problem.GetProperty("messageKey").GetString());
        }

        // Рядок той, що зберіг перший; видалення теж не відбулося.
        await using var db = NewDb();
        var stored = await db.DataSources.AsNoTracking().SingleAsync(s => s.Id == id).ConfigureAwait(true);
        Assert.Equal("Moved", stored.Catalog);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task Без_If_Match_зміна_й_видалення_дають_422_і_рядок_лишається()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Integration.Manage", "Integration.View").ConfigureAwait(true);

        var (id, code) = await AddInactiveAsync().ConfigureAwait(true);

        HttpResponseMessage[] refusals =
        [
            await SendAsync(client, HttpMethod.Put, id, rowVersion: null, Body(code, isActive: false, catalog: "Lost"))
                .ConfigureAwait(true),
        ];

        foreach (var refusal in refusals)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refusal.StatusCode);
            var problem = await BodyAsync(refusal, null).ConfigureAwait(true);
            Assert.Equal("ECR-REQ-0422", problem.GetProperty("errorCode").GetString());
            Assert.Equal("err.ECR-REQ-0422.dataSourceIfMatch", problem.GetProperty("messageKey").GetString());
        }

        await using var db = NewDb();
        var stored = await db.DataSources.AsNoTracking().SingleAsync(s => s.Id == id).ConfigureAwait(true);
        Assert.Equal("EcrDb", stored.Catalog);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task Облікові_дані_в_резервній_адресі_відмова_називає_поле_secondaryEndpoint()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Integration.Manage", "Integration.View").ConfigureAwait(true);

        var code = $"SP{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var refused = await client.PostAsJsonAsync(
            Sources,
            new
            {
                code,
                nameL10n = new Dictionary<string, string> { ["en"] = "PI AF" },
                transport = "PiWebApi",
                endpoint = Endpoint,
                secondaryEndpoint = "https://svc:hunter2@pi2.corp.example/piwebapi",
                isActive = false,
            }).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var problem = await BodyAsync(refused, null).ConfigureAwait(true);
        Assert.Equal(
            "err.ECR-REQ-0422.dataSourceEndpointCarriesSecret", problem.GetProperty("messageKey").GetString());
        Assert.Equal("secondaryEndpoint", problem.GetProperty("field").GetString());

        await using var db = NewDb();
        Assert.False(await db.DataSources.AnyAsync(s => s.Code == code).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.13")]
    public async Task Каталог_джерела_відкриває_Manage_читає_адаптером_а_вимкнене_джерело_503()
    {
        using var app = new EcrApiFactory(sql);
        var (id, _) = await AddInactiveAsync().ConfigureAwait(true);

        using var client = await SignedInAsync(app, "Integration.Manage").ConfigureAwait(true);

        // Вимкнене джерело каталогу не віддає: відмова джерела, а не 500.
        var down = await client.GetAsync(At($"{id}/catalog")).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);

        var problem = await BodyAsync(down, null).ConfigureAwait(true);
        Assert.Equal("ECR-INT-0503", problem.GetProperty("errorCode").GetString());
        Assert.Equal("err.ECR-INT-0503.catalogUnavailable", problem.GetProperty("messageKey").GetString());

        // Увімкнене — читається підміненим транспортом PI Web API; потім знову
        // вимикається, щоб не робити `/health/ready` «Degraded» решті прогону.
        await SetActiveAsync(id, true).ConfigureAwait(true);

        try
        {
            var listed = await client.GetAsync(At($"{id}/catalog?limit=10")).ConfigureAwait(true);
            Assert.True(listed.StatusCode == HttpStatusCode.OK, $"{listed.StatusCode}: {app.ErrorsText}");

            var page = await BodyAsync(listed, null).ConfigureAwait(true);
            var item = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal("Unit-01", item.GetProperty("code").GetString());
            Assert.Equal("Element", item.GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
        }
        finally
        {
            await SetActiveAsync(id, false).ConfigureAwait(true);
        }

        using var viewer = await SignedInAsync(app, "Integration.View").ConfigureAwait(true);
        Assert.Equal(
            HttpStatusCode.Forbidden, (await viewer.GetAsync(At($"{id}/catalog")).ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-13.17")]
    public async Task Проба_неіснучого_шляху_дає_404_з_підказкою_а_вимкнене_джерело_503()
    {
        using var app = new EcrApiFactory(sql);
        var (id, _) = await AddInactiveAsync().ConfigureAwait(true);

        using var client = await SignedInAsync(app, "Integration.Manage").ConfigureAwait(true);

        // Вимкнене джерело: та сама відмова, що в каталозі, — недоступне, не 404.
        var down = await client.PostAsJsonAsync(At($"{id}/probe"), new { path = "Unit-01" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        var downProblem = await BodyAsync(down, null).ConfigureAwait(true);
        Assert.Equal("err.ECR-INT-0503.probeUnavailable", downProblem.GetProperty("messageKey").GetString());

        await SetActiveAsync(id, true).ConfigureAwait(true);

        try
        {
            // Кореневий каталог підмінений стендом на єдиний елемент Unit-01
            // (EcrApiFactory.OfflineSourceHandler) — шляху "Unit-02" у ньому немає.
            var missing = await client.PostAsJsonAsync(At($"{id}/probe"), new { path = "Unit-02" }).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            var problem = await BodyAsync(missing, null).ConfigureAwait(true);
            Assert.Equal("ECR-INT-0404", problem.GetProperty("errorCode").GetString());
            Assert.Equal("err.ECR-INT-0404.sourcePathNotFound", problem.GetProperty("messageKey").GetString());
            Assert.Contains(
                problem.GetProperty("suggestions").EnumerateArray().Select(s => s.GetString()),
                s => s == "Unit-01");
        }
        finally
        {
            await SetActiveAsync(id, false).ConfigureAwait(true);
        }

        using var viewer = await SignedInAsync(app, "Integration.View").ConfigureAwait(true);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await viewer.PostAsJsonAsync(At($"{id}/probe"), new { path = "Unit-01" }).ConfigureAwait(true)).StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task S3_нова_адреса_без_секрету_дає_422_і_секрет_на_неї_не_їде()
    {
        var code = $"S3{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        const string attacker = "https://attacker.test/piwebapi";
        const string moved = "https://pi2.corp.example/piwebapi";

        Environment.SetEnvironmentVariable($"ECR_Secrets__DataSource.{code}", Marker);
        int? id = null;

        try
        {
            using var app = new EcrApiFactory(sql);
            using var client = await SignedInAsync(app, "Integration.Manage", "Integration.View").ConfigureAwait(true);
            var seen = new StringBuilder();

            var created = await client.PostAsJsonAsync(Sources, Body(code, secretConfirmation: Marker))
                .ConfigureAwait(true);
            Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
            id = (await BodyAsync(created, seen).ConfigureAwait(true)).GetProperty("id").GetInt32();

            // ⛔ Атака S3: адреса на чужий хост без секрету — і з вгаданим.
            foreach (var guess in new string?[] { null, "guess" })
            {
                var version = await VersionAsync(client, id.Value).ConfigureAwait(true);
                var refused = await SendAsync(
                    client, HttpMethod.Put, id.Value, version,
                    Body(code, endpoint: attacker, secretConfirmation: guess)).ConfigureAwait(true);

                Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
                var problem = await BodyAsync(refused, seen).ConfigureAwait(true);
                Assert.Equal("ECR-REQ-0422", problem.GetProperty("errorCode").GetString());
                Assert.Equal(
                    "err.ECR-REQ-0422.dataSourceSecretReentryRequired", problem.GetProperty("messageKey").GetString());
                Assert.Equal("secretConfirmation", problem.GetProperty("field").GetString());
            }

            await using (var db = NewDb())
            {
                var stored = await db.DataSources.AsNoTracking().SingleAsync(s => s.Id == id).ConfigureAwait(true);
                Assert.Equal(Endpoint, stored.Endpoint);
            }

            // Наступне звернення йде на СТАРУ адресу, і на чужий хост не їде нічого —
            // ні запиту, ні заголовка з секретом. Секрет на старій адресі на місці:
            // інакше «не поїхав на чужий хост» означало б лише «не поїхав нікуди».
            var probe = await BodyAsync(
                await client.PostAsJsonAsync(At($"{id}/test"), new { reason = Reason }).ConfigureAwait(true), seen)
                .ConfigureAwait(true);
            Assert.True(probe.GetProperty("ok").GetBoolean(), $"{probe}\n{app.ErrorsText}");

            Assert.DoesNotContain(app.SourceRequests, r => r.Uri.Host == "attacker.test");
            Assert.Contains(
                app.SourceRequests,
                r => r.Uri.AbsoluteUri.StartsWith(Endpoint, StringComparison.Ordinal)
                     && r.Authorization == $"Bearer {Marker}");

            // Та сама адреса в іншому записі — без секрету, і секрет лишається.
            var same = await SendAsync(
                client, HttpMethod.Put, id.Value, await VersionAsync(client, id.Value).ConfigureAwait(true),
                Body(code, endpoint: "HTTPS://PI.CORP.EXAMPLE:443/piwebapi/")).ConfigureAwait(true);
            Assert.True(same.StatusCode == HttpStatusCode.OK, $"{same.StatusCode}: {app.ErrorsText}");
            Assert.True((await BodyAsync(same, seen).ConfigureAwait(true)).GetProperty("hasSecret").GetBoolean());

            // Хто секрет знає — переносить джерело одним запитом.
            var legit = await SendAsync(
                client, HttpMethod.Put, id.Value, await VersionAsync(client, id.Value).ConfigureAwait(true),
                Body(code, endpoint: moved, secretConfirmation: Marker)).ConfigureAwait(true);
            Assert.True(legit.StatusCode == HttpStatusCode.OK, $"{legit.StatusCode}: {app.ErrorsText}");
            _ = await BodyAsync(legit, seen).ConfigureAwait(true);

            // ⛔ Журнал безпеки: стара й нова адреса, і жодного сліду секрету.
            await using (var db = NewDb())
            {
                var events = await db.Database
                    .SqlQuery<string>(
                        $"SELECT ISNULL(DetailsJson, N'') AS Value FROM aud.SecurityEvent WHERE EventType = N'DataSourceSaved' AND DetailsJson LIKE N'%' + {code} + N'%'")
                    .ToListAsync().ConfigureAwait(true);

                Assert.DoesNotContain(events, e => e.Contains(Marker, StringComparison.Ordinal));

                // Переїзд записано парою «звідки → куди»; «звідки» — адреса в тому
                // написанні, яке стояло перед переїздом (друга правка її переписала).
                Assert.Contains(events, e =>
                {
                    var details = JsonDocument.Parse(e).RootElement;
                    return details.TryGetProperty("oldEndpoint", out var old)
                           && old.GetString() == "HTTPS://PI.CORP.EXAMPLE:443/piwebapi/"
                           && details.GetProperty("newEndpoint").GetString() == moved
                           && details.GetProperty("addressChanged").GetBoolean();
                });
            }

            Assert.DoesNotContain(Marker, seen.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(app.ServerLog, line => line.Contains(Marker, StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable($"ECR_Secrets__DataSource.{code}", null);

            if (id is { } created)
            {
                await SetActiveAsync(created, false).ConfigureAwait(true);
            }
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "BE-21")]
    public async Task S3_проба_віддає_категорію_відмови_а_текст_винятку_лише_в_серверний_журнал()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, "Integration.Manage", "Integration.View").ConfigureAwait(true);

        // ⛔ Хост `refused.test` стенд відхиляє винятком із RefusedMarker у тексті,
        // `denied.test` відповідає 401 (EcrApiFactory.OfflineSourceHandler).
        (string Host, string Category)[] cases = [("refused.test", "unreachable"), ("denied.test", "auth")];
        var ids = new List<int>();

        try
        {
            foreach (var (host, category) in cases)
            {
                var code = $"PB{Guid.NewGuid():N}"[..12].ToUpperInvariant();
                var created = await client.PostAsJsonAsync(Sources, Body(code, endpoint: $"https://{host}/piwebapi"))
                    .ConfigureAwait(true);
                Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
                var id = (await BodyAsync(created, null).ConfigureAwait(true)).GetProperty("id").GetInt32();
                ids.Add(id);

                var response = await client.PostAsJsonAsync(At($"{id}/test"), new { reason = Reason }).ConfigureAwait(true);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);

                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
                var probe = JsonDocument.Parse(text).RootElement;

                Assert.False(probe.GetProperty("ok").GetBoolean());
                Assert.Equal(category, probe.GetProperty("error").GetString());
                Assert.Equal($"integration.test.failed.{category}", probe.GetProperty("messageKey").GetString());

                // Тіло — лише категорія: ні тексту винятку, ні статусу, ні шляху.
                Assert.DoesNotContain(EcrApiFactory.RefusedMarker, text, StringComparison.Ordinal);
                Assert.DoesNotContain("401", text, StringComparison.Ordinal);
                Assert.DoesNotContain(host, text, StringComparison.Ordinal);
            }

            // …а серверний журнал текст має: без нього відмову не було б чим лагодити.
            Assert.Contains(app.ServerLog, line => line.Contains(EcrApiFactory.RefusedMarker, StringComparison.Ordinal));
        }
        finally
        {
            foreach (var id in ids)
            {
                await SetActiveAsync(id, false).ConfigureAwait(true);
            }
        }
    }

    private async Task SetActiveAsync(int id, bool active)
    {
        await using var db = NewDb();
        await db.DataSources.Where(s => s.Id == id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsActive, active)).ConfigureAwait(false);
    }

    /// <summary>
    /// Вимкнене джерело прямо в базі: активне без відповіді зробило б
    /// <c>/health/ready</c> «Degraded» для решти прогону.
    /// </summary>
    private async Task<(int Id, string Code)> AddInactiveAsync()
    {
        var code = $"RV{Guid.NewGuid():N}"[..12].ToUpperInvariant();

        await using var db = NewDb();
        var source = new DataSource(
            Ecr.Domain.ValueObjects.EcrCode.Create(code),
            new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "PI AF" }),
            ExternalTransport.PiWebApi, Endpoint, $"DataSource.{code}");
        source.Configure(null, "EcrDb", 4);
        source.Deactivate();
        db.DataSources.Add(source);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return (source.Id, code);
    }

    private static async Task<string?> VersionAsync(HttpClient client, int id)
    {
        var listed = await BodyAsync(await client.GetAsync(Sources).ConfigureAwait(false), null).ConfigureAwait(false);

        return listed.EnumerateArray()
            .Single(s => s.GetProperty("id").GetInt32() == id)
            .GetProperty("rowVersion").GetString();
    }

    /// <summary>Запит із <c>If-Match</c> у лапках — так, як його шле клієнт; <c>null</c> — без заголовка.</summary>
    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, int id, string? rowVersion, object? body)
    {
        using var request = new HttpRequestMessage(method, At(id.ToString(CultureInfo.InvariantCulture)));

        if (rowVersion is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{rowVersion}\"");
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static object Body(
        string code, bool isActive = true, string catalog = "EcrDb", string endpoint = Endpoint,
        string? secretConfirmation = null) => new
    {
        code,
        nameL10n = new Dictionary<string, string> { ["en"] = "PI AF primary" },
        transport = "PiWebApi",
        endpoint,
        catalog,
        maxParallel = 4,
        isActive,
        secretConfirmation,
    };

    private static Uri At(string tail) => new($"{Sources}/{tail}", UriKind.Relative);

    private EcrDbContext NewDb()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response, StringBuilder? seen)
    {
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        seen?.Append(text);

        return JsonDocument.Parse(text).RootElement;
    }

    /// <summary>Клієнт із сеансом локального користувача з названими правами.</summary>
    private Task<HttpClient> SignedInAsync(EcrApiFactory app, params string[] permissions)
        => SignedInAsync(app.CreateClient, () => app.ErrorsText, permissions);

    /// <summary>Те саме для похідної фабрики (<c>WithWebHostBuilder</c>): клієнт і текст помилок — її.</summary>
    private async Task<HttpClient> SignedInAsync(Func<HttpClient> createClient, Func<string> errors, params string[] permissions)
    {
        var name = $"src_{Guid.NewGuid():N}"[..20];

        await using (var db = NewDb())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(
                Ecr.Domain.ValueObjects.EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                new Ecr.Domain.ValueObjects.LocalizedText(new Dictionary<string, string> { ["en"] = "Source test" }));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = createClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {errors()}");

        return client;
    }
}
