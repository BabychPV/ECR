// tests/Ecr.Api.Tests/YearWriteBenchTests.cs
#nullable disable
using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// Year of a document in memory, step 1: what does the real write of one calculated document-year cost? Invented data, three
/// shapes; read, calculation, write and the time under the document lock, each for itself; one or many writers; edits meanwhile.
/// </summary>
/// <remarks>
/// Optional (<c>Category=Bench</c>): without <c>ECR_PERF_YEARWRITE</c> nothing runs. <c>arrange</c> builds the database
/// (<c>ECR_TEST_DB</c> + <c>_yw</c>) and leaves it, <c>drop</c> removes it, anything else is a list of measurements separated by
/// <c>;</c>: <c>today:L</c>, <c>one:L:touch=0:runs=3</c>, <c>many:L:writers=4</c>, <c>edits:L:writers=2</c>. No product code depends on it.
/// </remarks>
[Trait(TestCategories.Category, "Bench")]
[Trait("Perf", "YearWrite")]
public sealed class YearWriteBenchTests(ITestOutputHelper output)
{
    private const int Year = 2026;
    private static readonly DateTime Now = new(2026, 12, 24, 9, 0, 0, DateTimeKind.Utc);
    private static readonly (string Shape, int Tables, int Rows, int Documents)[] Shapes = [("S", 1, 10, 8), ("M", 4, 25, 8), ("L", 8, 50, 8)];
    private const int InputColumns = 15;
    private const int FormulaColumns = 4;
    private const int Outputs = 40;

    private sealed record Scenario(int ProjectId, int VersionId, int UserId, int[] Tables, int[] Sheets, int[] Methodologies, Dictionary<string, long[]> Documents);

    private readonly StringBuilder _log = new();

