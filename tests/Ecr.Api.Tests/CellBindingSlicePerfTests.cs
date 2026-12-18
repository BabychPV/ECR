using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ D-603 (вимога людини 18.12: «максимально продуктивне на тисячі документів»): зріз таблиці одного документа з 60
/// PI-комірками (5 рядків × 12 колонок, усі зі збереженим значенням PI) і PATCH ручного значення / повернення до PI для
/// 10 PI-комірок — коли в базі 1, 500, 2 000 і 5 000 документів того самого шаблону (у кожного — ті самі 60 значень PI і
/// 60 комірок). Число звернень до SQL не має залежати від кількості документів.
/// </summary>
/// <remarks>
/// <para>
/// Справжній хост, SQL Server, лічильник УСІХ команд SqlClient лише в потоці заміру (як
/// <see cref="CellSourceOverrideHttpFlowTests"/>). Документи додаються наростаючим підсумком трьома
/// <c>INSERT … SELECT</c>; після кожного кроку — розігрів (зріз, ручне й повернення), далі заміри. Час — медіана п'яти
/// теплих викликів, у вивід, без порогів. Власна база (<c>_d603slice</c>), видаляється наприкінці.
/// </para>
/// <para>
/// ⚠ Колонки — звичайні числові (C2..C13), як у <see cref="CellSourceOverrideHttpFlowTests"/>: зріз і PATCH для PI-комірки
/// не розрізняють місячну колонку й звичайну (вид колонки важить лише синку), а місячна колонка в місячному проєкті
/// маршрутизує комірку в період-власник (Q-17) — інший вимір.
/// </para>
/// <para>
/// Опційний: без <c>ECR_PERF_D603=1</c> тест нічого не робить (храповик «звернення зрізу й PATCH не ростуть з кількістю
/// прив'язаних комірок» — <see cref="CellSourceOverrideHttpFlowTests"/>). Числа — <c>docs/build/perf/D603-cell-binding-perf.md</c>.
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Decision", "D-603")]
[Trait("Perf", "D603-Slice")]
public sealed class CellBindingSlicePerfTests(ITestOutputHelper output)
{
    private const string Password = "Cell-Source-D603-Perf!";
    private const decimal StoredPi = 42.5m;
    private const int Rows = 5;
    private const int Columns = 12;
    private const int Repeats = 5;

    private static readonly TimeZoneInfo SiteZone = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    /// <summary>10 PI-комірок PATCH: рядки 1–2 × перші п'ять прив'язаних колонок.</summary>
    private static readonly (int Row, int Column)[] Patched =
        [.. from r in Enumerable.Range(0, 2) from c in Enumerable.Range(0, 5) select (r, c)];

    [Fact]
    public async Task Зріз_і_PATCH_PI_комірок_не_ростуть_з_кількістю_документів()
    {
        if (Sizes() is not { } sizes)
        {
            return;
        }

        var database = SqlServerFixture.WithOwnDatabase("_d603slice");
        await database.InitializeAsync().ConfigureAwait(true);
        try
        {
            await MeasureAsync(database, sizes).ConfigureAwait(true);
        }
        finally
        {
            await database.DisposeAsync().ConfigureAwait(true);
            await DropAsync(database).ConfigureAwait(true);
        }
    }

    /// <summary>Власна база — геть (фікстура власні бази не видаляє).</summary>
    private static async Task DropAsync(SqlServerFixture database)
    {
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(database.ConnectionString) { InitialCatalog = "master", Pooling = false };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"IF DB_ID(N'{database.DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{database.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database.DatabaseName}]; END";
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static int[]? Sizes()
    {
        var value = Environment.GetEnvironmentVariable("ECR_PERF_D603");
        if (string.IsNullOrWhiteSpace(value) || value == "0")
        {
            return null;
        }

        return value == "1"
            ? [1, 500, 2000, 5000]
            : [1, .. value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => int.Parse(v.Trim(), CultureInfo.InvariantCulture))];
    }

