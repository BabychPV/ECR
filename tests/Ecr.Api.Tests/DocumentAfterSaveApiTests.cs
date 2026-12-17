// tests/Ecr.Api.Tests/DocumentAfterSaveApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ perf phase 2 (комірка ≤ 3 запити): <c>GET …/jobs/{jobId}/settle</c> чекає кінця задачі правки на сервері й віддає разом
/// стан розрахунку; <c>POST …/revalidate</c> — тиха перевірка місяців разом зі станом таблиць, розрахунку й річним результатом.
/// </summary>
/// <remarks>
/// Мутації (локально, не комітити):
/// <list type="bullet">
///   <item><c>Settle</c>: прибрати цикл очікування — <c>Settle_чекає_кінця_задачі_і_дає_стан_розрахунку</c> червоний (стан
///   <c>Running</c>);</item>
///   <item><c>Revalidate</c>: не читати річний результат (<c>year = null</c>) — <c>Revalidate_…</c> червоний.</item>
/// </list>
/// </remarks>
[Collection("SqlServer")]
public sealed class DocumentAfterSaveApiTests(SqlServerFixture sql)
{
    private const string Password = "After-Save-Perf2-2026!";

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-phase2-cell-commit")]
    public async Task Settle_чекає_кінця_задачі_і_дає_стан_розрахунку()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.GetStatusAsync("IRecalculationJob-perf2", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IRecalculationJob-perf2", "Running", 10, null, null),
            new JobStatus("IRecalculationJob-perf2", "Running", 50, null, null),
            new JobStatus("IRecalculationJob-perf2", "Succeeded", 100, null, null, WrittenCount: 3, WrittenPeriods: [202601]));
        jobs.GetStatusAsync("IRecalculationJob-gone", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IRecalculationJob-gone", "Unknown", 0, null, null));
        var (client, doc, app) = await SignInAsync(jobs).ConfigureAwait(true);
        using var _ = app;

        var settled = await client.GetFromJsonAsync<JsonElement>(SettleUri(doc, "IRecalculationJob-perf2", 5000)).ConfigureAwait(true);

        var job = settled.GetProperty("job");
        Assert.Equal("Succeeded", job.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Object, settled.GetProperty("calcStatus").ValueKind);
        Assert.True(settled.GetProperty("calcStatus").TryGetProperty("activeJobs", out var _), settled.ToString());

        using var gone = await client.GetAsync(SettleUri(doc, "IRecalculationJob-gone", 0)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    /// <summary>
    /// ⛔ S-5 (аудит 17.12): задача іншого документа — 404, як «задачі немає» (без важких читань); <c>settle</c> — у лічильнику
    /// <c>validate</c>: понад межу — 429.
    /// </summary>
    /// <remarks>Мутація (червоніє): без звірки <c>DocumentId</c> — 200 зі станом чужої задачі; без <c>[EnableRateLimiting]</c> — 200 замість 429.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "S-5")]
    public async Task Settle_задачі_іншого_документа_404_і_межа_частоти_429()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.GetStatusAsync("IRecalculationJob-other", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IRecalculationJob-other", "Succeeded", 100, null, null, DocumentId: long.MaxValue, WrittenCount: 3));
        jobs.GetStatusAsync("IRecalculationJob-own", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IRecalculationJob-own", "Queued", 0, null, null));
        var (client, doc, app) = await SignInAsync(jobs, validatePermit: 3).ConfigureAwait(true);
        using var _ = app;

        using (var other = await client.GetAsync(SettleUri(doc, "IRecalculationJob-other", 0)).ConfigureAwait(true))
        {
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        }

        for (var i = 0; i < 2; i++)
        {
            using var own = await client.GetAsync(SettleUri(doc, "IRecalculationJob-own", 0)).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        }

        using var limited = await client.GetAsync(SettleUri(doc, "IRecalculationJob-own", 0)).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-phase2-cell-commit")]
    public async Task Settle_без_очікування_відповідає_одразу_поточним_станом()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.GetStatusAsync("IRecalculationJob-busy", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IRecalculationJob-busy", "Queued", 0, null, null));
        var (client, doc, app) = await SignInAsync(jobs).ConfigureAwait(true);
        using var _ = app;

        var settled = await client.GetFromJsonAsync<JsonElement>(SettleUri(doc, "IRecalculationJob-busy", 0)).ConfigureAwait(true);

        Assert.Equal("Queued", settled.GetProperty("job").GetProperty("state").GetString());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-phase2-cell-commit")]
    public async Task Revalidate_перевіряє_місяці_і_віддає_таблиці_розрахунок_і_річний_результат()
    {
        var (client, doc, app) = await SignInAsync(null).ConfigureAwait(true);
        using var _ = app;
        var period = doc.PeriodKey.Value;

        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/revalidate", UriKind.Relative),
            new { periodKey = period, months = new[] { period, period }, year = true }).ConfigureAwait(true);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(true);
        Assert.True(response.IsSuccessStatusCode, body.ToString());

        var validation = Assert.Single(body.GetProperty("validations").EnumerateArray());
        Assert.Equal(period, validation.GetProperty("periodKey").GetInt32());
        Assert.True(validation.GetProperty("validated").GetBoolean());

        // Річний результат прочитано ПІСЛЯ перевірки — той самий, що GET …/validation?year=true.
        var year = body.GetProperty("yearValidation");
        Assert.True(year.GetProperty("validated").GetBoolean(), body.ToString());
        var stored = await client.GetFromJsonAsync<JsonElement>(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/validation?periodKey={Num(period)}&year=true", UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(stored.GetProperty("messages").GetArrayLength(), year.GetProperty("messages").GetArrayLength());

        var tables = await client.GetFromJsonAsync<JsonElement>(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/tables/status?periodKey={Num(period)}", UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(tables.GetArrayLength(), body.GetProperty("tableStatus").GetArrayLength());
        Assert.Equal(JsonValueKind.Object, body.GetProperty("calcStatus").ValueKind);

        // Без року — річного результату немає.
        using var monthOnly = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/revalidate", UriKind.Relative),
            new { periodKey = period }).ConfigureAwait(true);
        var monthBody = await monthOnly.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(true);
        Assert.Equal(JsonValueKind.Null, monthBody.GetProperty("yearValidation").ValueKind);
        Assert.Single(monthBody.GetProperty("validations").EnumerateArray());
    }

    /// <summary>
    /// ✎ fx-cell-commit-3-requests (коміт комірки ≤ 3 запити): <c>settle</c> завершеної задачі, що щось записала, віддає разом
    /// зрізи названих таблиць (компактна форма, як <c>GET …/compact</c>), проблеми розрахунку і стан таблиць — прочитані після
    /// кінця задачі; чужої таблиці у відповіді немає; задача нічого не записала — нічого з цього й немає.
    /// </summary>
    /// <remarks>
    /// Мутації (локально, не комітити): у <c>Settle</c> не читати зрізи (<c>fresh = null</c>) — тест червоний (slices null);
    /// прибрати умову <c>job.WrittenCount == 0</c> — червоний (у «нічого не записано» є зрізи).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-cell-commit-3-requests")]
    public async Task Settle_дає_зрізи_проблеми_і_стан_таблиць_після_кінця_задачі()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.GetStatusAsync("IFormulaRecalculationJob-wrote", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IFormulaRecalculationJob-wrote", "Succeeded", 100, Outcome(FormulaRecalcOutcome.DoneKey, written: "2"), null));
        // ⚠ `writtenCount` обробник стану бере з СИРОГО конверта повідомлення задачі (`FormulaRecalcOutcome`), а не з поля.
        jobs.GetStatusAsync("IFormulaRecalculationJob-none", Arg.Any<CancellationToken>()).Returns(
            new JobStatus("IFormulaRecalculationJob-none", "Succeeded", 100, Outcome(FormulaRecalcOutcome.NoneKey), null));
        var (client, doc, app) = await SignInAsync(jobs).ConfigureAwait(true);
        using var _ = app;
        var extras = $"&tables={Num(doc.TableInstanceId)}&issues=true&tableStatus=true";

        var settled = await client.GetFromJsonAsync<JsonElement>(
            new Uri(SettleUri(doc, "IFormulaRecalculationJob-wrote", 0) + extras, UriKind.Relative)).ConfigureAwait(true);

        // Зріз — той самий, що окремий GET …/compact.
        var slice = Assert.Single(settled.GetProperty("slices").EnumerateArray());
        var compact = await client.GetFromJsonAsync<JsonElement>(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/tables/{Num(doc.TableInstanceId)}/compact", UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(doc.TableInstanceId, slice.GetProperty("slice").GetProperty("tableInstanceId").GetInt64());
        Assert.Equal(compact.GetProperty("rows").GetArrayLength(), slice.GetProperty("rows").GetArrayLength());
        Assert.Equal(JsonValueKind.Object, settled.GetProperty("calculationIssues").ValueKind);
        var status = await client.GetFromJsonAsync<JsonElement>(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/tables/status?periodKey={Num(doc.PeriodKey.Value)}", UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(status.GetArrayLength(), settled.GetProperty("tableStatus").GetArrayLength());

        // Без параметрів — як доти: лише задача і стан розрахунку.
        var plain = await client.GetFromJsonAsync<JsonElement>(SettleUri(doc, "IFormulaRecalculationJob-wrote", 0)).ConfigureAwait(true);
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("slices").ValueKind);
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("calculationIssues").ValueKind);
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("tableStatus").ValueKind);

        // Задача нічого не записала — перечитувати нічого: зрізів немає, навіть попрошених.
        var none = await client.GetFromJsonAsync<JsonElement>(
            new Uri(SettleUri(doc, "IFormulaRecalculationJob-none", 0) + extras, UriKind.Relative)).ConfigureAwait(true);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("slices").ValueKind);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("tableStatus").ValueKind);

        // Огляд #1166: СХОВАНА таблиця (Deny на таблицю для ролі) — зрізу немає, як і окремого GET …/compact.
        var (hidden, hiddenDoc, hiddenApp) = await SignInAsync(jobs, denyTable: true).ConfigureAwait(true);
        using var __ = hiddenApp;
        using var direct = await hidden.GetAsync(
            new Uri($"/api/v1/documents/{Num(hiddenDoc.DocumentId)}/tables/{Num(hiddenDoc.TableInstanceId)}/compact", UriKind.Relative)).ConfigureAwait(true);
        Assert.False(direct.IsSuccessStatusCode, $"схована таблиця читається напряму: {direct.StatusCode}");
        var denied = await hidden.GetFromJsonAsync<JsonElement>(
            new Uri(SettleUri(hiddenDoc, "IFormulaRecalculationJob-wrote", 0) + $"&tables={Num(hiddenDoc.TableInstanceId)}", UriKind.Relative)).ConfigureAwait(true);
        Assert.Empty(denied.GetProperty("slices").EnumerateArray());
    }

    /// <summary>
    /// ⛔ Огляд #1078 (1). Мутація: повернути цикл «повний <c>GetJobStatusHandler</c> кожні 200 мс» — місце в черзі
    /// рахується на кожному читанні (5 разів), тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-phase2-cell-commit")]
    public async Task Settle_у_черзі_читає_лише_стан_а_місце_в_черзі_раз_на_початку()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var queued = new JobStatus("IRecalculationJob-queued", "Queued", 0, null, null);
        jobs.GetStatusAsync("IRecalculationJob-queued", Arg.Any<CancellationToken>()).Returns(
            queued, queued, queued, queued, queued,
            new JobStatus("IRecalculationJob-queued", "Succeeded", 100, null, null, WrittenCount: 1, WrittenPeriods: [202601]));
        var position = Substitute.For<IJobQueuePosition>();
        position.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new JobQueuePosition(2, null));
        var (client, doc, app) = await SignInAsync(jobs, position).ConfigureAwait(true);
        using var _ = app;

        var settled = await client.GetFromJsonAsync<JsonElement>(SettleUri(doc, "IRecalculationJob-queued", 15000)).ConfigureAwait(true);

        Assert.Equal("Succeeded", settled.GetProperty("job").GetProperty("state").GetString());
        await position.Received(1).GetAsync("IRecalculationJob-queued", Arg.Any<CancellationToken>()).ConfigureAwait(true);
        Assert.InRange(jobs.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.GetStatusAsync)), 6, 8);
    }

    /// <summary>
    /// ⛔ Огляд #1078 (2). Мутація: прибрати доплату <c>budget.TryCharge</c> у <c>Revalidate</c> — два місяці при межі 1/хв
    /// проходять (не 429), тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-phase2-cell-commit")]
    public async Task Revalidate_платить_дозвіл_за_кожен_місяць()
    {
        var (client, doc, app) = await SignInAsync(null, null, validatePermit: 1).ConfigureAwait(true);
        using var _ = app;
        var period = doc.PeriodKey.Value;
        var other = period % 100 == 1 ? period + 1 : period - 1;

        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{Num(doc.DocumentId)}/revalidate", UriKind.Relative),
            new { periodKey = period, months = new[] { period, other } }).ConfigureAwait(true);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.Contains("ECR-REQ-0429", body, StringComparison.Ordinal);
    }

    private static string Outcome(string key, string? written = null)
        => JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            key,
            written is null ? null : new Dictionary<string, string> { [FormulaRecalcOutcome.WrittenParam] = written }));

    private static Uri SettleUri(TestDocument doc, string jobId, int waitMs)
        => new(
            $"/api/v1/documents/{Num(doc.DocumentId)}/jobs/{Uri.EscapeDataString(jobId)}/settle?periodKey={Num(doc.PeriodKey.Value)}&waitMs={Num(waitMs)}",
            UriKind.Relative);

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private async Task<(HttpClient Client, TestDocument Doc, IDisposable App)> SignInAsync(
        IBackgroundJobScheduler? scheduler, IJobQueuePosition? position = null, int? validatePermit = null, bool denyTable = false)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync().ConfigureAwait(false);
        var userName = $"aftr_{Guid.NewGuid():N}"[..20];

        await using (var db = builder.CreateContext())
        {
            var user = new User(userName, userName, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);

            var role = new Role(
                EcrCode.Create($"AFTR_{Guid.NewGuid():N}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "After save" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);

            db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
            db.RolePermissions.Add(new RolePermission(role.Id, "System.ViewHealth"));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Read));
            if (denyTable)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Table, doc.TableDefId, GrantLevel.Read, isDeny: true));
            }
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        var app = new EcrApiFactory(sql);
        IDisposable owner = app;
        HttpClient client;
        if (scheduler is null && position is null && validatePermit is null)
        {
            client = app.CreateClient();
        }
        else
        {
            var derived = app.WithWebHostBuilder(b =>
            {
                if (validatePermit is { } permit)
                {
                    b.UseSetting(
                        Ecr.Api.Security.DocumentValidateRateLimitPolicy.PermitKey,
                        permit.ToString(CultureInfo.InvariantCulture));
                }

                b.ConfigureTestServices(services =>
                {
                    if (scheduler is not null)
                    {
                        services.AddSingleton(scheduler);
                    }

                    if (position is not null)
                    {
                        services.AddSingleton(position);
                    }
                });
            });
            owner = derived;
            client = derived.CreateClient();
        }

        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return (client, doc, owner);
    }
}