    [Fact]
    public async Task Step_1_the_real_write()
    {
        var plan = Environment.GetEnvironmentVariable("ECR_PERF_YEARWRITE");
        if (string.IsNullOrWhiteSpace(plan)) { return; }

        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            if (plan == "drop") { await DropAsync(); return; }
            if (plan == "arrange") { await ArrangeAsync(); return; }

            var s = JsonSerializer.Deserialize<Scenario>((string)await ScalarAsync("SELECT Body FROM dbo.YearWriteScenario"));
            await using var bench = new Bench(this, s);
            foreach (var step in plan.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = step.Split(':');
                var o = parts.Skip(2).Select(p => p.Split('=')).ToDictionary(p => p[0], p => int.Parse(p[1], CultureInfo.InvariantCulture));
                await bench.RunAsync(parts[0], parts[1], o);
            }
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("ECR_PERF_YEARWRITE_LOG") is { Length: > 0 } file) { await File.AppendAllTextAsync(file, _log.ToString()); }
        }
    }

    private void Say(FormattableString text)
    {
        var line = text.ToString(CultureInfo.InvariantCulture);
        _log.AppendLine(line);
        output.WriteLine(line);
    }

    private static string Database => (Environment.GetEnvironmentVariable("ECR_TEST_DB") ?? "Ecr_B") + "_yw";

    private static string Cs => new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ECR_TEST_SQL")!)
    {
        InitialCatalog = Database, MaxPoolSize = 200, ApplicationName = "year-write",
    }.ConnectionString;

    private static async Task<object> ScalarAsync(string text, string cs = null)
    {
        await using var c = new SqlConnection(cs ?? Cs);
        await c.OpenAsync();
        await using var k = c.CreateCommand();
        k.CommandText = text;
        k.CommandTimeout = 1800;
        return await k.ExecuteScalarAsync();
    }

    private static async Task DropAsync()
    {
        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(Cs) { InitialCatalog = "master", Pooling = false }.ConnectionString;
        await ScalarAsync($"IF DB_ID(N'{Database}') IS NOT NULL BEGIN ALTER DATABASE [{Database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Database}]; END", master);
    }

    // ───────────────────────────── invented data ─────────────────────────────

    private async Task ArrangeAsync()
    {
        var database = SqlServerFixture.WithOwnDatabase("_yw");
        await database.InitializeAsync();
        var cs = database.ConnectionString;
        Assert.Equal(Database, database.DatabaseName);

        // Growth of the files must not land inside a measurement.
        await ScalarAsync("""
            DECLARE @s nvarchar(max) = N'';
            SELECT @s += N'ALTER DATABASE CURRENT MODIFY FILE (NAME = N''' + f.name + N''', SIZE = 3072MB);'
              FROM sys.database_files f WHERE f.type = 1 AND f.size < 393216;
            SELECT @s += N'ALTER DATABASE CURRENT MODIFY FILE (NAME = N''' + f.name + N''', SIZE = ' + v.mb + N'MB);'
              FROM sys.database_files f JOIN sys.filegroups g ON g.data_space_id = f.data_space_id
              CROSS APPLY (SELECT CASE WHEN g.name LIKE N'%HOT%' THEN N'3072' WHEN g.name LIKE N'%AUDIT%' THEN N'256' ELSE N'256' END AS mb) v
             WHERE f.type = 0 AND f.size < 32768 AND g.name NOT LIKE N'%ARCH%';
            EXEC sys.sp_executesql @s;
            """, cs);

        var builder = new TestDocumentBuilder(cs);
        var doc = await builder.BuildAsync(periodKey: (Year * 100) + 1, columnCount: 2, rowCount: 1);
        for (var m = 2; m <= 12; m++) { await builder.AddPeriodAsync(doc, new PeriodKey((Year * 100) + m)); }

        await using var db = builder.CreateContext();
        foreach (var p in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync()) { p.AdvanceTo(PeriodState.Open, Now); }
        await db.SaveChangesAsync();
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

        var (tables, sheets, methodologies) = (new List<int>(), new List<int>(), new List<int>());
        for (var t = 1; t <= Shapes.Max(s => s.Tables); t++)
        {
            var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"YWS{t}"), Name($"Sheet {t}"), 10 + t);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            var table = new TableDef(sheet.Id, EcrCode.Create($"YWT{t}"), Name($"Table {t}"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
            db.TableDefs.Add(table);
            await db.SaveChangesAsync();

            var kind = new ColumnDef(table.Id, EcrCode.Create("KIND"), Name("Kind"), 1, CellDataType.String);
            var inputs = Enumerable.Range(1, InputColumns).Select(i => new ColumnDef(table.Id, EcrCode.Create($"I{i}"), Name($"Input {i}"), 1 + i, CellDataType.Decimal)).ToList();
            var formulas = Enumerable.Range(1, FormulaColumns).Select(i => new ColumnDef(table.Id, EcrCode.Create($"F{i}"), Name($"Formula {i}"), 20 + i, CellDataType.Decimal)).ToList();
            var results = Enumerable.Range(1, 5).Select(i => new ColumnDef(table.Id, EcrCode.Create($"Y{i}"), Name($"Result {i}"), 30 + i, CellDataType.Calculated)).ToList();
            db.ColumnDefs.Add(kind);
            db.ColumnDefs.AddRange(inputs);
            db.ColumnDefs.AddRange(formulas);
            db.ColumnDefs.AddRange(results);
            await db.SaveChangesAsync();

            for (var i = 0; i < FormulaColumns; i++)
            {
                var formula = new FormulaDef(table.Id, FormulaScope.Column, $"[I{i + 1}] * 1.0007 + [I{i + 2}] / 3", ExpressionDialect.Template);
                formula.AssignColumn(formulas[i].Id);
                db.FormulaDefs.Add(formula);
                await db.SaveChangesAsync();
                for (var d = 0; d < 2; d++)
                {
                    db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                        formula.Id, dependsOnKind: 0, table.Id, rowKey: null, inputs[i + d].Id, filterJson: null, periodOffset: null, sortOrder: d));
                }
            }

            var methodology = new Methodology(EcrCode.Create($"YWM{t}"), Name($"Methodology {t}"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var text = new StringBuilder($"rows from YWT{t} where row.KIND == \"gas\";\nvar a = row.F1 * 1.01 + row.I6;\nvar b = row.F2 / 7 + row.I7;\nvar c = row.I8 * row.I9;\n");
            for (var o = 1; o <= Outputs; o++) { text.Append(CultureInfo.InvariantCulture, $"output Y{o}: kg = (a * {o} + b) / 3 + c / {o + 1};\n"); }
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
            version.SetModes(NumericMode.Strict, CalendarMode.Actual, Ecr.Domain.Enums.TraceLevel.Full);
            version.SetScript(text.ToString(), ScriptCompiler.Hash(text.ToString()));
            version.Publish(2, "bench", new DateOnly(2000, 1, 1), testsPassed: true, Now);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync();
            for (var o = 1; o <= Outputs; o++)
            {
                var def = new MethodologyOutput(version.Id, EcrCode.Create($"Y{o}"), unit, o);
                def.SetPerSubstance(false);
                db.MethodologyOutputs.Add(def);
                if (o <= results.Count) { db.CalculationBindings.Add(new CalculationBinding(table.Id, results[o - 1].Id, methodology.Id, $"Y{o}", "{}")); }
            }

            await db.SaveChangesAsync();
            tables.Add(table.Id);
            sheets.Add(sheet.Id);
            methodologies.Add(methodology.Id);
        }

        var role = new Role(EcrCode.Create("YW_WRITER"), Name("Bench writer"));
        db.Roles.Add(role);
        var user = new User("yw_writer", "Bench writer", AuthProvider.Local);
        user.SetPassword("not-a-real-hash");
        db.Users.Add(user);
        await db.SaveChangesAsync();
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, doc.ProjectId, GrantLevel.Write));
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
        await db.SaveChangesAsync();

        var documents = new Dictionary<string, long[]>();
        foreach (var (shape, tableCount, rows, count) in Shapes)
        {
            var made = Enumerable.Range(1, count).Select(i => new Document(doc.ProjectId, $"YW-{shape}{i}", 1, Now)).ToList();
            db.Documents.AddRange(made);
            await db.SaveChangesAsync();
            documents[shape] = [.. made.Select(d => d.Id)];
            foreach (var d in documents[shape]) { await FillAsync(cs, d, [.. tables.Take(tableCount)], rows); }
        }

        var scenario = new Scenario(doc.ProjectId, doc.TemplateVersionId, user.Id, [.. tables], [.. sheets], [.. methodologies], documents);
        await ScalarAsync($"CREATE TABLE dbo.YearWriteScenario (Body nvarchar(max)); INSERT dbo.YearWriteScenario VALUES (N'{JsonSerializer.Serialize(scenario)}'); UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableRow; UPDATE STATISTICS doc.TableInstance; CHECKPOINT;", cs);
        Say($"arranged {database.DatabaseName}: {string.Join(", ", documents.Select(d => $"{d.Key} {d.Value.Length}"))}");
    }

    /// <summary>12 months of one document: instances, rows, 20 cells a row, numbers of the formula cells left for the first calculation.</summary>
    private static async Task FillAsync(string cs, long document, int[] tables, int rows)
    {
        var loader = new BulkCellLoader(cs, 1000);
        var firstInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 12 * tables.Length, CancellationToken.None);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", 12 * tables.Length * rows, CancellationToken.None);
        await ScalarAsync($"""
            SET NOCOUNT ON;
            SELECT m.n AS M, t.n AS T, CAST(j.[value] AS int) AS TableDefId, {firstInstance} + (m.n * {tables.Length}) + t.n AS InstanceId
              INTO #i
              FROM (SELECT TOP (12) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 1 AS n FROM sys.all_objects) m
              CROSS JOIN OPENJSON(N'[{string.Join(',', tables)}]') j CROSS APPLY (SELECT CAST(j.[key] AS int) AS n) t;
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT {(Year * 100) + 1} + M, InstanceId, {document}, TableDefId, SYSUTCDATETIME(), SYSUTCDATETIME() FROM #i;
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, ModifiedAt)
            SELECT {(Year * 100) + 1} + i.M, {firstRow} + ((i.InstanceId - {firstInstance}) * {rows}) + r.n, i.InstanceId, CONCAT(N'ROW-', r.n + 1), r.n + 1, SYSUTCDATETIME()
              FROM #i i CROSS JOIN (SELECT TOP ({rows}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 1 AS n FROM sys.all_objects) r;
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, ValueString, IsCalculated)
            SELECT r.PeriodKey, r.Id, c.Id, i.TableDefId,
                   CASE WHEN c.Code = N'KIND' THEN NULL ELSE CAST(1 + ((r.Id * 7919 + c.Id * 104729) % 1000003) / 977.0 AS decimal(34,16)) END,
                   CASE WHEN c.Code = N'KIND' THEN N'gas' END, CASE WHEN c.Code LIKE N'F%' THEN 1 ELSE 0 END
              FROM #i i JOIN doc.TableRow r ON r.PeriodKey = {(Year * 100) + 1} + i.M AND r.TableInstanceId = i.InstanceId
              JOIN cfg.ColumnDef c ON c.TableDefId = i.TableDefId AND c.Code NOT LIKE N'Y%';
            """, cs);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    // ───────────────────────────── measurement ─────────────────────────────

    private sealed class Quiet : IJobProgress
    {
        public Task ReportAsync(int percent, string message, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Time, CPU, logical reads and writes of the steps of one session.</summary>
    private sealed class Cost(SqlConnection c, bool count)
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private (long Cpu, long Reads, long Writes) _last;
        public readonly Dictionary<string, (double Ms, long Cpu, long Reads, long Writes, int Times)> Parts = [];

        public async Task StartAsync()
        {
            if (count) { _last = await SessionAsync(); }
            _watch.Restart();
        }

        public async Task MarkAsync(string name)
        {
            var ms = _watch.Elapsed.TotalMilliseconds;
            (long Cpu, long Reads, long Writes) now = count ? await SessionAsync() : default;
            var was = Parts.GetValueOrDefault(name);
            Parts[name] = (was.Ms + ms, was.Cpu + now.Cpu - _last.Cpu, was.Reads + now.Reads - _last.Reads, was.Writes + now.Writes - _last.Writes, was.Times + 1);
            _last = now;
            _watch.Restart();
        }

        private async Task<(long Cpu, long Reads, long Writes)> SessionAsync()
        {
            await using var k = c.CreateCommand();
            k.CommandText = "SELECT CAST(cpu_time AS bigint), logical_reads, writes FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
            if (Tx is not null) { k.Transaction = Tx; }
            await using var r = await k.ExecuteReaderAsync();
            await r.ReadAsync();
            return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2));
        }

        public SqlTransaction Tx { get; set; }
    }

    private sealed class Written
    {
        public int Results, Inputs, Cells, Retries, Left;
        public double Invisible, Lock, LockWait, Purge, Total;
        public ConcurrentBag<double> Holds = [];
        public Dictionary<string, (double Ms, long Cpu, long Reads, long Writes, int Times)> Parts;
    }

    private sealed class Bench : IAsyncDisposable
    {
        private readonly YearWriteBenchTests _t;
        private readonly Scenario _s;
        private readonly ServiceProvider _memory;
        private readonly ServiceProvider _product;
        private int _turn;

        public Bench(YearWriteBenchTests t, Scenario s)
        {
            (_t, _s) = (t, s);
            _product = Provider(s.UserId, null);
            _memory = Provider(null, services =>
            {
                services.AddScoped<ICellStore>(_ => new BenchCells(BenchYear.Ambient.Value));
                services.AddScoped<RowStore>();
                services.AddScoped<IRowStore>(sp => BenchPort<IRowStore>.Make(sp.GetRequiredService<RowStore>(), BenchPorts.Rows));
                services.AddScoped<IUnitOfWork>(_ => BenchPort<IUnitOfWork>.Make(null, BenchPorts.UnitOfWork));
                services.AddScoped<ISheetEditGate>(_ => BenchPort<ISheetEditGate>.Make(null, BenchPorts.Gate));
                services.AddScoped<IAuditWriter>(_ => BenchPort<IAuditWriter>.Make(null, BenchPorts.Audit));
                services.AddScoped<FormulaErrorStore>();
                services.AddScoped<IFormulaErrorStore>(sp => BenchPort<IFormulaErrorStore>.Make(sp.GetRequiredService<FormulaErrorStore>(), BenchPorts.Errors));
                services.AddScoped<PeriodStore>();
                services.AddScoped<IPeriodStore>(sp => BenchPort<IPeriodStore>.Make(sp.GetRequiredService<PeriodStore>(), BenchPorts.Periods));
                services.AddScoped<CalculationResultStore>();
                services.AddScoped<ICalculationResultStore>(sp => BenchPort<ICalculationResultStore>.Make(sp.GetRequiredService<CalculationResultStore>(), BenchPorts.Results));
                services.AddScoped<ICurrentResultFilterReader>(sp => BenchPort<ICurrentResultFilterReader>.Make(sp.GetRequiredService<CalculationResultStore>(), BenchPorts.Results));
            });
        }

        private static ServiceProvider Provider(int? user, Action<IServiceCollection> more)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string> { ["ConnectionStrings:Ecr"] = Cs })
                .Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddEcrInfrastructure(configuration);
            services.AddEcrCalculations();
            services.AddEcrApplication();
            var who = Substitute.For<ICurrentUser>();
            who.UserId.Returns(user);
            who.UserName.Returns("yw_writer");
            who.Language.Returns("en");
            who.CorrelationId.Returns("bench");
            services.AddSingleton(who);
            services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
            services.AddSingleton(new Ecr.Infrastructure.Caching.CacheLifetimes(TimeSpan.FromHours(3), TimeSpan.FromHours(3), revision: TimeSpan.FromHours(3)));
            services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
            more?.Invoke(services);
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
        }

        public async ValueTask DisposeAsync()
        {
            await _memory.DisposeAsync();
            await _product.DisposeAsync();
        }

        public async Task RunAsync(string kind, string shape, Dictionary<string, int> o)
        {
            var documents = _s.Documents[shape];
            var runs = o.GetValueOrDefault("runs", 1);
            var touch = o.GetValueOrDefault("touch", 0);
            var batch = o.GetValueOrDefault("batch", 2000);
            _t.Say($"== {kind} {shape} {string.Join(' ', o.Select(p => $"{p.Key}={p.Value}"))} | processors {Environment.ProcessorCount}, started {DateTime.Now:HH:mm:ss}");
            for (var run = 1; run <= runs; run++)
            {
                switch (kind)
                {
                    case "today": await TodayAsync(documents[0]); break;
                    case "one": await OneAsync(shape, documents[(run - 1) % documents.Length], run, touch, batch, o.GetValueOrDefault("count", 0) == 1, o.GetValueOrDefault("verify", 0) == 1); break;
                    case "many": await ManyAsync(documents, o.GetValueOrDefault("writers", 4), touch, batch, 0); break;
                    case "edits": await ManyAsync(documents, o.GetValueOrDefault("writers", 2), touch, batch, o.GetValueOrDefault("every", 500)); break;
                    default: throw new ArgumentException(kind);
                }
            }
        }

        // ── today's path, for scale ──
        private async Task TodayAsync(long document)
        {
            await using var provider = Provider(null, null);
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => true);
            var log = await LogBytesAsync();
            var watch = Stopwatch.StartNew();
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            object payload = new RecalculationRequest(ProjectId: _s.ProjectId, DocumentId: document, PeriodKey: null, TriggeredByUserId: 1, Year: Year, ForceFull: true);
            var steps = 0;
            while (true)
            {
                await using var scope = provider.CreateAsyncScope();
                steps++;
                try
                {
                    await scope.ServiceProvider.GetRequiredService<IRecalculationJob>().ExecuteAsync(payload, new Quiet(), CancellationToken.None);
                    break;
                }
                catch (JobContinuedException next) { payload = next.PayloadJson; }
            }

            _t.Say($"   TODAY document {document}: {watch.Elapsed.TotalMilliseconds:0} ms in {steps} steps, commands {counter.Tally.Snapshot().Total}, own cpu {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds:0} ms, log {(await LogBytesAsync() - log) / 1048576.0:0.0} MB, current results {await ScalarAsync($"SELECT COUNT(*) FROM calc.CalculationRun r JOIN calc.CalculationResult x ON x.CalculationRunId=r.Id AND x.PeriodKey=r.PeriodKey WHERE r.DocumentId={document} AND r.Status='Current'")}, inputs {await ScalarAsync($"SELECT COUNT(*) FROM calc.CalculationRun r JOIN calc.CalculationInput x ON x.CalculationRunId=r.Id AND x.PeriodKey=r.PeriodKey WHERE r.DocumentId={document} AND r.Status='Current'")}");
        }

        // ── one document, each part for itself ──
        private async Task OneAsync(string shape, long document, int run, int touch, int batch, bool count, bool verify)
        {
            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => true);
            var memory = GC.GetTotalMemory(true);
            await using var c = new SqlConnection(Cs);
            await c.OpenAsync();
            var cost = new Cost(c, count);
            await cost.StartAsync();
            var y = new BenchYear();
            var watch = Stopwatch.StartNew();
            await y.ReadAsync(c, document, Year, cost.MarkAsync);
            var (read, readCommands) = (watch.Elapsed.TotalMilliseconds, counter.Tally.Snapshot().Total);
            y.BytesHeld = GC.GetTotalMemory(true) - memory;
            counter.Tally.Reset();
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            watch.Restart();
            var (formulas, methodologies) = await CalculateAsync(y);
            var (calculate, calculateCommands) = (watch.Elapsed.TotalMilliseconds, counter.Tally.Snapshot().Total);
            cpu = Process.GetCurrentProcess().TotalProcessorTime - cpu;
            if (verify) { Verify(y); }
            y.Finish(y.Stored.Count == 0 ? -1 : touch, ++_turn);
            counter.Tally.Reset();
            var log = await LogBytesAsync();
            var w = await WriteAsync(y, batch, count, null);
            var writeCommands = counter.Tally.Snapshot().Total;
            var logged = (await LogBytesAsync() - log) / 1048576.0;
            _t.Say($"   run {run} document {document}: cells {y.ByAddress.Count}, results {w.Results}, inputs {w.Inputs}, changed cells {w.Cells} | READ {read:0} ms, {readCommands} commands, {y.BytesHeld / 1048576} MB kept | CALCULATE {calculate:0} ms (formulas {formulas:0}, methodologies {methodologies:0}), own cpu {cpu.TotalMilliseconds:0} ms, live commands {calculateCommands} | WRITE {w.Total:0} ms = invisible {w.Invisible:0} + document lock {w.Lock:0} + purge {w.Purge:0}, {writeCommands} commands, log {logged:0.0} MB | one month held median {Pc(w.Holds, .5):0}, max {Pc(w.Holds, 1):0} ms, retries {w.Retries}");
            if (count || run == 1)
            {
                foreach (var (n, p) in cost.Parts.Concat(w.Parts)) { _t.Say($"      {n,-34} {p.Ms,7:0} ms, sql cpu {p.Cpu,6} ms, pages {p.Reads,8}, writes {p.Writes,6}, times {p.Times}"); }
                _t.Say($"      answered by the product store during the calculation: {string.Join(", ", y.Fell.OrderByDescending(f => f.Value).Take(8).Select(f => $"{f.Key} {f.Value}"))}");
            }
        }

        private static double Pc(IEnumerable<double> values, double q)
        {
            var l = values.Order().ToList();
            return l.Count == 0 ? 0 : l[Math.Min(l.Count - 1, (int)(l.Count * q))];
        }

        private void Verify(BenchYear y)
        {
            static (int, int, long?, string, string) K(BenchYear.Res r) => (r.P, r.V, r.T, r.Row, r.Code);
            var stored = y.Stored.ToDictionary(K, r => (r.Val, r.Unit));
            var mine = y.Results.Values.SelectMany(r => r).ToDictionary(K, r => (r.Val, r.Unit));
            var different = mine.Count(m => !stored.TryGetValue(m.Key, out var v) || v != m.Value);
            _t.Say($"   VERIFY against the stored results: mine {mine.Count}, stored {stored.Count}, different or missing there {different}, missing here {stored.Keys.Count(k => !mine.ContainsKey(k))}; formula cells changed by the calculation {y.Before.Count(b => b.Value?.ValueNumeric != y.ByAddress[b.Key].ValueNumeric)}");
        }

        private async Task<(double Formulas, double Methodologies)> CalculateAsync(BenchYear y)
        {
            BenchYear.Ambient.Value = y;
            using var cache = CalculationJobCache.Begin();
            cache.Cache.Announce(_s.Methodologies);
            var methodologyOf = _s.Tables.Zip(_s.Methodologies).ToDictionary(p => p.First, p => p.Second);
            using var scope = _memory.CreateScope();
            var formulas = scope.ServiceProvider.GetRequiredService<RecalculationService>();
            var runner = scope.ServiceProvider.GetRequiredService<ICalculationRunner>();
            var (f, m) = (0d, 0d);
            foreach (var p in y.InstByPeriod.Keys.Order())
            {
                var watch = Stopwatch.StartNew();
                await formulas.RecalculateAllAsync(y.Doc, new PeriodKey(p), CancellationToken.None);
                f += watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                var bindings = y.InstByPeriod[p].Where(i => methodologyOf.ContainsKey(i.TableDefId)).Select(i => new CalculationBindingRef(i.TableInstanceId, methodologyOf[i.TableDefId])).ToList();
                var profile = await runner.RunAsync(y.RunOf(p), y.Doc, new PeriodKey(p), bindings, new Quiet(), Now, CancellationToken.None);
                y.Statuses[p] = profile.RowStatuses ?? [];
                m += watch.Elapsed.TotalMilliseconds;
            }

            return (f, m);
        }

        // ── many writers, and edits meanwhile ──
        private async Task ManyAsync(long[] documents, int writers, int touch, int batch, int editEveryMs)
        {
            // Read and calculated first: only the write is concurrent.
            var years = new List<BenchYear>();
            foreach (var d in documents.Take(editEveryMs > 0 ? writers : documents.Length))
            {
                await using var c = new SqlConnection(Cs);
                await c.OpenAsync();
                var y = new BenchYear();
                await y.ReadAsync(c, d, Year, _ => Task.CompletedTask);
                await CalculateAsync(y);
                y.Finish(y.Stored.Count == 0 ? -1 : touch, ++_turn);
                years.Add(y);
            }

            using var stop = new CancellationTokenSource();
            var edits = new ConcurrentBag<(double Ms, string Error)>();
            var submits = new ConcurrentBag<(double Ms, string Error)>();
            Task people = Task.CompletedTask;
            if (editEveryMs > 0)
            {
                using var warm = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await PeopleAsync(documents[..writers], editEveryMs, edits, submits, warm.Token);
                _t.Say($"   people alone: {Text(edits)}; submission lock {Text(submits)}");
                edits.Clear();
                submits.Clear();
                foreach (var y in years) { y.Watermark = Convert.ToInt64(await ScalarAsync("SELECT CAST(IDENT_CURRENT('aud.CellChange') AS bigint)"), CultureInfo.InvariantCulture); }
                people = PeopleAsync(documents[..writers], editEveryMs, edits, submits, stop.Token);
            }

            var log = await LogBytesAsync();
            var waits = await WaitsAsync();
            var queue = new ConcurrentQueue<BenchYear>(years);
            var done = new ConcurrentBag<Written>();
            var wall = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, writers).Select(_ => Task.Run(async () =>
            {
                while (queue.TryDequeue(out var y)) { done.Add(await WriteAsync(y, batch, false, editEveryMs > 0 ? y.Watermark : null)); }
            })));
            wall.Stop();
            await stop.CancelAsync();
            await people;
            var after = await WaitsAsync();
            var all = done.ToList();
            _t.Say($"   {writers} writers, {all.Count} documents: wall {wall.Elapsed.TotalMilliseconds:0} ms = {wall.Elapsed.TotalMilliseconds / all.Count:0} per document | per document total median {Pc(all.Select(w => w.Total), .5):0}, max {Pc(all.Select(w => w.Total), 1):0} | invisible median {Pc(all.Select(w => w.Invisible), .5):0} | document lock median {Pc(all.Select(w => w.Lock), .5):0}, max {Pc(all.Select(w => w.Lock), 1):0} | purge median {Pc(all.Select(w => w.Purge), .5):0} | one month held median {Pc(all.SelectMany(w => w.Holds), .5):0}, p95 {Pc(all.SelectMany(w => w.Holds), .95):0}, max {Pc(all.SelectMany(w => w.Holds), 1):0} | retries {all.Sum(w => w.Retries)}, months left because an input changed {all.Sum(w => w.Left)} of {all.Count * 12} | log {(await LogBytesAsync() - log) / 1048576.0:0.0} MB");
            _t.Say($"      waits, ms: {string.Join(", ", after.Select(a => (a.Key, Ms: a.Value - waits.GetValueOrDefault(a.Key))).Where(a => a.Ms > 20).OrderByDescending(a => a.Ms).Take(8).Select(a => $"{a.Key} {a.Ms}"))}");
            if (editEveryMs > 0) { _t.Say($"   people during the write: {Text(edits)}; submission lock {Text(submits)}"); }
        }

        private static string Text(IEnumerable<(double Ms, string Error)> all)
        {
            var ok = all.Where(e => e.Error is null).Select(e => e.Ms).ToList();
            var bad = all.Where(e => e.Error is not null).GroupBy(e => e.Error).Select(g => $"{g.Count()} x {g.Key}").Take(3).ToList();
            return string.Create(CultureInfo.InvariantCulture, $"{ok.Count} ok, median {Pc(ok, .5):0}, p95 {Pc(ok, .95):0}, max {Pc(ok, 1):0} ms{(bad.Count == 0 ? "" : "; refused " + string.Join(" / ", bad))}");
        }

        /// <summary>A person changes an input of June through the product's handler; another takes the lock a submission takes.</summary>
        private async Task PeopleAsync(long[] documents, int everyMs, ConcurrentBag<(double, string)> edits, ConcurrentBag<(double, string)> submits, CancellationToken stop)
        {
            var random = new Random(7);
            async Task LoopAsync(ConcurrentBag<(double, string)> into, Func<long, Task<double>> act)
            {
                while (!stop.IsCancellationRequested)
                {
                    long d;
                    lock (random) { d = documents[random.Next(documents.Length)]; }
                    try { into.Add((await act(d), null)); }
                    catch (Exception e) { into.Add((0, $"{e.GetType().Name}: {e.Message[..Math.Min(110, e.Message.Length)]}")); }
                    try { await Task.Delay(everyMs, stop); } catch (OperationCanceledException) { return; }
                }
            }

            await Task.WhenAll(
                LoopAsync(edits, async d =>
                {
                    long instance;
                    string row, version;
                    int n;
                    lock (random) { n = random.Next(1, 9); }
                    await using (var c = new SqlConnection(Cs))
                    {
                        await c.OpenAsync(CancellationToken.None);
                        await using var k = c.CreateCommand();
                        k.CommandText = "SELECT TOP 1 i.Id, r.RowKey, r.RowVersion FROM doc.TableInstance i JOIN doc.TableRow r ON r.PeriodKey=i.PeriodKey AND r.TableInstanceId=i.Id WHERE i.DocumentId=@d AND i.PeriodKey=@p AND r.Ordinal=@n ORDER BY i.Id";
                        k.Parameters.AddWithValue("@d", d);
                        k.Parameters.AddWithValue("@p", (Year * 100) + 6);
                        k.Parameters.AddWithValue("@n", n);
                        await using var r = await k.ExecuteReaderAsync(CancellationToken.None);
                        await r.ReadAsync(CancellationToken.None);
                        (instance, row, version) = (r.GetInt64(0), r.GetString(1), Convert.ToBase64String((byte[])r.GetValue(2)));
                    }

                    await using var scope = _product.CreateAsyncScope();
                    var watch = Stopwatch.StartNew();
                    await scope.ServiceProvider.GetRequiredService<PatchCellsHandler>().HandleAsync(
                        new PatchCellsRequest(instance, (Year * 100) + 6, "UserEdit", [new PatchRow(row, version, [new PatchCell("I14", (decimal)(Stopwatch.GetTimestamp() % 100000) / 7m)])], true), CancellationToken.None);
                    return watch.Elapsed.TotalMilliseconds;
                }),
                LoopAsync(submits, async d =>
                {
                    await using var scope = _product.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
                    var gate = scope.ServiceProvider.GetRequiredService<ISheetEditGate>();
                    int month, sheet;
                    lock (random) { (month, sheet) = (random.Next(1, 13), _s.Sheets[random.Next(_s.Sheets.Length)]); }
                    var watch = Stopwatch.StartNew();
                    await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                    {
                        await using var tx = await db.Database.BeginTransactionAsync();
                        await gate.EnterStructureForPeriodAsync(d, false, (Year * 100) + month, CancellationToken.None);
                        await gate.EnterSubmitAsync(d, sheet, new PeriodKey((Year * 100) + month), CancellationToken.None);
                        await tx.RollbackAsync();
                    });
                    return watch.Elapsed.TotalMilliseconds;
                }));
        }

        private static async Task<long> LogBytesAsync()
            => Convert.ToInt64(await ScalarAsync("SELECT SUM(v.num_of_bytes_written) FROM sys.database_files f CROSS APPLY sys.dm_io_virtual_file_stats(DB_ID(), f.file_id) v WHERE f.type = 1"), CultureInfo.InvariantCulture);

        private static async Task<Dictionary<string, long>> WaitsAsync()
        {
            var all = new Dictionary<string, long>();
            await using var c = new SqlConnection(Cs);
            await c.OpenAsync();
            await using var k = c.CreateCommand();
            k.CommandText = "SELECT wait_type, wait_time_ms FROM sys.dm_os_wait_stats WHERE wait_type LIKE 'LCK%' OR wait_type LIKE 'PAGEIOLATCH%' OR wait_type LIKE 'PAGELATCH%' OR wait_type IN ('WRITELOG','RESOURCE_SEMAPHORE','LOGBUFFER','SOS_SCHEDULER_YIELD','LATCH_EX')";
            await using var r = await k.ExecuteReaderAsync();
            while (await r.ReadAsync()) { all[r.GetString(0)] = r.GetInt64(1); }
            return all;
        }

        // ── the write itself ──
        private static object N(object value) => value ?? DBNull.Value;

        private static DataTable Table(params (string Name, Type Type)[] columns)
        {
            var t = new DataTable();
            foreach (var (name, type) in columns) { t.Columns.Add(name, type); }
            return t;
        }

        private static async Task BulkAsync(SqlConnection c, SqlTransaction tx, string to, DataTable t, int batch)
        {
            if (t.Rows.Count == 0) { return; }
            using var b = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints, tx) { DestinationTableName = to, BulkCopyTimeout = 300, BatchSize = batch };
            foreach (DataColumn d in t.Columns) { b.ColumnMappings.Add(d.ColumnName, d.ColumnName); }
            await b.WriteToServerAsync(t);
        }

        private static async Task<long> RangeAsync(SqlConnection c, SqlTransaction tx, int size)
        {
            await using var k = new SqlCommand("sys.sp_sequence_get_range", c, tx) { CommandType = CommandType.StoredProcedure };
            k.Parameters.AddWithValue("@sequence_name", "calc.CalculationResultSeq");
            k.Parameters.AddWithValue("@range_size", (long)size);
            var first = new SqlParameter("@range_first_value", SqlDbType.Variant) { Direction = ParameterDirection.Output };
            k.Parameters.Add(first);
            await k.ExecuteNonQueryAsync();
            return Convert.ToInt64(first.Value, CultureInfo.InvariantCulture);
        }

        /// <summary>Section 4 of the design. With <paramref name="watermark"/> a month whose inputs changed since is left, and every later one.</summary>
        private async Task<Written> WriteAsync(BenchYear y, int batch, bool count, long? watermark)
        {
            var w = new Written();
            var all = Stopwatch.StartNew();
            var months = y.InstByPeriod.Keys.Order().ToList();
            await using var scope = _product.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<EcrDbContext>();
            await db.Database.OpenConnectionAsync();
            var c = (SqlConnection)db.Database.GetDbConnection();
            var cost = new Cost(c, count);
            await cost.StartAsync();

            // 1. What nobody sees yet, without any lock of the document: a transaction per month, as the runs are per month.
            var ids = new Dictionary<int, long>();
            await using (var k = new SqlCommand("INSERT calc.CalculationRun(ProjectId,PeriodKey,TriggeredByUserId,Status,StartedAt,DocumentId,RegistryAsOfUtc,FullAsOfUtc,InputsCellChangeWatermark) OUTPUT inserted.PeriodKey,inserted.Id SELECT @r,j.p,1,N'Running',SYSUTCDATETIME(),@d,SYSUTCDATETIME(),SYSUTCDATETIME(),@w FROM OPENJSON(@p) WITH(p int '$') j", c))
            {
                k.Parameters.AddWithValue("@r", y.Project);
                k.Parameters.AddWithValue("@d", y.Doc);
                k.Parameters.AddWithValue("@w", y.Watermark);
                k.Parameters.AddWithValue("@p", JsonSerializer.Serialize(months));
                await using var r = await k.ExecuteReaderAsync();
                while (await r.ReadAsync()) { ids[r.GetInt32(0)] = r.GetInt64(1); }
            }

            await cost.MarkAsync("runs");
            foreach (var p in months)
            {
                var results = Table(("PeriodKey", typeof(int)), ("Id", typeof(long)), ("CalculationRunId", typeof(long)), ("MethodologyVersionId", typeof(int)), ("DocumentId", typeof(long)), ("SourceRowKey", typeof(string)), ("OutputCode", typeof(string)), ("Value", typeof(decimal)), ("UnitId", typeof(int)), ("SubstanceEntryId", typeof(int)), ("Kind", typeof(byte)), ("TableInstanceId", typeof(long)));
                var mine = y.Results.GetValueOrDefault(p) ?? [];
                await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
                cost.Tx = tx;
                var id = mine.Count > 0 ? await RangeAsync(c, tx, mine.Count) : 0;
                foreach (var x in mine.OrderBy(x => x.Kind).ThenBy(x => x.T)) { results.Rows.Add(p, id++, ids[p], x.V, y.Doc, N(x.Row), x.Code, x.Val, x.Unit, DBNull.Value, x.Kind, N(x.T)); }
                var inputs = Table(("Id", typeof(long)), ("PeriodKey", typeof(int)), ("CalculationRunId", typeof(long)), ("DocumentId", typeof(long)), ("SourceRowKey", typeof(string)), ("ArgumentCode", typeof(string)), ("Value", typeof(decimal)), ("ValueString", typeof(string)), ("UnitId", typeof(int)), ("TableInstanceId", typeof(long)));
                var arguments = y.Inputs.Where(i => i.P == p).ToList();
                id = arguments.Count > 0 ? await RangeAsync(c, tx, arguments.Count) : 0;
                foreach (var i in arguments) { inputs.Rows.Add(id++, p, ids[p], y.Doc, N(i.Row), i.Code, N(i.Val), N(i.Text), N(i.Unit), N(i.T)); }
                var statuses = Table(("CalculationRunId", typeof(long)), ("TableInstanceId", typeof(long)), ("RowKey", typeof(string)), ("MethodologyId", typeof(int)), ("DocumentId", typeof(long)), ("PeriodKey", typeof(int)), ("Reason", typeof(byte)));
                foreach (var s in y.Statuses[p].DistinctBy(s => (s.TableInstanceId, s.RowKey, s.MethodologyId))) { statuses.Rows.Add(ids[p], s.TableInstanceId, s.RowKey, s.MethodologyId, y.Doc, p, (byte)s.Reason); }
                await cost.MarkAsync("rows prepared in memory, ids");
                await BulkAsync(c, tx, "calc.CalculationResult", results, batch);
                await cost.MarkAsync("results");
                await BulkAsync(c, tx, "calc.CalculationInput", inputs, batch);
                await cost.MarkAsync("inputs");
                await BulkAsync(c, tx, "calc.CalculationRowStatus", statuses, batch);
                await cost.MarkAsync("row outcomes");
                await tx.CommitAsync();
                cost.Tx = null;
                await cost.MarkAsync("commit of the invisible part");
                w.Results += results.Rows.Count;
                w.Inputs += inputs.Rows.Count;
            }

            var cells = Table(("PeriodKey", typeof(int)), ("TableRowId", typeof(long)), ("ColumnDefId", typeof(int)), ("TableDefId", typeof(int)), ("RowKey", typeof(string)), ("OldNumeric", typeof(decimal)), ("ValueNumeric", typeof(decimal)), ("ValueString", typeof(string)), ("IsEmpty", typeof(bool)));
            foreach (var x in y.Changed) { cells.Rows.Add(x.A.PeriodKey.Value, x.A.TableRowId, x.A.ColumnDefId, x.Table, x.Key, N(x.Old?.ValueNumeric), N(x.New.ValueNumeric), N(x.New.ValueString), x.New.IsEmpty); }
            w.Cells = cells.Rows.Count;
            if (w.Cells > 0)
            {
                await using (var k = new SqlCommand("CREATE TABLE #w(PeriodKey int,TableRowId bigint,ColumnDefId int,TableDefId int,RowKey nvarchar(100) COLLATE DATABASE_DEFAULT,OldNumeric decimal(34,16),ValueNumeric decimal(34,16),ValueString nvarchar(4000) COLLATE DATABASE_DEFAULT,IsEmpty bit,PRIMARY KEY(PeriodKey,TableRowId,ColumnDefId))", c)) await k.ExecuteNonQueryAsync();
                await BulkAsync(c, null, "#w", cells, 0);
                await cost.MarkAsync("changed cells to a temporary table");
            }

            w.Invisible = all.Elapsed.TotalMilliseconds;

            // 2. The switch, month by month, in the order of #1431.
            var gate = sp.GetRequiredService<ISheetEditGate>();
            var store = sp.GetRequiredService<ICalculationResultStore>();
            var issues = sp.GetRequiredService<ICalculationIssueStore>();
            var periods = sp.GetRequiredService<IPeriodStore>();
            var uow = sp.GetRequiredService<IUnitOfWork>();
            var sheetOf = _s.Tables.Zip(_s.Sheets).ToDictionary(p => p.First, p => p.Second);
            var gone = new List<SupersededRun>();
            var ct = CancellationToken.None;
            var watch = Stopwatch.StartNew();
            await using (var lease = await RecalculationDocumentLock.AcquireAsync(db, y.Doc, TimeSpan.FromSeconds(60), ct, months))
            {
                w.LockWait = watch.Elapsed.TotalMilliseconds;
                await cost.MarkAsync("document lock taken");
                watch.Restart();
                foreach (var p in months)
                {
                    if (w.Left > 0) { w.Left++; continue; }
                    for (var attempt = 1; ; attempt++)
                    {
                        db.ChangeTracker.Clear();
                        IReadOnlyList<SupersededRun> old = [];
                        var hold = new Stopwatch();
                        var changed = false;
                        try
                        {
                            await uow.ExecuteInTransactionAsync(async _ =>
                            {
                                (changed, old) = (false, []);
                                var tx = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
                                cost.Tx = tx;
                                hold.Restart();
                                await gate.EnterStructureForPeriodAsync(y.Doc, false, p, ct);
                                var sheets = y.InstByPeriod[p].Where(i => sheetOf.ContainsKey(i.TableDefId)).Select(i => sheetOf[i.TableDefId]).Distinct().Order().Select(s => new SheetPeriod(s, null, p)).ToList();
                                if ((await gate.EnterSheetsWaitingForFirstAsync(y.Doc, sheets, false, ct)).Contains(DocumentStatus.Approved)) { throw new InvalidOperationException("approved meanwhile"); }
                                if (await periods.HoldForRecalculationAsync(y.Doc, p, false, ct) != Ecr.Application.Calculations.RecalculationWriteDenial.None) { throw new InvalidOperationException("month refused"); }
                                await cost.MarkAsync("structure, sheets, month");
                                await using (var k = new SqlCommand("SELECT CASE WHEN EXISTS(SELECT 1 FROM aud.CellChange WHERE DocumentId=@d AND PeriodKey BETWEEN @a AND @b AND Id>@w AND Origin<>N'Recalculation') THEN 1 ELSE 0 END", c, tx))
                                {
                                    k.Parameters.AddWithValue("@d", y.Doc);
                                    k.Parameters.AddWithValue("@a", (Year * 100) + 1);
                                    k.Parameters.AddWithValue("@b", p);
                                    k.Parameters.AddWithValue("@w", watermark ?? long.MaxValue);
                                    changed = (int)await k.ExecuteScalarAsync(ct) == 1;
                                }

                                await cost.MarkAsync("did an input change");
                                if (changed) { return; }
                                if (w.Cells > 0)
                                {
                                    await using var k = new SqlCommand("""
                                        UPDATE x SET ValueNumeric=w.ValueNumeric,ValueString=w.ValueString,IsEmpty=w.IsEmpty,IsCalculated=1 FROM #w w JOIN doc.CellValue x WITH(ROWLOCK) ON x.PeriodKey=w.PeriodKey AND x.TableRowId=w.TableRowId AND x.ColumnDefId=w.ColumnDefId WHERE w.PeriodKey=@p AND x.PeriodKey=@p OPTION(RECOMPILE,LOOP JOIN,FORCE ORDER);
                                        INSERT doc.CellValue(PeriodKey,TableRowId,ColumnDefId,TableDefId,ValueNumeric,ValueString,IsCalculated,IsEmpty) SELECT w.PeriodKey,w.TableRowId,w.ColumnDefId,w.TableDefId,w.ValueNumeric,w.ValueString,1,w.IsEmpty FROM #w w WHERE w.PeriodKey=@p AND NOT EXISTS(SELECT 1 FROM doc.CellValue x WHERE x.PeriodKey=@p AND x.TableRowId=w.TableRowId AND x.ColumnDefId=w.ColumnDefId) OPTION(RECOMPILE,LOOP JOIN);
                                        INSERT aud.CellChange(ChangedAt,PeriodKey,DocumentId,TableRowId,RowKey,ColumnDefId,OldValue,NewValue,ChangedByUserId,Origin,IsLateEdit) SELECT SYSUTCDATETIME(),PeriodKey,@d,TableRowId,RowKey,ColumnDefId,CONVERT(nvarchar(80),OldNumeric),CONVERT(nvarchar(80),ValueNumeric),1,N'Recalculation',0 FROM #w WHERE PeriodKey=@p;
                                        UPDATE i SET ModifiedAt=SYSUTCDATETIME() FROM doc.TableInstance i WHERE i.PeriodKey=@p AND i.DocumentId=@d AND i.TableDefId IN (SELECT TableDefId FROM #w WHERE PeriodKey=@p);
                                        """, c, tx);
                                    k.Parameters.AddWithValue("@p", p);
                                    k.Parameters.AddWithValue("@d", y.Doc);
                                    await k.ExecuteNonQueryAsync(ct);
                                    await cost.MarkAsync("changed cells and journal");
                                }

                                await store.ChangedResultsAsync(ids[p], y.Doc, _s.Methodologies, ct);
                                await cost.MarkAsync("comparison with the current results");
                                old = await store.SwitchCurrentRunAsync(ids[p], "{}", ct);
                                await issues.CarryOverAsync(ids[p], [.. old.Select(x => x.RunId)], ct);
                                await db.SaveChangesAsync(ct);
                                await cost.MarkAsync("switch, issues");
                            }, ct);
                            hold.Stop();
                            cost.Tx = null;
                            await cost.MarkAsync("commit of the switch");
                            w.Holds.Add(hold.Elapsed.TotalMilliseconds);
                            if (changed) { w.Left++; }
                            gone.AddRange(old);
                            break;
                        }
                        catch (Exception e) when (attempt < 40 && (e is Ecr.Application.Errors.ConcurrencyConflictException || e.GetBaseException() is SqlException { Number: 1205 or 1222 }))
                        {
                            cost.Tx = null;
                            w.Retries++;
                            await Task.Delay(100, ct);
                        }
                    }
                }

                await using (var k = new SqlCommand("UPDATE calc.CalculationRun SET CellChangeWatermark=CAST(IDENT_CURRENT('aud.CellChange') AS bigint) WHERE Id IN (SELECT CAST([value] AS bigint) FROM OPENJSON(@i)) AND Status=N'Current'", c))
                {
                    k.Parameters.AddWithValue("@i", JsonSerializer.Serialize(ids.Values));
                    await k.ExecuteNonQueryAsync(ct);
                }

                await cost.MarkAsync("limit of the journal");
                w.Lock = watch.Elapsed.TotalMilliseconds;
            }

            // 3. After the lock. Runs of months that were left are closed here only to keep the measurement clean.
            if (w.Left > 0)
            {
                await using var k = new SqlCommand("UPDATE calc.CalculationRun SET Status=N'Superseded', FinishedAt=SYSUTCDATETIME() OUTPUT inserted.Id,inserted.PeriodKey WHERE Status=N'Running' AND Id IN (SELECT CAST([value] AS bigint) FROM OPENJSON(@i))", c);
                k.Parameters.AddWithValue("@i", JsonSerializer.Serialize(ids.Values));
                await using var r = await k.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) { gone.Add(new SupersededRun(r.GetInt64(0), r.GetInt32(1), y.Doc)); }
            }

            watch.Restart();
            await cost.StartAsync();
            if (gone.Count > 0) { await store.PurgeSupersededRunsAsync(gone, ct); }
            w.Purge = watch.Elapsed.TotalMilliseconds;
            await cost.MarkAsync("old runs removed");
            w.Total = all.Elapsed.TotalMilliseconds;
            w.Parts = cost.Parts;
            return w;
        }
    }
}
