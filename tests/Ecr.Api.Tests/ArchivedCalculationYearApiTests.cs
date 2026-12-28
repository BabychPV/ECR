// tests/Ecr.Api.Tests/ArchivedCalculationYearApiTests.cs
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window етап 7, §10.4 (P6): огляд року (<c>GET /documents/{id}/calculation-results/year/summary</c> і <c>…/rows</c>)
/// заархівованого періоду — рядки з підписами й числом ЗНІМКА: до перенесення, після перенесення і після зміни прив'язки й
/// перерахунку наживо сторінки рядків ті самі, байт у байт. Справжній шлях: <c>arc.usp_ArchiveYear</c>, реальні сховища й служба доступу.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Зріз <c>GET /documents/{id}/tables/{instance}</c> заархівованого періоду HTTP-тестом не покрито: екземпляр після
/// перенесення є лише в <c>arc.TableInstance</c>, а <c>RowStore.ResolveTableInstancesAsync</c> шукає в <c>doc.TableInstance</c>
/// (404 ще до P6). Накладку зрізу зі знімка перевіряє <c>ArchivedSnapshotOverlayTests</c> (Application).
/// </para>
/// <para>
/// ⚠ Свій далекий період 2047 (не зайнятий іншими тестами збірки), повернення в гарячу схему — у <c>finally</c>.
/// Читання не змінюють <c>arc.*</c> — <see cref="ArchiveFingerprint"/> до й після.
/// </para>
/// <para>
/// ⚠ Зведення до й після перенесення не порівнюється: §7a — змінюється лише позначка «в архіві». Порівнюються сторінки
/// рядків (до/після) і зведення після перенесення до/після зміни наживо.
/// </para>
/// <para>
/// ⚠ Рядки тут фіксовані (підпис — з <c>RowDef</c>); підписи динамічних рядків з <c>arc.CellValue</c> перевіряє
/// <c>ArchivedCalculationSnapshotStoreTests</c> (Infrastructure) на рівні читача року.
/// </para>
/// <para>
/// Мутації (локально): огляд року без прогонів знімка — червоний (999 або порожньо замість 7.5); звуження обмеженого
/// читача за живими прив'язками — червоний (число зникає після вимкнення прив'язки, P6b).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class ArchivedCalculationYearApiTests(SqlServerFixture sql)
{
    private const string Password = "Archived-Calc-Year-P6!";
    private const string Output = "OUT_P6";
    private const int Period = 204701;
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.4 (P6)")]
    public async Task Огляд_року_архівного_періоду_той_самий_до_і_після_зміни_прив_язки()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var archived = false;
        try
        {
            string hot;
            string hotLimited;
            using (var app = new EcrApiFactory(sql))
            {
                hot = (await YearAsync(app, s, s.UserName).ConfigureAwait(true)).Rows;
                hotLimited = (await YearAsync(app, s, s.LimitedUserName).ConfigureAwait(true)).Rows;
            }

            // Контроль: до перенесення рядок огляду справді має число — інакше рівність нічого не доводила б. Обмежений
            // читач (Deny на колонку входу — звуження ввімкнено) теж бачить число: прив'язана колонка йому видима.
            Assert.Contains("7.5", hot, StringComparison.Ordinal);
            Assert.Contains("7.5", hotLimited, StringComparison.Ordinal);

            await ArchiveAsync(s.Doc.ProjectId).ConfigureAwait(true);
            archived = true;
            var fingerprint = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None).ConfigureAwait(true);

            using (var app = new EcrApiFactory(sql))
            {
                var cold = await YearAsync(app, s, s.UserName).ConfigureAwait(true);
                Assert.Equal(hot, cold.Rows);
                Assert.Equal(hotLimited, (await YearAsync(app, s, s.LimitedUserName).ConfigureAwait(true)).Rows);

                // Після перенесення наживо: прив'язку змінено й вимкнено, число перераховано, прогін замінено.
                await ExecuteAsync($"""
                    UPDATE cfg.CalculationBinding SET IsActive = 0, OutputCode = N'OUT_X' WHERE Id = {s.BindingId};
                    UPDATE calc.CalculationResult SET Value = 999 WHERE CalculationRunId = {s.RunId};
                    UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {s.RunId};
                    """).ConfigureAwait(true);

                var drifted = await YearAsync(app, s, s.UserName).ConfigureAwait(true);
                Assert.Equal(hot, drifted.Rows);
                Assert.Equal(cold.Summary, drifted.Summary);

                // ✎ P6b: звуження обмеженого читача — за прив'язками ЗНІМКА; живу прив'язку вимкнено, а число лишається.
                Assert.Equal(hotLimited, (await YearAsync(app, s, s.LimitedUserName).ConfigureAwait(true)).Rows);
            }

            ArchiveFingerprint.AssertUnchanged(
                fingerprint, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None).ConfigureAwait(true));
        }
        finally
        {
            if (archived)
            {
                await ExecuteAsync(
                    $"EXEC arc.usp_RestoreYear @ProjectId = {s.Doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};")
                    .ConfigureAwait(true);
            }

            await ExecuteAsync(
                $"UPDATE calc.CalculationRun SET Status = 'Superseded' WHERE ProjectId = {s.Doc.ProjectId} AND Status <> 'Superseded'")
                .ConfigureAwait(true);
        }
    }

    private sealed record Scenario(TestDocument Doc, string UserName, string LimitedUserName, int BindingId, long RunId);

    /// <summary>
    /// Огляд року 2047 (<c>GET …/calculation-results/year/summary</c> і <c>…/rows</c> усіх таблиць зведення) — текстом JSON.
    /// </summary>
    private static async Task<(string Summary, string Rows)> YearAsync(EcrApiFactory app, Scenario s, string userName)
    {
        using var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");

        var root = $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/calculation-results/year";
        var year = (Period / 100).ToString(CultureInfo.InvariantCulture);
        var summary = await GetOkAsync(app, client, $"{root}/summary?year={year}").ConfigureAwait(false);
        var rows = new List<string>();
        foreach (var table in JsonDocument.Parse(summary).RootElement.GetProperty("tables").EnumerateArray())
        {
            var key = Uri.EscapeDataString(table.GetProperty("key").GetString()!);
            rows.Add(await GetOkAsync(app, client, $"{root}/rows?year={year}&table={key}").ConfigureAwait(false));
        }

        Assert.NotEmpty(rows);
        return (summary, string.Join('\n', rows));
    }

    private static async Task<string> GetOkAsync(EcrApiFactory app, HttpClient client, string url)
    {
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{url}: {(int)response.StatusCode}\n{body}\n{app.ErrorsText}");
        return body;
    }

    /// <summary>
    /// Документ 204701: вхід 10.5 у рядку 1, колонка <c>Calculated</c> «CALC» з прив'язкою <c>OUT_P6</c>, актуальний
    /// прогін документа з числом 7.5 рядка 1; читач із <c>Document.View</c> і <c>Calculation.View</c>
    /// на проєкт.
    /// </summary>
    private async Task<Scenario> ArrangeAsync()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, Period, Period).ConfigureAwait(false);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(Period, columnCount: 2, rowCount: 2).ConfigureAwait(false);
        await builder.OpenPeriodAsync(doc).ConfigureAwait(false);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({Period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 10.5, 0, 0);
            """).ConfigureAwait(false);

        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"P6A{tag}"), Name("P6 archived slice"));
        db.Methodologies.Add(methodology);
        var column = new ColumnDef(doc.TableDefId, EcrCode.Create($"CALC_{tag}"), Name("Calc"), 10, CellDataType.Calculated);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        var binding = new CalculationBinding(doc.TableDefId, column.Id, methodology.Id, Output, "{}");
        db.CalculationBindings.Add(binding);
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        var run = new CalculationRun(doc.ProjectId, Period, triggeredByUserId: null, Now, doc.DocumentId);
        run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);

        var userName = $"p6s{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"P6R{Guid.NewGuid():N}"[..14]), Name("P6 archived slice reader"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(role.Id, "Calculation.View"));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Write));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
        await db.SaveChangesAsync().ConfigureAwait(false);

        // ✎ P6b: обмежений читач — та сама роль і Deny на колонку входу (звуження огляду ввімкнено).
        var limitedName = $"p6l{Guid.NewGuid():N}"[..20];
        var limited = new User(limitedName, limitedName, AuthProvider.Local);
        limited.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(limited);
        var limitedRole = new Role(EcrCode.Create($"P6L{Guid.NewGuid():N}"[..14]), Name("P6 limited year reader"));
        db.Roles.Add(limitedRole);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(limitedRole.Id, "Document.View"));
        db.RolePermissions.Add(new RolePermission(limitedRole.Id, "Calculation.View"));
        db.ResourceGrants.Add(new ResourceGrant(limitedRole.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Write));
        db.ResourceGrants.Add(new ResourceGrant(limitedRole.Id, ResourceKind.Column, doc.ColumnDefIds[1], GrantLevel.Read, isDeny: true));
        db.RoleAssignments.Add(new RoleAssignment(limitedRole.Id, limited.Id, principalSid: null));
        await db.SaveChangesAsync().ConfigureAwait(false);

        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0])
            .Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id}, {Period}, {doc.DocumentId},
                    {rowKey}, {Output}, CAST(7.5 AS decimal(34,16)), {unit}, {doc.TableInstanceId})
            """).ConfigureAwait(false);

        return new Scenario(doc, userName, limitedName, binding.Id, run.Id);
    }

    /// <summary>Архівація так, як її виконує система (див. <c>ArchiveCalcSnapshotTests.ArchiveAsync</c>).</summary>
    private async Task ArchiveAsync(int projectId)
    {
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {Period});
            """).ConfigureAwait(false);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};")
            .ConfigureAwait(false);
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
