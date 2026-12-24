using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Api.Health;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Health має пояснювати стан, а не лише повідомляти «живий».
/// </summary>
/// <remarks>
/// ⚠ Позначені <c>Integration</c>, хоча в `06d` цієї позначки не було
/// (`Q-053`): підняти застосунок без бази неможливо — послідовність старту
/// першим кроком чекає на з'єднання і без нього не стартує навмисно.
/// </remarks>
[Collection("SqlServer")]
public sealed class HealthTests(SqlServerFixture sql)
{
    /// <summary>Перевірки, які мають бути в звіті готовності.</summary>
    /// <remarks>
    /// ⚠ Перелік ЗАКРИТИЙ: нова перевірка має потрапити сюди свідомо, а зникла
    /// — завалити тест. Інакше підсистема тихо випадає зі спостереження, а
    /// звіт лишається зеленим.
    /// </remarks>
    private static readonly string[] ExpectedChecks = ["airtypes", "approvedcontent", "calcpurge", "consistency", "db", "jobs", "manualmarks", "recalcoutbox", "registryuses", "reportdatasets", "reportviews", "snapshotpurge", "sources", "sourcetrash", "transport", "tzdata", "worker"];

    private const string Password = "Api-Health-Probe-2026!";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Health_db_повідомляє_режим_редакції()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app);

        var data = await ReadDbDataAsync(client);

        // АРХ-7 п. 5: адміністратор має бачити, у якому режимі працює система.
        // «Healthy» без цього не пояснює, чому нічна операція поводиться інакше.
        Assert.True(data.TryGetProperty("effectiveMode", out var mode));
        Assert.False(string.IsNullOrWhiteSpace(mode.GetString()));
        Assert.True(data.TryGetProperty("edition", out var edition));
        Assert.Contains("Edition", edition.GetString()!, StringComparison.OrdinalIgnoreCase);

        // І що саме в цьому режимі недоступне — інакше режим це просто слово.
        Assert.True(data.TryGetProperty("limitations", out var limitations));
        Assert.NotEmpty(limitations.EnumerateArray());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Health_db_повідомляє_стан_RCSI()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app);

        var data = await ReadDbDataAsync(client);

        // ⚠ Регресія на Q-052: у скелеті стояло
        // DATABASEPROPERTYEX(...,'IsReadCommittedSnapshotOn'), а такої
        // властивості не існує — вона повертає NULL, і health довіку
        // повідомляв би, що RCSI вимкнено.
        Assert.True(data.TryGetProperty("rcsi", out var rcsi));
        Assert.True(rcsi.GetBoolean(), "Фікстура вмикає RCSI скриптом 06-rcsi.sql.");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Health_db_повідомляє_запас_партицій()
    {
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app);

        var data = await ReadDbDataAsync(client);

        // Менше двох попереду — Degraded, і дізнатися про це треба на старті,
        // а не вночі, коли архівація впреться у відсутню межу.
        Assert.True(data.TryGetProperty("partitionsAhead", out var ahead));
        Assert.True(ahead.GetInt32() >= 0);
        Assert.True(data.TryGetProperty("filegroups", out var filegroups));
        Assert.Contains(
            filegroups.EnumerateArray().Select(x => x.GetString()),
            fg => string.Equals(fg, "DATA_HOT", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Health_db_без_сеансу_дає_401()
    {
        // ⛔ Q-221: подробиці БД (редакція, RCSI, файлові групи, запас
        // партицій) — не для будь-кого, хто дістанеться порту.
        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();

        var response = await client.GetAsync(new Uri("/health/db", UriKind.Relative));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Health_ready_не_дублює_подробиці_БД_анонімно()
    {
        // ⛔ Q-221: DatabaseHealthCheck зареєстрований з тегами ["db", "ready"]
        // — той самий екземпляр, ті самі Data, потрапляє і в /health/db
        // (тепер під авторизацією), і в навмисно анонімний /health/ready.
        // Авторизація на /health/db нічого не закриває, якщо ready просто
        // копіює ту саму деталізацію без гейту — цей тест ловить САМЕ це:
        // не "чи є взагалі якісь дані", а "чи лишились чутливі дані там, де
        // авторизації немає".
        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();

        var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative));
        var report = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        var dbCheck = report.GetProperty("checks")
            .EnumerateArray()
            .Single(c => string.Equals(c.GetProperty("name").GetString(), "db", StringComparison.Ordinal));

        // Статус лишається справжнім — moніторинг має бачити реальний стан.
        Assert.False(string.IsNullOrWhiteSpace(dbCheck.GetProperty("status").GetString()));

        // А подробиці — порожні: саме вони перед цим фіксом витікали без
        // авторизації через цей самий ендпоінт.
        Assert.Empty(dbCheck.GetProperty("data").EnumerateObject());

        // L1-11: і текст опису перевірки (RCSI-скрипт, файлові групи, відбитки сертифікатів) не віддається анонімно.
        // A2-11: допустимо лише null (Healthy) або фраза з білого списку PublicHealthReason.
        var description = dbCheck.GetProperty("description");
        Assert.True(
            description.ValueKind == JsonValueKind.Null
            || PublicHealthReason.KnownDescriptions.Contains(description.GetString()),
            $"description: {description}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Health_live_не_звертається_до_БД()
    {
        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();

        var response = await client.GetAsync(new Uri("/health/live", UriKind.Relative));
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} — {app.ErrorsText}");

        // ⚠ /health/live опитує оркестратор. Якби він ходив у базу, повільна
        // або недоступна база спричиняла б перезапуск процесу, який працює, —
        // тобто рівно те, чого liveness-проба має уникати.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("db", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Форма_звіту_збігається_зі_спільним_зразком_який_читає_клієнт()
    {
        // ⛔ Це межа «сервер → клієнт», на якій ДВІЧІ жив `A7-04`: клієнт
        // читав `entries` словником, сервер писав `checks` масивом, дашборд
        // здоров'я відкривався порожнім — і виглядав точно як здорова система
        // без перевірок. `Object.entries(undefined ?? {})` не падає.
        //
        // ⚠ `/health/*` — middleware, а не контролер: його немає в OpenAPI, і
        // згенерувати клієнтський тип нема з чого. Тому форму тримає спільний
        // зразок, який читають ОБИДВА боки: цей тест і `health.test.tsx`.
        // Розійтися нишком вони більше не можуть.
        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();

        var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative));
        var live = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        var sample = JsonDocument.Parse(
            await File.ReadAllTextAsync(TestFixtures.Path("health-response.json"))).RootElement;

        // 1. Верхній рівень: ті самі поля, з тими самими типами.
        Assert.Equal(JsonValueKind.String, live.GetProperty("status").ValueKind);
        Assert.Equal(JsonValueKind.Number, live.GetProperty("totalDurationMs").ValueKind);
        Assert.Equal(JsonValueKind.Array, live.GetProperty("checks").ValueKind);

        // 2. Кожна перевірка має рівно ті поля, що й у зразку. Саме тут
        //    ловиться перейменування `checks` → `entries` і навпаки.
        var expected = sample.GetProperty("checks")[0]
            .EnumerateObject()
            .Select(p => p.Name)
            .Order(StringComparer.Ordinal)
            .ToList();

        foreach (var check in live.GetProperty("checks").EnumerateArray())
        {
            var actual = check.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(expected, actual);
        }

        // 3. Перевірки знаходяться ЗА ІМЕНЕМ, не за позицією: порядок задає
        //    контейнер, і покластися на нього означає зламатися від наступної
        //    зареєстрованої перевірки.
        var names = live.GetProperty("checks")
            .EnumerateArray()
            .Select(c => c.GetProperty("name").GetString())
            .ToList();

        Assert.Contains("db", names);
        Assert.Contains("jobs", names);
        Assert.Contains("sources", names);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Перевірки_задач_і_джерел_не_відповідають_заглушкою()
    {
        // ⛔ Обидві перевірки від ЕТАПУ 5 повертали `Degraded` із текстом
        // «з'явиться на Етапі 5» — незалежно ні від чого. Етап 5 закритий,
        // задач сім, збір працює, а `/health/ready` світився жовтим ЗАВЖДИ.
        //
        // ⚠ Моніторинг, який роками показує те саме, навчають ігнорувати —
        // і справжню деградацію після цього не помічає ніхто. Перевірка, яка
        // ніколи не змінює відповіді, не перевіряє нічого.
        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();

        var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative));
        var report = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        foreach (var name in new[] { "jobs", "sources" })
        {
            var check = report.GetProperty("checks")
                .EnumerateArray()
                .Single(c => string.Equals(c.GetProperty("name").GetString(), name, StringComparison.Ordinal));

            var description = check.GetProperty("description").GetString() ?? string.Empty;

            Assert.DoesNotContain("Етапі 5", description, StringComparison.Ordinal);
            Assert.NotEmpty(check.GetProperty("data").EnumerateObject());

            // Дані перевірки більше не «stage = 5», а щось вимірюване.
            Assert.False(check.GetProperty("data").TryGetProperty("stage", out _));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-10.8")]
    public async Task Health_ready_зелений_і_перелік_перевірок_повний()
    {
        // ⛔ ДВІ умови, не одна. Зелений при півтора перевірках теж зелений:
        // якщо `sources` випаде з реєстрації, звіт лишиться `Healthy`, і
        // ніхто не помітить, що ціла підсистема більше не спостерігається.
        //
        // ⚠ Це вимога до ЕТАПУ 8: післявстановна перевірка інсталятора читає
        // саме цей ендпоінт і вимагає ЗЕЛЕНОГО, не «не червоного» (`D-139`).
        // Індикатор, жовтий завжди, навчає не помічати себе — і в день, коли
        // пожовтіє по справі, ніхто не подивиться.
        //
        // ⛔ ВЛАСНА база, не спільна база колекції. Прогін 40007519316 (api-2, 23.10, 19:06:45Z) упав
        // «jobs: Degraded — The last failure digest reached no one: 2 failures, 0 sent»: о 19:05 у
        // застосунку якогось тесту колекції спрацював справжній щогодинний `NotificationJob`
        // (`RecurringScheduleService.HourlyCron` = «0 5 * * * ?»; Quartz у EcrApiFactory живий), звів
        // збої задач, які лишили інші тести, нікому їх не надіслав (транспорту на стенді немає) і
        // записав у спільну базу зведення `Succeeded` із failures = 2, sent = 0. Таке зведення
        // жовтить `jobs` на добу (`JobsHealthCheck.NotificationDigestWindow`, CL-5) — тобто тест
        // падав лише тоді, коли виконувався після межі hh:05, і виглядав плаваючим. Те саме могли б
        // зробити завислі/вичерпані/повільні задачі інших тестів (штучні годинники 2032–2037 тут ні
        // до чого — це справжній «зараз»). На порожній базі чужих збоїв немає, тож і зведення о hh:05
        // (якщо спрацює посеред тесту) не має failures > 0 — асерт «зелений» не послаблено, а
        // вимога D-139 перевіряється на тому стані, для якого вона сформульована: свіжа інсталяція.
        var database = SqlServerFixture.WithOwnDatabase("_health");
        await database.InitializeAsync();
        try
        {
            await AssertReadyGreenWithFullCheckListAsync(database);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    private static async Task AssertReadyGreenWithFullCheckListAsync(SqlServerFixture database)
    {
        using var app = new EcrApiFactory(database);
        using var client = app.CreateClient();

        var response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative));
        var report = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        var names = report.GetProperty("checks")
            .EnumerateArray()
            .Select(c => c.GetProperty("name").GetString())
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(ExpectedChecks, names);

        // ⚠ Падіння в CI (прогін 37286945514) дало лише «Degraded» без назви перевірки: тоді база була спільна для
        // всієї колекції SqlServer, і жовтою перевірку робив стан, що лишили інші тести. При падінні — хто і чому.
        var notHealthy = report.GetProperty("checks")
            .EnumerateArray()
            .Where(c => c.GetProperty("status").GetString() != "Healthy")
            .Select(c => $"{c.GetProperty("name").GetString()}: {c.GetProperty("status").GetString()} — "
                         + (c.TryGetProperty("description", out var d) ? d.ToString() : "(без опису)"))
            .ToList();
        Assert.True(
            report.GetProperty("status").GetString() == "Healthy",
            $"Звіт готовності не зелений: {string.Join("; ", notHealthy)}; сервер: {app.ErrorsText}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Клієнт із чинним сеансом локального користувача (/health/db вимагає авторизації, Q-221).</summary>
    private async Task<HttpClient> SignedInAsync(EcrApiFactory app)
    {
        var name = $"health_{Guid.NewGuid():N}"[..20];

        var options = new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString)
            .Options;

        await using (var db = new EcrDbContext(options))
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));

            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var client = app.CreateClient();

        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName = name, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return client;
    }

    private static async Task<JsonElement> ReadDbDataAsync(HttpClient client)
    {
        var response = await client.GetAsync(new Uri("/health/db", UriKind.Relative));
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        // ⚠ ЗА ІМЕНЕМ, а не за позицією: порядок перевірок задає контейнер,
        // і покластися на нього означає зламатися від наступної зареєстрованої.
        return json.RootElement.GetProperty("checks")
            .EnumerateArray()
            .Single(c => string.Equals(c.GetProperty("name").GetString(), "db", StringComparison.Ordinal))
            .GetProperty("data");
    }
}
