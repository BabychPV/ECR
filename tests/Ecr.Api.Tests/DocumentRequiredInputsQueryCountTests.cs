// tests/Ecr.Api.Tests/DocumentRequiredInputsQueryCountTests.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ perf-missing-inputs-panel (AC-1, AC-U, AC-P): панель «бракує даних» документа — <c>GET /documents/{id}/required-inputs</c>
/// — один HTTP-запит на документ і період, і число звернень до бази НЕ росте з кількістю таблиць: документ шаблону з 2
/// таблицями і документ ІНШОГО шаблону з 7 таблицями (кожна зі своєю методологією й порожнім обов'язковим входом) платять
/// однаково. До виправлення сервер ходив по таблиці (~996 запитів на doc 96, 136–178 с).
/// </summary>
/// <remarks>
/// <para>Лічильник — <see cref="SqlClientCommandCounter"/> з <c>AsyncLocal</c>-міткою (як <c>EditAssignmentsPatchQueryCountTests</c>).</para>
/// <para>
/// ⛔ Мутаційний доказ: у <c>GetDocumentRequiredInputsHandler</c> повернути цикл по таблицях (план, рядки й зріз на кожну) —
/// червоніє рівність 2 ≡ 7.
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-missing-inputs-panel")]
public sealed class DocumentRequiredInputsQueryCountTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string Password = "Api-Doc-ReqIn-QC-2026!";

    private const int MeasuredRounds = 2;

    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    [Fact]
    public async Task Панель_входів_документа_не_росте_запитами_з_кількістю_таблиць_і_на_іншому_шаблоні()
    {
        var few = await ArrangeAsync(tables: 2);
        var many = await ArrangeAsync(tables: 7);

        var (fewCount, fewShape) = await MeasureAsync(few);
        var (manyCount, manyShape) = await MeasureAsync(many);
        output.WriteLine($"2 таблиці: {fewCount} звернень; 7 таблиць: {manyCount}.");

        Assert.True(
            manyCount == fewCount,
            $"Панель входів документа: 2 таблиці — {fewCount} звернень до бази, 7 таблиць іншого шаблону — {manyCount} (мають збігатися).\n2 таблиці:\n{fewShape}\n7 таблиць:\n{manyShape}");
    }

    /// <summary>The table alone: the instance says already that no approval has late columns, so nobody asks for them.</summary>
    [Fact]
    [Trait("Finding", "I17")]
    public async Task The_inputs_of_a_table_do_not_ask_for_late_columns_the_instance_says_are_not_there()
    {
        var s = await ArrangeAsync(tables: 1);
        using var app = new EcrApiFactory(sql, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(5)) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        app.Server.PreserveExecutionContext = true;
        using var client = await SignInAsync(app, s.UserName);
        var uri = new Uri(
            $"/api/v1/documents/{Num(s.Document.DocumentId)}/tables/{Num(s.Document.TableInstanceId)}/required-inputs", UriKind.Relative);
        await GetJsonAsync(client, uri, app);
        Forget(app);
        var asked = 0;
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            if (command.CommandText.Contains("ApprovedLateColumn", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref asked);
            }

            return true;
        });
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        try
        {
            Assert.Equal(1, (await GetJsonAsync(client, uri, app)).GetProperty("total").GetInt32());
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        output.WriteLine($"{counter.Tally.Snapshot().Total} commands, {asked} name the late columns");
        Assert.Equal(1, asked); // the one that reads the instance
    }

    /// <summary>
    /// ✎ Огляд L (M2, 1000 користувачів): перелік документа бере ту саму пам'ять, що й таблиця (ключ — версії рядків): другий
    /// запит без змін не читає зрізів ЗОВСІМ, а після правки рядка однієї таблиці — зріз лише цієї таблиці.
    /// </summary>
    /// <remarks>Мутація: у <c>GetDocumentRequiredInputsHandler</c> не брати з пам'яті (завжди зріз) — червоний «0 читань».</remarks>
    [Fact]
    public async Task Другий_запит_без_змін_не_читає_зрізів_правка_рядка_перечитує_лише_свою_таблицю()
    {
        var s = await ArrangeAsync(tables: 3);
        using var app = new EcrApiFactory(sql, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(5))
        {
            LayoutRegistry = EmptyLayoutRegistry.Instance,
        };
        app.Server.PreserveExecutionContext = true;
        using var client = await SignInAsync(app, s.UserName);
        var uri = new Uri(
            $"/api/v1/documents/{Num(s.Document.DocumentId)}/required-inputs?periodKey={Num(s.Document.PeriodKey.Value)}",
            UriKind.Relative);
        var instanceIds = s.Required.Keys.ToHashSet();
        var sliced = new List<HashSet<long>>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true } || !command.CommandText.Contains("CellValue", StringComparison.Ordinal))
            {
                return false;
            }

            lock (sliced)
            {
                sliced.Add([.. command.Parameters.Cast<System.Data.Common.DbParameter>()
                    .Select(p => p.Value is long id ? id : 0)
                    .Where(instanceIds.Contains)]);
            }

            return true;
        });

        async Task<List<HashSet<long>>> SlicesOfAsync()
        {
            sliced.Clear();
            var flag = new StrongBox<bool>(true);
            Measuring.Value = flag;
            try
            {
                AssertBody(s, await GetJsonAsync(client, uri, app));
            }
            finally
            {
                flag.Value = false;
                Measuring.Value = null;
            }

            return [.. sliced];
        }

        var cold = await SlicesOfAsync();
        Assert.Contains(cold, ids => ids.SetEquals(instanceIds));

        var warm = await SlicesOfAsync();
        Assert.True(warm.Count == 0, $"Другий запит без змін прочитав зрізи {warm.Count} раз(и).");

        // Правка рядка ОДНІЄЇ таблиці піднімає її версію рядків — перечитується лише вона.
        var changed = s.Document.TableInstanceId;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {s.Document.PeriodKey.Value} AND Id = {s.Document.RowIds[0]}");
        }

        var after = await SlicesOfAsync();
        var read = Assert.Single(after, ids => ids.Count > 0);
        Assert.Equal([changed], read);
    }
    /// <summary>Найгірший теплий замір звернень до бази на один запит панелі; заодно — зміст відповіді.</summary>
    private async Task<(int Total, string Shape)> MeasureAsync(Scenario s)
    {
        using var app = new EcrApiFactory(sql, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(5))
        {
            LayoutRegistry = EmptyLayoutRegistry.Instance,
        };
        app.Server.PreserveExecutionContext = true;
        using var client = await SignInAsync(app, s.UserName);
        var uri = new Uri(
            $"/api/v1/documents/{Num(s.Document.DocumentId)}/required-inputs?periodKey={Num(s.Document.PeriodKey.Value)}",
            UriKind.Relative);

        // Розігрів: кеші метаданих, доступу, штампа; заодно — зміст: кожна таблиця з одним Block.
        AssertBody(s, await GetJsonAsync(client, uri, app));

        var worst = 0;
        var shape = string.Empty;
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
        for (var round = 1; round <= MeasuredRounds; round++)
        {
            // Холодний перелік: пам'ять переліків таблиць (спільна з таблицею) стерта — міряється повний шлях (рядки, зрізи).
            Forget(app);
            counter.Tally.Reset();
            var flag = new StrongBox<bool>(true);
            Measuring.Value = flag;
            try
            {
                AssertBody(s, await GetJsonAsync(client, uri, app));
            }
            finally
            {
                flag.Value = false;
                Measuring.Value = null;
            }

            counter.AssertObserved();
            var snapshot = counter.Tally.Snapshot();
            if (snapshot.Total >= worst)
            {
                worst = snapshot.Total;
                shape = snapshot.Format();
            }
        }

        return (worst, shape);
    }

    private static void Forget(EcrApiFactory app)
        => ((MemoryCache)app.Services.GetRequiredService<IMemoryCache>()).Compact(1.0);

    private static void AssertBody(Scenario s, JsonElement body)
    {
        Assert.Equal(s.Document.PeriodKey.Value, body.GetProperty("periodKey").GetInt32());
        var tables = body.GetProperty("tables").EnumerateArray()
            .ToDictionary(t => t.GetProperty("tableInstanceId").GetInt64(), t => t);
        Assert.Equal(s.Required.Count, tables.Count);
        foreach (var (instanceId, code) in s.Required)
        {
            var table = tables[instanceId];
            var cell = Assert.Single(table.GetProperty("cells").EnumerateArray());
            Assert.Equal(code, cell.GetProperty("columnCode").GetString());
            Assert.Equal("block", cell.GetProperty("level").GetString());
            Assert.Equal(1, table.GetProperty("total").GetInt32());
        }
    }

    /// <summary>
    /// Документ НОВОГО шаблону з <paramref name="tables"/> таблицями; кожна — своя опублікована методологія з Block-входом (рушії
    /// навпереміну legacy/скрипт), рядок
    /// розпочато (вхід), обов'язкове поле порожнє.
    /// </summary>
    private async Task<Scenario> ArrangeAsync(int tables)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var first = await builder.BuildAsync(periodKey: 202605, columnCount: 3, rowCount: 1);
        var all = new List<TestDocument> { first };
        for (var i = 1; i < tables; i++)
        {
            all.Add(await builder.AddTableAsync(first, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 3, rowCount: 1));
        }

        var required = new Dictionary<long, string>();
        await using (var db = builder.CreateContext())
        {
            var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var (table, index) in all.Select((t, i) => (t, i)))
            {
                var requiredColumn = table.ColumnDefIds[2];
                required[table.TableInstanceId] = (await db.ColumnDefs.AsNoTracking().SingleAsync(c => c.Id == requiredColumn)).Code;

                var methodology = new Methodology(
                    EcrCode.Create($"DQ_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
                db.Methodologies.Add(methodology);
                await db.SaveChangesAsync();
                // Рушії навпереміну: legacy (прапорці D-425) і скрипт (тексти версій) — обидва шляхи читання правил рядків.
                var engine = index % 2 == 0 ? MethodologyEngine.Formulas : MethodologyEngine.Script;
                var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, at, engine);
                version.Publish(2, "dq", new DateOnly(2026, 1, 1), testsPassed: true, at);
                db.MethodologyVersions.Add(version);
                await db.SaveChangesAsync();
                db.MethodologyRules.Add(new MethodologyRule(version.Id, EcrCode.Create("ALL"), "{}", 100));
                db.MethodologyRequiredInputs.Add(new MethodologyRequiredInput(version.Id, requiredColumn, RequiredInputSeverity.Block, hint: null));
                db.CalculationBindings.Add(new CalculationBinding(table.TableDefId, table.ColumnDefIds[0], methodology.Id, "tons", "{}"));
                await db.SaveChangesAsync();

                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                    VALUES ({table.PeriodKey.Value}, {table.RowIds[0]}, {table.ColumnDefIds[1]}, {table.TableDefId}, 5, 0, 0)
                    """);
            }
        }

        return new Scenario(first, required, await UserAsync(builder, first));
    }

    private static async Task<string> UserAsync(TestDocumentBuilder builder, TestDocument document)
    {
        await using var db = builder.CreateContext();
        var userName = $"dqreq_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"DQREQ_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Document required inputs" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Write));
        await db.SaveChangesAsync();
        return userName;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, Uri uri, EcrApiFactory app)
    {
        var response = await client.GetAsync(uri);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private sealed record Scenario(TestDocument Document, IReadOnlyDictionary<long, string> Required, string UserName);
}
