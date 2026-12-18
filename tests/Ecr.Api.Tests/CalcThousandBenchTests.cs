// tests/Ecr.Api.Tests/CalcThousandBenchTests.cs
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12, крок 0: еталонний замір A3 аудиту — N малих документів × M скриптових методологій,
/// поставлених разом через <c>ICalculationTrigger.RequestAsync</c> (той самий виклик, що PI-синхронізація й
/// матеріалізація) крізь справжній хост і справжню чергу Quartz (<c>Executor=InProcess</c>).
/// </summary>
/// <remarks>
/// <para>
/// Опційний (<c>Category=Bench</c>): без <c>ECR_PERF_CALC1000</c> тест нічого не робить, CI його не ганяє. Значення —
/// <c>1</c> (A3: 250 документів × 4 методології) або <c>N×M</c> (наприклад <c>1000x1</c> — сценарій E). Додаткові ключі
/// конфігурації хоста — <c>ECR_PERF_CALC1000_SETTINGS</c> (<c>ключ=значення;…</c>, наприклад
/// <c>Jobs:Recalculation:MaxConcurrent=16</c>) — ідуть у хост змінними оточення <c>ECR_…</c>. ✎ Режим черги в БД —
/// <c>Jobs:Queue:Mode=Database</c> (справжній <c>JobWorker</c> процесу Api, місця — <c>Jobs:Api:MaxConcurrency</c>, стеля —
/// <c>Jobs:Recalculation:MaxConcurrent</c>); рядок <c>job queue</c> виводу каже, який режим справді діяв.
/// </para>
/// <para>
/// Документ: одна таблиця, два рядки (<c>gas</c>, 10 і 5). Методологія: <c>rows … where</c> і три обчислення. Латентність —
/// від постановки до <c>FinishedAt</c> прогону документа. Лічильники SQL — різниці <c>sys.dm_os_performance_counters</c> і
/// <c>sys.dm_os_wait_stats</c> на весь сервер (під час заміру інших тестових процесів бути не повинно). Команди застосунку
/// — <see cref="SqlClientCommandCounter"/> без власних опитувань тесту. Власна база (<c>_calc1000</c>), видаляється.
/// Числа — <c>docs/build/perf/CALC-1000.md</c>.
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, "Bench")]
[Trait("Perf", "CALC-1000")]
public sealed class CalcThousandBenchTests(ITestOutputHelper output)
{
    private static readonly AsyncLocal<bool> Polling = new();
    private static readonly TimeZoneInfo SiteZone = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();

    [Fact]
    public async Task A3_тисяча_прогонів_методологій_разом()
    {
        if (Shape() is not { } shape)
        {
            return;
        }

        var settings = Settings();
        foreach (var (key, value) in settings)
        {
            Environment.SetEnvironmentVariable("ECR_" + key.Replace(":", "__", StringComparison.Ordinal), value);
        }

        var database = SqlServerFixture.WithOwnDatabase("_calc1000");
        await database.InitializeAsync().ConfigureAwait(true);
        try
        {
            await MeasureAsync(database, shape.Documents, shape.Methodologies, settings).ConfigureAwait(true);
        }
        finally
        {
            foreach (var (key, _) in settings)
            {
                Environment.SetEnvironmentVariable("ECR_" + key.Replace(":", "__", StringComparison.Ordinal), null);
            }

            await database.DisposeAsync().ConfigureAwait(true);
            await DropAsync(database).ConfigureAwait(true);
        }
    }

