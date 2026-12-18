// tests/Ecr.Api.Tests/DocumentRequiredInputsEquivalenceTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ perf-missing-inputs-panel (огляд L, M1): перелік документа (<c>GET /documents/{id}/required-inputs</c>) — ТОЙ САМИЙ, що N
/// запитів по таблиці (<c>GET …/tables/{id}/required-inputs</c>), на двох шаблонах (обидва синтетичні, різної форми): умови
/// гілок скрипта (#1315: поле гілки вимагається лише там, де гілка виконується), legacy-методологія, що успадковує правило
/// таблиці «рядок не рахується» (D-425 / R3 F2), legacy-прапорець методології; і доступ — схована таблиця й схована колонка
/// через пакет не просочуються.
/// </summary>
/// <remarks>
/// Мутації (локально): (1) у <c>GetDocumentRequiredInputsHandler</c> прибрати фільтр <c>CanReadTable</c> — червоний «доступ»;
/// (2) у <c>RequiredInputsScanner</c> не перевіряти умову гілки — червоний «еквівалентність» (поле гілки вимагається і в рядку,
/// де гілка не виконується).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-missing-inputs-panel")]
public sealed class DocumentRequiredInputsEquivalenceTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string Password = "Api-Doc-ReqIn-Eq-2026!";

    [Fact]
    public async Task Пакет_документа_дорівнює_запитам_по_таблиці_на_двох_шаблонах_з_умовами_гілок_і_правилом_таблиці()
    {
        var s = await ArrangeAsync();
        var reader = await UserAsync(s.A, deniedTable: null, deniedColumn: null, also: s.B);

        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, reader);

        foreach (var document in new[] { s.A, s.B })
        {
            var batch = await TablesAsync(client, app, document);
            Assert.Equal(document.Instances.Count, batch.Count);
            foreach (var instance in document.Instances)
            {
                var single = await GetJsonAsync(client, app, TableUri(document.Document, instance));
                output.WriteLine($"{instance}: {single.GetRawText()}");
                Assert.Equal(single.GetRawText(), batch[instance].GetRawText());
            }
        }

        // Зміст, а не лише рівність: гілка виконується (R1) — поле гілки Block; не виконується (R2) — нічого.
        var guarded = (await TablesAsync(client, app, s.A))[s.GuardTable];
        Assert.Equal(
            [$"{s.GuardRows[0]}:{s.GuardField}:block"],
            guarded.GetProperty("cells").EnumerateArray()
                .Select(c => $"{c.GetProperty("rowKey").GetString()}:{c.GetProperty("columnCode").GetString()}:{c.GetProperty("level").GetString()}"));

        // Правило таблиці (статус рахується лише = 1) успадковане legacy-методологією: вимога — лише в рядку, що рахується.
        var ruled = (await TablesAsync(client, app, s.A))[s.RuleTable];
        Assert.Equal(
            [$"{s.RuleRows[0]}:{s.RuleField}"],
            ruled.GetProperty("cells").EnumerateArray()
                .Select(c => $"{c.GetProperty("rowKey").GetString()}:{c.GetProperty("columnCode").GetString()}"));
    }

    [Fact]
    public async Task Схована_таблиця_і_схована_колонка_через_пакет_не_просочуються()
    {
        var s = await ArrangeAsync();
        var blind = await UserAsync(s.A, deniedTable: s.HiddenTableDefId, deniedColumn: s.GuardFieldColumnId);

        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, blind);

        var batch = await TablesAsync(client, app, s.A);
        Assert.DoesNotContain(s.HiddenTable, batch.Keys);
        Assert.Equal(s.A.Instances.Count - 1, batch.Count);
        Assert.DoesNotContain(
            batch[s.GuardTable].GetProperty("cells").EnumerateArray(),
            c => c.GetProperty("columnCode").GetString() == s.GuardField);

        // Таблиця напряму — та сама відмова, що й завжди (404), а видима — та сама, що в пакеті.
        var hidden = await client.GetAsync(TableUri(s.A.Document, s.HiddenTable));
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Equal(
            (await GetJsonAsync(client, app, TableUri(s.A.Document, s.GuardTable))).GetRawText(),
            batch[s.GuardTable].GetRawText());
    }

    private static Uri TableUri(TestDocument doc, long instance)
        => new($"/api/v1/documents/{Num(doc.DocumentId)}/tables/{Num(instance)}/required-inputs", UriKind.Relative);

    private static async Task<Dictionary<long, JsonElement>> TablesAsync(HttpClient client, EcrApiFactory app, Doc document)
    {
        var body = await GetJsonAsync(
            client, app,
            new Uri($"/api/v1/documents/{Num(document.Document.DocumentId)}/required-inputs?periodKey={Num(document.Document.PeriodKey.Value)}", UriKind.Relative));
        return body.GetProperty("tables").EnumerateArray().ToDictionary(t => t.GetProperty("tableInstanceId").GetInt64(), t => t);
    }

    /// <summary>
    /// Шаблон A: T1 — скрипт з умовою гілки; T2 — legacy, правило таблиці; T3 — звичайний Block (для доступу — схована).
    /// Шаблон B (інша форма): B1 — legacy з прапорцем D-425, B2 — скрипт без умов.
    /// </summary>
    private async Task<Scenario> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var a1 = await builder.BuildAsync(periodKey: 202605, columnCount: 4, rowCount: 2);
        var a2 = await builder.AddTableAsync(a1, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 4, rowCount: 2);
        var a3 = await builder.AddTableAsync(a1, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 4, rowCount: 2);
        var b1 = await builder.BuildAsync(periodKey: 202605, columnCount: 3, rowCount: 1);
        var b2 = await builder.AddTableAsync(b1, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 3, rowCount: 1);

        await using var db = builder.CreateContext();
        var codes = await db.ColumnDefs.AsNoTracking()
            .Where(c => new[] { a1.TableDefId, a2.TableDefId, a3.TableDefId, b1.TableDefId, b2.TableDefId }.Contains(c.TableDefId))
            .ToDictionaryAsync(c => c.Id, c => (string)c.Code);
        var rowKeys = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == a1.PeriodKey.Value
                        && new[] { a1.TableInstanceId, a2.TableInstanceId, a3.TableInstanceId }.Contains(r.TableInstanceId))
            .ToDictionaryAsync(r => r.Id, r => r.RowKeyValue);

        // T1: output O = row.c1 > 10 ? (row.c2 == 3 ? 1 : 2) : 0 — c2 читається лише в гілці «c1 > 10».
        var c1 = codes[a1.ColumnDefIds[1]];
        var c2 = codes[a1.ColumnDefIds[2]];
        var script = $"rows from Main;\noutput O : t = row.{c1} > 10 ? (row.{c2} == 3 ? 1 : 2) : 0;\n";
        var compiled = ScriptCompiler.Compile(script, new ScriptCompileOptions(NumericMode.Strict, false));
        Assert.True(compiled.Diagnostics.Count == 0, string.Join("; ", compiled.Diagnostics.Select(d => d.Code)));
        var guards = ScriptBranchGuards.Of(compiled.Script!, null);
        var guardVersion = await MethodologyAsync(db, a1, MethodologyEngine.Script, required: null, filter: null);
        db.MethodologyReadFields.AddRange(
            new MethodologyReadField(guardVersion, MethodologyReadField.RecordedMarker, otherMonths: false).WithGuard(guards.Conditions),
            new MethodologyReadField(guardVersion, c1, otherMonths: false).WithConditional(false),
            new MethodologyReadField(guardVersion, c2, otherMonths: false).WithConditional(true).WithGuard(guards.Fields[c2]));
        await db.SaveChangesAsync();
        await CellAsync(db, a1, 0, 1, 12); // R1: гілка виконується, c2 порожнє — Block
        await CellAsync(db, a1, 1, 1, 5);  // R2: гілка не виконується — нічого

        // T2: правило таблиці «рахується, коли c3 = 1»; legacy-методологія без прапорця його успадковує; вимога — c2.
        var c3 = codes[a2.ColumnDefIds[3]];
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TableDef SET RowExclusionJson = {new TableRowExclusion(c3, [1]).ToJson()} WHERE Id = {a2.TableDefId}");
        await MethodologyAsync(db, a2, MethodologyEngine.Formulas, required: a2.ColumnDefIds[2], filter: null);
        await CellAsync(db, a2, 0, 1, 7);
        await StatusAsync(db, a2, 0, "1"); // R1 рахується — c2 Block
        await CellAsync(db, a2, 1, 1, 7);
        await StatusAsync(db, a2, 1, "2"); // R2 не рахується — нічого

        // T3: звичайний Block (у тесті доступу — схована таблиця).
        await MethodologyAsync(db, a3, MethodologyEngine.Formulas, required: a3.ColumnDefIds[2], filter: null);
        await CellAsync(db, a3, 0, 1, 4);

        // Шаблон B: B1 — legacy з прапорцем D-425, B2 — скрипт без умов (поле читається на кожному шляху).
        await MethodologyAsync(db, b1, MethodologyEngine.Formulas, required: b1.ColumnDefIds[2], filter: "LAND_GENERIC_EQUIPSTATUS:Running");
        await CellAsync(db, b1, 0, 1, 3);
        var plain = await MethodologyAsync(db, b2, MethodologyEngine.Script, required: null, filter: null);
        db.MethodologyReadFields.AddRange(
            new MethodologyReadField(plain, MethodologyReadField.RecordedMarker, otherMonths: false),
            new MethodologyReadField(plain, codes[b2.ColumnDefIds[2]], otherMonths: false).WithConditional(false));
        await db.SaveChangesAsync();
        await CellAsync(db, b2, 0, 1, 3);

        return new Scenario(
            new Doc(a1, [a1.TableInstanceId, a2.TableInstanceId, a3.TableInstanceId]),
            new Doc(b1, [b1.TableInstanceId, b2.TableInstanceId]),
            a1.TableInstanceId, [rowKeys[a1.RowIds[0]], rowKeys[a1.RowIds[1]]], c2, a1.ColumnDefIds[2],
            a2.TableInstanceId, [rowKeys[a2.RowIds[0]], rowKeys[a2.RowIds[1]]], codes[a2.ColumnDefIds[2]],
            a3.TableInstanceId, a3.TableDefId);
    }

    private static async Task<int> MethodologyAsync(
        Infrastructure.Persistence.EcrDbContext db, TestDocument table, MethodologyEngine engine, int? required, string? filter)
    {
        var at = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var methodology = new Methodology(
            EcrCode.Create($"DE_{Guid.NewGuid():N}"[..20]), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        if (filter is not null)
        {
            methodology.SetRowActivityFilter(filter);
        }

        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, at, engine);
        version.Publish(2, "de", new DateOnly(2026, 1, 1), testsPassed: true, at);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.MethodologyRules.Add(new MethodologyRule(version.Id, EcrCode.Create("ALL"), "{}", 100));
        if (required is { } column)
        {
            db.MethodologyRequiredInputs.Add(new MethodologyRequiredInput(version.Id, column, RequiredInputSeverity.Block, hint: null));
        }

        db.CalculationBindings.Add(new CalculationBinding(table.TableDefId, table.ColumnDefIds[0], methodology.Id, "tons", "{}"));
        await db.SaveChangesAsync();
        return version.Id;
    }

    private static Task<int> CellAsync(Infrastructure.Persistence.EcrDbContext db, TestDocument table, int row, int column, decimal value)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({table.PeriodKey.Value}, {table.RowIds[row]}, {table.ColumnDefIds[column]}, {table.TableDefId}, {value}, 0, 0)
            """);

    // Статус — текстом Id запису (як значення Lookup): правило порівнює саме його.
    private static Task<int> StatusAsync(Infrastructure.Persistence.EcrDbContext db, TestDocument table, int row, string entryId)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, IsCalculated, IsEmpty)
            VALUES ({table.PeriodKey.Value}, {table.RowIds[row]}, {table.ColumnDefIds[3]}, {table.TableDefId}, {entryId}, 0, 0)
            """);
    private async Task<string> UserAsync(Doc document, int? deniedTable, int? deniedColumn, Doc? also = null)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var userName = $"dqeq_{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"DQEQ_{Guid.NewGuid():N}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Document required inputs equivalence" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.Document.ProjectId, GrantLevel.Write));
        if (also is not null && also.Document.ProjectId != document.Document.ProjectId)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, also.Document.ProjectId, GrantLevel.Write));
        }
        if (deniedTable is { } table)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Table, table, GrantLevel.Read, isDeny: true));
        }

        if (deniedColumn is { } column)
        {
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Column, column, GrantLevel.Read, isDeny: true));
        }

        await db.SaveChangesAsync();
        return userName;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, EcrApiFactory app, Uri uri)
    {
        var response = await client.GetAsync(uri);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{uri}: {response.StatusCode}: {body}\n{app.ErrorsText}");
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

    private sealed record Doc(TestDocument Document, IReadOnlyList<long> Instances);

    private sealed record Scenario(
        Doc A, Doc B,
        long GuardTable, IReadOnlyList<string> GuardRows, string GuardField, int GuardFieldColumnId,
        long RuleTable, IReadOnlyList<string> RuleRows, string RuleField,
        long HiddenTable, int HiddenTableDefId);
}
