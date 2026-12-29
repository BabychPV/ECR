using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ D-603 (крок 5) «Ручне значення на сервері» наскрізно через HTTP (справжній хост, SQL Server): комірка, прив'язана до
/// PI, працює як комірка формули D-461 — запис лише з правом і причиною ставить позначку <c>SourceKind = Pi</c> і журнал
/// <c>SourceOverride</c>; видалення повертає збережене значення PI (<c>SourceRestored</c>), а без значення — порожньо;
/// прив'язка без «Дозволити ручне значення» відмовляє; зріз несе <c>source</c>/<c>piValue</c> і <c>sourceCells</c>, а
/// число звернень зрізу й PATCH не росте з кількістю прив'язаних комірок.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не комітяться):
/// (а) <c>EditRules.CanEdit</c>: прибрати <c>CellIsSourced</c> з гілки формули — червоніє «без права — 403»;
/// (б) <c>PatchCellsHandler.PlanFormulaOverridesAsync</c>: повернення PI як видалення (без <c>PlanSourceRestoresAsync</c>) —
///     червоніє «повернення записало 42.5»;
/// (в) <c>FormulaOverrideStore.ApplyAsync</c>: не писати <c>SourceKind</c>/<c>BindingId</c> — червоніє позначка Pi;
/// (г) <c>CellSourceCatalog.ReadValuesAsync</c> на кожну комірку — червоніє «зріз 10 = зріз 1».
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CellSourceOverrideHttpFlowTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string Password = "Cell-Source-D603-Step5!";
    private const decimal StoredPi = 42.5m;

    private static readonly TimeZoneInfo SiteZone = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Ручне_значення_замість_PI_і_повернення_до_PI_наскрізно()
    {
        // R1 — прив'язка з дозволом і збереженим PI 42.5; R2 — з дозволом, PI ще немає; R3 — без дозволу.
        var s = await ArrangeAsync(rows: 3, bound: [0, 1, 2], stored: [0], forbidden: [2]).ConfigureAwait(true);
        var writer = await NewUserAsync(s, GrantLevel.Write).ConfigureAwait(true);
        var overrider = await NewUserAsync(s, GrantLevel.Write, EditRules.OverrideFormulaPermission).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        using var writerClient = await SignInAsync(app, writer).ConfigureAwait(true);
        using var client = await SignInAsync(app, overrider).ConfigureAwait(true);
        var (r1, r2, r3) = (s.RowKeys[0], s.RowKeys[1], s.RowKeys[2]);
        const string secret = "причина-не-для-відмови";

        // ── Без права: як комірка формули — 403 CalculatedCell, причина у відмову не потрапляє ──
        var denied = await ExpectAsync(app, HttpStatusCode.Forbidden,
            PatchAsync(writerClient, s, r1, "100", secret, await VersionAsync(writerClient, s, r1).ConfigureAwait(true)))
            .ConfigureAwait(true);
        Assert.Equal(nameof(EditDenyReason.CalculatedCell), ReasonOf(denied));
        Assert.DoesNotContain(secret, denied, StringComparison.Ordinal);

        // ── Без причини — 422 overrideReasonRequired ──
        var noReason = await ExpectAsync(app, HttpStatusCode.UnprocessableEntity,
            PatchAsync(client, s, r1, "100", "  ", await VersionAsync(client, s, r1).ConfigureAwait(true)))
            .ConfigureAwait(true);
        Assert.Contains("overrideReasonRequired", noReason, StringComparison.Ordinal);

        // ── Прив'язка без дозволу — 403, право не допомагає ──
        var forbidden = await ExpectAsync(app, HttpStatusCode.Forbidden,
            PatchAsync(client, s, r3, "5", "ручне", await VersionAsync(client, s, r3).ConfigureAwait(true)))
            .ConfigureAwait(true);
        Assert.Equal(nameof(EditDenyReason.CalculatedCell), ReasonOf(forbidden));

        // ── Ручне значення: позначка Pi з прив'язкою, журнал SourceOverride з причиною ──
        await ExpectAsync(app, HttpStatusCode.OK,
            PatchAsync(client, s, r1, "100", "ручне PI", await VersionAsync(client, s, r1).ConfigureAwait(true)))
            .ConfigureAwait(true);
        Assert.Equal(100m, await StoredAsync(s, r1).ConfigureAwait(true));
        Assert.Equal((CellOverrideSourceKind.Pi, (int?)s.Bindings[0]), await MarkAsync(s, r1).ConfigureAwait(true));
        Assert.Equal((CellChangeOrigins.SourceOverride, "ручне PI"), await LastChangeAsync(s, r1).ConfigureAwait(true));

        // ── Зріз: PI-комірки в overridableCells (крім R3), ручна — source = Pi і значення PI поруч; sourceCells ──
        var slice = Json(await SliceAsync(app, client, s).ConfigureAwait(true));
        var formulaOverride = slice.GetProperty("formulaOverride");
        var overridable = formulaOverride.GetProperty("overridableCells").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains($"{r1}:{s.ColumnCode}", overridable);
        Assert.Contains($"{r2}:{s.ColumnCode}", overridable);
        Assert.DoesNotContain($"{r3}:{s.ColumnCode}", overridable);

        var manual = formulaOverride.GetProperty("manualCells").GetProperty($"{r1}:{s.ColumnCode}");
        Assert.Equal("Pi", manual.GetProperty("source").GetString());
        Assert.Equal(StoredPi, Dec(manual.GetProperty("piValue")));
        Assert.Equal("ручне PI", manual.GetProperty("reason").GetString());

        var sources = slice.GetProperty("sourceCells");
        var bound = sources.GetProperty($"{r1}:{s.ColumnCode}");
        Assert.Equal(s.Bindings[0], bound.GetProperty("bindingId").GetInt32());
        Assert.Equal(StoredPi, Dec(bound.GetProperty("piValue")));
        Assert.Equal("CalendarMonth", bound.GetProperty("window").GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, sources.GetProperty($"{r2}:{s.ColumnCode}").GetProperty("piValue").ValueKind);
        Assert.False(sources.GetProperty($"{r3}:{s.ColumnCode}").GetProperty("allowManualOverride").GetBoolean());

        // ── Повернення до PI: позначка знята, у комірці — збережене значення PI, журнал SourceRestored ──
        await ExpectAsync(app, HttpStatusCode.OK,
            PatchAsync(client, s, r1, null, null, await VersionAsync(client, s, r1).ConfigureAwait(true)))
            .ConfigureAwait(true);
        Assert.Equal(StoredPi, await StoredAsync(s, r1).ConfigureAwait(true));
        Assert.Null(await MarkAsync(s, r1).ConfigureAwait(true));
        Assert.Equal(CellChangeOrigins.SourceRestored, (await LastChangeAsync(s, r1).ConfigureAwait(true)).Origin);

        // ── PI ще немає: повернення дає порожню комірку ──
        await ExpectAsync(app, HttpStatusCode.OK,
            PatchAsync(client, s, r2, "7", "ручне R2", await VersionAsync(client, s, r2).ConfigureAwait(true)))
            .ConfigureAwait(true);
        Assert.Equal(7m, await StoredAsync(s, r2).ConfigureAwait(true));
        await ExpectAsync(app, HttpStatusCode.OK,
            PatchAsync(client, s, r2, null, null, await VersionAsync(client, s, r2).ConfigureAwait(true)))
            .ConfigureAwait(true);
        Assert.Null(await StoredAsync(s, r2).ConfigureAwait(true));
        Assert.Null(await MarkAsync(s, r2).ConfigureAwait(true));
        Assert.Equal(CellChangeOrigins.SourceRestored, (await LastChangeAsync(s, r2).ConfigureAwait(true)).Origin);
    }

    /// <remarks>
    /// Вимога продуктивності (людина 18.12, тисячі документів): число звернень на теплий зріз і PATCH не залежить від
    /// кількості прив'язаних/ручних комірок, а таблиця з прив'язками платить сталу добавку (значення PI одним запитом і
    /// позначки одним запитом) проти такої самої таблиці без прив'язок.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Звернення_зрізу_й_PATCH_не_ростуть_з_кількістю_прив_язаних_комірок()
    {
        const int rows = 10;
        var all = Enumerable.Range(0, rows).ToArray();
        var s = await ArrangeAsync(rows, bound: all, stored: all, forbidden: []).ConfigureAwait(true);
        var plain = await ArrangeAsync(rows, bound: [], stored: [], forbidden: []).ConfigureAwait(true);
        var user = await NewUserAsync(s, GrantLevel.Write, EditRules.OverrideFormulaPermission).ConfigureAwait(true);
        await GrantAsync(plain, user, GrantLevel.Write).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql, stampCacheSeconds: 300)
        {
            CachesStay = true,
            LayoutRegistry = EmptyLayoutRegistry.Instance,
        };
        app.Server.PreserveExecutionContext = true;
        using var client = await SignInAsync(app, user).ConfigureAwait(true);

        var texts = new ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            // The setting of the server is read again every ten minutes, whatever is measured.
            if (Measuring.Value is not { Value: true } || command.CommandText == StaleMapQueryHintInterceptor.ServerDopSql)
            {
                return false;
            }

            texts.Enqueue(command.CommandText ?? string.Empty);
            return true;
        });

        async Task<int> MeasureAsync(Func<Task> call)
        {
            counter.Tally.Reset();
            texts.Clear();
            var flag = new StrongBox<bool>(true);
            Measuring.Value = flag;
            try
            {
                await call().ConfigureAwait(false);
            }
            finally
            {
                flag.Value = false;
                Measuring.Value = null;
            }

            counter.AssertObserved();
            return counter.Tally.Snapshot().Total;
        }

        // Розігрів: зрізи обох таблиць, одне ручне значення й повернення.
        await SliceAsync(app, client, plain).ConfigureAwait(true);
        await PatchManyAsync(app, client, s, [0], "warm", 3).ConfigureAwait(true);
        await PatchManyAsync(app, client, s, [0], null).ConfigureAwait(true);

        var slicePlain = await MeasureAsync(() => SliceAsync(app, client, plain)).ConfigureAwait(true);
        var sliceBound = await MeasureAsync(() => SliceAsync(app, client, s)).ConfigureAwait(true);
        var one = await MeasureAsync(() => PatchManyAsync(app, client, s, [1], "one", 7)).ConfigureAwait(true);
        var ten = await MeasureAsync(() => PatchManyAsync(app, client, s, all, "ten", 11)).ConfigureAwait(true);
        var sliceManual = await MeasureAsync(() => SliceAsync(app, client, s)).ConfigureAwait(true);
        var restoreOne = await MeasureAsync(() => PatchManyAsync(app, client, s, [1], null)).ConfigureAwait(true);
        var restoreNine = await MeasureAsync(() => PatchManyAsync(app, client, s, [0, 2, 3, 4, 5, 6, 7, 8, 9], null))
            .ConfigureAwait(true);

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"D-603 звернення: зріз без прив'язок = {slicePlain}; зріз {rows} прив'язок = {sliceBound}; "
            + $"зріз {rows} ручних = {sliceManual}; ручне 1 = {one}; ручні {rows} = {ten}; "
            + $"повернення 1 = {restoreOne}; повернення 9 = {restoreNine}"));

        Assert.True(sliceManual == sliceBound, $"Зріз: з ручними {sliceManual}, без {sliceBound}.\n{string.Join("\n", texts)}");
        // Стала добавка — та сама ціна, що в таблиці з формулою D-461: позначки для рішень (запис і фарбування) — 2,
        // позначки для зрізу — 1, значення PI — 1.
        Assert.True(sliceBound - slicePlain is >= 0 and <= 4, $"Зріз з прив'язками {sliceBound} проти без {slicePlain}.");
        Assert.True(ten == one, $"PATCH: {rows} ручних = {ten}, 1 = {one}.");
        Assert.True(restoreNine == restoreOne, $"Повернення: 9 = {restoreNine}, 1 = {restoreOne}.");

        // Значення PI після повернення — у всіх комірках.
        foreach (var key in s.RowKeys)
        {
            Assert.Equal(StoredPi, await StoredAsync(s, key).ConfigureAwait(true));
        }
    }

    /// <remarks>
    /// Обробники прив'язок (крок 3) скидають кеш прив'язок версії після коміту: зміна «Дозволити ручне значення» і зняття
    /// прив'язки діють на зріз (і доступ) ОДРАЗУ — кеш тут не старіє з часом, тож без скидання зріз лишався б старим.
    /// Мутаційний доказ: прибрати <c>InvalidateTableAsync</c> з <c>UpdateCellBindingHandler</c> — червоніє «після зміни».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Зміна_й_зняття_прив_язки_діють_на_зріз_одразу()
    {
        var s = await ArrangeAsync(rows: 1, bound: [0], stored: [0], forbidden: []).ConfigureAwait(true);
        var manager = await NewUserAsync(s, GrantLevel.Manage, EditRules.OverrideFormulaPermission, "Integration.Manage")
            .ConfigureAwait(true);

        using var app = new EcrApiFactory(sql) { CachesStay = true };
        using var client = await SignInAsync(app, manager).ConfigureAwait(true);
        var cell = $"{s.RowKeys[0]}:{s.ColumnCode}";

        // Прогрів: прив'язка з дозволом — комірка в overridableCells і в sourceCells.
        var warm = Json(await SliceAsync(app, client, s).ConfigureAwait(true));
        Assert.Contains(cell, Overridable(warm));
        Assert.True(warm.GetProperty("sourceCells").GetProperty(cell).GetProperty("allowManualOverride").GetBoolean());

        // Зміна: дозвіл знято — наступний зріз уже без ручного значення.
        var one = new Uri($"/api/v1/cell-bindings/{s.Bindings[0]}", UriKind.Relative);
        using (var changed = await client.PutAsJsonAsync(
                   one, new { aggregation = "TimeWeightedAvg", isStep = false, window = (object?)null, allowManualOverride = false })
                   .ConfigureAwait(true))
        {
            Assert.True(changed.StatusCode == HttpStatusCode.OK, $"{changed.StatusCode}: {app.ErrorsText}");
        }

        var afterChange = Json(await SliceAsync(app, client, s).ConfigureAwait(true));
        Assert.DoesNotContain(cell, Overridable(afterChange));
        Assert.False(afterChange.GetProperty("sourceCells").GetProperty(cell).GetProperty("allowManualOverride").GetBoolean());

        // Зняття: прив'язки немає — sourceCells порожній одразу.
        using (var removed = await client.DeleteAsync(one).ConfigureAwait(true))
        {
            Assert.True(removed.StatusCode == HttpStatusCode.NoContent, $"{removed.StatusCode}: {app.ErrorsText}");
        }

        var afterRemove = Json(await SliceAsync(app, client, s).ConfigureAwait(true));
        Assert.False(
            afterRemove.TryGetProperty("sourceCells", out var left) && left.ValueKind == JsonValueKind.Object
                && left.TryGetProperty(cell, out _),
            "знята прив'язка лишилась у зрізі");
    }

    private static List<string?> Overridable(JsonElement slice)
        => slice.TryGetProperty("formulaOverride", out var fo) && fo.ValueKind == JsonValueKind.Object
            ? [.. fo.GetProperty("overridableCells").EnumerateArray().Select(e => e.GetString())]
            : [];

    private sealed record Scenario(
        TestDocumentBuilder Builder, TestDocument Document, int PeriodKey, int ColumnId, string ColumnCode,
        IReadOnlyList<string> RowKeys, IReadOnlyList<int> Bindings);

    private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement;

    /// <summary>Десяткове число відповіді: контракт віддає decimal і числом, і рядком (точність).</summary>
    private static decimal Dec(JsonElement value)
        => value.ValueKind == JsonValueKind.String
            ? decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture)
            : value.GetDecimal();

    private static string ReasonOf(string body)
    {
        var root = Json(body);
        return root.TryGetProperty("reason", out var reason) ? reason.GetString() ?? string.Empty : body;
    }

    private static Task<HttpResponseMessage> PatchAsync(
        HttpClient client, Scenario s, string rowKey, string? value, string? reason, string baseVersion)
        => client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Document.TableInstanceId,
                periodKey = s.PeriodKey,
                origin = "UserEdit",
                rows = new[]
                {
                    new { rowKey, baseVersion, cells = new object[] { new { columnCode = s.ColumnCode, value, overrideReason = reason } } },
                },
            });

    private static async Task PatchManyAsync(
        EcrApiFactory app, HttpClient client, Scenario s, int[] rows, string? reason, int factor = 1)
    {
        var versions = await VersionsAsync(app, client, s).ConfigureAwait(false);
        using var response = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Document.TableInstanceId,
                periodKey = s.PeriodKey,
                origin = "UserEdit",
                rows = rows.Select(i => new
                {
                    rowKey = s.RowKeys[i],
                    baseVersion = versions[s.RowKeys[i]],
                    cells = new object[]
                    {
                        new
                        {
                            columnCode = s.ColumnCode,
                            value = reason is null ? null : ((i + 1) * factor).ToString(CultureInfo.InvariantCulture),
                            overrideReason = reason,
                        },
                    },
                }).ToArray(),
            }).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}\n{body}\n{app.ErrorsText}");
    }

    /// <summary>Версії рядків — поза заміром (допоміжне читання перед PATCH).</summary>
    private static async Task<Dictionary<string, string>> VersionsAsync(EcrApiFactory app, HttpClient client, Scenario s)
    {
        var flag = Measuring.Value;
        if (flag is not null)
        {
            flag.Value = false;
        }

        try
        {
            return Json(await SliceAsync(app, client, s).ConfigureAwait(false)).GetProperty("rows").EnumerateArray()
                .ToDictionary(r => r.GetProperty("rowKey").GetString()!, r => r.GetProperty("rowVersion").GetString()!);
        }
        finally
        {
            if (flag is not null)
            {
                flag.Value = true;
            }
        }
    }

    private static async Task<string> SliceAsync(EcrApiFactory app, HttpClient client, Scenario s)
        => await ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Document.DocumentId}/tables/{s.Document.TableInstanceId}", UriKind.Relative)))
            .ConfigureAwait(false);

    private static async Task<string> VersionAsync(HttpClient client, Scenario s, string rowKey)
    {
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Document.DocumentId}/tables/{s.Document.TableInstanceId}", UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, text);

        return Json(text).GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == rowKey)
            .GetProperty("rowVersion").GetString()!;
    }

    private static async Task<string> ExpectAsync(EcrApiFactory app, HttpStatusCode expected, Task<HttpResponseMessage> call)
    {
        using var response = await call.ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode} замість {(int)expected}\n{body}\n{app.ErrorsText}");
        return body;
    }

    private static async Task<decimal?> StoredAsync(Scenario s, string rowKey)
    {
        await using var db = s.Builder.CreateContext();
        return await (
                from c in db.CellValues.AsNoTracking()
                join r in db.TableRows.AsNoTracking() on new { c.PeriodKeyValue, Id = c.TableRowId } equals new { r.PeriodKeyValue, r.Id }
                where c.PeriodKeyValue == s.PeriodKey && c.ColumnDefId == s.ColumnId && r.RowKeyValue == rowKey
                      && r.TableInstanceId == s.Document.TableInstanceId
                select c.ValueNumeric)
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }

    private static async Task<(CellOverrideSourceKind Kind, int? BindingId)?> MarkAsync(Scenario s, string rowKey)
    {
        await using var db = s.Builder.CreateContext();
        var mark = await (
                from o in db.CellFormulaOverrides.AsNoTracking()
                join r in db.TableRows.AsNoTracking() on new { o.PeriodKeyValue, Id = o.TableRowId } equals new { r.PeriodKeyValue, r.Id }
                where o.PeriodKeyValue == s.PeriodKey && o.ColumnDefId == s.ColumnId && r.RowKeyValue == rowKey
                      && r.TableInstanceId == s.Document.TableInstanceId
                select new { o.SourceKind, o.BindingId })
            .SingleOrDefaultAsync().ConfigureAwait(false);
        return mark is null ? null : (mark.SourceKind, mark.BindingId);
    }

    private static async Task<(string Origin, string? Reason)> LastChangeAsync(Scenario s, string rowKey)
    {
        await using var db = s.Builder.CreateContext();
        var row = await db.Database.SqlQuery<ChangeRow>(
                $"""
                SELECT TOP (1) Origin, Reason FROM aud.CellChange
                WHERE DocumentId = {s.Document.DocumentId} AND ColumnDefId = {s.ColumnId} AND RowKey = {rowKey}
                  AND Origin <> N'Recalculation'
                ORDER BY Id DESC
                """)
            .SingleAsync().ConfigureAwait(false);
        return (row.Origin, row.Reason);
    }

    private sealed record ChangeRow(string Origin, string? Reason);

    private static async Task<string> NewUserAsync(Scenario s, GrantLevel level, params string[] permissions)
    {
        var name = $"d603_{Guid.NewGuid():N}"[..20];
        await using var db = s.Builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "D-603" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        foreach (var permission in permissions.Prepend("Document.View").Distinct(StringComparer.Ordinal))
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Document.ProjectId, level));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    /// <summary>Той самий користувач отримує грант і на проєкт іншого сценарію (роль — та сама).</summary>
    private static async Task GrantAsync(Scenario s, string userName, GrantLevel level)
    {
        await using var db = s.Builder.CreateContext();
        var userId = await db.Users.Where(u => u.UserName == userName).Select(u => u.Id).SingleAsync().ConfigureAwait(false);
        var roleId = await db.RoleAssignments.Where(a => a.UserId == userId).Select(a => a.RoleId).FirstAsync()
            .ConfigureAwait(false);
        db.ResourceGrants.Add(new ResourceGrant(roleId, ResourceKind.Project, s.Document.ProjectId, level));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>
    /// Таблиця Mixed: C1 текст, C2 — вхід (Decimal). Комірки C2 рядків <paramref name="bound"/> прив'язано до PI («сирий»
    /// мапінг неактивної сутності), <paramref name="forbidden"/> — без «Дозволити ручне значення»; для
    /// <paramref name="stored"/> збережено останнє значення PI <see cref="StoredPi"/>. Період поточний і відкритий.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(int rows, int[] bound, int[] stored, int[] forbidden)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var siteToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, SiteZone));
        var periodKey = (siteToday.Year * 100) + siteToday.Month;
        var document = await builder.BuildAsync(periodKey, columnCount: 2, rowCount: rows, rowMode: TableRowMode.Mixed)
            .ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = builder.CreateContext();
        var column = await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == document.ColumnDefIds[1]).ConfigureAwait(false);
        var rowKeys = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey && r.TableInstanceId == document.TableInstanceId)
            .OrderBy(r => r.Ordinal)
            .Select(r => r.RowKeyValue)
            .ToListAsync().ConfigureAwait(false);
        var authorId = await db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);

        var bindings = new List<int>();
        if (bound.Length > 0)
        {
            // ⚠ Сутність НЕАКТИВНА (як `CellSourceBindingTestKit`): активна без збору фарбує `SourcesHealthCheck`.
            var source = new DataSource(
                EcrCode.Create($"PIB{tag}"), Name("D-603"), ExternalTransport.PiWebApi, "https://example.test", "secret");
            db.DataSources.Add(source);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var entity = new SourceEntity(source.Id, $"PibEnt{tag}", RegistrySourceKind.External);
            entity.Deactivate();
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync().ConfigureAwait(false);

            foreach (var index in bound)
            {
                var map = EntityFieldMap.ToColumn(entity.Id, $"Flare_{tag}_{index}", column.Id);
                db.EntityFieldMaps.Add(map);
                await db.SaveChangesAsync().ConfigureAwait(false);

                var binding = CellSourceBinding.Create(
                    map.Id, document.TableDefId, column.Id, rowKeys[index], AggregationKind.TimeWeightedAvg, isStep: false,
                    CellWindowSpec.CalendarMonth, allowManualOverride: !forbidden.Contains(index), authorId, now);
                db.CellSourceBindings.Add(binding);
                await db.SaveChangesAsync().ConfigureAwait(false);
                bindings.Add(binding.Id);

                if (stored.Contains(index))
                {
                    db.CellSourceValues.Add(new CellSourceValue(
                        binding.Id, document.TableInstanceId, periodKey, StoredPi, 100m, 30,
                        now.AddDays(-30), now, now));
                }
            }
        }

        var project = await db.Projects.FirstAsync(p => p.Id == document.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods.FirstAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey)
            .ConfigureAwait(false);
        period.RecomputeBoundaries(policy, SiteZone);
        period.AdvanceTo(PeriodState.Open, now);
        await db.SaveChangesAsync().ConfigureAwait(false);

        return new Scenario(builder, document, periodKey, column.Id, column.Code, rowKeys, bindings);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