    private static (int Documents, int Methodologies)? Shape()
    {
        var value = Environment.GetEnvironmentVariable("ECR_PERF_CALC1000");
        if (string.IsNullOrWhiteSpace(value) || value == "0")
        {
            return null;
        }

        if (value == "1")
        {
            return (250, 4);
        }

        var parts = value.Split('x', 'X', '×');
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    private static List<(string Key, string Value)> Settings()
        => [.. (Environment.GetEnvironmentVariable("ECR_PERF_CALC1000_SETTINGS") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2)
            .Select(p => (p[0].Trim(), p[1].Trim()))];

    private async Task MeasureAsync(
        SqlServerFixture database, int documents, int methodologies, List<(string Key, string Value)> settings)
    {
        var s = await ArrangeAsync(database, methodologies).ConfigureAwait(true);
        await CloneDocumentsAsync(s, documents - 1).ConfigureAwait(true);
        var documentIds = await DocumentIdsAsync(s).ConfigureAwait(true);
        Assert.Equal(documents, documentIds.Count);

        using var app = new EcrApiFactory(database, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(5));
        using var counter = new SqlClientCommandCounter(new CommandTally(), _ => !Polling.Value);
        var clock = new SystemClock();

        // Розігрів: один документ до кінця (JIT, кеші метаданих, план) — поза заміром.
        var warmFrom = await MaxRunIdAsync(s).ConfigureAwait(true);
        await RequestAsync(app, [documentIds[0]], s.PeriodKey, clock).ConfigureAwait(true);
        await WaitAsync(s, warmFrom, 1, TimeSpan.FromMinutes(2)).ConfigureAwait(true);

        var before = await ServerCountersAsync(s).ConfigureAwait(true);
        var runFrom = await MaxRunIdAsync(s).ConfigureAwait(true);
        var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: false);
        var gcPauseBefore = GC.GetTotalPauseDuration();
        counter.Tally.Reset();

        var wall = Stopwatch.StartNew();
        var requested = await RequestAsync(app, documentIds, s.PeriodKey, clock).ConfigureAwait(true);
        var enqueueMs = wall.ElapsedMilliseconds;
        await WaitAsync(s, runFrom, documents, TimeSpan.FromMinutes(30)).ConfigureAwait(true);
        wall.Stop();

        process.Refresh();
        var cpu = process.TotalProcessorTime - cpuBefore;
        var allocated = GC.GetTotalAllocatedBytes(precise: false) - allocatedBefore;
        var gcPause = GC.GetTotalPauseDuration() - gcPauseBefore;
        var tally = counter.Tally.Snapshot();
        var commands = tally.Total;
        counter.AssertObserved();
        var after = await ServerCountersAsync(s).ConfigureAwait(true);
        var runs = await RunsAsync(s, runFrom).ConfigureAwait(true);

        var latencies = runs
            .GroupBy(r => r.DocumentId)
            .Select(g => (g.Min(r => r.FinishedAt) - requested[g.Key]).TotalMilliseconds)
            .Order()
            .ToList();
        var durations = runs.Select(r => (r.FinishedAt - r.StartedAt).TotalMilliseconds).Order().ToList();
        var seconds = wall.Elapsed.TotalSeconds;

        output.WriteLine($"settings: {(settings.Count == 0 ? "типові" : string.Join("; ", settings.Select(p => $"{p.Key}={p.Value}")))}");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"shape: {documents} docs × {methodologies} methodologies = {documents * methodologies} methodology runs; enqueue {enqueueMs} ms"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"wall: {seconds:0.0} s; docs/s {documents / seconds:0.00}; methodology runs/s {documents * methodologies / seconds:0.0}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"latency p50/p95: {Pct(latencies, 50) / 1000:0.0} / {Pct(latencies, 95) / 1000:0.0} s; run p50/p95: {Pct(durations, 50):0} / {Pct(durations, 95):0} ms"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"app SQL commands/doc: {(double)commands / documents:0.0}; server batches/doc: {(double)(after.Batches - before.Batches) / documents:0.0}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"app CPU/doc: {cpu.TotalMilliseconds / documents:0} ms; app busy cores {cpu.TotalMilliseconds / 1000 / seconds:0.00}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"alloc/doc: {allocated / documents / 1024.0 / 1024.0:0.0} MB; GC pause {gcPause.TotalSeconds:0.0} s"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"deadlocks: {after.Deadlocks - before.Deadlocks}; LCK_M_S: {(after.LckMsMs - before.LckMsMs) / 1000.0:0.0} s ({after.LckMsCount - before.LckMsCount} waits)"));
        output.WriteLine($"app errors: {app.ErrorsText}");
        output.WriteLine("top SQL commands/doc: " + string.Join("; ", tally.Categories.Take(12).Select(c =>
            string.Create(CultureInfo.InvariantCulture, $"{c.Category} {(double)c.Count / documents:0.0}"))));
        var queue = await QueueRowsAsync(s).ConfigureAwait(true);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"job queue: {(queue.Rows == 0 ? "Quartz" : "Database")}; DB-queue recalc rows {queue.Rows} (Succeeded {queue.Completed}); claims {queue.Claims}"));

        Assert.Equal(documents, latencies.Count);
    }

    private static double Pct(List<double> sorted, int p)
        => sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * p / 100.0) - 1, 0, sorted.Count - 1)];

    /// <summary>Постановка всіх документів разом; момент кожної — після повернення виклику.</summary>
    private static async Task<ConcurrentDictionary<long, DateTime>> RequestAsync(
        EcrApiFactory app, IReadOnlyList<long> documentIds, int periodKey, SystemClock clock)
    {
        var at = new ConcurrentDictionary<long, DateTime>();
        await Task.WhenAll(documentIds.Select(async id =>
        {
            await using var scope = app.Services.CreateAsyncScope();
            var trigger = scope.ServiceProvider.GetRequiredService<ICalculationTrigger>();
            var start = clock.UtcNow;
            var jobId = await trigger.RequestAsync(id, new PeriodKey(periodKey), CancellationToken.None).ConfigureAwait(false);
            Assert.NotNull(jobId);
            at[id] = start;
        })).ConfigureAwait(false);
        return at;
    }

    private static async Task WaitAsync(Scenario s, long fromRunId, int documents, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        Polling.Value = true;
        try
        {
            while (true)
            {
                await using var connection = new SqlConnection(s.ConnectionString);
                await connection.OpenAsync().ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT COUNT(DISTINCT CASE WHEN Status = N'Current' THEN DocumentId END), "
                    + "COUNT(CASE WHEN Status NOT IN (N'Current', N'Running', N'Superseded') THEN 1 END) "
                    + "FROM calc.CalculationRun WHERE ProjectId = @p AND Id > @from";
                command.Parameters.AddWithValue("@p", s.ProjectId);
                command.Parameters.AddWithValue("@from", fromRunId);
                await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
                await reader.ReadAsync().ConfigureAwait(false);
                var done = reader.GetInt32(0);
                var failed = reader.GetInt32(1);
                Assert.True(failed == 0, $"прогонів не в стані Current/Running: {failed}");
                if (done >= documents)
                {
                    return;
                }

                Assert.True(watch.Elapsed < timeout, $"за {timeout} завершено {done} з {documents}");
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
        finally
        {
            Polling.Value = false;
        }
    }

    private static async Task<List<(long DocumentId, DateTime StartedAt, DateTime FinishedAt)>> RunsAsync(Scenario s, long fromRunId)
    {
        await using var db = s.Builder.CreateContext();
        var rows = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.ProjectId == s.ProjectId && r.Id > fromRunId && r.FinishedAt != null && r.DocumentId != null)
            .Select(r => new { r.DocumentId, r.StartedAt, r.FinishedAt })
            .ToListAsync().ConfigureAwait(false);
        return [.. rows.Select(r => (r.DocumentId!.Value, r.StartedAt, r.FinishedAt!.Value))];
    }

    private static async Task<long> MaxRunIdAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.CalculationRuns.AsNoTracking().MaxAsync(r => (long?)r.Id).ConfigureAwait(false) ?? 0;
    }

    /// <summary>✎ Черга в БД: рядки лейна перерахунку <c>itg.JobProgress</c> (у режимі Quartz — 0) і сумарні claim.</summary>
    private static async Task<(int Rows, int Completed, int Claims)> QueueRowsAsync(Scenario s)
    {
        Polling.Value = true;
        try
        {
            await using var connection = new SqlConnection(s.ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT COUNT(*), COUNT(CASE WHEN [State] = 'Succeeded' THEN 1 END), ISNULL(SUM(ISNULL(Attempt, 0) + ISNULL(ReclaimCount, 0)), 0) "
                + "FROM itg.JobProgress WHERE Lane = 'recalc'";
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            await reader.ReadAsync().ConfigureAwait(false);
            return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
        }
        finally
        {
            Polling.Value = false;
        }
    }

    private sealed record ServerCounters(long Batches, long Deadlocks, long LckMsMs, long LckMsCount);

    private static async Task<ServerCounters> ServerCountersAsync(Scenario s)
    {
        Polling.Value = true;
        try
        {
            await using var connection = new SqlConnection(s.ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT
                  (SELECT TOP (1) cntr_value FROM sys.dm_os_performance_counters
                    WHERE counter_name = N'Batch Requests/sec' AND object_name LIKE N'%SQL Statistics%'),
                  (SELECT TOP (1) cntr_value FROM sys.dm_os_performance_counters
                    WHERE counter_name = N'Number of Deadlocks/sec' AND instance_name = N'_Total' AND object_name LIKE N'%:Locks%'),
                  (SELECT wait_time_ms FROM sys.dm_os_wait_stats WHERE wait_type = N'LCK_M_S'),
                  (SELECT waiting_tasks_count FROM sys.dm_os_wait_stats WHERE wait_type = N'LCK_M_S');
                """;
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            await reader.ReadAsync().ConfigureAwait(false);
            return new ServerCounters(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }
        finally
        {
            Polling.Value = false;
        }
    }

    private sealed record Scenario(
        string ConnectionString, TestDocumentBuilder Builder, TestDocument Document, int PeriodKey, int ProjectId);

    /// <summary>
    /// Поточний відкритий місяць, активний проєкт; таблиця з двома рядками (<c>gas</c> 10 і <c>gas</c> 5) і
    /// <paramref name="methodologies"/> опублікованих скриптів, кожен — у свою колонку <c>Calculated</c>.
    /// </summary>
    private static async Task<Scenario> ArrangeAsync(SqlServerFixture database, int methodologies)
    {
        var now = new SystemClock().UtcNow;
        var builder = new TestDocumentBuilder(database.ConnectionString);
        var siteToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, SiteZone));
        var periodKey = (siteToday.Year * 100) + siteToday.Month;
        var document = await builder.BuildAsync(periodKey, columnCount: 3, rowCount: 2).ConfigureAwait(false);
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        await using var db = builder.CreateContext();
        var project = await db.Projects.FirstAsync(p => p.Id == document.ProjectId).ConfigureAwait(false);
        project.Activate(now);
        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods.FirstAsync(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey)
            .ConfigureAwait(false);
        period.RecomputeBoundaries(policy, SiteZone);
        period.AdvanceTo(PeriodState.Open, now);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var table = await db.TableDefs.SingleAsync(t => t.Id == document.TableDefId).ConfigureAwait(false);
        var codes = await db.ColumnDefs
            .Where(c => document.ColumnDefIds.Contains(c.Id))
            .OrderBy(c => c.Ordinal)
            .Select(c => c.Code)
            .ToListAsync().ConfigureAwait(false);
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);

        var kinds = new[] { "gas", "gas" };
        var values = new[] { 10m, 5m };
        for (var i = 0; i < kinds.Length; i++)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(document.PeriodKey, document.RowIds[i], document.ColumnDefIds[0]),
                document.TableDefId, new CellValueData { ValueString = kinds[i] }));
            db.CellValues.Add(new CellValue(
                new CellAddress(document.PeriodKey, document.RowIds[i], document.ColumnDefIds[1]),
                document.TableDefId, new CellValueData { ValueNumeric = values[i] }));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);

        for (var m = 1; m <= methodologies; m++)
        {
            var column = new ColumnDef(table.Id, EcrCode.Create($"OUT{m}_{tag}"), Name($"Out {m}"), 10 + m, CellDataType.Calculated);
            db.ColumnDefs.Add(column);
            var methodology = new Methodology(EcrCode.Create($"BM{m}_{tag}"), Name("bench"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var text = $"rows from {table.Code} where row.{codes[0]} == \"gas\";\n"
                       + $"var a = row.{codes[1]} * {m};\nvar b = a + {m};\noutput Y{m}: kg = a + b;";
            var version = new MethodologyVersion(
                methodology.Id, "1.0", CalculationLevel.Configuration, 1, now, MethodologyEngine.Script);
            version.SetModes(NumericMode.Strict, CalendarMode.Actual, Ecr.Domain.Enums.TraceLevel.Full);
            version.SetScript(text, ScriptCompiler.Hash(text));
            version.Publish(2, "bench", new DateOnly(2000, 1, 1), testsPassed: true, now);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync().ConfigureAwait(false);

            var output = new MethodologyOutput(version.Id, EcrCode.Create($"Y{m}"), unitId, 1);
            output.SetPerSubstance(false);
            db.MethodologyOutputs.Add(output);
            db.CalculationBindings.Add(new CalculationBinding(table.Id, column.Id, methodology.Id, $"Y{m}", "{}"));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return new Scenario(database.ConnectionString, builder, document, periodKey, document.ProjectId);
    }

    /// <summary>
    /// Ще <paramref name="count"/> документів проєкту: екземпляр тієї самої таблиці, ті самі рядки й комірки —
    /// <c>INSERT … SELECT</c> (Id екземплярів і рядків — діапазоном послідовностей).
    /// </summary>
    private static async Task CloneDocumentsAsync(Scenario s, int count)
    {
        if (count <= 0)
        {
            return;
        }

        var rows = s.Document.RowIds.Count;
        var loader = new BulkCellLoader(s.ConnectionString, 1000);
        var firstInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", count, CancellationToken.None).ConfigureAwait(false);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", count * rows, CancellationToken.None).ConfigureAwait(false);
        var prefix = $"B{Guid.NewGuid():N}"[..9];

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

            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString)
            SELECT @pk, nr.Id, c.ColumnDefId, c.TableDefId, c.ValueNumeric, c.ValueString
              FROM doc.TableRow AS nr
              JOIN doc.TableRow AS r ON r.PeriodKey = @pk AND r.TableInstanceId = @chainInstance AND r.Ordinal = nr.Ordinal
              JOIN doc.CellValue AS c ON c.PeriodKey = @pk AND c.TableRowId = r.Id
             WHERE nr.PeriodKey = @pk AND nr.TableInstanceId BETWEEN @firstInstance AND @firstInstance + @count - 1;
            """,
            new SqlParameter("@prefix", prefix),
            new SqlParameter("@count", count),
            new SqlParameter("@doc", s.Document.DocumentId),
            new SqlParameter("@project", s.ProjectId),
            new SqlParameter("@pk", s.PeriodKey),
            new SqlParameter("@firstInstance", firstInstance),
            new SqlParameter("@firstRow", firstRow),
            new SqlParameter("@rows", rows),
            new SqlParameter("@tableDef", s.Document.TableDefId),
            new SqlParameter("@chainInstance", s.Document.TableInstanceId)).ConfigureAwait(false);
    }

    private static async Task<List<long>> DocumentIdsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Documents.AsNoTracking()
            .Where(d => d.ProjectId == s.ProjectId)
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .ToListAsync().ConfigureAwait(false);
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

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
