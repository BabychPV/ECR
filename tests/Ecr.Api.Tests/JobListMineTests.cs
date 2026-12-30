// tests/Ecr.Api.Tests/JobListMineTests.cs
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// `BE-08`: <c>GET /api/v1/jobs?mine=true</c> — власні фонові задачі без права
/// <c>System.ViewHealth</c>, і межа, яку не обійти.
/// </summary>
/// <remarks>
/// ⛔ Предмет — саме МЕЖА ДОСТУПУ, а не зручність фільтра. Автор отримує
/// <c>jobId</c> у відповіді <c>202</c> і доти міг подивитися лише його один
/// (<c>GET /jobs/{jobId}</c>, Q-156): перелік власних задач вимагав права на
/// стан СИСТЕМИ, тобто шухляда «Мої задачі» була порожня для всіх, крім
/// адміністраторів.
///
/// ⛔ Звідси два твердження, які мусять триматися РАЗОМ:
/// <list type="number">
/// <item><c>mine=true</c> показує рівно свої задачі — і ЖОДНОЇ чужої;</item>
/// <item>без <c>mine</c> і без права — <c>403</c>, а не порожній перелік:
/// «задач немає» і «вам їх не показують» — різні відповіді, і перша тут
/// неправда.</item>
/// </list>
///
/// ⚠ Тести НАСКРІЗНІ (справжній HTTP, справжня автентифікація, справжня база),
/// і саме тому третій із них щось доводить: підставити чужого власника можна
/// лише РЯДКОМ ЗАПИТУ, а рядок запиту бачить лише справжній конвеєр прив'язки
/// моделі. Виклик обробника напряму довів би, що параметра немає в сигнатурі —
/// і нічого про те, що його не можна додати ззовні.
///
/// ⚠ Рядки <c>itg.JobProgress</c> створюються доменною сутністю (той самий
/// шлях, що й у <c>JobProgressStore</c>), а не прямим SQL: предмет перевірки —
/// ЧИТАННЯ з фільтром, і задача, поставлена планувальником, писала б у ті самі
/// стовпці.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class JobListMineTests(SqlServerFixture sql)
{
    private const string Password = "Api-Job-List-Mine-2026!";

    /// <summary>Право на перегляд ЧУЖИХ задач — стану системи.</summary>
    private const string ViewHealth = "System.ViewHealth";

    /// <summary>Мітка прогону: код задачі, за яким свої рядки впізнаються серед чужих.</summary>
    private readonly string _tag = $"T{Guid.NewGuid():N}"[..12];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "BE-08")]
    public async Task Автор_без_ViewHealth_бачить_рівно_свої_задачі_і_жодної_чужої()
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        var stranger = await SignedInAsync(app).ConfigureAwait(true);
        stranger.Client.Dispose();

        // ⚠ У наборі ОБОВ'ЯЗКОВО задачі двох різних авторів і одна системна
        // (без автора). Один автор довів би лише те, що запит щось повертає:
        // фільтр, який не фільтрує нічого, був би так само зеленим.
        var mine = await QueueAsync(author.UserId, count: 2).ConfigureAwait(true);
        var others = await QueueAsync(stranger.UserId, count: 2).ConfigureAwait(true);
        var system = await QueueAsync(createdByUserId: null, count: 1).ConfigureAwait(true);

        var seen = await IdsAsync(client, app, "mine=true").ConfigureAwait(true);

        // ⛔ Мутаційний доказ: прибрати з `JobProgressStore.ListRecentAsync`
        // предикат `p.CreatedByUserId == author` (або перестати класти
        // `userId` у `JobListFilter` в `ListJobsHandler`) — і сюди приїдуть
        // задачі чужого автора разом із системними.
        Assert.Equal(mine.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));

        foreach (var foreign in others.Concat(system))
        {
            Assert.DoesNotContain(foreign, seen, StringComparer.Ordinal);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "BE-08")]
    public async Task Без_mine_і_без_права_перелік_відмовляє_а_не_віддає_порожній()
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        await QueueAsync(author.UserId, count: 1).ConfigureAwait(true);

        var denied = await client
            .GetAsync(new Uri("/api/v1/jobs", UriKind.Relative))
            .ConfigureAwait(true);

        // ⛔ Мутаційний доказ: замінити відмову на порожній перелік (тобто
        // завжди фільтрувати за автором, коли права немає) — і тут стане 200.
        // Порожній перелік читається як «задач немає», тобто бреше рівно тому,
        // хто прийшов дізнатися, що в системі коїться.
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var body = await denied.Content.ReadAsStringAsync().ConfigureAwait(true);

        // Відмова називає ПРАВО, якого бракує: інакше єдина доступна дія —
        // писати в підтримку «щось не працює».
        Assert.Contains(ViewHealth, body, StringComparison.Ordinal);

        // ⚠ Те саме для `mine=false`, написаного явно: інакше межу можна
        // «полагодити» перевіркою лише відсутності параметра.
        var explicitFalse = await client
            .GetAsync(new Uri("/api/v1/jobs?mine=false", UriKind.Relative))
            .ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Forbidden, explicitFalse.StatusCode);

        // ⚠ Друга половина доказу: та сама адреса тому самому конвеєру, лише з
        // правом, віддає 200. Без неї 403 міг би походити від чого завгодно —
        // від зламаного маршруту до збою автентифікації.
        var admin = await SignedInAsync(app, ViewHealth).ConfigureAwait(true);
        using var allowed = admin.Client;

        var granted = await allowed
            .GetAsync(new Uri("/api/v1/jobs", UriKind.Relative))
            .ConfigureAwait(true);

        Assert.True(granted.IsSuccessStatusCode, $"{granted.StatusCode}: {app.ErrorsText}");
    }

    /// <summary>
    /// The months a job names are cut by the limits of its document. The limits of all documents of the page are read together: a page of
    /// fifty documents costs the same commands as a page of one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "pc2-role-months")]
    public async Task The_limits_of_fifty_documents_are_read_with_the_commands_of_one()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var first = await builder.BuildAsync(periodKey: 202604).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var author = await SignedInAsync(app, "Document.View").ConfigureAwait(true);
        using var client = author.Client;

        List<long> documents = [first.DocumentId];
        await using (var db = Context())
        {
            var role = await db.RoleAssignments.Where(a => a.UserId == author.UserId).Select(a => a.RoleId).SingleAsync().ConfigureAwait(true);
            db.ResourceGrants.Add(new ResourceGrant(role, ResourceKind.Project, first.ProjectId, GrantLevel.Read));
            var closing = new Role(
                EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), new LocalizedText(new Dictionary<string, string> { ["en"] = "One month closed" }));
            db.Roles.Add(closing);
            var more = Enumerable.Range(1, 49).Select(i => new Document(first.ProjectId, $"{_tag}{i}", author.UserId, DateTime.UtcNow)).ToList();
            db.Documents.AddRange(more);
            db.Periods.Add(new Period(first.ProjectId, new PeriodKey(202605), 5, new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31)));
            await db.SaveChangesAsync().ConfigureAwait(true);

            var limited = new RoleAssignment(closing.Id, author.UserId, principalSid: null);
            limited.SetScope(RoleAssignmentScope.Create(
                [first.ProjectId], periodFrom: new PeriodKey(202605), periodTo: new PeriodKey(202605)));
            db.RoleAssignments.Add(limited);
            db.ResourceGrants.Add(new ResourceGrant(closing.Id, ResourceKind.Sheet, first.SheetDefId, GrantLevel.None, isDeny: true));
            documents.AddRange(more.Select(d => d.Id));
            db.DocumentSheets.AddRange(documents.Select(id => new DocumentSheet(id, first.SheetDefId)));
            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        await QueueForAsync(author.UserId, documents.Take(1)).ConfigureAwait(true);
        await CommandsOfAsync(client).ConfigureAwait(true); // the first request fills the caches
        var (oneShown, one) = await CommandsOfAsync(client).ConfigureAwait(true);

        await QueueForAsync(author.UserId, documents.Skip(1)).ConfigureAwait(true);
        var (allShown, all) = await CommandsOfAsync(client).ConfigureAwait(true);

        // The limits are really asked: April is named, May is not, for each document.
        Assert.Single(oneShown);
        Assert.Equal(50, allShown.Count);
        Assert.All(allShown, text =>
        {
            Assert.Contains("2026-04", text, StringComparison.Ordinal);
            Assert.DoesNotContain("2026-05", text, StringComparison.Ordinal);
        });
        Assert.True(one.Count == all.Count, $"1 document: {one.Count} commands, 50 documents: {all.Count}.\n{string.Join('\n', all.Except(one))}");
    }

    private async Task QueueForAsync(int userId, IEnumerable<long> documents)
    {
        var message = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "jobs.recalcMonthsClosed", new Dictionary<string, string> { ["document"] = "D", ["months"] = "2026-04, 2026-05" }));
        await using var db = Context();
        foreach (var document in documents)
        {
            var now = DateTime.UtcNow;
            var entry = new JobProgress($"{_tag}#{Guid.NewGuid():N}"[..40], _tag, now, userId);
            entry.Queue(now, documentId: document);
            entry.Report(10, message, now);
            entry.Finish("Succeeded", null, now);
            db.JobProgresses.Add(entry);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The messages of the own jobs and the commands sent under the trace of this one request.</summary>
    private static async Task<(List<string> Shown, List<string> Commands)> CommandsOfAsync(HttpClient client, bool hideRoutine = false)
    {
        var trace = ActivityTraceId.CreateRandom();
        var commands = new List<string>();
        bool Mine(DbCommand command)
        {
            if (Activity.Current?.TraceId != trace)
            {
                return false;
            }

            lock (commands)
            {
                commands.Add(command.CommandText);
            }

            return true;
        }

        using var counter = new SqlClientCommandCounter(new CommandTally(), Mine);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/jobs?mine=true&hideRoutine={(hideRoutine ? "true" : "false")}");
        request.Headers.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.Equal(0, counter.UnreadablePayloads);
        var root = JsonDocument.Parse(body).RootElement;
        var items = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("items");
        lock (commands)
        {
            return ([.. items.EnumerateArray().Select(i => i.GetProperty("message").GetString()!)], [.. commands]);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "BE-08")]
    public async Task Чужий_ідентифікатор_у_запиті_не_змінює_видачі()
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        var stranger = await SignedInAsync(app).ConfigureAwait(true);
        stranger.Client.Dispose();

        var mine = await QueueAsync(author.UserId, count: 1).ConfigureAwait(true);
        var others = await QueueAsync(stranger.UserId, count: 2).ConfigureAwait(true);

        // ⛔ Головне твердження файлу. `mine=true` не вимагає
        // `System.ViewHealth`, тож будь-який спосіб НАЗВАТИ чужого власника
        // перетворив би це звільнення на читання чужої черги. Тут перелічені
        // всі імена, під якими такий параметр міг би з'явитися — зокрема ті,
        // що вже існують в інших ендпоінтах (`author` — у журналі аудиту,
        // `createdByUserId` — у стовпці `itg.JobProgress`).
        var spoofed = await IdsAsync(
            client,
            app,
            $"mine=true&createdByUserId={stranger.UserId}&userId={stranger.UserId}"
            + $"&author={stranger.UserId}&ownerId={stranger.UserId}&createdBy={stranger.UserId}")
            .ConfigureAwait(true);

        Assert.Equal(mine.Order(StringComparer.Ordinal), spoofed.Order(StringComparer.Ordinal));

        foreach (var foreign in others)
        {
            Assert.DoesNotContain(foreign, spoofed, StringComparer.Ordinal);
        }

        // ⚠ І другий бік тієї самої спроби: назвати чужий ідентифікатор БЕЗ
        // `mine` — це запит на чужу чергу, тобто 403, а не тихе звуження до
        // названого автора.
        var withoutMine = await client
            .GetAsync(new Uri(
                $"/api/v1/jobs?createdByUserId={stranger.UserId}", UriKind.Relative))
            .ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.Forbidden, withoutMine.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "BE-08")]
    public async Task Власник_ViewHealth_бачить_задачі_всіх_авторів()
    {
        using var app = new EcrApiFactory(sql);

        var admin = await SignedInAsync(app, ViewHealth).ConfigureAwait(true);
        using var client = admin.Client;

        var stranger = await SignedInAsync(app).ConfigureAwait(true);
        stranger.Client.Dispose();

        var mine = await QueueAsync(admin.UserId, count: 1).ConfigureAwait(true);
        var others = await QueueAsync(stranger.UserId, count: 1).ConfigureAwait(true);

        // ⚠ Фільтр за кодом — щоб не залежати від чужих рядків спільної бази:
        // перелік віддає 50 найсвіжіших задач ВСІЄЇ системи, і сусідній тест,
        // що поставив свою, інакше витіснив би звідси мою.
        var seen = await IdsAsync(client, app, $"code={_tag}").ConfigureAwait(true);

        Assert.Equal(
            mine.Concat(others).Order(StringComparer.Ordinal),
            seen.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "BE-08")]
    public async Task Фільтр_стану_звужує_перелік_а_невідомий_стан_відхиляється()
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        var running = await QueueAsync(author.UserId, count: 1).ConfigureAwait(true);
        var finished = await QueueAsync(author.UserId, count: 1, state: "Succeeded").ConfigureAwait(true);

        // ⛔ Мутація: прибрати предикат `p.State == state` — сюди приїдуть оби-
        // два рядки, і фільтр «покажи, що зараз виконується» нічого не означає.
        Assert.Equal(
            finished,
            await IdsAsync(client, app, "mine=true&state=Succeeded").ConfigureAwait(true));

        Assert.Equal(
            running,
            await IdsAsync(client, app, "mine=true&state=Running").ConfigureAwait(true));

        // ⛔ Невідомий стан — 422, а не порожній перелік. Друкарська помилка у
        // фільтрі інакше відповідала б «таких задач немає» — тобто збрехала б
        // саме тому, хто шукає збій.
        var unknown = await client
            .GetAsync(new Uri("/api/v1/jobs?mine=true&state=Frozen", UriKind.Relative))
            .ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Contains(
            "ECR-REQ-0422",
            await unknown.Content.ReadAsStringAsync().ConfigureAwait(true),
            StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "BE-08")]
    public async Task Розмір_переліку_поза_межами_відхиляється_а_не_обрізається_мовчки()
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        foreach (var limit in new[] { "0", "5000" })
        {
            var response = await client
                .GetAsync(new Uri($"/api/v1/jobs?mine=true&limit={limit}", UriKind.Relative))
                .ConfigureAwait(true);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        }

        // ⚠ А межа з дозволеного діапазону приймається — інакше перевірка вище
        // трималася б на тому, що параметр просто не працює.
        var accepted = await client
            .GetAsync(new Uri("/api/v1/jobs?mine=true&limit=1", UriKind.Relative))
            .ConfigureAwait(true);

        Assert.True(accepted.IsSuccessStatusCode, $"{accepted.StatusCode}: {app.ErrorsText}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Directive", "BE-08")]
    public async Task Перелік_віддає_автора_і_повідомлення_а_стан_стелю_спроб()
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        var jobId = Assert.Single(await QueueAsync(author.UserId, count: 1, message: "step-2").ConfigureAwait(true));

        var items = await client
            .GetFromJsonAsync<JsonElement>(new Uri("/api/v1/jobs?mine=true", UriKind.Relative))
            .ConfigureAwait(true);
        var item = items.EnumerateArray().Single(i => i.GetProperty("jobId").GetString() == jobId);

        Assert.Equal(author.Name, item.GetProperty("createdByDisplayName").GetString());
        Assert.Equal("step-2", item.GetProperty("message").GetString());
        // Рядок переліку завжди з журналу — стеля та сама, що в стані: 1 + 3 ретраї.
        Assert.Equal(4, item.GetProperty("maxAttempts").GetInt32());

        var status = await client
            .GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/jobs/{Uri.EscapeDataString(jobId)}", UriKind.Relative))
            .ConfigureAwait(true);

        Assert.Equal(4, status.GetProperty("maxAttempts").GetInt32());

        // Id автора — і в переліку, і в стані: з нього клієнт вирішує «Повторити».
        Assert.Equal(author.UserId, item.GetProperty("createdByUserId").GetInt32());
        Assert.Equal(author.UserId, status.GetProperty("createdByUserId").GetInt32());

        // Системна задача (автор null) — null в обох місцях; бачить її лише ViewHealth.
        var systemId = Assert.Single(await QueueAsync(createdByUserId: null, count: 1).ConfigureAwait(true));
        var admin = await SignedInAsync(app, ViewHealth).ConfigureAwait(true);
        using var adminClient = admin.Client;

        var all = await adminClient
            .GetFromJsonAsync<JsonElement>(new Uri("/api/v1/jobs?limit=50", UriKind.Relative))
            .ConfigureAwait(true);
        var systemItem = all.EnumerateArray().Single(i => i.GetProperty("jobId").GetString() == systemId);
        Assert.Equal(JsonValueKind.Null, systemItem.GetProperty("createdByUserId").ValueKind);

        var systemStatus = await adminClient
            .GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/jobs/{Uri.EscapeDataString(systemId)}", UriKind.Relative))
            .ConfigureAwait(true);
        Assert.Equal(JsonValueKind.Null, systemStatus.GetProperty("createdByUserId").ValueKind);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F4-01")]
    public async Task Шухляда_бачить_експорт_після_60_успішних_перерахунків_формул()
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        // ⚠ Час — відносно одного «зараз», з явними зсувами: експорт найстаріший, перерахунки
        // новіші за нього по секунді кожен. Без зсувів порядок за UpdatedAt був би випадковим.
        var now = DateTime.UtcNow;
        var recalcCode = typeof(Ecr.Application.Ports.IFormulaRecalculationJob).FullName!;
        var exportId = await AddJobAsync(
            author.UserId, typeof(Ecr.Application.Ports.IExcelExportJob).FullName!, "Succeeded", now.AddMinutes(-10))
            .ConfigureAwait(true);
        var failedRecalc = await AddJobAsync(author.UserId, recalcCode, "Failed", now.AddMinutes(-9))
            .ConfigureAwait(true);

        for (var i = 0; i < 60; i++)
        {
            await AddJobAsync(author.UserId, recalcCode, "Succeeded", now.AddMinutes(-8).AddSeconds(i))
                .ConfigureAwait(true);
        }

        await AskAsync(author.UserId, exportId).ConfigureAwait(true);

        // ⛔ Сама вада: без `hideRoutine` стеля 50 заповнена успішними перерахунками, і експорт
        // у відповідь не потрапляє. Якщо цей рядок почервоніє — стеля чи порядок змінились, і
        // тест нижче вже нічого не доводить.
        var plain = await IdsAsync(client, app, "mine=true").ConfigureAwait(true);
        Assert.DoesNotContain(exportId, plain, StringComparer.Ordinal);

        // ⛔ Мутаційний доказ: прибрати предикат `HideRoutine` з `JobProgressStore.ListRecentAsync`
        // (або не передати прапорець у `JobListFilter` в `ListJobsHandler`) — і експорт зникне.
        var drawer = await IdsAsync(client, app, "mine=true&hideRoutine=true").ConfigureAwait(true);
        Assert.Equal(
            new[] { failedRecalc, exportId }.Order(StringComparer.Ordinal),
            drawer.Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Pages_give_every_job_of_a_state_once_and_the_total_counts_them()
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        var stranger = await SignedInAsync(app).ConfigureAwait(true);
        stranger.Client.Dispose();

        // One moment for all: only a fixed order of equal moments keeps a job from being on two pages or on none.
        var now = DateTime.UtcNow;
        var failed = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            failed.Add(await AddJobAsync(author.UserId, _tag, "Failed", now).ConfigureAwait(true));
        }

        // And an older one, so that a page goes on into another moment.
        failed.Add(await AddJobAsync(author.UserId, _tag, "Failed", now.AddMinutes(-1)).ConfigureAwait(true));

        await AddJobAsync(author.UserId, _tag, "Succeeded", now).ConfigureAwait(true);
        await AddJobAsync(stranger.UserId, _tag, "Failed", now).ConfigureAwait(true);

        var (first, afterFirst) = await PageAsync(client, app, "mine=true&state=Failed&limit=2", null).ConfigureAwait(true);
        var (second, afterSecond) = await PageAsync(client, app, "mine=true&state=Failed&limit=2", afterFirst).ConfigureAwait(true);
        var (third, afterThird) = await PageAsync(client, app, "mine=true&state=Failed&limit=2", afterSecond).ConfigureAwait(true);
        var (past, _) = await PageAsync(client, app, "mine=true&state=Failed&limit=2", afterThird).ConfigureAwait(true);

        Assert.Equal([2, 2, 2, 0], new[] { first.Count, second.Count, third.Count, past.Count });
        Assert.Equal(
            failed.Order(StringComparer.Ordinal),
            first.Concat(second).Concat(third).Order(StringComparer.Ordinal));

        // The list of everybody's jobs orders equal moments the other way round, and has its own place to go on from.
        var admin = await SignedInAsync(app, ViewHealth).ConfigureAwait(true);
        using var allowed = admin.Client;
        var all = new List<string>();
        var place = (string?)null;
        for (var page = 0; page < 5; page++)
        {
            (var ids, place) = await PageAsync(allowed, app, $"code={_tag}&state=Failed&limit=2", place).ConfigureAwait(true);
            all.AddRange(ids);
            if (ids.Count < 2)
            {
                break;
            }
        }

        Assert.Equal(7, all.Count);
        Assert.Equal(7, all.Distinct(StringComparer.Ordinal).Count());

        Assert.Equal(6, await TotalAsync(client, app, "mine=true&state=Failed").ConfigureAwait(true));
        Assert.Equal(7, await TotalAsync(client, app, "mine=true").ConfigureAwait(true));
        Assert.Equal(0, await TotalAsync(client, app, "mine=true&state=Failed&code=none").ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_total_has_the_access_rule_of_the_list()
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;
        var admin = await SignedInAsync(app, ViewHealth).ConfigureAwait(true);
        using var allowed = admin.Client;

        await QueueAsync(author.UserId, count: 1).ConfigureAwait(true);
        await QueueAsync(admin.UserId, count: 2).ConfigureAwait(true);

        // Without the right the number of other people's jobs is refused, not given as a zero or as one's own.
        foreach (var query in new[] { $"code={_tag}", $"mine=false&code={_tag}", $"createdByUserId={admin.UserId}" })
        {
            var denied = await client
                .GetAsync(new Uri($"/api/v1/jobs/count?{query}", UriKind.Relative)).ConfigureAwait(true);

            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Contains(ViewHealth, await denied.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);
        }

        Assert.Equal(1, await TotalAsync(client, app, $"mine=true&createdByUserId={admin.UserId}").ConfigureAwait(true));
        Assert.Equal(3, await TotalAsync(allowed, app, $"code={_tag}").ConfigureAwait(true));
        Assert.Equal(2, await TotalAsync(allowed, app, $"mine=true&code={_tag}").ConfigureAwait(true));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData("jobs?mine=true&beforeId=x", "err.ECR-REQ-0422.jobCursor")]
    [InlineData("jobs?mine=true&before=yesterday&beforeId=x", "err.ECR-REQ-0422.jobCursor")]
    [InlineData("jobs/count?mine=true&state=Frozen", "err.ECR-REQ-0422.jobState")]
    [InlineData("jobs/count?mine=true&kind=nope", "err.ECR-REQ-0422.jobKind")]
    public async Task A_wrong_page_or_filter_is_refused(string address, string messageKey)
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        var refused = await client.GetAsync(new Uri($"/api/v1/{address}", UriKind.Relative)).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains(messageKey, await refused.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);
    }

    /// <summary>
    /// The failed documents of one project recalculation are asked with a limit of their own; numbers, not <c>MaxLimit</c>, so that the
    /// limit cannot move together with the test. That the browser stays within it is held by <c>OneMoreThanShownTests</c>.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [InlineData(50, HttpStatusCode.OK)]
    [InlineData(51, HttpStatusCode.UnprocessableEntity)]
    public async Task The_failed_jobs_of_a_schedule_are_given_up_to_the_limit(int limit, HttpStatusCode expected)
    {
        using var app = new EcrApiFactory(sql);

        var author = await SignedInAsync(app).ConfigureAwait(true);
        using var client = author.Client;

        var answer = await client
            .GetAsync(new Uri($"/api/v1/jobs?mine=true&state=Failed&parentJobId=x&limit={limit}", UriKind.Relative))
            .ConfigureAwait(true);

        Assert.True(answer.StatusCode == expected, $"limit {limit}: {answer.StatusCode}, expected {expected}. {app.ErrorsText}");
        if (expected != HttpStatusCode.OK)
        {
            Assert.Contains(
                "err.ECR-REQ-0422.jobLimit", await answer.Content.ReadAsStringAsync().ConfigureAwait(true), StringComparison.Ordinal);
        }
    }

    /// <summary>One page of the list from <paramref name="place"/>, and the place after it (<c>null</c> - nothing on it).</summary>
    private static async Task<(List<string> Ids, string? Place)> PageAsync(
        HttpClient client, EcrApiFactory app, string query, string? place)
    {
        var response = await client
            .GetAsync(new Uri($"/api/v1/jobs?{query}{place}", UriKind.Relative)).ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {app.ErrorsText}");

        var items = (await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(true)).EnumerateArray().ToList();
        var ids = items.Select(i => i.GetProperty("jobId").GetString()!).ToList();

        // The value the server gave goes back to it unchanged, as the screen does.
        return (ids, items.Count == 0
            ? place
            : $"&before={Uri.EscapeDataString(items[^1].GetProperty("updatedAt").GetString()!)}"
              + $"&beforeId={Uri.EscapeDataString(ids[^1])}");
    }

    /// <summary>The total of <c>GET /jobs/count</c>; fails with the text of the server when it is not 200.</summary>
    private static async Task<int> TotalAsync(HttpClient client, EcrApiFactory app, string query)
    {
        var response = await client
            .GetAsync(new Uri($"/api/v1/jobs/count?{query}", UriKind.Relative)).ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {app.ErrorsText}");

        return (await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(true)).GetProperty("total").GetInt32();
    }

    /// <summary>Один рядок <c>itg.JobProgress</c> із заданим кодом, кінцевим станом і моментом.</summary>
    private async Task<string> AddJobAsync(int createdByUserId, string jobCode, string state, DateTime at)
    {
        await using var db = Context();

        var jobId = $"{_tag}#{Guid.NewGuid():N}"[..40];
        var entry = new JobProgress(jobId, jobCode, at, createdByUserId);
        entry.Finish(state, null, at);

        db.JobProgresses.Add(entry);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return jobId;
    }

    /// <summary>Ідентифікатори задач із відповіді; падає з текстом сервера на не-200.</summary>
    private static async Task<List<string>> IdsAsync(HttpClient client, EcrApiFactory app, string query)
    {
        var address = $"/api/v1/jobs?{query}";

        var response = await client
            .GetAsync(new Uri(address, UriKind.Relative))
            .ConfigureAwait(true);

        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{response.StatusCode} на {address}: "
            + $"{await response.Content.ReadAsStringAsync().ConfigureAwait(true)} {app.ErrorsText}");

        var items = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(true);

        return [.. items.EnumerateArray().Select(i => i.GetProperty("jobId").GetString() ?? string.Empty)];
    }

    /// <summary>Ставить у <c>itg.JobProgress</c> задачі одного автора.</summary>
    /// <param name="createdByUserId">Автор; <c>null</c> — системна задача за розкладом.</param>
    /// <param name="count">Скільки рядків.</param>
    /// <param name="state">Кінцевий стан; <c>null</c> — лишити <c>Running</c>.</param>
    /// <param name="message">Повідомлення прогресу; <c>null</c> — без нього.</param>
    private async Task<List<string>> QueueAsync(
        int? createdByUserId, int count, string? state = null, string? message = null)
    {
        await using var db = Context();

        var ids = new List<string>();
        var now = DateTime.UtcNow;

        for (var i = 0; i < count; i++)
        {
            var jobId = $"{_tag}#{Guid.NewGuid():N}"[..40];
            var entry = new JobProgress(jobId, _tag, now, createdByUserId);

            if (message is not null)
            {
                entry.Report(10, message, now);
            }

            if (state is not null)
            {
                entry.Finish(state, null, now);
            }

            db.JobProgresses.Add(entry);
            ids.Add(jobId);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        return ids;
    }

    /// <summary>Користувач із чинним сеансом і його ідентифікатор.</summary>
    private sealed record Session(HttpClient Client, int UserId, string Name);

    /// <summary>Заводить користувача, видає права й входить локально.</summary>
    /// <param name="app">Фабрика застосунку.</param>
    /// <param name="permissions">Права; порожньо — користувач без жодного.</param>
    private async Task<Session> SignedInAsync(EcrApiFactory app, params string[] permissions)
    {
        var name = $"job_{Guid.NewGuid():N}"[..20];
        int userId;

        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));

            db.Users.Add(user);
            await db.SaveChangesAsync().ConfigureAwait(false);

            userId = user.Id;

            if (permissions.Length > 0)
            {
                var role = new Role(
                    EcrCode.Create($"R{Guid.NewGuid():N}"[..12]),
                    new LocalizedText(new Dictionary<string, string> { ["en"] = "Job list test" }));

                db.Roles.Add(role);
                await db.SaveChangesAsync().ConfigureAwait(false);

                foreach (var permission in permissions)
                {
                    db.RolePermissions.Add(new RolePermission(role.Id, permission));
                }

                db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }

        var client = app.CreateClient();

        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName = name, password = Password }).ConfigureAwait(false);

        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");

        return new Session(client, userId, name);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