    private async Task MeasureAsync(SqlServerFixture database, int[] sizes)
    {
        var s = await ArrangeAsync(database).ConfigureAwait(true);
        var user = await NewUserAsync(s).ConfigureAwait(true);

        using var app = new EcrApiFactory(database, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(5))
        {
            LayoutRegistry = EmptyLayoutRegistry.Instance,
        };
        app.Server.PreserveExecutionContext = true;
        using var client = await SignInAsync(app, user).ConfigureAwait(true);
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });

        async Task<(int Commands, double Ms)> MeasureOnceAsync(Func<Task> call)
        {
            counter.Tally.Reset();
            var flag = new StrongBox<bool>(true);
            Measuring.Value = flag;
            var clock = Stopwatch.StartNew();
            try
            {
                await call().ConfigureAwait(false);
            }
            finally
            {
                clock.Stop();
                flag.Value = false;
                Measuring.Value = null;
            }

            counter.AssertObserved();
            return (counter.Tally.Snapshot().Total, clock.Elapsed.TotalMilliseconds);
        }

        var results = new List<SliceResult>();
        var documents = 1;
        foreach (var target in sizes)
        {
            var seed = Stopwatch.StartNew();
            await CloneDocumentsAsync(s, target - documents).ConfigureAwait(true);
            seed.Stop();
            documents = target;

            // Розігрів після заливки: зріз, ручне 10 і повернення 10.
            await SliceAsync(app, client, s).ConfigureAwait(true);
            await PatchAsync(app, client, s, "warm").ConfigureAwait(true);
            await PatchAsync(app, client, s, null).ConfigureAwait(true);

            var slices = new List<(int Commands, double Ms)>();
            var overrides = new List<(int Commands, double Ms)>();
            var restores = new List<(int Commands, double Ms)>();
            for (var i = 0; i < Repeats; i++)
            {
                slices.Add(await MeasureOnceAsync(() => SliceAsync(app, client, s)).ConfigureAwait(true));
                overrides.Add(await MeasureOnceAsync(() => PatchAsync(app, client, s, $"perf {i}")).ConfigureAwait(true));
                restores.Add(await MeasureOnceAsync(() => PatchAsync(app, client, s, null)).ConfigureAwait(true));
            }

            await PatchAsync(app, client, s, "manual slice").ConfigureAwait(true);
            var sliceManual = await MeasureOnceAsync(() => SliceAsync(app, client, s)).ConfigureAwait(true);
            await PatchAsync(app, client, s, null).ConfigureAwait(true);

            results.Add(new SliceResult(target, seed.ElapsedMilliseconds, Summary(slices), Summary(overrides), Summary(restores), sliceManual));
        }

        output.WriteLine("N | seed ms | slice cmds | slice ms (median) | slice 10 manual cmds | override 10 cmds | override ms | restore 10 cmds | restore ms");
        foreach (var r in results)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Documents} | {r.SeedMs} | {r.Slice.Commands} | {r.Slice.Ms:0.0} | {r.SliceManual.Commands} | "
                + $"{r.Override.Commands} | {r.Override.Ms:0.0} | {r.Restore.Commands} | {r.Restore.Ms:0.0}"));
        }

        // Після останнього повернення у всіх 10 комірках — збережене значення PI.
        foreach (var (row, column) in Patched)
        {
            Assert.Equal(StoredPi, await StoredAsync(s, s.RowKeys[row], s.ColumnIds[column]).ConfigureAwait(true));
        }

        // ⛔ Сталість: зріз, ручне 10 і повернення 10 — те саме число звернень на будь-якому N.
        Assert.True(results.Select(r => r.Slice.Commands).Distinct().Count() == 1, Table(results, r => r.Slice.Commands));
        Assert.True(results.Select(r => r.SliceManual.Commands).Distinct().Count() == 1, Table(results, r => r.SliceManual.Commands));
        Assert.True(results.Select(r => r.Override.Commands).Distinct().Count() == 1, Table(results, r => r.Override.Commands));
        Assert.True(results.Select(r => r.Restore.Commands).Distinct().Count() == 1, Table(results, r => r.Restore.Commands));
    }

    private static string Table(List<SliceResult> results, Func<SliceResult, int> pick)
        => string.Join(", ", results.Select(r => $"N={r.Documents}: {pick(r)}"));

    /// <summary>Звернення — стале між повторами (інакше — максимум, щоб не сховати зростання), час — медіана.</summary>
    private static (int Commands, double Ms) Summary(List<(int Commands, double Ms)> runs)
    {
        var ms = runs.Select(r => r.Ms).Order().ToList();
        return (runs.Max(r => r.Commands), ms[ms.Count / 2]);
    }

    private sealed record SliceResult(
        int Documents, long SeedMs, (int Commands, double Ms) Slice, (int Commands, double Ms) Override,
        (int Commands, double Ms) Restore, (int Commands, double Ms) SliceManual);

    private sealed record Scenario(
        string ConnectionString, TestDocumentBuilder Builder, TestDocument Document, int PeriodKey, IReadOnlyList<int> ColumnIds,
        IReadOnlyList<string> ColumnCodes, IReadOnlyList<string> RowKeys);

    // ---------------------------------------------------------------- HTTP

    /// <summary>Ручне значення (з причиною) або повернення до PI (<paramref name="reason"/> = <c>null</c>) для 10 комірок.</summary>
    private static async Task PatchAsync(EcrApiFactory app, HttpClient client, Scenario s, string? reason)
    {
        var versions = await VersionsAsync(app, client, s).ConfigureAwait(false);
        var rows = Patched.GroupBy(p => p.Row).Select(g => new
        {
            rowKey = s.RowKeys[g.Key],
            baseVersion = versions[s.RowKeys[g.Key]],
            cells = g.Select(p => (object)new
            {
                columnCode = s.ColumnCodes[p.Column],
                value = reason is null ? null : ((p.Row * 10) + p.Column + 1).ToString(CultureInfo.InvariantCulture),
                overrideReason = reason,
            }).ToArray(),
        }).ToArray();

        using var response = await client.PatchAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/cells", UriKind.Relative),
            new { tableInstanceId = s.Document.TableInstanceId, periodKey = s.PeriodKey, origin = "UserEdit", rows })
            .ConfigureAwait(false);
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
            return JsonDocument.Parse(await SliceAsync(app, client, s).ConfigureAwait(false)).RootElement
                .GetProperty("rows").EnumerateArray()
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
    {
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Document.DocumentId}/tables/{s.Document.TableInstanceId}", UriKind.Relative)).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}\n{body}\n{app.ErrorsText}");
        return body;
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"Вхід {userName}: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    // ---------------------------------------------------------------- стенд

    private static async Task<decimal?> StoredAsync(Scenario s, string rowKey, int columnId)
    {
        await using var db = s.Builder.CreateContext();
        return await (
                from c in db.CellValues.AsNoTracking()
                join r in db.TableRows.AsNoTracking() on new { c.PeriodKeyValue, Id = c.TableRowId } equals new { r.PeriodKeyValue, r.Id }
                where c.PeriodKeyValue == s.PeriodKey && c.ColumnDefId == columnId && r.RowKeyValue == rowKey
                      && r.TableInstanceId == s.Document.TableInstanceId
                select c.ValueNumeric)
            .SingleOrDefaultAsync().ConfigureAwait(false);
    }

    private static async Task<string> NewUserAsync(Scenario s)
    {
        var name = $"d603p_{Guid.NewGuid():N}"[..20];
        await using var db = s.Builder.CreateContext();
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(
            EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "D-603 perf" }));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        foreach (var permission in new[] { "Document.View", EditRules.OverrideFormulaPermission })
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Document.ProjectId, GrantLevel.Write));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    /// <summary>
    /// Поточний відкритий місяць; таблиця Mixed: C1 текст, C2..C13 — вхід. Усі 60 комірок C2..C13 прив'язано до PI (два
    /// «сирі» мапінги неактивної сутності), у кожної — збережене значення PI і таке саме значення в комірці.
    /// </summary>
    private static async Task<Scenario> ArrangeAsync(SqlServerFixture database)
    {
        var now = new SystemClock().UtcNow;
        var builder = new TestDocumentBuilder(database.ConnectionString);
        var siteToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, SiteZone));
        var periodKey = (siteToday.Year * 100) + siteToday.Month;
        var document = await builder.BuildAsync(periodKey, columnCount: Columns + 1, rowCount: Rows, rowMode: TableRowMode.Mixed)
            .ConfigureAwait(false);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = builder.CreateContext();
        var columnIds = document.ColumnDefIds.Skip(1).Take(Columns).ToList();
        var columnCodes = await db.ColumnDefs.AsNoTracking()
            .Where(c => columnIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.Code).ConfigureAwait(false);
        var rowKeys = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == periodKey && r.TableInstanceId == document.TableInstanceId)
            .OrderBy(r => r.Ordinal)
            .Select(r => r.RowKeyValue)
            .ToListAsync().ConfigureAwait(false);
        var authorId = await db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);

        // ⚠ Сутність НЕАКТИВНА (як `CellSourceBindingTestKit`): активна без збору фарбує `SourcesHealthCheck`.
        var source = new DataSource(
            EcrCode.Create($"PIP{tag}"), Name("D-603 perf"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var entity = new SourceEntity(source.Id, $"PipEnt{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var mapA = EntityFieldMap.ToColumn(entity.Id, $"FlareA_{tag}", columnIds[0]);
        var mapB = EntityFieldMap.ToColumn(entity.Id, $"FlareB_{tag}", columnIds[0]);
        db.EntityFieldMaps.AddRange(mapA, mapB);
        await db.SaveChangesAsync().ConfigureAwait(false);

        for (var r = 0; r < Rows; r++)
        {
            foreach (var columnId in columnIds)
            {
                db.CellSourceBindings.Add(CellSourceBinding.Create(
                    r < 3 ? mapA.Id : mapB.Id, document.TableDefId, columnId, rowKeys[r], AggregationKind.TimeWeightedAvg,
                    isStep: false, CellWindowSpec.CalendarMonth, allowManualOverride: true, authorId, now));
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

        var s = new Scenario(database.ConnectionString, builder, document, periodKey, columnIds, [.. columnIds.Select(id => columnCodes[id])], rowKeys);
        await FillInstancesAsync(s, document.TableInstanceId, document.TableInstanceId).ConfigureAwait(false);
        return s;
    }

    /// <summary>
    /// Ще <paramref name="count"/> документів проєкту: екземпляр тієї самої таблиці, ті самі рядки, 60 значень PI і 60
    /// комірок — <c>INSERT … SELECT</c> (Id екземплярів і рядків — діапазоном послідовностей, як <c>BulkCellLoader</c>).
    /// </summary>
    private static async Task CloneDocumentsAsync(Scenario s, int count)
    {
        if (count <= 0)
        {
            return;
        }

        var loader = new BulkCellLoader(s.ConnectionString, 1000);
        var firstInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", count, CancellationToken.None).ConfigureAwait(false);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", count * Rows, CancellationToken.None).ConfigureAwait(false);
        var prefix = $"P{Guid.NewGuid():N}"[..9];

        await using var db = s.Builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(@prefix, N'_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d
             CROSS JOIN (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
                           FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
             WHERE d.Id = @doc;

            WITH docs AS (
                SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) - 1 AS k
                  FROM doc.Document
                 WHERE ProjectId = @project AND BusinessKey LIKE @prefix + N'[_]%')
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT @pk, @firstInstance + k, Id, @tableDef, SYSUTCDATETIME(), SYSUTCDATETIME() FROM docs;

            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
            SELECT @pk, @firstRow + ((t.Id - @firstInstance) * @rows) + r.Ordinal - 1, t.Id, r.RowKey, r.RowDefId, r.Ordinal, SYSUTCDATETIME()
              FROM doc.TableInstance AS t
             CROSS JOIN doc.TableRow AS r
             WHERE t.PeriodKey = @pk AND t.Id BETWEEN @firstInstance AND @firstInstance + @count - 1
               AND r.PeriodKey = @pk AND r.TableInstanceId = @chainInstance;
            """,
            new SqlParameter("@prefix", prefix),
            new SqlParameter("@count", count),
            new SqlParameter("@doc", s.Document.DocumentId),
            new SqlParameter("@project", s.Document.ProjectId),
            new SqlParameter("@pk", s.PeriodKey),
            new SqlParameter("@firstInstance", firstInstance),
            new SqlParameter("@firstRow", firstRow),
            new SqlParameter("@rows", Rows),
            new SqlParameter("@tableDef", s.Document.TableDefId),
            new SqlParameter("@chainInstance", s.Document.TableInstanceId)).ConfigureAwait(false);

        await FillInstancesAsync(s, firstInstance, firstInstance + count - 1).ConfigureAwait(false);
    }

    /// <summary>Значення PI кожної прив'язки й таке саме число в комірці — для екземплярів у діапазоні Id.</summary>
    private static async Task FillInstancesAsync(Scenario s, long fromInstance, long toInstance)
    {
        await using var db = s.Builder.CreateContext();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO ext.CellSourceValue (BindingId, TableInstanceId, PeriodKey, Value, PercentGood, PointCount, WindowStartUtc, WindowEndUtc, FoldedAt)
            SELECT b.Id, t.Id, t.PeriodKey, @value, 100, 30, '2026-01-01', '2026-02-01', SYSUTCDATETIME()
              FROM doc.TableInstance AS t
              JOIN ext.CellSourceBinding AS b ON b.TableDefId = t.TableDefId
             WHERE t.PeriodKey = @pk AND t.TableDefId = @tableDef AND t.Id BETWEEN @from AND @to;

            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric)
            SELECT r.PeriodKey, r.Id, b.ColumnDefId, b.TableDefId, @value
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS t ON t.PeriodKey = r.PeriodKey AND t.Id = r.TableInstanceId
              JOIN ext.CellSourceBinding AS b ON b.TableDefId = t.TableDefId AND b.RowKey = r.RowKey
             WHERE r.PeriodKey = @pk AND t.TableDefId = @tableDef AND t.Id BETWEEN @from AND @to;
            """,
            new SqlParameter("@value", StoredPi),
            new SqlParameter("@pk", s.PeriodKey),
            new SqlParameter("@tableDef", s.Document.TableDefId),
            new SqlParameter("@from", fromInstance),
            new SqlParameter("@to", toInstance)).ConfigureAwait(false);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
