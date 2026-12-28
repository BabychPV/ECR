// tests/Ecr.Api.Tests/ArchivedTableSliceApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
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
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window етап 7, §10.4 / §7a #5 (P6b): зріз <c>GET /documents/{id}/tables/{instance}</c> перенесеного в архів
/// періоду читається безшовно — рядки, підписи й комірки (вхід і колонка <c>Calculated</c> зі ЗНІМКА) ті самі до
/// перенесення, після нього і після зміни прив'язки й перерахунку наживо; запис у той самий екземпляр — 403
/// <c>ProjectArchived</c>, і <c>arc.*</c> не змінюється. Вивантаження JSON (<see cref="DocumentDataExporter"/>) — так само. Справжній шлях: <c>arc.usp_ArchiveYear</c>, реальні сховища й доступ.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ До P6b екземпляр перенесеного року (лише в <c>arc.TableInstance</c>) <c>RowStore.ResolveTableInstancesAsync</c> не
/// знаходив — зріз давав 404, а запис — 404 замість відмови «проєкт архівовано».
/// </para>
/// <para>
/// ⚠ Порівнюються ключ, порядок, підпис і комірки рядків; <c>RowVersion</c> архівного рядка — сталий замінник (у
/// <c>arc.TableRow</c> версії немає), а ознаки редагування після архівації законно інші (§7a: лише «в архіві»).
/// </para>
/// <para>
/// ⚠ Свій далекий період 2048, повернення в гарячу схему — у <c>finally</c>; новий екземпляр застосунку після
/// перенесення (маркери знімка кешуються на 30 с).
/// </para>
/// <para>
/// Мутації (локально): резолв без архівного фолбеку — червоний (404); накладка без знімка — червоний (комірка
/// <c>Calculated</c> зникає після зміни прив'язки); вивантаження без знімка — червоний; відмова запису без архівної
/// гілки — червоний (<c>NoGrant</c> замість <c>ProjectArchived</c>).
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class ArchivedTableSliceApiTests(SqlServerFixture sql)
{
    private const string Password = "Archived-Table-Slice-P6b!";
    private const string Output = "OUT_P6B";
    private const int Period = 204801;
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §7a #5 (P6b)")]
    public async Task Зріз_перенесеного_періоду_той_самий_до_і_після_зміни_прив_язки_а_запис_відмовляє_ProjectArchived()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var archived = false;
        try
        {
            string hot;
            string hotExport;
            using (var app = new EcrApiFactory(sql))
            {
                hot = (await SliceAsync(app, s).ConfigureAwait(true)).Rows;
                hotExport = await ExportAsync(app, s).ConfigureAwait(true);
            }

            // Контроль: до перенесення є і вхід, і число колонки Calculated — інакше рівність нічого не доводила б.
            Assert.Contains("10.5", hot, StringComparison.Ordinal);
            Assert.Contains("7.5", hot, StringComparison.Ordinal);
            Assert.Contains("7.5", hotExport, StringComparison.Ordinal);

            await ArchiveAsync(s.Doc.ProjectId).ConfigureAwait(true);
            archived = true;
            var fingerprint = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None).ConfigureAwait(true);

            using (var app = new EcrApiFactory(sql))
            {
                var cold = await SliceAsync(app, s).ConfigureAwait(true);
                Assert.Equal(hot, cold.Rows);
                Assert.Equal(hotExport, await ExportAsync(app, s).ConfigureAwait(true));

                // Запис у перенесений екземпляр — наявна відмова «проєкт архівовано», не 404 і не 500.
                using (var client = await SignInAsync(app, s.UserName).ConfigureAwait(true))
                using (var patch = await PatchAsync(client, s, cold.RowVersion).ConfigureAwait(true))
                {
                    var body = await patch.Content.ReadAsStringAsync().ConfigureAwait(true);
                    Assert.True(patch.StatusCode == HttpStatusCode.Forbidden, $"{(int)patch.StatusCode}\n{body}\n{app.ErrorsText}");
                    var problem = JsonDocument.Parse(body).RootElement;
                    Assert.Equal("ECR-ACCS-0403", problem.GetProperty("errorCode").GetString());
                    Assert.Equal(nameof(EditDenyReason.ProjectArchived), problem.GetProperty("reason").GetString());
                }

                // Після перенесення наживо: прив'язку змінено й вимкнено, число перераховано, прогін замінено.
                await ExecuteAsync($"""
                    UPDATE cfg.CalculationBinding SET IsActive = 0, OutputCode = N'OUT_X' WHERE Id = {s.BindingId};
                    UPDATE calc.CalculationResult SET Value = 999 WHERE CalculationRunId = {s.RunId};
                    UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {s.RunId};
                    """).ConfigureAwait(true);

                Assert.Equal(hot, (await SliceAsync(app, s).ConfigureAwait(true)).Rows);
                Assert.Equal(hotExport, await ExportAsync(app, s).ConfigureAwait(true));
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

    private sealed record Scenario(TestDocument Doc, string UserName, int BindingId, long RunId, string RowKey, string InputCode);

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative),
            new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Рядки зрізу (ключ, порядок, підпис, комірки) текстом у порядку сітки і версія рядка 1.</summary>
    private static async Task<(string Rows, string RowVersion)> SliceAsync(EcrApiFactory app, Scenario s)
    {
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(false);
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/tables/{s.Doc.TableInstanceId.ToString(CultureInfo.InvariantCulture)}",
            UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}\n{text}\n{app.ErrorsText}");

        var rows = JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray().ToList();
        var version = rows.First(r => r.GetProperty("rowKey").GetString() == s.RowKey).GetProperty("rowVersion").GetString()!;
        return (string.Join('\n', rows.Select(r =>
            r.GetProperty("rowKey").GetString() + "|" + r.GetProperty("ordinal").GetRawText() + "|"
            + (r.TryGetProperty("label", out var label) ? label.GetRawText() : "") + "=" + r.GetProperty("cells").GetRawText())), version);
    }

    /// <summary>Вивантаження JSON документа за період (<see cref="DocumentDataExporter"/> з контейнера застосунку).</summary>
    private static async Task<string> ExportAsync(EcrApiFactory app, Scenario s)
    {
        using var scope = app.Services.CreateScope();
        var exporter = scope.ServiceProvider.GetRequiredService<DocumentDataExporter>();
        var bytes = await exporter
            .ExportAsync(s.Doc.DocumentId, Period, "json", includeFormulas: false, hiddenTables: null, hiddenColumns: null, CancellationToken.None)
            .ConfigureAwait(false);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, Scenario s, string rowVersion)
        => client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative),
            new
            {
                tableInstanceId = s.Doc.TableInstanceId,
                periodKey = Period,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKey,
                        baseVersion = rowVersion,
                        cells = new object[] { new { columnCode = s.InputCode, value = (object)"11.5" } },
                    },
                },
            });

    /// <summary>
    /// Документ 204801: вхід 10.5 у рядку 1, колонка <c>Calculated</c> «CALC» з прив'язкою <c>OUT_P6B</c>, актуальний
    /// прогін документа з числом 7.5 рядка 1; користувач із <c>Document.View</c> і грантом <c>Write</c> на проєкт.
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
        var methodology = new Methodology(EcrCode.Create($"P6B{tag}"), Name("P6b archived slice"));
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

        var userName = $"p6b{Guid.NewGuid():N}"[..20];
        var user = new User(userName, userName, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"P6W{Guid.NewGuid():N}"[..14]), Name("P6b archived slice writer"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Write));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
        await db.SaveChangesAsync().ConfigureAwait(false);

        var inputCode = await db.ColumnDefs.AsNoTracking().Where(c => c.Id == doc.ColumnDefIds[1])
            .Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == doc.RowIds[0])
            .Select(r => r.RowKeyValue).SingleAsync().ConfigureAwait(false);
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id}, {Period}, {doc.DocumentId},
                    {rowKey}, {Output}, CAST(7.5 AS decimal(34,16)), {unit}, {doc.TableInstanceId})
            """).ConfigureAwait(false);

        return new Scenario(doc, userName, binding.Id, run.Id, rowKey, inputCode);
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
