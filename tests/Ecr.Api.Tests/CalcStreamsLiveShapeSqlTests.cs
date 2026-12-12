using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Adapters.PiAf;
using Ecr.Application;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ fx-calc-streams-live-ready (AC-4): вісім потоків каталогу з ФОРМОЮ справжнього (UNION авто/добових/ручних вʼюх із
/// фільтрами рідини й потоку та псевдонімом ID, добові з ключем зʼєднання, слоти, два довідкові) → <c>apply-streams.sql</c>
/// (Shadow, привʼязка до проєкту з каталогу) → справжній синк → справжній прогін → паритет із фікстурою legacy (місяць —
/// за <c>StartTime</c>). Фейковий PI — схема SQL Server, у якій ЗБЕРЕЖЕНІ у визначенні потоку запити виконуються як є
/// (<c>[Master].[Category].</c> → тестова схема, <c>INSTR</c> → <c>CHARINDEX</c>); іменовані параметри перевіряє справжній
/// <see cref="PiSqlClientDataSource.Positional"/>.
/// </summary>
/// <remarks>
/// Мутації (докази): звірка за сирою вʼюхою сутності (ViewQuery) замість запиту потоку — червоніє синк (у вʼюсі немає EFID) і
/// повторний синк (ручні події «зникли»); Shadow, що пише під кодом старого суб'єкта, — червоніє «старий не чіпано»; дата
/// рядка за EndTime — червоніє межова подія 31.10 → 01.11 у паритеті.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CalcStreamsLiveShapeSqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 11, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Фікстура legacy: потік → період → «ключ рядка|результат Y».</summary>
    private static readonly Dictionary<string, Dictionary<int, string[]>> Legacy = new(StringComparer.Ordinal)
    {
        ["INT_SG"] = new() { [202610] = ["A1|20", "A2|8"], [202611] = ["D1|10", "M1|14"] },   // A2: 31.10 22:00 → 01.11 01:00 — жовтень
        ["INT_FG"] = new() { [202610] = ["M2|16", "MD1|18"], [202611] = ["A3|12"] },
        ["INT_FG_N2"] = new() { [202611] = ["A4|6"] },
        ["CONT_SG"] = new() { [202610] = ["R1;Island_Sour|4", "R1;Onshore_Sour|2"], [202611] = ["R2;Island_Sour|8"] },
        ["CONT_FG"] = new() { [202610] = ["R1;HP_Purge|6"], [202611] = ["R2;HP_Pilot|12", "R2;HP_Purge|10"] },
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-4")]
    public async Task Вісім_потоків_каталогу_синк_прогін_і_паритет_з_legacy_за_місяцем_StartTime()
    {
        var f = await ArrangeAsync();
        try
        {
            // AC-3: Shadow — старий INT_SG (не потік) не чіпається, потік пишеться тіньовим INT_SG_PI; решта — під своїми кодами.
            var applied = await ApplyCatalogAsync(f);
            Assert.Equal(8, applied.Count);
            Assert.All(applied.Values, a => Assert.Equal("Inserted", a.Action));
            Assert.True(applied.ContainsKey(f.Code("INT_SG") + "_PI"));

            var ids = await SubjectIdsAsync(f);
            var results = new Dictionary<string, Dictionary<int, string[]>>(StringComparer.Ordinal);
            var stored = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (name, id) in ids)
            {
                var sync = await SyncAsync(f, id);
                Assert.Equal(0, sync.RowsDeleted);
                stored[name] = sync.RowsUpserted;
                results[name] = [];
                foreach (var period in sync.EnqueuedPeriods)
                {
                    _ = await RunAsync(f, id, period);
                    results[name][period] = await ResultsAsync(f, id, period);
                }
            }

            // Паритет: кожен розрахунковий потік — ті самі рядки й значення за тими самими місяцями, що й legacy.
            foreach (var (name, expected) in Legacy)
            {
                Assert.Equal(expected.Keys.Order(), results[name].Keys.Order());
                foreach (var (period, rows) in expected)
                {
                    Assert.Equal(rows.Order(StringComparer.Ordinal), results[name][period]);
                }
            }

            // Слоти: дата рядка — зі слота Date (T2 о 05:00 01.11 несе день 31.10 — жовтень); слот без роздільника відкинуто.
            Assert.Equal([202610], results["TOX"].Keys);
            Assert.Equal(["12", "6", "9"], results["TOX"][202610].Select(r => r[(r.IndexOf('|', StringComparison.Ordinal) + 1)..]).Order(StringComparer.Ordinal));

            // Довідкові потоки: рядки збережено, прогону немає.
            Assert.Equal((2, 0), (stored["TOX_LIMIT_T"], results["TOX_LIMIT_T"].Count));
            Assert.Equal((1, 0), (stored["TOX_LIMIT_GS"], results["TOX_LIMIT_GS"].Count));

            // Старий INT_SG не чіпано: запит, не потік, жодного рядка й результату.
            await using (var db = f.Builder.CreateContext())
            {
                var legacy = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == f.Code("INT_SG"));
                Assert.Equal((LegacyQuery, (int?)null), (legacy.SourceQuery, legacy.SourceEntityId));
                Assert.False(await db.CalcSubjectSourceRows.AnyAsync(r => r.CalcSubjectId == legacy.Id));
                Assert.False(await db.CalculationResults.AnyAsync(r => r.CalcSubjectId == legacy.Id));
            }

            // ✎ огляд #1118 MED: тіньовий INT_SG_PI має результати, але НЕ потрапляє ні у звітну вʼюху факелів, ні в експорт,
            // ні в рядки rpt.v_CalcSubjectRow, ні у вʼюху rpt.cs_, ні в перелік джерел звітних наборів; сусід INT_FG — потрапляє.
            await AssertShadowHiddenAsync(f, ids["INT_SG"], ids["INT_FG"]);

            // AC-2: повторний синк нічого не видаляє (ручні й добові події — у тому самому запиті звірки); зникла ручна подія —
            // видаляється, її відкритий місяць знову в черзі.
            var shadow = ids["INT_SG"];
            Assert.Equal(0, (await SyncAsync(f, shadow)).RowsDeleted);
            await ExecAsync(f, $"DELETE FROM [{f.Schema}].[Evt_Manual_V] WHERE ID = N'M1';");
            var after = await SyncAsync(f, shadow);
            Assert.Equal((1, 0), (after.RowsDeleted, after.SkippedDeletes));
            Assert.Equal([202611], after.EnqueuedPeriods);
        }
        finally
        {
            await DropSchemaAsync(f);
        }
    }

    private static readonly string[] EventViews = ["Evt_Auto_V", "Evt_Auto_Day_V", "Evt_Manual_V", "Evt_Manual_Day_V"];
    private static readonly string[] OtherViews = ["Daily_V", "Tox_V", "Tox_Limit_t_V", "Tox_Limit_gs_V"];
    private static readonly string[] EntityViews = ["Evt_Auto_V", "Daily_V", "Tox_V", "Tox_Limit_t_V", "Tox_Limit_gs_V"];
    private static readonly string[] StreamNames = ["INT_SG", "INT_FG", "INT_FG_N2", "CONT_SG", "CONT_FG", "TOX", "TOX_LIMIT_T", "TOX_LIMIT_GS"];

    private async Task AssertShadowHiddenAsync(Fixture f, int shadowId, int neighbourId)
    {
        await using var db = f.Builder.CreateContext();
        var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
        Assert.True((await store.FindAsync(shadowId, default))!.IsShadow);
        Assert.False((await store.FindAsync(neighbourId, default))!.IsShadow);
        Assert.True(await db.CalculationResults.AnyAsync(r => r.CalcSubjectId == shadowId));   // результати тіні є — сховано саме звітом

        foreach (var period in new[] { 202610, 202611 })
        {
            var export = await store.ReadExportAsync(period, null, 10_000, default);
            Assert.DoesNotContain(export, r => r.SubjectCode == f.Code("INT_SG") + "_PI");
            Assert.Empty(await store.ReadExportAsync(period, shadowId, 10_000, default));
            Assert.Contains(export, r => r.SubjectCode == f.Code("INT_FG"));
        }

        Assert.Equal((0, true, 0, true), (
            await CountAsync($"SELECT COUNT(*) FROM rpt.v_FlaringResults WHERE CalcSubjectId = {shadowId}"),
            await CountAsync($"SELECT COUNT(*) FROM rpt.v_FlaringResults WHERE CalcSubjectId = {neighbourId}") > 0,
            await CountAsync($"SELECT COUNT(*) FROM rpt.v_CalcSubjectRow WHERE CalcSubjectId = {shadowId}"),
            await CountAsync($"SELECT COUNT(*) FROM rpt.v_CalcSubjectRow WHERE CalcSubjectId = {neighbourId}") > 0));
        Assert.Equal((0, 1), (
            await CountAsync($"SELECT COUNT(*) FROM sys.views WHERE [object_id] = OBJECT_ID(N'rpt.' + QUOTENAME(rpt.fn_SafeViewName(N'cs_{f.Code("INT_SG")}_PI')))"),
            await CountAsync($"SELECT COUNT(*) FROM sys.views WHERE [object_id] = OBJECT_ID(N'rpt.' + QUOTENAME(rpt.fn_SafeViewName(N'cs_{f.Code("INT_FG")}')))")));

        var datasets = new ReportDatasetStore(db);
        var listed = (await datasets.CalcSubjectsAsync(default)).Select(s => s.Code).ToList();
        Assert.DoesNotContain(f.Code("INT_SG") + "_PI", listed);
        Assert.Contains(f.Code("INT_FG"), listed);
        Assert.Empty(await datasets.CalcSubjectDetailsAsync([f.Code("INT_SG") + "_PI"], default));
    }

    private async Task<int> CountAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private const string LegacyQuery = "SELECT 1 AS EFID WHERE @PeriodStart < @PeriodEnd";

    private sealed record Fixture(TestDocumentBuilder Builder, string Tag, string Schema, string SourceCode, string ProjectCode)
    {
        public string Code(string name) => $"{name}_{Tag}";
    }

    private async Task<Fixture> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var projectId = (await builder.BuildAsync(periodKey: 202610, columnCount: 1, rowCount: 1)).ProjectId;
        string projectCode;
        await using (var db = builder.CreateContext())
        {
            projectCode = await db.Projects.Where(p => p.Id == projectId).Select(p => p.Code).SingleAsync();
            var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            var source = new DataSource(EcrCode.Create("LS_" + tag), Name("live-shape pi"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            await db.SaveChangesAsync();
            foreach (var view in EntityViews)
            {
                db.SourceEntities.Add(new SourceEntity(source.Id, view, RegistrySourceKind.External, SourceEntityKind.TemplateView));
            }

            var evt = await MethodologyAsync(db, "M_EVT_" + tag, "row.Total * 2", unitId);
            _ = await MethodologyAsync(db, "M_TOX_" + tag, "row.Volume * 3", unitId);

            // Старий суб'єкт із кодом потоку каталогу (запит на кожен прогін) — як живі FLERT_* 11–15.
            db.CalcSubjects.Add(new CalcSubject($"INT_SG_{tag}", "legacy", source.Id, LegacyQuery, "EFID", "EndTime", evt, CalcSubjectGrain.Event));
            await db.SaveChangesAsync();
        }

        var f = new Fixture(builder, tag, "fpi_" + tag.ToLowerInvariant(), "LS_" + tag, projectCode);
        await CreateFakePiAsync(f);
        return f;
    }

    private static async Task<int> MethodologyAsync(EcrDbContext db, string code, string formula, int unitId)
    {
        var methodology = new Methodology(EcrCode.Create(code), Name(code));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var text = $"rows from FLERT;\noutput Y: kg = {formula};";
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(2025, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        var output = new MethodologyOutput(version.Id, EcrCode.Create("Y"), unitId, 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);
        await db.SaveChangesAsync();
        return methodology.Id;
    }

    /// <summary>Вʼюхи «PI» — таблиці тестової схеми з даними, на яких legacy дав фікстуру <see cref="Legacy"/>.</summary>
    private Task CreateFakePiAsync(Fixture f)
    {
        var s = f.Schema;
        var events = string.Concat(EventViews.Select(v =>
            $"CREATE TABLE [{s}].[{v}] (ID nvarchar(20) NOT NULL, Location nvarchar(50) NULL, StartTime datetime2(0) NOT NULL, EndTime datetime2(0) NULL, "
            + "Modified datetime2(0) NOT NULL, FluidDepressurized nvarchar(50) NULL, Stream nvarchar(50) NULL, AdjustedV decimal(18,4) NULL);\n"));
        return ExecAsync(f, $"""
            EXEC (N'CREATE SCHEMA [{s}]');
            {events}
            CREATE TABLE [{s}].[Daily_V] (ID nvarchar(20) NOT NULL, StartTime datetime2(0) NOT NULL, Modified datetime2(0) NOT NULL,
                Onshore_Sour decimal(18,4) NULL, Island_Sour decimal(18,4) NULL, HP_Purge decimal(18,4) NULL, HP_Pilot decimal(18,4) NULL);
            CREATE TABLE [{s}].[Tox_V] (ID nvarchar(20) NOT NULL, Time datetime2(0) NOT NULL, Modified datetime2(0) NOT NULL,
                A0010 nvarchar(100) NULL, A0020 nvarchar(100) NULL);
            CREATE TABLE [{s}].[Tox_Limit_t_V] (Name nvarchar(50) NOT NULL, Time datetime2(0) NOT NULL, Total decimal(18,4) NULL, Train nvarchar(20) NULL);
            CREATE TABLE [{s}].[Tox_Limit_gs_V] (Name nvarchar(50) NOT NULL, Time datetime2(0) NOT NULL, Total decimal(18,4) NULL, Train nvarchar(20) NULL);

            INSERT INTO [{s}].[Evt_Auto_V] VALUES
              (N'A1', N'Onshore', '2026-10-05T10:00:00', '2026-10-05T11:00:00', '2026-10-05T12:00:00', N'sour gas', N'Flare', 10),
              (N'A2', N'Onshore', '2026-10-31T22:00:00', '2026-11-01T01:00:00', '2026-11-01T02:00:00', N'sour gas', N'Flare', 4),
              (N'A3', N'A Island', '2026-11-03T10:00:00', '2026-11-03T11:00:00', '2026-11-03T12:00:00', N'fuel gas', N'Flare', 6),
              (N'A4', N'A Island', '2026-11-04T10:00:00', '2026-11-04T11:00:00', '2026-11-04T12:00:00', N'gas', N'Nitrogen', 3),
              (N'A5', N'Onshore', '2026-11-06T10:00:00', NULL, '2026-11-06T12:00:00', N'sour gas', N'Flare', 99);
            INSERT INTO [{s}].[Evt_Auto_Day_V] VALUES
              (N'D1', N'Onshore', '2026-11-10T00:00:00', '2026-11-11T00:00:00', '2026-11-11T01:00:00', N'sour gas', N'Flare', 5);
            INSERT INTO [{s}].[Evt_Manual_V] VALUES
              (N'M1', N'D Island', '2026-11-12T08:00:00', '2026-11-12T09:00:00', '2026-11-12T10:00:00', N'sour', N'Flare', 7),
              (N'M2', N'D Island', '2026-10-20T08:00:00', '2026-10-20T09:00:00', '2026-10-20T10:00:00', N'fuel gas', N'Flare', 8);
            INSERT INTO [{s}].[Evt_Manual_Day_V] VALUES
              (N'MD1', N'A Island', '2026-10-22T00:00:00', '2026-10-23T00:00:00', '2026-10-23T01:00:00', N'gas', NULL, 9);
            INSERT INTO [{s}].[Daily_V] VALUES
              (N'R1', '2026-10-30T00:00:00', '2026-10-31T00:00:00', 1, 2, 3, NULL),
              (N'R2', '2026-11-02T00:00:00', '2026-11-03T00:00:00', NULL, 4, 5, 6);
            INSERT INTO [{s}].[Tox_V] VALUES
              (N'T1', '2026-10-15T05:00:00', '2026-10-15T06:00:00', N'T1;2026-10-14;2', N'T2;2026-10-14;3'),
              (N'T2', '2026-11-01T05:00:00', '2026-11-01T06:00:00', N'T1;2026-10-31;4', N'nosep');
            INSERT INTO [{s}].[Tox_Limit_t_V] VALUES (N'EF1', '2026-10-01T00:00:00', 100, N'T1'), (N'EF1', '2026-10-01T00:00:00', 120, N'T2');
            INSERT INTO [{s}].[Tox_Limit_gs_V] VALUES (N'EF2', '2026-10-01T00:00:00', 50, N'T1');
            """);
    }

    private async Task DropSchemaAsync(Fixture f)
    {
        var tables = EventViews.Concat(OtherViews);
        await ExecAsync(f, string.Concat(tables.Select(t => $"DROP TABLE IF EXISTS [{f.Schema}].[{t}];\n")) + $"IF SCHEMA_ID(N'{f.Schema}') IS NOT NULL EXEC (N'DROP SCHEMA [{f.Schema}]');");
    }

    private async Task ExecAsync(Fixture f, string text)
    {
        _ = f;
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// ✎ integ-pi-sync-own-query: усі вісім запитів каталогу робочої форми аналізатор визнає ділимими — синк читає їх помісячно
    /// (інакше два-три прив'язані роки впираються в стелю рядків). Паритет помісячного читання з legacy — тест вище.
    /// </summary>
    /// <remarks>Мутація: аналізатор відхиляє дужки з OR чи псевдонім ID — червоніє відповідний потік із причиною.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-1")]
    public async Task Запити_каталогу_робочої_форми_ділимі_помісячно()
    {
        using var catalog = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tests", "Ecr.Api.Tests", "CalcStreams", "live-shape-streams.json")));
        var streams = catalog.RootElement.GetProperty("streams").EnumerateArray().ToList();

        Assert.Equal(8, streams.Count);
        Assert.All(streams, stream =>
        {
            var verdict = SourceQuerySplit.Analyze(stream.GetProperty("query").GetString(), stream.GetProperty("rangeColumn").GetString());
            Assert.True(verdict.IsSplittable, stream.GetProperty("code").GetString() + ": " + verdict.Reason);
        });
    }

    private async Task<Dictionary<string, (string Action, string Message)>> ApplyCatalogAsync(Fixture f)
    {
        var catalog = (await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tests", "Ecr.Api.Tests", "CalcStreams", "live-shape-streams.json")))
            .Replace("__TAG", "_" + f.Tag, StringComparison.Ordinal)
            .Replace("__SOURCE__", f.SourceCode, StringComparison.Ordinal)
            .Replace("__PROJECT__", f.ProjectCode, StringComparison.Ordinal);
        var script = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "tools", "calc-streams", "apply-streams.sql"));
        var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(script, connection) { CommandTimeout = 120 };
        command.Parameters.Add(new SqlParameter("@Catalog", SqlDbType.NVarChar, -1) { Value = catalog });
        command.Parameters.Add(new SqlParameter("@Mode", SqlDbType.NVarChar, 16) { Value = "Shadow" });
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = (reader.GetString(2), reader.IsDBNull(3) ? string.Empty : reader.GetString(3));
        }

        return result;
    }

    /// <summary>Імена потоків фікстури → Id цілі запису (тіньовий для INT_SG).</summary>
    private static async Task<Dictionary<string, int>> SubjectIdsAsync(Fixture f)
    {
        var names = StreamNames;
        await using var db = f.Builder.CreateContext();
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var code = name == "INT_SG" ? f.Code(name) + "_PI" : f.Code(name);
            var subject = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Code == code);
            Assert.NotNull(subject.SourceEntityId);
            Assert.True(await db.CalcSubjectProjects.AnyAsync(l => l.CalcSubjectId == subject.Id));   // AC-3: привʼязано з каталогу
            result[name] = subject.Id;
        }

        return result;
    }

    private async Task<CalcSubjectSyncResult> SyncAsync(Fixture f, int subjectId)
    {
        await using var provider = Provider(f);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CalcSubjectSyncHandler>().SyncAsync(subjectId, 7, CancellationToken.None);
    }

    private async Task<CalcSubjectRunResult> RunAsync(Fixture f, int subjectId, int periodKey)
    {
        await using var provider = Provider(f);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>().RunAsync(subjectId, periodKey, 7, CancellationToken.None);
    }

    private static async Task<string[]> ResultsAsync(Fixture f, int subjectId, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var rows = await new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now))).ReadResultsAsync(subjectId, periodKey, 100, default);
        return [.. rows.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.SourceRowKey}|{r.Value:0.####}")).Order(StringComparer.Ordinal)];
    }

    private ServiceProvider Provider(Fixture f)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();
        var pi = new SqlServerFakePi(sql.ConnectionString, f.Schema);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton<ICurrentUser>(Substitute.For<ICurrentUser>());
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        services.AddSingleton<IExternalTableSource>(pi);
        services.AddSingleton<IExternalEventIdSource>(pi);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Корінь репозиторію (Ecr.sln) не знайдено.");
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>
    /// «PI» на SQL Server: виконує текст запиту потоку (ключ налаштувань → запит із визначення → типовий запит вʼюхи) у тестовій
    /// схемі. RTQP-діалект зводиться до T-SQL лише там, де він відрізняється: <c>[Master].[Category].</c> і <c>INSTR(x, s, 1, 1)</c>.
    /// </summary>
    private sealed partial class SqlServerFakePi(string connectionString, string schema) : IExternalTableSource, IExternalEventIdSource
    {
        public ExternalTransport Transport => ExternalTransport.Sql;

        public string DefaultRangeColumn => PiSqlClientDataSource.StartTimeColumn;

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public async Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
        {
            var text = PiSqlClientDataSource.RequireSelectOnly(fallbackQuery ?? throw new InvalidOperationException($"no query for {queryKey}"));
            _ = PiSqlClientDataSource.Positional(text, parameters);   // той самий набір параметрів, що прийняв би адаптер PI
            var sqlText = Instr().Replace(text.Replace("[Master].[Category].", $"[{schema}].", StringComparison.Ordinal), "CHARINDEX($2, $1)");
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand(sqlText, connection);
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue("@" + name, value ?? DBNull.Value);
            }

            await using var reader = await command.ExecuteReaderAsync(ct);
            return await PiSqlClientDataSource.ReadTableRowsAsync(reader, maxRows, ct);
        }

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn)
            => PiSqlClientDataSource.ViewRowsQuery(view, rangeColumn, modifiedColumn);

        [GeneratedRegex(@"INSTR\(\s*(\w+)\s*,\s*(N'[^']*')\s*,\s*1\s*,\s*1\s*\)", RegexOptions.CultureInvariant, 1000)]
        private static partial Regex Instr();
    }
}
