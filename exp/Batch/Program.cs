using System.Collections.Concurrent; using System.Data; using System.Diagnostics; using System.Globalization; using System.Reflection; using System.Threading.Channels;
using Ecr.Application; using Ecr.Application.Calculations; using Ecr.Application.Common; using Ecr.Application.Ports; using Ecr.Application.Recalculation; using Ecr.Calculations;
using Ecr.Domain.Enums; using Ecr.Domain.ValueObjects; using Ecr.Infrastructure; using Ecr.Infrastructure.Jobs; using Ecr.Infrastructure.Persistence;
using Exp; using Microsoft.Data.SqlClient; using Microsoft.EntityFrameworkCore; using Microsoft.Extensions.Configuration; using Microsoft.Extensions.DependencyInjection; using Microsoft.Extensions.Logging;

// THROWAWAY: staged batch over many documents. Reads EcrScratch_tb with SELECT only; the only write is a #temp table in a rolled-back transaction.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (File.Exists(@"G:\ecr-wt\LOAD-RUNNING.txt") && Environment.GetEnvironmentVariable("MY_TURN") != "1") { Console.WriteLine("LOAD-RUNNING: not started"); return 9; }
string Arg(string n, string d) { var i = Array.IndexOf(args, "--" + n); return i >= 0 ? args[i + 1] : d; }
var docsArg = Arg("docs", "206,207"); var year = int.Parse(Arg("year", "2026")); var chunk = int.Parse(Arg("chunk", "5")); var threads = Arg("threads", "4").Split(',').Select(int.Parse).ToList(); var readers = int.Parse(Arg("readers", "1")); var writers = int.Parse(Arg("writers", "2")); var fail = long.Parse(Arg("fail", "0"));
var par = Arg("par", "1"); var hint = Arg("plan", "loop") == "loop" ? "OPTION(RECOMPILE,MAXDOP 1,LOOP JOIN,FORCE ORDER)" : "OPTION(RECOMPILE,MAXDOP 1)";
var DbName = Arg("db", "EcrScratch_tb"); if (!DbName.StartsWith("EcrScratch_", StringComparison.Ordinal)) { Console.WriteLine("scratch copies only"); return 8; } var real = Arg("write", "temp") == "real"; if (real && DbName == "EcrScratch_tb") { Console.WriteLine("EcrScratch_tb is read only"); return 8; }
string Cs = $"Server=localhost;Database={DbName};Integrated Security=true;TrustServerCertificate=True;Application Name=exp-batch;ApplicationIntent=ReadOnly";
if (!real && Arg("people", "0") == "0") DiagnosticListener.AllListeners.Subscribe(new Guard());
var api = Path.GetFullPath(@"G:\ecr-wt\exp-batch\src\Ecr.Api\appsettings.json");
IServiceProvider RealServices(int? user)
{
    var rc = $"Server=localhost;Database={DbName};Integrated Security=true;TrustServerCertificate=True;Max Pool Size=200;Application Name=exp-{(user is null ? "write" : "people")}"; var q = new ServiceCollection(); var rf = new ConfigurationBuilder().AddJsonFile(api).AddInMemoryCollection(new Dictionary<string, string> { ["ConnectionStrings:Ecr"] = rc, ["Jobs:Queue:Mode"] = "Database" }).Build();
    q.AddSingleton<IConfiguration>(rf); q.AddLogging(b => b.SetMinimumLevel(LogLevel.Error).AddSimpleConsole()); q.AddMemoryCache(); q.AddEcrInfrastructure(rf); q.AddEcrCalculations(rf.GetSection(CalculationLimits.SectionName).Get<CalculationLimits>()); q.AddEcrApplication(); q.AddScoped<ICurrentUser>(_ => new Person(user)); return q.BuildServiceProvider();
}
var over = new Dictionary<string, string> { ["ConnectionStrings:Ecr"] = Cs, ["Calculations:MaxParallelism"] = par };
var cfg = new ConfigurationBuilder().AddJsonFile(api).AddInMemoryCollection(over).Build();
var replay = new Replay { Cs = Cs }; var s = new ServiceCollection();
s.AddSingleton<IConfiguration>(cfg); s.AddLogging(b => b.SetMinimumLevel(LogLevel.Error).AddSimpleConsole()); s.AddMemoryCache();
s.AddEcrInfrastructure(cfg); s.AddEcrCalculations(cfg.GetSection(CalculationLimits.SectionName).Get<CalculationLimits>()); s.AddEcrApplication();
s.AddScoped<ICurrentUser, Nobody>();
s.ConfigureDbContext<EcrDbContext>((sp, o) => o.AddInterceptors(replay));
(bool, object) No = (false, null); static (bool, object) Yes(object o) => (true, o); static object TR<T>(T v) => Task.FromResult(v);
s.AddScoped<ICellStore>(sp => new MemCells(Cur.Y, sp.GetRequiredService<IMonthColumnRouter>(), sp.GetRequiredService<IMetadataCache>()));
s.AddScoped<MemResults>(sp => new MemResults(Cur.Y, ActivatorUtilities.CreateInstance<CalculationResultStore>(sp))); s.AddScoped<ICalculationResultStore>(sp => sp.GetRequiredService<MemResults>()); s.AddScoped<ICalculationYearReader>(sp => sp.GetRequiredService<MemResults>()); s.AddScoped<ICurrentResultFilterReader>(sp => sp.GetRequiredService<MemResults>());
IReadOnlyDictionary<string, long> NoRows = new Dictionary<string, long>();
s.AddScoped<RowStore>(sp => ActivatorUtilities.CreateInstance<RowStore>(sp));
s.AddScoped<IRowStore>(sp => Over<IRowStore>.Make(sp.GetRequiredService<RowStore>(), (m, a) =>
{
    var y = Cur.Y; if (y == null) return No;
    switch (m.Name)
    {
        case "ResolveTableInstanceAsync": return y.Inst.TryGetValue((long)a[0], out var i) ? Yes(TR(i)) : No;
        case "ResolveTableInstancesAsync": { var d = new Dictionary<long, TableInstanceRef>(); foreach (var id in (IReadOnlyCollection<long>)a[0]) { if (!y.Inst.TryGetValue(id, out var x)) return No; d[id] = x; } return Yes(TR<IReadOnlyDictionary<long, TableInstanceRef>>(d)); }
        case "GetRowIdsAsync": return Yes(TR(y.Rows.TryGetValue((long)a[0], out var r) ? (IReadOnlyDictionary<string, long>)r : NoRows));
        case "GetRowIdsBatchAsync": { var d = new Dictionary<long, IReadOnlyDictionary<string, long>>(); foreach (var id in (IReadOnlyList<long>)a[0]) if (y.Rows.TryGetValue(id, out var x)) d[id] = x; return Yes(TR<IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>(d)); }
        case "GetRowIdsOfPeriodsAsync": { var d = new Dictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>(); foreach (var (p, ids) in (IReadOnlyDictionary<int, IReadOnlyList<long>>)a[0]) { var q = new Dictionary<long, IReadOnlyDictionary<string, long>>(); foreach (var id in ids) if (y.Rows.TryGetValue(id, out var x)) q[id] = x; d[p] = q; } return Yes(TR<IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>>(d)); }
        case "GetTableInstancesAsync": return (long)a[0] == y.Doc && y.InstByPeriod.TryGetValue(((PeriodKey)a[1]).Value, out var l) ? Yes(TR(l)) : No;
        case "GetTableInstancesOfPeriodsAsync": { var ps = (IReadOnlyCollection<int>)a[1]; if ((long)a[0] != y.Doc || !ps.All(y.InstByPeriod.ContainsKey)) return No; return Yes(TR<IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>>>(ps.Distinct().ToDictionary(p => p, p => y.InstByPeriod[p]))); }
        case "GetTableInstancesOfTableInYearAsync": return (long)a[0] == y.Doc && (int)a[2] == year ? Yes(TR<IReadOnlyList<TableInstanceRef>>(y.InstByPeriod.OrderBy(k => k.Key).SelectMany(k => k.Value).Where(x => x.TableDefId == (int)a[1] && x.SheetCopyId == null).ToList())) : No;
        case "GetTableInstancesOfTablesInYearAsync": return (long)a[0] == y.Doc && (int)a[2] == year ? Yes(TR<IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>>>(((IReadOnlyCollection<int>)a[1]).Distinct().ToDictionary(t => t, t => (IReadOnlyList<TableInstanceRef>)y.InstByPeriod.OrderBy(k => k.Key).SelectMany(k => k.Value).Where(x => x.TableDefId == t && x.SheetCopyId == null).ToList()))) : No;
    }
    return No;
}));
s.AddScoped<IUnitOfWork>(_ => Over<IUnitOfWork>.Make(null, (m, a) => m.Name switch { "SaveChangesAsync" => Yes(TR(0)), "ExecuteInTransactionAsync" => Yes(((Func<CancellationToken, Task>)a[0])((CancellationToken)a[1])), "ReleaseSavedRegistryRows" or "DiscardTracked" => Yes(null), _ => No }));
s.AddScoped<ISheetEditGate>(_ => Over<ISheetEditGate>.Make(null, (m, a) => m.Name switch
{
    "EnterEditAsync" or "EnterEditNoWaitAsync" => Yes(TR((DocumentStatus)Cur.Y.Status.GetValueOrDefault(((int)a[1], ((PeriodKey)a[2]).Value, 0L)))),
    "EnterCopyEditAsync" or "EnterCopyEditNoWaitAsync" => Yes(TR((DocumentStatus)Cur.Y.Status.GetValueOrDefault(((int)a[1], ((PeriodKey)a[2]).Value, (long)a[3])))),
    "EnterStructureForPeriodAsync" => Yes(TR<int?>(Cur.Y.InstByPeriod[(int)a[2]][0].TemplateVersionId)), _ => No
}));
s.AddScoped<IAuditWriter>(_ => Over<IAuditWriter>.Make(null, (m, a) => { if (m.Name != "WriteCellChangesAsync") return No; Cur.Y.AuditRows += ((IReadOnlyList<CellChangeRecord>)a[0]).Count; return Yes(Task.CompletedTask); }));
s.AddScoped<FormulaErrorStore>(); s.AddScoped<IFormulaErrorStore>(sp => Over<IFormulaErrorStore>.Make(sp.GetRequiredService<FormulaErrorStore>(), (m, a) => { if (m.Name == "ReadInstancesAsync" && Cur.Y.Errors is { } er) { var p = ((PeriodKey)a[1]).Value; var ids = ((IReadOnlyCollection<long>)a[0]).ToHashSet(); return Yes(TR<IReadOnlyList<FormulaErrorRow>>(er.Where(e => e.PeriodKey == p && ids.Contains(e.TableInstanceId)).ToList())); } if (m.Name != "ApplyAsync") return No; Cur.Y.ErrUp += ((IReadOnlyCollection<FormulaErrorRow>)a[0]).Count; Cur.Y.ErrDel += ((IReadOnlyCollection<CellAddress>)a[1]).Count; return Yes(Task.CompletedTask); }));
s.AddScoped<IMonthColumnRouter>(sp =>
{
    var r = new MonthColumnRouter(sp.GetRequiredService<EcrDbContext>(), cfg, sp.GetRequiredService<ITemplateLayoutRegistry>()); if (Cur.Y is not { } y) return r;
    lock (y.L)
    {
        FieldInfo F(string f) => typeof(MonthColumnRouter).GetField(f, BindingFlags.Instance | BindingFlags.NonPublic); var reg = sp.GetRequiredService<ITemplateLayoutRegistry>();
        if (y.SeedInst is null)
        {
            var i = (System.Collections.IDictionary)F("_instances").GetValue(r); var d = (System.Collections.IDictionary)F("_periodDocuments").GetValue(r);
            foreach (var x in y.Inst.Values) { var ok = x.SheetCopyId is null && reg.IsYearVersion(x.TemplateVersionId); var md = new MonthRoutingDocument(x.DocumentId, x.ProjectId.Value, x.TemplateVersionId); if (!d.Contains((x.DocumentId, x.PeriodKey))) d[(x.DocumentId, x.PeriodKey)] = reg.IsYearVersion(x.TemplateVersionId) ? md : null; i[x.TableInstanceId] = ok ? new MonthRoutingInstance(x.TableInstanceId, md, x.TableDefId, new PeriodKey(x.PeriodKey)) : null; }
            y.SeedInst = i; y.SeedDoc = d;
        }
        else { F("_instances").SetValue(r, y.SeedInst); F("_periodDocuments").SetValue(r, y.SeedDoc); }
    }
    return r;
});
var fixedNow = DateTime.UtcNow; s.AddSingleton<Ecr.Domain.Abstractions.IClock>(_ => Over<Ecr.Domain.Abstractions.IClock>.Make(null, (m, a) => m.Name == "get_UtcNow" ? Yes(fixedNow) : No));
s.AddScoped<SourceDocumentReader>(sp => new SourceDocumentReader(sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<ICalculationResultStore>(), sp.GetRequiredService<SourceDocumentCompositionCache>(), null));
s.AddScoped<ISourceDocumentValues>(sp => Over<ISourceDocumentValues>.Make(sp.GetRequiredService<SourceDocumentReader>(), (m, a) => m.Name == "ProjectOfDocumentAsync" && Cur.Y is { } y && (long)a[0] == y.Doc ? Yes(Task.FromResult<int?>(y.Project)) : m.Name != "GetAsync" ? No : Yes(Shared.Source.GetOrAdd($"{a[0]}|{a[1]}|{a[2]}", _ => new Lazy<Task<SourceDocumentData>>(() => sp.GetRequiredService<SourceDocumentReader>().GetAsync((int)a[0], (string)a[1], (int)a[2], default))).Value)));
s.AddScoped<PeriodStore>(sp => ActivatorUtilities.CreateInstance<PeriodStore>(sp));
s.AddScoped<IPeriodStore>(sp => { var real = sp.GetRequiredService<PeriodStore>(); return Over<IPeriodStore>.Make(real, (m, a) => Cur.Y is { } y && a.Length > 0 && a[0] is long d && d == y.Doc && y.Rep != d ? Yes(m.Invoke(real, [y.Rep, .. a.Skip(1)])) : No); });
s.AddScoped<DocumentHeaderStore>(sp => ActivatorUtilities.CreateInstance<DocumentHeaderStore>(sp));
s.AddScoped<IDocumentHeaderStore>(sp => Over<IDocumentHeaderStore>.Make(sp.GetRequiredService<DocumentHeaderStore>(), (m, a) => m.Name == "GetExpressionValuesAsync" && Cur.Y?.Headers is { } h ? Yes(Task.FromResult(h)) : No));
if (Arg("people", "0") == "1")
{
    var who = RealServices(int.Parse(Arg("user", "9"))); var list = new List<long>(); await using (var pc0 = new SqlConnection(Cs)) { await pc0.OpenAsync(); var k0 = pc0.CreateCommand(); k0.CommandText = docsArg[4..]; await using var r0 = await k0.ExecuteReaderAsync(); while (r0.Read()) list.Add(Convert.ToInt64(r0.GetValue(0))); }
    await People.RunAsync(who, Cs, list, int.Parse(Arg("period", "202611")), int.Parse(Arg("seconds", "60")), Arg("stop", "people.stop")); return 0;
}
Writer writer = null; var realSp = real ? RealServices(null) : null;
var root = s.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
await root.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(default);

