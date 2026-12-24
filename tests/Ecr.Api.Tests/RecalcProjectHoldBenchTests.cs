using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Security;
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
/// How long "Recalculate project" keeps each document from being submitted, asked by the gate of the product
/// (<see cref="ISourceCascadePendingGate"/>). ECR_RP200 = "docs:places[:key=value,...];..." ; without it the test does nothing.
/// "press=5" among the keys: every 5 s a person recalculates one of the documents already released; how long the job waits is reported.
/// Not in the "SqlServer" collection on purpose: its shared fixture sweeps databases of other runs.
/// </summary>
[Trait(TestCategories.Category, "Bench")]
public sealed class RecalcProjectHoldBenchTests
{
    private const string Password = "Recalc-Project-Hold-1!";
    private const int Rows = 25;
    private const int Columns = 6;
    private const int Methodologies = 4;
    private static readonly TimeZoneInfo SiteZone = SiteTimeZone.Create("Asia/Atyrau").ToTimeZoneInfo();
    private static readonly AsyncLocal<bool> Polling = new();
    private static readonly string LogPath = Environment.GetEnvironmentVariable("ECR_RP200_LOG") ?? "rp200-log.txt";

    [Fact]
    public async Task Project_recalculation_holds_documents()
    {
        var plan = Environment.GetEnvironmentVariable("ECR_RP200");
        if (string.IsNullOrWhiteSpace(plan))
        {
            return;
        }

        var runs = plan.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split(':', 3))
            .Select(p => (Docs: int.Parse(p[0], CultureInfo.InvariantCulture), Places: int.Parse(p[1], CultureInfo.InvariantCulture),
                Extra: p.Length > 2 ? p[2] : ""))
            .ToList();
        var database = SqlServerFixture.WithOwnDatabase("_rp200");
        await database.InitializeAsync();
        Log($"database {database.DatabaseName}");
        try
        {
            var s = await ArrangeAsync(database);
            for (var i = 0; i < runs.Count; i++)
            {
                await GrowAsync(s, runs[i].Docs);
                await RunAsync(database, s, i + 1, runs[i].Docs, runs[i].Places, runs[i].Extra, last: i == runs.Count - 1);
            }
        }
        finally
        {
            await DropAsync(database);
            Log($"dropped {database.DatabaseName}");
        }
    }

    private static async Task RunAsync(SqlServerFixture database, Scenario s, int no, int documents, int places, string extra, bool last)
    {
        var settings = new List<(string Key, string Value)>
        {
            ("Jobs:Queue:Mode", "Database"), ("Jobs:Api:MaxConcurrency", places.ToString(CultureInfo.InvariantCulture)),
        };
        settings.AddRange(extra.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=')).Select(p => (p[0], p[1])));
        var oneMonth = settings.RemoveAll(x => x.Key == "month") > 0;
        var pressEvery = settings.Where(x => x.Key == "press").Select(x => double.Parse(x.Value, CultureInfo.InvariantCulture)).FirstOrDefault();
        settings.RemoveAll(x => x.Key == "press");
        foreach (var (key, value) in settings)
        {
            Environment.SetEnvironmentVariable("ECR_" + key.Replace(":", "__", StringComparison.Ordinal), value);
        }

        try
        {
            // New inputs of every month: the numbers really change and are written.
            foreach (var month in s.Months)
            {
                await ExecAsync(s, $"UPDATE doc.CellValue SET ValueNumeric = ValueNumeric + 1 WHERE PeriodKey = {month} AND ColumnDefId IN ({string.Join(',', s.InputColumns)})");
            }

            await ExecAsync(s, "CHECKPOINT; UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableInstance; UPDATE STATISTICS doc.TableRow;");
            using var app = new EcrApiFactory(database, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(5));
            using var client = app.CreateClient();
            using (var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = s.UserName, password = Password }))
            {
                Assert.True(login.IsSuccessStatusCode, app.ErrorsText);
            }

            var ids = await IdsAsync(s, $"SELECT Id FROM doc.Document WHERE ProjectId = {s.ProjectId} ORDER BY Id");
            Assert.Equal(documents, ids.Count);
            if (!s.Published)
            {
                using var publish = await client.PostAsJsonAsync(new Uri($"/api/v1/template-versions/{s.VersionId}/publish", UriKind.Relative), new { reason = "bench" });
                Assert.True(publish.IsSuccessStatusCode, await publish.Content.ReadAsStringAsync() + app.ErrorsText);
                s.Published = true;
            }

            // Warm-up: one document of the year by its own button.
            using (var warm = await client.PostAsJsonAsync(new Uri($"/api/v1/documents/{ids[0]}/recalculate", UriKind.Relative), new { periodKey = s.Months[^1], full = true }))
            {
                Assert.True(warm.IsSuccessStatusCode, await warm.Content.ReadAsStringAsync() + app.ErrorsText);
            }

            await UntilIdleAsync(s, TimeSpan.FromMinutes(3));
            await ExecAsync(s, "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
            Polling.Value = true;
            foreach (var id in ids)
            {
                Assert.False(await HeldAsync(app, id, s.Months[^1]), $"document {id} is held before the press: {app.ErrorsText}");
            }

            Polling.Value = false;
            var runFrom = (await IdsAsync(s, "SELECT ISNULL(MAX(Id), 0) FROM calc.CalculationRun"))[0];
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => !Polling.Value);
            using var clock = new ClientSqlClock();
            var process = Process.GetCurrentProcess();
            var cpu0 = process.TotalProcessorTime;
            var sys0 = SystemTimes();
            var pressedUtc = DateTime.UtcNow;
            var wall = Stopwatch.StartNew();

            using var press = await client.PostAsJsonAsync(new Uri($"/api/v1/projects/{s.ProjectId}/recalculate", UriKind.Relative), new { periodKey = oneMonth ? s.Months[^1] : (int?)null });
            Assert.True(press.StatusCode == HttpStatusCode.Accepted, await press.Content.ReadAsStringAsync() + app.ErrorsText);
            var pressMs = wall.ElapsedMilliseconds;

            Polling.Value = true;
            var heldAtOnce = await HeldAsync(app, ids[^1], s.Months[^1]);
            using var refused = await SubmitAsync(client, ids[^1], s);
            var refusal = $"{(int)refused.StatusCode} {Short(await refused.Content.ReadAsStringAsync())}";
            var free = new Dictionary<long, double>();
            var waits = new Dictionary<string, int>(StringComparer.Ordinal);
            var gateMs = new List<double>();
            var samples = 0;
            var reheld = 0;
            var early = 0;
            var maxRunning = 0;
            var nextSweep = 0.0;
            double? parentEnd = null;
            var pressed = new HashSet<long>();
            var nextPress = 0.0;
            while (free.Count < ids.Count)
            {
                Assert.True(wall.Elapsed < TimeSpan.FromMinutes(40), $"only {free.Count} free\n{app.ErrorsText}");
                var live = (await IdsAsync(s, "SELECT ISNULL(DocumentId, -1) FROM itg.JobProgress WHERE [State] IN ('Queued','Running') AND Lane = 'recalc'")).ToHashSet();
                if (!live.Contains(-1))
                {
                    parentEnd ??= wall.Elapsed.TotalSeconds;
                    foreach (var id in ids.Where(i => !live.Contains(i) && !free.ContainsKey(i)))
                    {
                        var t = Stopwatch.GetTimestamp();
                        var held = await HeldAsync(app, id, s.Months[^1]);
                        gateMs.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                        if (!held)
                        {
                            free[id] = wall.Elapsed.TotalSeconds;
                        }
                    }
                }

                if (wall.Elapsed.TotalSeconds >= nextSweep)
                {
                    // The gate for every document: the queue read above must not be the only witness.
                    foreach (var id in ids.Where(i => !pressed.Contains(i)))
                    {
                        var held = await HeldAsync(app, id, s.Months[^1]);
                        if (held && free.Remove(id))
                        {
                            reheld++;
                        }
                        else if (!held && !free.ContainsKey(id))
                        {
                            early++;
                            free[id] = wall.Elapsed.TotalSeconds;
                        }
                    }

                    nextSweep = wall.Elapsed.TotalSeconds + 20;
                }

                if (pressEvery > 0 && wall.Elapsed.TotalSeconds >= nextPress && free.Keys.FirstOrDefault(i => !pressed.Contains(i)) is > 0 and var chosen)
                {
                    pressed.Add(chosen);
                    nextPress = wall.Elapsed.TotalSeconds + pressEvery;
                    using var own = await client.PostAsJsonAsync(new Uri($"/api/v1/documents/{chosen}/recalculate", UriKind.Relative), new { periodKey = s.Months[^1], full = true });
                    Assert.True(own.IsSuccessStatusCode, await own.Content.ReadAsStringAsync() + app.ErrorsText);
                }

                foreach (var (wait, running) in await RequestsAsync(s))
                {
                    waits[wait] = waits.GetValueOrDefault(wait) + 1;
                    maxRunning = Math.Max(maxRunning, running);
                }

                samples++;
                await Task.Delay(250);
            }

            var total = wall.Elapsed.TotalSeconds;
            var client1 = clock.Report(documents, total);
            await UntilIdleAsync(s, TimeSpan.FromMinutes(3));
            var idle = wall.Elapsed.TotalSeconds;
            process.Refresh();
            var cpu = (process.TotalProcessorTime - cpu0).TotalSeconds;
            var sys1 = SystemTimes();
            var busy = 1 - ((sys1.Idle - sys0.Idle) / (sys1.All - sys0.All));
            var tally = counter.Tally.Snapshot();
            var times = free.Values.Order().ToList();

            var text = new StringBuilder();
            text.AppendLine(Inv($"=== run {no}: {documents} documents, places {places}, month only {oneMonth}, {string.Join(", ", settings.Select(x => $"{x.Key}={x.Value}"))}"));
            text.AppendLine(Inv($"held: first {times[0]:0.0} s; median {Pct(times, 50):0.0} s; p90 {Pct(times, 90):0.0} s; last {times[^1]:0.0} s; queue idle {idle:0.0} s"));
            text.AppendLine(Inv($"press answered {pressMs} ms; held at once {heldAtOnce}; submit then: {refusal}"));
            text.AppendLine(Inv($"project job seen gone at {parentEnd:0.00} s; gate ms p50/p95 {Pct([.. gateMs.Order()], 50):0.0}/{Pct([.. gateMs.Order()], 95):0.0}; held again {reheld}; free while a job lived {early}"));
            text.AppendLine(Inv($"CPU: PC {busy:P0} of {Environment.ProcessorCount}; this process {cpu / total:0.00} cores; {cpu / documents:0.00} s/doc; app SQL commands/doc {(double)tally.Total / documents:0}"));
            text.AppendLine(Inv($"max running SQL requests {maxRunning}; SQL waits by sample ({samples}): {string.Join("; ", waits.OrderByDescending(w => w.Value).Take(10).Select(w => $"{w.Key} {w.Value}"))}"));
            text.Append(client1);
            text.Append(await TableAsync(s, Inv($"""
                SELECT DATEDIFF(ms, MIN(StartedAt), MAX(UpdatedAt))/1000.0 AS children_span_s, SUM(DATEDIFF(ms, StartedAt, UpdatedAt))/1000.0 AS children_ran_s,
                       SUM(CASE WHEN Attempt > 1 THEN 1 ELSE 0 END) AS retried, MAX(ReclaimCount) AS reclaimed
                  FROM itg.JobProgress WHERE CreatedAt >= '{pressedUtc:yyyy-MM-ddTHH:mm:ss.fff}' AND Lane='recalc' AND FanOutParentJobId IS NOT NULL
                """)));
            text.Append(await TableAsync(s, Inv($"""
                WITH j AS (SELECT q.*, DATEDIFF(ms, CreatedAt, StartedAt)/1000.0 AS waited, DATEDIFF(ms, StartedAt, UpdatedAt)/1000.0 AS ran
                             FROM itg.JobProgress q WHERE q.CreatedAt >= '{pressedUtc:yyyy-MM-ddTHH:mm:ss.fff}' AND q.Lane='recalc')
                SELECT CASE WHEN FanOutParentJobId IS NOT NULL THEN 'child' WHEN DocumentId IS NULL THEN 'project' ELSE 'other' END AS kind, [State], COUNT(*) AS jobs,
                       MIN(ran) AS ran_min, AVG(ran) AS ran_avg, MAX(ran) AS ran_max, SUM(ran) AS ran_sum, MAX(waited) AS waited_max, MAX(ISNULL(Attempt,0)) AS attempt_max,
                       MIN(DATEDIFF(ms,'{pressedUtc:yyyy-MM-ddTHH:mm:ss.fff}',CreatedAt)) AS created_first_ms, MAX(DATEDIFF(ms,'{pressedUtc:yyyy-MM-ddTHH:mm:ss.fff}',CreatedAt)) AS created_last_ms
                  FROM j GROUP BY CASE WHEN FanOutParentJobId IS NOT NULL THEN 'child' WHEN DocumentId IS NULL THEN 'project' ELSE 'other' END, [State]
                """)));
            text.Append(await TableAsync(s, Inv($"""
                SELECT 'own press' AS kind, q.DocumentId, DATEDIFF(ms, '{pressedUtc:yyyy-MM-ddTHH:mm:ss.fff}', q.CreatedAt)/1000.0 AS pressed_at_s,
                       DATEDIFF(ms, q.CreatedAt, q.StartedAt)/1000.0 AS waited_s, DATEDIFF(ms, q.StartedAt, q.UpdatedAt)/1000.0 AS ran_s, q.[State]
                  FROM itg.JobProgress q WHERE q.CreatedAt >= '{pressedUtc:yyyy-MM-ddTHH:mm:ss.fff}' AND q.Lane='recalc' AND q.CreatedByUserId IS NOT NULL
                   AND q.DocumentId IS NOT NULL AND q.FanOutParentJobId IS NULL ORDER BY q.CreatedAt
                """)));
            text.Append(await TableAsync(s, Inv($"""
                SELECT Status, COUNT(*) AS runs, COUNT(DISTINCT DocumentId) AS docs, COUNT(DISTINCT PeriodKey) AS months,
                       AVG(1.0*DATEDIFF(ms, StartedAt, FinishedAt)) AS run_avg_ms, MAX(DATEDIFF(ms, StartedAt, FinishedAt)) AS run_max_ms
                  FROM calc.CalculationRun WHERE Id > {runFrom} GROUP BY Status
                """)));
            // Only the plans of this database: the text of another one's plan opens that database (PlanCacheForeignDatabaseTests).
            text.Append(await TableAsync(s, """
                SET NOCOUNT ON;
                DECLARE @own TABLE (sql_handle varbinary(64), statement_start_offset int, query_hash binary(8), execution_count bigint,
                                    total_worker_time bigint, total_elapsed_time bigint, total_logical_reads bigint);
                INSERT @own
                SELECT q.sql_handle, q.statement_start_offset, q.query_hash, q.execution_count, q.total_worker_time, q.total_elapsed_time, q.total_logical_reads
                  FROM sys.dm_exec_query_stats q CROSS APPLY sys.dm_exec_plan_attributes(q.plan_handle) a
                 WHERE a.attribute = 'dbid' AND CAST(a.value AS int) = DB_ID();
                SELECT TOP (14) SUM(q.execution_count) AS n, SUM(q.total_worker_time)/1000 AS cpu_ms, SUM(q.total_elapsed_time)/1000 AS elapsed_ms,
                       SUM(q.total_logical_reads) AS reads, LEFT(REPLACE(REPLACE(MIN(SUBSTRING(t.text, q.statement_start_offset/2+1, 150)), CHAR(13), ' '), CHAR(10), ' '), 150) AS stmt
                  FROM @own AS q CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) t
                 GROUP BY q.query_hash ORDER BY SUM(q.total_elapsed_time) DESC
                """));
            text.Append(await TableAsync(s, """
                SELECT SUM(q.total_worker_time)/1000 AS sql_cpu_ms, SUM(q.total_elapsed_time)/1000 AS sql_elapsed_ms, SUM(q.execution_count) AS n
                  FROM sys.dm_exec_query_stats q CROSS APPLY sys.dm_exec_plan_attributes(q.plan_handle) a WHERE a.attribute = 'dbid' AND CAST(a.value AS int) = DB_ID()
                """));
            text.Append(await TableAsync(s, "SELECT name, size/128 AS size_mb FROM sys.database_files WHERE size/128 > 40"));
            text.Append(await TableAsync(s, "SELECT (SELECT COUNT_BIG(*) FROM doc.CellValue) AS cells, (SELECT COUNT_BIG(*) FROM doc.CellValue WHERE IsCalculated = 1) AS calculated, (SELECT COUNT_BIG(*) FROM calc.CalculationResult) AS results"));
            text.Append(Phases(app.ServerLog, documents, places));
            text.AppendLine("release times s: " + string.Join(' ', times.Where((_, i) => i % Math.Max(1, times.Count / 20) == 0).Select(t => Inv($"{t:0}"))));
            if (last)
            {
                using var accepted = await SubmitAsync(client, ids[^1], s);
                text.AppendLine(Inv($"submit after release: {(int)accepted.StatusCode} {Short(await accepted.Content.ReadAsStringAsync())}"));
            }

            text.AppendLine("errors: " + Short(app.ErrorsText));
            Log(text.ToString());
        }
        finally
        {
            Polling.Value = false;
            foreach (var (key, _) in settings)
            {
                Environment.SetEnvironmentVariable("ECR_" + key.Replace(":", "__", StringComparison.Ordinal), null);
            }
        }
    }

    /// <summary>Where the time of the places went, by the worker's own clock (its Debug line per job).</summary>
    private static string Phases(IEnumerable<string> log, int documents, int places)
    {
        string[] names = ["claim", "передача", "підготовка", "тіло", "оренда+фіксація", "після фіксації", "разом"];
        var jobs = log.Where(l => l.Contains("B85:", StringComparison.Ordinal) && l.Contains("лейн recalc", StringComparison.Ordinal)).TakeLast(documents).ToList();
        var text = new StringBuilder(Inv($"phases of {jobs.Count} jobs, places {places}, ms (sum | average | highest):\n"));
        foreach (var name in names)
        {
            var ms = jobs.Select(l => long.Parse(System.Text.RegularExpressions.Regex.Match(l, System.Text.RegularExpressions.Regex.Escape(name) + " (\\d+) мс").Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
            text.AppendLine(Inv($"  {name}: {ms.Sum()} | {ms.Average():0} | {ms.Max()}"));
        }

        return text.ToString();
    }

    private static async Task<bool> HeldAsync(EcrApiFactory app, long documentId, int periodKey)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISourceCascadePendingGate>().IsPendingAsync(documentId, periodKey, CancellationToken.None);
    }

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient client, long documentId, Scenario s)
        => client.PostAsJsonAsync(new Uri($"/api/v1/documents/{documentId}/submit", UriKind.Relative), new { sheetDefId = s.SheetDefId, periodKey = s.Months[^1] });

    private static async Task UntilIdleAsync(Scenario s, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        var before = Polling.Value;
        Polling.Value = true;
        while ((await IdsAsync(s, "SELECT COUNT_BIG(*) FROM itg.JobProgress WHERE [State] IN ('Queued','Running') AND Lane IN ('recalc','interactive')"))[0] > 0)
        {
            Assert.True(watch.Elapsed < timeout, "the queue is not idle");
            await Task.Delay(200);
        }

        Polling.Value = before;
    }

    private static async Task<List<(string Wait, int Running)>> RequestsAsync(Scenario s)
    {
        var rows = new List<(string, int)>();
        await using var connection = new SqlConnection(s.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CASE WHEN r.status IN ('running','runnable') THEN r.status ELSE ISNULL(r.wait_type, r.status) END, COUNT(*) OVER () FROM sys.dm_exec_requests r WHERE r.database_id = DB_ID() AND r.session_id <> @@SPID AND r.session_id > 50";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetInt32(1)));
        }

        return rows;
    }

    private sealed class Scenario
    {
        public required string ConnectionString { get; init; }
        public required TestDocumentBuilder Builder { get; init; }
        public required int ProjectId { get; init; }
        public required int VersionId { get; init; }
        public required int SheetDefId { get; init; }
        public required long DocumentId { get; init; }
        public required int[] Months { get; init; }
        public required List<int> InputColumns { get; init; }
        public required string UserName { get; init; }
        public bool Published { get; set; }
        public int Documents { get; set; } = 1;
    }

    /// <summary>One document: 3 sheets, 4 tables of 25 rows, 6 input columns and 2 formula columns each, 12 months, 4 script methodologies.</summary>
    private static async Task<Scenario> ArrangeAsync(SqlServerFixture database)
    {
        var now = new SystemClock().UtcNow;
        var builder = new TestDocumentBuilder(database.ConnectionString);
        var year = TimeZoneInfo.ConvertTimeFromUtc(now, SiteZone).Year;
        var months = Enumerable.Range(1, 12).Select(m => (year * 100) + m).ToArray();
        var doc = await builder.BuildAsync(months[0], columnCount: Columns, rowCount: Rows);
        var added = await MultiTableDocument.AddTablesAsync(builder, doc, [2, 1], columnCount: Columns, rowCount: Rows);
        foreach (var month in months.Skip(1))
        {
            await builder.AddPeriodAsync(doc, new PeriodKey(month));
        }

        await using var db = builder.CreateContext();
        var project = await db.Projects.FirstAsync(p => p.Id == doc.ProjectId);
        project.Activate(now);
        var policy = await db.PeriodPolicies.FirstAsync(p => p.Id == project.PeriodPolicyId);
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
        {
            period.RecomputeBoundaries(policy, SiteZone);
            period.AdvanceTo(PeriodState.Open, now);
        }

        var main = await db.TableDefs.AsNoTracking().SingleAsync(t => t.Id == doc.TableDefId);
        var tables = new List<(int Id, string Code, int Sheet, IReadOnlyList<int> Columns, IReadOnlyList<long> Rows)>
        {
            (main.Id, main.Code, doc.SheetDefId, doc.ColumnDefIds, doc.RowIds),
        };
        tables.AddRange(added.Select(a => (a.TableDefId, a.TableCode, a.SheetDefId, a.ColumnDefIds, a.RowIds)));
        var sheets = await db.SheetDefs.AsNoTracking().Where(x => x.TemplateVersionId == doc.TemplateVersionId).ToDictionaryAsync(x => x.Id, x => x.Code);
        foreach (var sheet in sheets.Keys)
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, sheet));
        }

        await db.SaveChangesAsync();

        var inputs = new List<int>();
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        string? previousTotal = null;
        foreach (var table in tables)
        {
            var codes = await db.ColumnDefs.AsNoTracking().Where(c => table.Columns.Contains(c.Id)).OrderBy(c => c.Ordinal).Select(c => c.Code).ToListAsync();
            var text = table.Id == main.Id;
            for (var r = 0; r < table.Rows.Count; r++)
            {
                for (var c = 0; c < table.Columns.Count; c++)
                {
                    var value = text && c == 0
                        ? new CellValueData { ValueString = r % 2 == 0 ? "gas" : "oil" }
                        : new CellValueData { ValueNumeric = 10 + r + c };
                    db.CellValues.Add(new CellValue(new CellAddress(doc.PeriodKey, table.Rows[r], table.Columns[c]), table.Id, value));
                }
            }

            inputs.AddRange(table.Columns.Skip(text ? 1 : 0));
            var f1 = new ColumnDef(table.Id, EcrCode.Create($"F1_{table.Id}"), Name("F1"), 20, CellDataType.Formula);
            var f2 = new ColumnDef(table.Id, EcrCode.Create($"F2_{table.Id}"), Name("F2"), 21, CellDataType.Formula);
            db.ColumnDefs.AddRange(f1, f2);
            await db.SaveChangesAsync();
            var keys = await db.RowDefs.AsNoTracking().Where(x => x.TableDefId == table.Id).OrderBy(x => x.Ordinal).Select(x => x.RowKeyValue).ToListAsync();

            // F1 - the row; F2 - F1 and a total of the table before (another sheet), or of this one.
            var total = $"SUM([{sheets[table.Sheet]}].[{table.Code}].[{keys[0]}:{keys[^1]}].[{codes[2]}])";
            AddFormula(db, table.Id, f1.Id, $"[{codes[1]}] * [{codes[2]}] + [{codes[3]}] / 7");
            AddFormula(db, table.Id, f2.Id, $"[F1_{table.Id}] * 2 + {previousTotal ?? total}");
            previousTotal = total;
            await db.SaveChangesAsync();
        }

        var mainCodes = await db.ColumnDefs.AsNoTracking().Where(c => doc.ColumnDefIds.Contains(c.Id)).OrderBy(c => c.Ordinal).Select(c => c.Code).ToListAsync();
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        for (var m = 1; m <= Methodologies; m++)
        {
            var column = new ColumnDef(main.Id, EcrCode.Create($"OUT{m}_{tag}"), Name($"Out {m}"), 30 + m, CellDataType.Calculated);
            db.ColumnDefs.Add(column);
            var methodology = new Methodology(EcrCode.Create($"RP{m}_{tag}"), Name("bench"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var text = $"rows from {main.Code} where row.{mainCodes[0]} == \"gas\";\nvar a = row.{mainCodes[1]} * {m};\nvar b = a + row.{mainCodes[2]};\noutput Y{m}: kg = a + b;";
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, now, MethodologyEngine.Script);
            version.SetModes(NumericMode.Strict, CalendarMode.Actual, Ecr.Domain.Enums.TraceLevel.Full);
            version.SetScript(text, ScriptCompiler.Hash(text));
            version.Publish(2, "bench", new DateOnly(2000, 1, 1), testsPassed: true, now);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync();
            var result = new MethodologyOutput(version.Id, EcrCode.Create($"Y{m}"), unitId, 1);
            result.SetPerSubstance(false);
            db.MethodologyOutputs.Add(result);
            db.CalculationBindings.Add(new CalculationBinding(main.Id, column.Id, methodology.Id, $"Y{m}", "{}"));
            await db.SaveChangesAsync();
        }

        var s = new Scenario
        {
            ConnectionString = database.ConnectionString, Builder = builder, ProjectId = doc.ProjectId, VersionId = doc.TemplateVersionId,
            SheetDefId = doc.SheetDefId, DocumentId = doc.DocumentId, Months = months, InputColumns = inputs, UserName = await NewUserAsync(db, doc.ProjectId),
        };
        foreach (var month in months.Skip(1))
        {
            await CopyMonthAsync(s, month, "d.Id = @doc");
        }

        return s;
    }

    private static void AddFormula(EcrDbContext db, int table, int column, string expression)
    {
        var formula = new FormulaDef(table, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(column);
        db.FormulaDefs.Add(formula);
    }

    /// <summary>Documents up to <paramref name="documents"/>: copies of the inputs of the first one, all months.</summary>
    private static async Task GrowAsync(Scenario s, int documents)
    {
        var count = documents - s.Documents;
        if (count <= 0)
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        var prefix = $"RP{s.Documents}";
        await ExecAsync(s, $"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            SELECT d.ProjectId, CONCAT(N'{prefix}_', n.i), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects) AS n
             WHERE d.Id = {s.DocumentId};
            INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal)
            SELECT n.Id, x.SheetDefId, x.IsIncluded, x.CopyOrdinal FROM doc.Document n CROSS JOIN doc.DocumentSheet x
             WHERE n.ProjectId = {s.ProjectId} AND n.BusinessKey LIKE N'{prefix}[_]%' AND x.DocumentId = {s.DocumentId};
            """);
        foreach (var month in s.Months)
        {
            await CopyMonthAsync(s, month, $"d.ProjectId = {s.ProjectId} AND d.BusinessKey LIKE N'{prefix}[_]%'");
            await ExecAsync(s, "CHECKPOINT");
        }

        s.Documents = documents;
        Log(Inv($"grown to {documents} documents in {watch.Elapsed.TotalSeconds:0} s"));
    }

    /// <summary>The first month of the first document - instances, rows and inputs - into <paramref name="month"/> of the chosen documents.</summary>
    private static async Task CopyMonthAsync(Scenario s, int month, string documents)
    {
        var where = documents.Replace("@doc", s.DocumentId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var first = s.Months[0];
        var instances = (await IdsAsync(s, $"SELECT COUNT_BIG(*) FROM doc.Document d CROSS JOIN doc.TableInstance t WHERE {where} AND t.PeriodKey = {first} AND t.DocumentId = {s.DocumentId}"))[0];
        var loader = new BulkCellLoader(s.ConnectionString, 1000);
        var firstInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", (int)instances, CancellationToken.None);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", (int)instances * Rows, CancellationToken.None);
        await ExecAsync(s, $"""
            SELECT d.Id AS DocumentId, t.TableDefId, t.Id AS FromId, {firstInstance} + ROW_NUMBER() OVER (ORDER BY d.Id, t.Id) - 1 AS NewId
              INTO #i FROM doc.Document d CROSS JOIN doc.TableInstance t
             WHERE {where} AND t.PeriodKey = {first} AND t.DocumentId = {s.DocumentId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {month}, NewId, DocumentId, TableDefId, SYSUTCDATETIME(), SYSUTCDATETIME() FROM #i;
            SELECT r.Id AS FromRow, {firstRow} + (i.NewId - {firstInstance}) * {Rows} + r.Ordinal - 1 AS NewRow, i.NewId, r.RowKey, r.RowDefId, r.Ordinal
              INTO #r FROM #i i JOIN doc.TableRow r ON r.PeriodKey = {first} AND r.TableInstanceId = i.FromId;
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, ModifiedAt)
            SELECT {month}, NewRow, NewId, RowKey, RowDefId, Ordinal, SYSUTCDATETIME() FROM #r;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString)
            SELECT {month}, r.NewRow, c.ColumnDefId, c.TableDefId, c.ValueNumeric, c.ValueString
              FROM #r r JOIN doc.CellValue c ON c.PeriodKey = {first} AND c.TableRowId = r.FromRow AND c.IsCalculated = 0;
            """);
    }

    private static async Task<string> NewUserAsync(EcrDbContext db, int projectId)
    {
        var name = $"rp_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("bench"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        foreach (var permission in new[] { "Document.View", "Document.Submit", "Template.View", "Template.Edit", "Template.Publish", "Calculation.Recalculate" })
        {
            db.RolePermissions.Add(new RolePermission(role.Id, permission));
        }

        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Manage));
        await db.SaveChangesAsync();
        return name;
    }

    private static async Task ExecAsync(Scenario s, string sql)
    {
        await using var connection = new SqlConnection(s.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 900;
        command.CommandText = "SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;\n" + sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<long>> IdsAsync(Scenario s, string sql)
    {
        var ids = new List<long>();
        await using var connection = new SqlConnection(s.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
        }

        return ids;
    }

    private static async Task<string> TableAsync(Scenario s, string sql)
    {
        var text = new StringBuilder();
        await using var connection = new SqlConnection(s.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        text.AppendLine("  " + string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)));
        while (await reader.ReadAsync())
        {
            text.AppendLine("  " + string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i) switch
            {
                decimal d => d.ToString("0.##", CultureInfo.InvariantCulture),
                var v => Convert.ToString(v, CultureInfo.InvariantCulture),
            })));
        }

        return text.ToString();
    }

    private static async Task DropAsync(SqlServerFixture database)
    {
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(database.ConnectionString) { InitialCatalog = "master", Pooling = false };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"IF DB_ID(N'{database.DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{database.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database.DatabaseName}]; END";
        await command.ExecuteNonQueryAsync();
    }

    private static void Log(string text) => File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss}] {text}\n");

    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private static string Short(string text) => text.Length > 700 ? text[..700] : text;

    private static double Pct(List<double> sorted, int p)
        => sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * p / 100.0) - 1, 0, sorted.Count - 1)];

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Time of the SQL calls as the application sees them: round trip, waits and commits included.</summary>
    private sealed class ClientSqlClock : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly List<IDisposable> _subscriptions = [];
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (long At, string Kind)> _open = new();
        private readonly Dictionary<string, (int Count, double Ms)> _kinds = new(StringComparer.Ordinal);
        private readonly Lock _lock = new();
        private int _inFlight;
        private long _busyFrom;
        private double _busyMs;

        public ClientSqlClock() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is null || Get(value.Value, "OperationId") is not Guid id)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            if (value.Key.EndsWith("Before", StringComparison.Ordinal))
            {
                if (Polling.Value)
                {
                    return;
                }

                var kind = value.Key.Contains("Command", StringComparison.Ordinal) && Get(value.Value, "Command") is System.Data.Common.DbCommand c
                    ? "sql " + string.Join(' ', c.CommandText.Split((char[]?)null, 12, StringSplitOptions.RemoveEmptyEntries).Take(11))
                    : value.Key.Replace("Microsoft.Data.SqlClient.Write", "", StringComparison.Ordinal).Replace("Before", "", StringComparison.Ordinal);
                _open[id] = (now, kind.Length > 90 ? kind[..90] : kind);
                lock (_lock)
                {
                    if (_inFlight++ == 0)
                    {
                        _busyFrom = now;
                    }
                }
            }
            else if (_open.TryRemove(id, out var begun))
            {
                lock (_lock)
                {
                    if (--_inFlight == 0)
                    {
                        _busyMs += Stopwatch.GetElapsedTime(_busyFrom, now).TotalMilliseconds;
                    }

                    var known = _kinds.GetValueOrDefault(begun.Kind);
                    _kinds[begun.Kind] = (known.Count + 1, known.Ms + Stopwatch.GetElapsedTime(begun.At, now).TotalMilliseconds);
                }
            }
        }

        public string Report(int documents, double seconds)
        {
            lock (_lock)
            {
                var text = new StringBuilder();
                text.AppendLine(Inv($"client SQL: {_kinds.Values.Sum(k => k.Count) / (double)documents:0} calls/doc, {_kinds.Values.Sum(k => k.Ms) / 1000 / documents:0.00} s/doc; at least one call open {_busyMs / 10 / seconds:0} % of the time"));
                foreach (var (kind, (count, ms)) in _kinds.OrderByDescending(k => k.Value.Ms).Take(16))
                {
                    text.AppendLine(Inv($"  {ms / 1000:0.0} s | {count} | {ms / count:0.0} ms | {kind}"));
                }

                return text.ToString();
            }
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }

        public void Dispose() => _subscriptions.ForEach(x => x.Dispose());

        private static object? Get(object payload, string name)
            => payload is IReadOnlyList<KeyValuePair<string, object>> list
                ? list.FirstOrDefault(p => p.Key == name).Value
                : payload.GetType().GetProperty(name)?.GetValue(payload);
    }

    private static (double Idle, double All) SystemTimes()
    {
        GetSystemTimes(out var idle, out var kernel, out var user);
        return (idle, kernel + user);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