var J = typeof(RecalculationJob); const BindingFlags BF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
async Task<object> Call(object o, string n, params object[] a) { var t = (Task)J.GetMethod(n, BF).Invoke(o, a); await t; return t.GetType().GetProperty("Result").GetValue(t); }
var asOf = new DateTime(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
async Task<List<T>> Rows<T>(SqlConnection c, string sql, Func<SqlDataReader, T> f) { var k = c.CreateCommand(); k.CommandText = sql; k.CommandTimeout = 300; var l = new List<T>(); await using var r = await k.ExecuteReaderAsync(); while (r.Read()) l.Add(f(r)); return l; }
async Task<(double Cpu, double Reads)> Spid(SqlConnection c) => (await Rows(c, "SELECT CAST(cpu_time AS float),CAST(logical_reads AS float) FROM sys.dm_exec_sessions WHERE session_id=@@SPID", r => (r.GetDouble(0), r.GetDouble(1))))[0];
async Task<string> Mark() { await using var c = new SqlConnection(Cs); await c.OpenAsync(); return (await Rows(c, "SELECT CONCAT((SELECT MAX(Id) FROM calc.CalculationRun),'/',IDENT_CURRENT('aud.CellChange'))", r => r.GetString(0)))[0]; }
var mark0 = await Mark();
await using var ctl = new SqlConnection(Cs); await ctl.OpenAsync();
var docs = docsArg.StartsWith("sql:") ? await Rows(ctl, docsArg[4..], r => Convert.ToInt64(r.GetValue(0))) : docsArg.Split(',').Select(long.Parse).ToList();
var ids = string.Join(',', docs);
var info = (await Rows(ctl, $"SELECT d.Id,d.ProjectId,ISNULL(d.TemplateId,0),d.CreatedByUserId,CASE WHEN EXISTS(SELECT 1 FROM doc.DocumentPeriodReopen x WHERE x.DocumentId=d.Id AND x.ClosedAt IS NULL) THEN 1 ELSE 0 END FROM doc.Document d WHERE d.Id IN ({ids})", r => (Id: r.GetInt64(0), P: r.GetInt32(1), T: r.GetInt32(2), U: r.IsDBNull(3) ? (int?)null : Convert.ToInt32(r.GetValue(3)), Re: r.GetInt32(4)))).ToDictionary(x => x.Id);
var reps = info.Values.Where(x => x.Re == 0).GroupBy(x => (x.P, x.T)).ToDictionary(g => g.Key, g => g.Min(x => x.Id));
var methOf = (await Rows(ctl, "SELECT Id,MethodologyId FROM calc.MethodologyVersion", r => (r.GetInt32(0), r.GetInt32(1)))).ToDictionary(x => x.Item1, x => x.Item2);
Console.WriteLine($"documents {docs.Count}: " + string.Join("; ", info.Values.GroupBy(x => (x.P, x.T)).Select(g => $"project {g.Key.P} template {g.Key.T} = {g.Count()}")) + $"; with open reopen {info.Values.Count(x => x.Re == 1)}");

var sheetOf = (await Rows(ctl, "SELECT Id,SheetDefId FROM cfg.TableDef", r => (r.GetInt32(0), r.GetInt32(1)))).ToDictionary(x => x.Item1, x => x.Item2);
async Task<double> LogMb() => real ? (await Rows(ctl, $"SELECT CAST(cntr_value AS float)/1048576 FROM sys.dm_os_performance_counters WHERE counter_name LIKE 'Log Bytes Flushed/sec%' AND instance_name='{DbName}'", r => r.GetDouble(0)))[0] : 0;
// ---- stage 0: which documents have changed inputs (set-based, one statement) ----
var sw = Stopwatch.StartNew(); var before = await Spid(ctl);
var changed = await Rows(ctl, $@"SELECT r.DocumentId,r.PeriodKey FROM calc.CalculationRun r WHERE r.Status='Current' AND r.PeriodKey IS NOT NULL AND r.DocumentId IS NOT NULL
 AND EXISTS(SELECT 1 FROM aud.CellChange c WHERE c.DocumentId=r.DocumentId AND c.PeriodKey=r.PeriodKey AND c.ChangedAt>=DATEADD(second,-5,r.StartedAt) AND c.Id>ISNULL(r.InputsCellChangeWatermark,0)) OPTION(RECOMPILE,MAXDOP 1)", r => (Convert.ToInt64(r.GetValue(0)), r.GetInt32(1)));
var after = await Spid(ctl); Console.WriteLine($"STAGE 0 changed-check, all documents of the copy: {sw.Elapsed.TotalMilliseconds:0} ms wall, cpu {after.Cpu - before.Cpu:0} ms, reads {after.Reads - before.Reads:0}; document-months with own later edits: {changed.Count}");

// ---- stage 1: plan per document with today's private methods ----
async Task<Plan> PlanAsync(long doc)
{
    using var scope = root.CreateScope(); var job = ActivatorUtilities.CreateInstance<RecalculationJob>(scope.ServiceProvider); var ct = CancellationToken.None;
    var req = new RecalculationRequest(info[doc].P, doc, null, null, Year: year);
    var refused = await Call(job, "RefusedPeriodsAsync", req, ct, new HashSet<int>(), null); var ps = (IReadOnlyList<int>)await Call(job, "ScopePeriodsAsync", req, refused, ct);
    var plan = await Call(job, "BindingsAsync", req, ps, await Call(job, "ApprovedSheetsAsync", req, null, ct), ct); T Prop<T>(string q) => (T)plan.GetType().GetProperty(q).GetValue(plan);
    var c1 = new HashSet<(int, long)>(); var c2 = new HashSet<(int, int)>();
    foreach (var (p, l) in Prop<IReadOnlyDictionary<int, IReadOnlyCollection<long>>>("CarryOverInstanceIds")) foreach (var i in l) c1.Add((p, i));
    foreach (var (p, l) in Prop<IReadOnlyDictionary<int, IReadOnlyCollection<int>>>("CarryOver")) foreach (var i in l) c2.Add((p, i));
    return new Plan(ps, Prop<IReadOnlyDictionary<int, IReadOnlyList<CalculationBindingRef>>>("Bindings"), c1, c2);
}

// ---- stage 3: one set of statements for a chunk of documents ----
async Task<List<Year>> ReadChunkAsync(IReadOnlyList<long> part, Stats st)
{
    var t0 = Stopwatch.StartNew(); await using var c = new SqlConnection(Cs); await c.OpenAsync(); var s0 = await Spid(c); var inD = string.Join(',', part); var from = year * 100 + 1; var to = year * 100 + 12; var keys = string.Join(',', Enumerable.Range(from, 12));
    var ys = part.ToDictionary(d => d, d => new Year { Doc = d, Project = info[d].P, Rep = info[d].Re == 1 ? d : reps[(info[d].P, info[d].T)] });
    var wm = (await Rows(c, "SELECT CAST(ISNULL(IDENT_CURRENT('aud.CellChange'),0) AS bigint)", r => r.GetInt64(0)))[0]; foreach (var y in ys.Values) y.Watermark = wm;
    var inst = await Rows(c, $"SELECT t.PeriodKey,t.Id,t.DocumentId,t.TableDefId,t.SheetCopyId,CASE WHEN EXISTS(SELECT 1 FROM calc.FormulaError e WHERE e.PeriodKey=t.PeriodKey AND e.TableInstanceId=t.Id) THEN 1 ELSE 0 END FROM doc.TableInstance t WHERE t.PeriodKey IN ({keys}) AND t.DocumentId IN ({inD}) OPTION(RECOMPILE,MAXDOP 1)", r => (P: r.GetInt32(0), Id: r.GetInt64(1), D: r.GetInt64(2), T: r.GetInt32(3), C: r.IsDBNull(4) ? (long?)null : Convert.ToInt64(r.GetValue(4)), E: r.GetInt32(5)));
    var need = inst.Select(i => (info[i.D].P, info[i.D].T, i.P)).Distinct().Where(k => !Shared.Versions.ContainsKey(k)).ToList();
    foreach (var k in need) Shared.Versions[k] = (await Rows(c, $"SELECT {(k.Item2 == 0 ? $"doc.fn_VersionOf({k.Item1},{k.Item3})" : $"doc.fn_TemplateVersionOf({k.Item1},{k.Item2},{k.Item3})")}", r => r.GetInt32(0)))[0];
    foreach (var g in inst.GroupBy(i => (i.D, i.P))) ys[g.Key.D].InstByPeriod[g.Key.P] = g.OrderBy(i => i.C ?? 0).ThenBy(i => i.Id).Select(i => new TableInstanceRef(i.Id, i.D, i.T, Shared.Versions[(info[i.D].P, info[i.D].T, i.P)], i.P, i.C, i.E == 1, info[i.D].P, info[i.D].U)).ToList();
    var docOf = inst.ToDictionary(i => i.Id, i => ys[i.D]); foreach (var y in ys.Values) y.Periods = y.InstByPeriod.Keys.Order().ToList();
    var k2 = c.CreateCommand(); k2.CommandTimeout = 600;
    k2.CommandText = $"SELECT r.Id,r.TableInstanceId,r.RowKey FROM doc.TableInstance t JOIN doc.TableRow r ON r.PeriodKey=t.PeriodKey AND r.TableInstanceId=t.Id AND r.IsDeleted=0 WHERE t.PeriodKey IN ({keys}) AND t.DocumentId IN ({inD}) {hint}";
    await using (var r = await k2.ExecuteReaderAsync()) while (r.Read()) docOf[r.GetInt64(1)].RawRows.Add((r.GetInt64(0), r.GetInt64(1), r.GetString(2)));
    k2.CommandText = $"SELECT c.PeriodKey,r.TableInstanceId,c.TableRowId,c.ColumnDefId,c.TableDefId,c.ValueString,c.ValueNumeric,c.ValueDate,c.ValueBool,c.ValueRegistryEntryId,c.ValueUnitId,c.IsCalculated,c.IsEmpty FROM doc.TableInstance t JOIN doc.TableRow r ON r.PeriodKey=t.PeriodKey AND r.TableInstanceId=t.Id AND r.IsDeleted=0 JOIN doc.CellValue c ON c.PeriodKey=r.PeriodKey AND c.TableRowId=r.Id WHERE t.PeriodKey IN ({keys}) AND t.DocumentId IN ({inD}) {hint}";
    await using (var r = await k2.ExecuteReaderAsync()) while (r.Read()) { var (p, i, cell) = Year.Cell(r); docOf[i].RawCells.Add((p, i, cell)); Interlocked.Increment(ref st.Cells); }
    k2.CommandText = $"SELECT x.PeriodKey,x.CalculationRunId,x.MethodologyVersionId,x.TableInstanceId,x.SourceRowKey,x.OutputCode,x.Value,x.UnitId,x.SubstanceEntryId,CAST(x.Kind AS int),x.DocumentId FROM calc.CalculationRun r JOIN calc.CalculationResult x ON x.CalculationRunId=r.Id AND x.PeriodKey=r.PeriodKey AND x.DocumentId=r.DocumentId WHERE r.DocumentId IN ({inD}) AND r.Status='Current' AND r.PeriodKey IN ({keys}) AND x.PeriodKey IN ({keys}) OPTION(RECOMPILE,MAXDOP 1)";
    await using (var r = await k2.ExecuteReaderAsync()) while (r.Read()) ys[Convert.ToInt64(r.GetValue(10))].Stored.Add(Year.ResOf(r));
    k2.CommandText = $"SELECT DocumentId,SheetDefId,PeriodKey,ISNULL(SheetCopyId,0),CAST(Status AS int) FROM wf.ApprovalState WHERE DocumentId IN ({inD})";
    await using (var r = await k2.ExecuteReaderAsync()) while (r.Read()) ys[Convert.ToInt64(r.GetValue(0))].Status[(r.GetInt32(1), r.GetInt32(2), Convert.ToInt64(r.GetValue(3)))] = (byte)r.GetInt32(4);
    using (var sc = root.CreateScope())
    {
        var h = await sc.ServiceProvider.GetRequiredService<DocumentHeaderStore>().GetExpressionValuesManyAsync(part.ToList(), default); foreach (var y in ys.Values) y.Headers = h[y.Doc];
        var es = sc.ServiceProvider.GetRequiredService<FormulaErrorStore>();
        foreach (var y in ys.Values) y.Errors = []; foreach (var g in inst.Where(i => i.E == 1).GroupBy(i => i.P)) foreach (var e in await es.ReadInstancesAsync(g.Select(i => i.Id).ToList(), new PeriodKey(g.Key), default)) docOf[e.TableInstanceId].Errors.Add(e);
    }
    var s1 = await Spid(c); lock (st) { st.ReadMs += t0.Elapsed.TotalMilliseconds; st.ReadCpu += s1.Cpu - s0.Cpu; st.Reads += s1.Reads - s0.Reads; }
    return [.. ys.Values];
}

// ---- stage 4: calculation, no database ----
async Task CalcAsync(Year y, Plan plan, Stats st)
{
    var t0 = Stopwatch.StartNew(); y.Build(); y.RawRows = null; Cur.Y = y; var ct = CancellationToken.None; if (y.Doc == fail) throw new InvalidOperationException("injected failure");
    using var scope = root.CreateScope(); var sp = scope.ServiceProvider; var orch = sp.GetRequiredService<ICalculationRunner>(); var formulas = sp.GetRequiredService<RecalculationService>(); var built = t0.Elapsed.TotalMilliseconds; double f = 0, m = 0; var stat = 0;
    foreach (var p in plan.Periods)
    {
        var b = plan.Bindings.TryGetValue(p, out var q) ? q : []; var pk = new PeriodKey(p); var run = y.Doc * 1_000_000 + p; var t1 = Stopwatch.StartNew();
        await formulas.RecalculateAllAsync(y.Doc, pk, ct, null, new HashSet<(int, int)>(), true, new HashSet<(int, long?)>(), new HashSet<(int, int)>()); f += t1.Elapsed.TotalMilliseconds; t1.Restart();
        await orch.EnsureSchedulableAsync(y.Doc, pk, b, ct); var pr = await orch.RunAsync(run, y.Doc, pk, b, new Quiet(), asOf, ct); y.Statuses[p] = pr.RowStatuses; stat += pr.RowStatuses.Count; y.RunRows.TryAdd(run, new()); y.RunOfPeriod[p] = run; m += t1.Elapsed.TotalMilliseconds;
    }
    y.Finish(int.Parse(Arg("touch", "0")));
    int eq = 0, diff = 0, missing = 0, extra = 0, carry = 0; static (int, int, long?, string, string, long?) K(Year.Res r) => (r.P, r.V, r.T, r.Row, r.Code, r.Sub);
    var mine = y.RunRows.Where(r => y.RunOfPeriod.ContainsValue(r.Key)).SelectMany(r => r.Value).ToList(); var have = mine.ToLookup(K); var old = y.Stored.Where(r => y.RunOfPeriod.ContainsKey(r.P)).ToLookup(K); var bad = new SortedDictionary<string, int>();
    void Bad(string k) => bad[k] = bad.GetValueOrDefault(k) + 1;
    foreach (var g in old) { var a = g.Select(x => (x.Val, x.Unit)).Order().ToList(); var b = have[g.Key].Select(x => (x.Val, x.Unit)).Order().ToList(); if (b.Count == 0) { if (g.Key.Item3 is { } ti && plan.Carry.Contains((g.Key.Item1, ti)) || plan.CarryM.Contains((g.Key.Item1, methOf.GetValueOrDefault(g.Key.Item2)))) carry += a.Count; else { missing += a.Count; Bad($"{g.Key.Item1} missing v{g.Key.Item2}"); } } else if (a.SequenceEqual(b)) eq += a.Count; else { diff += a.Count; Bad($"{g.Key.Item1} diff v{g.Key.Item2} {g.Key.Item4}"); } }
    foreach (var g in have) if (!old.Contains(g.Key)) { extra += g.Count(); if (y.Stored.Count > 0) Bad($"{g.Key.Item1} extra v{g.Key.Item2}"); }
    foreach (var a in y.Before.Keys) Bad($"{a.PeriodKey.Value} formula cell");
    lock (st) { st.Docs++; st.CalcMs += t0.Elapsed.TotalMilliseconds; st.BuildMs += built; st.FormulaMs += f; st.MethMs += m; st.Eq += eq; st.Diff += diff; st.Missing += missing; st.Extra += extra; st.Carry += carry; st.FormulaCells += y.RawCells.Count(c => c.C.Value.IsCalculated); st.Rewritten += y.Before.Count; st.Results += mine.Count; st.Inputs += y.InputRows.Count; st.Stat += stat; foreach (var (k, v) in bad) st.Bad[$"{k}"] = st.Bad.GetValueOrDefault(k) + v; if (bad.Count > 0) st.BadDocs.Add(y.Doc); st.Each.Add(t0.Elapsed.TotalMilliseconds); }
}

// ---- stage 5: one short transaction per document-month into a temporary table, rolled back ----
async Task WriteAsync(SqlConnection c, Year y, Stats st)
{
    foreach (var p in y.RunOfPeriod.Keys.Order())
    {
        var tab = new DataTable(); foreach (var (n, ty) in new (string, Type)[] { ("K", typeof(int)), ("PeriodKey", typeof(int)), ("Doc", typeof(long)), ("V", typeof(int)), ("T", typeof(long)), ("Row", typeof(string)), ("Code", typeof(string)), ("Val", typeof(decimal)) }) tab.Columns.Add(n, ty); object N(object o) => o ?? DBNull.Value;
        foreach (var r in y.RunRows[y.RunOfPeriod[p]]) tab.Rows.Add(1, p, y.Doc, r.V, N(r.T), N(r.Row), r.Code, r.Val);
        foreach (var r in y.InputRows) if ((int)r[0] == p) tab.Rows.Add(2, p, y.Doc, DBNull.Value, N(r[2]), N(r[3]), r[4], N(r[5] is null ? null : Convert.ToDecimal(r[5])));
        foreach (var r in y.Statuses[p]) tab.Rows.Add(3, p, y.Doc, r.MethodologyId, r.TableInstanceId, r.RowKey, r.Reason.ToString(), DBNull.Value);
        foreach (var (a, _, v) in y.Written) if (a.PeriodKey.Value == p) tab.Rows.Add(4, p, y.Doc, a.ColumnDefId, a.TableRowId, DBNull.Value, "", N(v.ValueNumeric));
        var t0 = Stopwatch.StartNew(); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(); var k = c.CreateCommand(); k.Transaction = tx; k.CommandText = "CREATE TABLE #dy_w (K int,PeriodKey int,Doc bigint,V int,T bigint,Row nvarchar(200),Code nvarchar(200),Val decimal(34,16),N int IDENTITY PRIMARY KEY)"; await k.ExecuteNonQueryAsync();
        using (var b = new SqlBulkCopy(c, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#dy_w" }) { foreach (DataColumn d in tab.Columns) b.ColumnMappings.Add(d.ColumnName, d.ColumnName); await b.WriteToServerAsync(tab); } await tx.RollbackAsync();
        lock (st) { st.WriteMs += t0.Elapsed.TotalMilliseconds; st.Tx++; st.Written += tab.Rows.Count; }
    }
}

async Task<Stats> RunBatch(string name, int calc, bool report)
{
    writer = real && name != "WARM-UP" ? new Writer(realSp, Cs) : null; var log0 = await LogMb();
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); var st = new Stats(); Shared.Source.Clear(); Shared.Versions.Clear(); var miss0 = replay.Miss; lock (replay.MissSql) replay.MissSql.Clear();
    var cpu0 = Load.Times(); var pc = Process.GetCurrentProcess(); var own0 = pc.TotalProcessorTime; var gc0 = GC.GetTotalPauseDuration(); var alloc0 = GC.GetTotalAllocatedBytes(); var wall = Stopwatch.StartNew(); long peak = 0; using var stop = new CancellationTokenSource();
    var sampler = Task.Run(async () => { while (!stop.IsCancellationRequested) { peak = Math.Max(peak, Environment.WorkingSet); try { await Task.Delay(100, stop.Token); } catch (OperationCanceledException) { } } });
    using var cache = CalculationJobCache.Begin(); // one cache for the whole batch: settings, scripts and registries are prepared once
    var prep = replay.Uses.IsEmpty ? (Ms: 0d, N: 0, Rows: 0L) : await replay.RefreshAsync(1); replay.Uses.Clear(); st.PrepMs = prep.Ms; st.PrepSql = prep.N;
    var plans = new ConcurrentDictionary<long, Plan>(); var tp = Stopwatch.StartNew(); await Parallel.ForEachAsync(docs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (d, _) => plans[d] = await PlanAsync(d)); st.PlanMs = tp.Elapsed.TotalMilliseconds; st.PlanSql = replay.Miss - miss0;
    if (report) Console.WriteLine($"   planned {plans.Count} in {st.PlanMs:0} ms");
    cache.Cache.Announce(plans.Values.SelectMany(p => p.Bindings.Values).SelectMany(b => b).Select(b => b.MethodologyId).Distinct());
    var missCalc = replay.Miss; var chunks = new ConcurrentQueue<long[]>(docs.OrderBy(d => info[d].T).ThenBy(d => d).Chunk(chunk));
    var q1 = Channel.CreateBounded<Year>(Math.Max(1, Math.Min(chunk, calc))); var q2 = Channel.CreateBounded<Year>(writers * 2);
    async Task<List<Year>> Safe(long[] part) { try { return await ReadChunkAsync(part, st); } catch (Exception e) { Console.WriteLine("READ FAILED " + e); lock (st) st.Failed.AddRange(part.Select(d => d + ": read")); return []; } }
    var tr = Task.WhenAll(Enumerable.Range(0, readers).Select(_ => Task.Run(async () => { while (chunks.TryDequeue(out var part)) foreach (var y in await Safe(part)) { var w = Stopwatch.StartNew(); await q1.Writer.WriteAsync(y); lock (st) st.ReaderWait += w.Elapsed.TotalMilliseconds; } }))); _ = tr.ContinueWith(t => q1.Writer.Complete(t.Exception));
    var tc = Task.WhenAll(Enumerable.Range(0, calc).Select(_ => Task.Run(async () => { while (true) { var w = Stopwatch.StartNew(); if (!await q1.Reader.WaitToReadAsync()) break; if (!q1.Reader.TryRead(out var y)) continue; lock (st) st.CalcWait += w.Elapsed.TotalMilliseconds; try { await CalcAsync(y, plans[y.Doc], st); y.Cells = null; y.RawCells = null; y.ByAddr = null; y.Routed.Clear(); await q2.Writer.WriteAsync(y); } catch (Exception e) { lock (st) { st.Failed.Add($"{y.Doc}: {e.Message}"); if (y.Doc != fail && st.Failed.Count == 1) Console.WriteLine("CALC FAILED " + e); } } } }))); _ = tc.ContinueWith(t => q2.Writer.Complete(t.Exception));
    Guard.AllowTemp = true; var tw = Task.WhenAll(Enumerable.Range(0, writers).Select(_ => Task.Run(async () => { await using var c = new SqlConnection(Cs); await c.OpenAsync(); await foreach (var y in q2.Reader.ReadAllAsync()) { if (writer is null) await WriteAsync(c, y, st); else try { await writer.WriteAsync(y, sheetOf, methOf, plans[y.Doc].CarryM, plans[y.Doc].Carry); } catch (Exception e) { lock (st) st.Failed.Add($"{y.Doc} write: {e.Message}"); Console.WriteLine("WRITE FAILED " + e); } } })));
    await tr; await tc; st.CalcWall = wall.Elapsed.TotalMilliseconds; await tw; Guard.AllowTemp = false; st.Wall = wall.Elapsed.TotalMilliseconds; stop.Cancel(); await sampler;
    var cpu1 = Load.Times(); var own = (Process.GetCurrentProcess().TotalProcessorTime - own0).TotalMilliseconds; var pcCpu = 100.0 * (cpu1.Busy - cpu0.Busy) / (cpu1.All - cpu0.All); var sqlOther = Math.Max(0, pcCpu - 100.0 * own / st.Wall / Environment.ProcessorCount);
    st.Each.Sort(); double Md(List<double> l) => l.Count == 0 ? 0 : l[l.Count / 2];
    Console.WriteLine($"{name} calc={calc} chunk={chunk} plan={Arg("plan", "loop")} readers={readers} writers={writers}: WALL {st.Wall / 1000:0.00} s = {st.Wall / docs.Count:0} ms/doc | settings, registries, source, plans once: {st.PrepMs:0} in {st.PrepSql} sql, cpu {replay.SqlCpu:0} | plan {st.PlanMs:0} ({st.PlanSql} sql) | read busy {st.ReadMs:0}, sql cpu {st.ReadCpu:0}, logical reads {st.Reads:0}, cells {st.Cells} | calc busy {st.CalcMs:0} (build {st.BuildMs:0}, formulas {st.FormulaMs:0}, methodologies {st.MethMs:0}), per doc median {Md(st.Each):0} | write busy {st.WriteMs:0} in {st.Tx} tx, {st.Written} rows | waits: readers {st.ReaderWait:0}, calculators {st.CalcWait:0} | live sql during calculation {replay.Miss - missCalc} | own cpu {own:0} | pc {pcCpu:0} %, not mine {sqlOther:0} % | gc pause {(GC.GetTotalPauseDuration() - gc0).TotalMilliseconds:0} | alloc {(GC.GetTotalAllocatedBytes() - alloc0) / 1048576 / docs.Count} MB/doc | peak {peak / 1048576} MB");
    writer?.Report(await LogMb() - log0);
    if (report) { Console.WriteLine($"   VALUES docs {st.Docs}, failed [{string.Join(';', st.Failed)}]: results equal {st.Eq}, different {st.Diff}, missing {st.Missing}, extra {st.Extra}, carried over {st.Carry}; formula cells {st.FormulaCells}, changed {st.Rewritten}; documents with any difference {st.BadDocs.Count} [{string.Join(',', st.BadDocs.Order().Take(12))}]"); foreach (var (k, v) in st.Bad.Take(25)) Console.WriteLine($"      {k}: {v}"); }
    if (report && replay.Miss > missCalc) foreach (var g in replay.Map.Values.Where(e => replay.MissSql.Contains(e.Sql)).GroupBy(e => e.Where).OrderByDescending(g => g.Count()).Take(15)) Console.WriteLine($"   LIVE {g.Count()} {g.Key}");
    return st;
}
var warm = int.Parse(Arg("warm", "2")); for (var w = 0; w < warm; w++) await RunBatch("WARM-UP", threads.Max(), w == 0); var reps2 = int.Parse(Arg("runs", "3"));
foreach (var t in threads) for (var r = 0; r < reps2; r++) await RunBatch("RUN", t, r == 0);
Console.WriteLine($"copy unchanged: {mark0} -> {await Mark()}"); return 0;

static class Cur { static readonly AsyncLocal<Year> V = new(); public static Year Y { get => V.Value; set => V.Value = value; } }
static class Shared { public static readonly ConcurrentDictionary<string, Lazy<Task<SourceDocumentData>>> Source = new(); public static readonly ConcurrentDictionary<(int, int, int), int> Versions = new(); }
sealed record Plan(IReadOnlyList<int> Periods, IReadOnlyDictionary<int, IReadOnlyList<CalculationBindingRef>> Bindings, HashSet<(int, long)> Carry, HashSet<(int, int)> CarryM);
sealed class Stats { public double ReadMs, ReadCpu, Reads, CalcMs, BuildMs, FormulaMs, MethMs, WriteMs, ReaderWait, CalcWait, PlanMs, PrepMs, Wall, CalcWall; public long Cells; public int PlanSql, PrepSql, Docs, Eq, Diff, Missing, Extra, Carry, FormulaCells, Rewritten, Results, Inputs, Stat, Tx, Written; public SortedDictionary<string, int> Bad = new(); public List<long> BadDocs = new(); public List<string> Failed = new(); public List<double> Each = new(); }
sealed class Nobody : ICurrentUser { public int? UserId => null; public string UserName => null; public string CorrelationId => "exp"; public string Language => "en"; public IReadOnlyList<string> GroupSids => []; }
sealed class Person(int? id) : ICurrentUser { public int? UserId => id; public string UserName => null; public string CorrelationId => "exp"; public string Language => "en"; public IReadOnlyList<string> GroupSids => []; }
sealed class Quiet : IJobProgress { public Task ReportAsync(int p, string m, CancellationToken ct) => Task.CompletedTask; }
static class Load { [System.Runtime.InteropServices.DllImport("kernel32")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user); public static (long Busy, long All) Times() { GetSystemTimes(out var i, out var k, out var u); return (k + u - i, k + u); } }
