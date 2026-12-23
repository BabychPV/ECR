using System.Collections.Concurrent; using System.Data; using System.Diagnostics; using System.Text.Json;
using Ecr.Application.Documents; using Ecr.Application.Documents.Dto; using Ecr.Application.Ports; using Ecr.Domain.Enums; using Ecr.Domain.ValueObjects; using Ecr.Infrastructure.Jobs; using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient; using Microsoft.EntityFrameworkCore; using Microsoft.EntityFrameworkCore.Storage; using Microsoft.Extensions.DependencyInjection;
namespace Exp;

/// <summary>THROWAWAY: the real write of one calculated document-year. 1) runs, results, inputs, row outcomes: invisible (Running), no document lock; 2) per month the switch with the product's gates; 3) purge.</summary>
public sealed class Writer(IServiceProvider root, string cs)
{
    public sealed class Doc { public long Id; public double Prepare, DocLock, Switches, MaxHold, SumHold, GateWait, Purge, Total; public int Rows, Cells, Months, Retries, Skipped, Changed; }
    public readonly ConcurrentBag<Doc> Docs = new(); public readonly ConcurrentBag<double> Holds = new(); public readonly ConcurrentDictionary<string, double> Parts = new(); public int TouchCells; public bool CheckInputs = true;
    static object N(object o) => o ?? DBNull.Value;
    static DataTable T(params (string, Type)[] cols) { var t = new DataTable(); foreach (var (n, ty) in cols) t.Columns.Add(n, ty); return t; }
    static async Task Bulk(SqlConnection c, SqlTransaction tx, string to, DataTable t)
    {
        if (t.Rows.Count == 0) return; using var b = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints, tx) { DestinationTableName = to, BulkCopyTimeout = 120, BatchSize = 0 };
        foreach (DataColumn d in t.Columns) b.ColumnMappings.Add(d.ColumnName, d.ColumnName); await b.WriteToServerAsync(t);
    }
    static async Task<long> Range(SqlConnection c, SqlTransaction tx, string seq, int n)
    {
        var k = new SqlCommand("sys.sp_sequence_get_range", c, tx) { CommandType = CommandType.StoredProcedure }; k.Parameters.AddWithValue("@sequence_name", seq); k.Parameters.AddWithValue("@range_size", (long)n);
        var o = new SqlParameter("@range_first_value", SqlDbType.Variant) { Direction = ParameterDirection.Output }; k.Parameters.Add(o); await k.ExecuteNonQueryAsync(); return Convert.ToInt64(o.Value);
    }
    void Part(string n, double ms) => Parts.AddOrUpdate(n, ms, (_, v) => v + ms);

    public async Task WriteAsync(Year y, IReadOnlyDictionary<int, int> sheetOfTable, IReadOnlyDictionary<int, int> methodologyOf, IReadOnlySet<(int, int)> carryM, IReadOnlySet<(int, long)> carryT)
    {
        var d = new Doc { Id = y.Doc }; var all = Stopwatch.StartNew(); var months = y.RunOfPeriod.Keys.Order().ToList(); d.Months = months.Count;
        using var scope = root.CreateScope(); var sp = scope.ServiceProvider; var db = sp.GetRequiredService<EcrDbContext>(); var ct = CancellationToken.None; await db.Database.OpenConnectionAsync(); var c = (SqlConnection)db.Database.GetDbConnection();
        var ids = new Dictionary<int, long>(); var sw = Stopwatch.StartNew();
        // 1. Everything that nobody can see yet: one transaction, no document lock.
        await using (var tx = (SqlTransaction)await c.BeginTransactionAsync())
        {
            var k = new SqlCommand("INSERT calc.CalculationRun(ProjectId,PeriodKey,TriggeredByUserId,Status,StartedAt,DocumentId,RegistryAsOfUtc,InputsAsOfUtc,InputsCellChangeWatermark,SourceStateJson) OUTPUT inserted.PeriodKey,inserted.Id SELECT o.ProjectId,o.PeriodKey,NULL,N'Running',SYSUTCDATETIME(),o.DocumentId,SYSUTCDATETIME(),NULL,@w,o.SourceStateJson FROM calc.CalculationRun o JOIN OPENJSON(@p) WITH(p int '$') j ON j.p=o.PeriodKey WHERE o.DocumentId=@d AND o.Status=N'Current'", c, tx);
            k.Parameters.AddWithValue("@d", y.Doc); k.Parameters.AddWithValue("@p", JsonSerializer.Serialize(months)); k.Parameters.AddWithValue("@w", y.Watermark);
            await using (var r = await k.ExecuteReaderAsync()) while (await r.ReadAsync()) ids[r.GetInt32(0)] = r.GetInt64(1);
            var res = T(("PeriodKey", typeof(int)), ("Id", typeof(long)), ("CalculationRunId", typeof(long)), ("MethodologyVersionId", typeof(int)), ("DocumentId", typeof(long)), ("SourceRowKey", typeof(string)), ("OutputCode", typeof(string)), ("Value", typeof(decimal)), ("UnitId", typeof(int)), ("SubstanceEntryId", typeof(int)), ("Kind", typeof(byte)), ("TableInstanceId", typeof(long)));
            var mine = months.Where(ids.ContainsKey).SelectMany(p => y.RunRows[y.RunOfPeriod[p]].Select(x => (p, x))).ToList(); if (mine.Count > 0) { var id = await Range(c, tx, "calc.CalculationResultSeq", mine.Count); foreach (var (p, x) in mine) res.Rows.Add(p, id++, ids[p], x.V, y.Doc, N(x.Row), x.Code, x.Val, x.Unit, N(x.Sub is { } s ? (int)s : null), x.Kind, N(x.T)); }
            var inp = T(("Id", typeof(long)), ("PeriodKey", typeof(int)), ("CalculationRunId", typeof(long)), ("DocumentId", typeof(long)), ("SourceRowKey", typeof(string)), ("ArgumentCode", typeof(string)), ("Value", typeof(decimal)), ("ValueString", typeof(string)), ("UnitId", typeof(int)), ("TableInstanceId", typeof(long)));
            var ins = y.InputRows.Where(r => ids.ContainsKey((int)r[0])).ToList(); if (ins.Count > 0) { var id = await Range(c, tx, "calc.CalculationResultSeq", ins.Count); foreach (var r in ins) inp.Rows.Add(id++, r[0], ids[(int)r[0]], y.Doc, N(r[3]), r[4], N(r[5] is null ? null : Convert.ToDecimal(r[5])), N(r[6]), N(r[7]), N(r[2])); }
            var sta = T(("CalculationRunId", typeof(long)), ("TableInstanceId", typeof(long)), ("RowKey", typeof(string)), ("MethodologyId", typeof(int)), ("DocumentId", typeof(long)), ("PeriodKey", typeof(int)), ("Reason", typeof(byte)));
            foreach (var p in ids.Keys) foreach (var r in y.Statuses.GetValueOrDefault(p) ?? []) sta.Rows.Add(ids[p], r.TableInstanceId, r.RowKey, r.MethodologyId, y.Doc, p, (byte)r.Reason);
            Part("runs, preparing rows", sw.Elapsed.TotalMilliseconds); sw.Restart(); await Bulk(c, tx, "calc.CalculationResult", res); Part("results", sw.Elapsed.TotalMilliseconds); sw.Restart(); await Bulk(c, tx, "calc.CalculationInput", inp); Part("inputs", sw.Elapsed.TotalMilliseconds); sw.Restart(); await Bulk(c, tx, "calc.CalculationRowStatus", sta); Part("row outcomes", sw.Elapsed.TotalMilliseconds); sw.Restart(); await tx.CommitAsync(); Part("commit 1", sw.Elapsed.TotalMilliseconds);
            d.Rows = res.Rows.Count + inp.Rows.Count + sta.Rows.Count;
        }
        sw.Restart();
        var cells = T(("PeriodKey", typeof(int)), ("TableRowId", typeof(long)), ("ColumnDefId", typeof(int)), ("TableDefId", typeof(int)), ("RowKey", typeof(string)), ("OldNumeric", typeof(decimal)), ("ValueNumeric", typeof(decimal)), ("ValueString", typeof(string)), ("IsEmpty", typeof(bool)));
        foreach (var (a, o, v, t, key) in y.Final) cells.Rows.Add(a.PeriodKey.Value, a.TableRowId, a.ColumnDefId, t, key, N(o?.ValueNumeric), N(v.ValueNumeric), N(v.ValueString), v.IsEmpty); d.Cells = cells.Rows.Count;
        if (cells.Rows.Count > 0) { await new SqlCommand("CREATE TABLE #w(PeriodKey int,TableRowId bigint,ColumnDefId int,TableDefId int,RowKey nvarchar(200) COLLATE DATABASE_DEFAULT,OldNumeric decimal(34,16),ValueNumeric decimal(34,16),ValueString nvarchar(4000) COLLATE DATABASE_DEFAULT,IsEmpty bit,PRIMARY KEY(PeriodKey,TableRowId,ColumnDefId))", c).ExecuteNonQueryAsync(); await Bulk(c, null, "#w", cells); }
        Part("changed cells to #temp", sw.Elapsed.TotalMilliseconds); d.Prepare = all.Elapsed.TotalMilliseconds;
        // 2. The switch, month by month, with the product's gates in the order of #1431.
        var gate = sp.GetRequiredService<ISheetEditGate>(); var store = sp.GetRequiredService<ICalculationResultStore>(); var issues = sp.GetRequiredService<ICalculationIssueStore>(); var periods = sp.GetRequiredService<IPeriodStore>(); var gone = new List<SupersededRun>(); var uow = sp.GetRequiredService<Ecr.Application.Ports.IUnitOfWork>();
        var lockT = Stopwatch.StartNew(); await using (var lease = await RecalculationDocumentLock.AcquireAsync(db, y.Doc, TimeSpan.FromSeconds(60), ct, months))
        {
            Part("wait for the document lock", lockT.Elapsed.TotalMilliseconds); lockT.Restart();
            foreach (var p in months.Where(ids.ContainsKey)) for (var attempt = 1; ; attempt++)
            {
                db.ChangeTracker.Clear(); var hold = new Stopwatch(); var g = Stopwatch.StartNew();
                try
                {
                    IReadOnlyList<SupersededRun> old = null; await uow.ExecuteInTransactionAsync(async _ => { var stx = (SqlTransaction)db.Database.CurrentTransaction.GetDbTransaction();
                    await gate.EnterStructureForPeriodAsync(y.Doc, false, p, ct); hold.Start(); var any = false; var pk = new PeriodKey(p);
                    foreach (var s in y.InstByPeriod[p].Where(i => i.SheetCopyId is null).Select(i => sheetOfTable[i.TableDefId]).Distinct().Order()) { if (y.Status.GetValueOrDefault((s, p, 0L)) == 2) continue; var st = any ? await gate.EnterEditNoWaitAsync(y.Doc, s, pk, ct) : await gate.EnterEditAsync(y.Doc, s, pk, ct); any = true; if (st == DocumentStatus.Approved) throw new InvalidOperationException("approved meanwhile"); }
                    if (await periods.HoldForRecalculationAsync(y.Doc, p, false, ct) != Ecr.Application.Calculations.RecalculationWriteDenial.None) throw new InvalidOperationException("month refused");
                    d.GateWait += g.Elapsed.TotalMilliseconds; Part("gates (structure, sheets, month)", g.Elapsed.TotalMilliseconds); g.Restart();
                    if (CheckInputs) { var q = new SqlCommand("SELECT CASE WHEN EXISTS(SELECT 1 FROM aud.CellChange WHERE DocumentId=@d AND PeriodKey BETWEEN @a AND @b AND Id>@w AND Origin<>N'Recalculation') THEN 1 ELSE 0 END", c, stx); q.Parameters.AddWithValue("@d", y.Doc); q.Parameters.AddWithValue("@a", p / 100 * 100); q.Parameters.AddWithValue("@b", p); q.Parameters.AddWithValue("@w", y.Watermark); if ((int)await q.ExecuteScalarAsync() == 1) throw new InputChanged(); Part("inputs changed meanwhile?", g.Elapsed.TotalMilliseconds); g.Restart(); }
                    if (cells.Rows.Count > 0)
                    {
                        var u = new SqlCommand("""
                            UPDATE x SET ValueNumeric=w.ValueNumeric,ValueString=w.ValueString,IsEmpty=w.IsEmpty,IsCalculated=1 FROM #w w JOIN doc.CellValue x WITH(ROWLOCK) ON x.PeriodKey=w.PeriodKey AND x.TableRowId=w.TableRowId AND x.ColumnDefId=w.ColumnDefId WHERE w.PeriodKey=@p AND x.PeriodKey=@p OPTION(RECOMPILE,LOOP JOIN,FORCE ORDER);
                            INSERT doc.CellValue(PeriodKey,TableRowId,ColumnDefId,TableDefId,ValueNumeric,ValueString,IsCalculated,IsEmpty) SELECT w.PeriodKey,w.TableRowId,w.ColumnDefId,w.TableDefId,w.ValueNumeric,w.ValueString,1,w.IsEmpty FROM #w w WHERE w.PeriodKey=@p AND NOT EXISTS(SELECT 1 FROM doc.CellValue x WHERE x.PeriodKey=@p AND x.TableRowId=w.TableRowId AND x.ColumnDefId=w.ColumnDefId) OPTION(RECOMPILE,LOOP JOIN);
                            INSERT aud.CellChange(ChangedAt,PeriodKey,DocumentId,TableRowId,RowKey,ColumnDefId,OldValue,NewValue,ChangedByUserId,Origin,IsLateEdit) SELECT SYSUTCDATETIME(),PeriodKey,@d,TableRowId,RowKey,ColumnDefId,CONVERT(nvarchar(80),OldNumeric),CONVERT(nvarchar(80),ValueNumeric),9,N'Recalculation',0 FROM #w WHERE PeriodKey=@p;
                            """, c, stx); u.Parameters.AddWithValue("@p", p); u.Parameters.AddWithValue("@d", y.Doc); await u.ExecuteNonQueryAsync(); Part("formula cells and journal", g.Elapsed.TotalMilliseconds); g.Restart();
                    }
                    var meth = y.RunRows[y.RunOfPeriod[p]].Select(r => methodologyOf[r.V]).Distinct().ToList();
                    if (meth.Count > 0) await store.ChangedResultsAsync(ids[p], y.Doc, meth, ct); Part("compare with the current results", g.Elapsed.TotalMilliseconds); g.Restart();
                    var cm = carryM.Where(x => x.Item1 == p).Select(x => x.Item2).ToList(); var ctbl = carryT.Where(x => x.Item1 == p).Select(x => x.Item2).ToList();
                    if (cm.Count > 0 || ctbl.Count > 0) await store.CarryOverResultsAsync(ids[p], y.Doc, cm, ct, ctbl.Count > 0 ? ctbl : null);
                    old = await store.SwitchCurrentRunAsync(ids[p], "{}", ct); await issues.CarryOverAsync(ids[p], [.. old.Select(o => o.RunId)], ct); await db.SaveChangesAsync(ct); Part("switch and issues", g.Elapsed.TotalMilliseconds); g.Restart();
                    }, ct); Part("commit", g.Elapsed.TotalMilliseconds); gone.AddRange(old); break;
                }
                catch (Exception e) when (attempt < 40 && (e is Ecr.Application.Errors.ConcurrencyConflictException || e.GetBaseException() is SqlException { Number: 1205 or 1222 })) { d.Retries++; await Task.Delay(100); }
                catch (InputChanged) { d.Changed++; break; }
                catch (InvalidOperationException e) { d.Skipped++; Console.WriteLine($"   {y.Doc}/{p}: {e.Message}"); break; }
                finally { if (hold.IsRunning) { var h = hold.Elapsed.TotalMilliseconds; Holds.Add(h); d.SumHold += h; d.MaxHold = Math.Max(d.MaxHold, h); } }
            }
            var m = new SqlCommand("UPDATE calc.CalculationRun SET CellChangeWatermark=CAST(IDENT_CURRENT('aud.CellChange') AS bigint) WHERE Id IN (SELECT value FROM OPENJSON(@i) WITH(value bigint '$'))", c); m.Parameters.AddWithValue("@i", JsonSerializer.Serialize(ids.Values)); await m.ExecuteNonQueryAsync(); d.DocLock = lockT.Elapsed.TotalMilliseconds;
        }
        d.Switches = d.DocLock; sw.Restart(); if (gone.Count > 0) await store.PurgeSupersededRunsAsync(gone, ct); d.Purge = sw.Elapsed.TotalMilliseconds; d.Total = all.Elapsed.TotalMilliseconds; Docs.Add(d);
    }

    static double Pc(IEnumerable<double> v, double q) { var l = v.Order().ToList(); return l.Count == 0 ? 0 : l[Math.Min(l.Count - 1, (int)(l.Count * q))]; }
    public void Report(double logMb)
    {
        var l = Docs.ToList(); if (l.Count == 0) return; string S(Func<Doc, double> f) => $"median {Pc(l.Select(f), .5):0}, p95 {Pc(l.Select(f), .95):0}, max {l.Max(f):0} ms";
        Console.WriteLine($"   WRITE per document-year: total {S(x => x.Total)} | invisible part {S(x => x.Prepare)} | document lock {S(x => x.DocLock)} | cleaning old runs {S(x => x.Purge)}");
        Console.WriteLine($"   WRITE one month: locks held median {Pc(Holds, .5):0}, p95 {Pc(Holds, .95):0}, max {(Holds.IsEmpty ? 0 : Holds.Max()):0} ms, {Holds.Count} months | rows {l.Average(x => x.Rows):0}, changed cells {l.Average(x => x.Cells):0} per document | retries {l.Sum(x => x.Retries)}, months left because inputs changed {l.Sum(x => x.Changed)}, refused {l.Sum(x => x.Skipped)} | log {logMb:0.0} MB = {logMb / l.Count:0.00} MB per document");
        Console.WriteLine("   PARTS, ms per document: " + string.Join("; ", Parts.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value / l.Count:0}")));
    }
}

/// <summary>THROWAWAY: people at the same time, in a process of their own: an edit through the product's handler, the lock a submission takes, a press (queue row, done by the running application).</summary>
public static class People
{
    public static async Task RunAsync(IServiceProvider root, string cs, IReadOnlyList<long> docs, int period, int seconds, string stopFile)
    {
        var lat = new ConcurrentDictionary<string, ConcurrentBag<(double At, double Ms, string Error)>>(); var t0 = Stopwatch.StartNew(); var rnd = new Random(7);
        async Task Loop(string name, int everyMs, Func<long, Task> act)
        {
            while (t0.Elapsed.TotalSeconds < seconds && !File.Exists(stopFile)) { long doc; lock (rnd) doc = docs[rnd.Next(docs.Count)]; var at = t0.Elapsed.TotalSeconds; var s = Stopwatch.StartNew(); string err = null; try { await act(doc); } catch (Exception e) { err = e.GetType().Name + ": " + e.Message[..Math.Min(140, e.Message.Length)]; } lat.GetOrAdd(name, _ => new()).Add((at, s.Elapsed.TotalMilliseconds, err)); await Task.Delay(Math.Max(50, everyMs - (int)s.ElapsedMilliseconds)); }
        }
        async Task<object[]> One(string sql, params (string, object)[] ps) { await using var c = new SqlConnection(cs); await c.OpenAsync(); var k = new SqlCommand(sql, c); foreach (var (n, v) in ps) k.Parameters.AddWithValue(n, v); await using var r = await k.ExecuteReaderAsync(); if (!await r.ReadAsync()) return null; var o = new object[r.FieldCount]; r.GetValues(o); return o; }
        async Task Edit(long doc)
        {
            var cell = await One("SELECT TOP 1 i.Id,r.RowKey,CONVERT(varchar(32),CAST(r.RowVersion AS bigint)),d.Code,c.ValueNumeric,r.RowVersion FROM doc.TableInstance i JOIN doc.TableRow r ON r.PeriodKey=i.PeriodKey AND r.TableInstanceId=i.Id AND r.IsDeleted=0 JOIN doc.CellValue c ON c.PeriodKey=r.PeriodKey AND c.TableRowId=r.Id JOIN cfg.ColumnDef d ON d.Id=c.ColumnDefId WHERE i.DocumentId=@d AND i.PeriodKey=@p AND c.IsCalculated=0 AND c.ValueNumeric>1 AND d.IsReadOnly=0 AND NOT EXISTS(SELECT 1 FROM cfg.FormulaDef f WHERE f.ColumnDefId=d.Id) ORDER BY r.Id DESC,d.Id", ("@d", doc), ("@p", period)); if (cell is null) throw new InvalidOperationException("no cell to edit");
            using var s = root.CreateScope(); var h = s.ServiceProvider.GetRequiredService<PatchCellsHandler>(); var t = Stopwatch.StartNew();
            await h.HandleAsync(new PatchCellsRequest((long)cell[0], period, "UserEdit", [new PatchRow((string)cell[1], Convert.ToBase64String((byte[])cell[5]), [new PatchCell((string)cell[3], (decimal)cell[4] + 0.001m)])], true), default); lat.GetOrAdd("edit: save only", _ => new()).Add((t0.Elapsed.TotalSeconds, t.Elapsed.TotalMilliseconds, null));
        }
        async Task Submit(long doc)
        {
            var sh = await One("SELECT TOP 1 t.SheetDefId FROM doc.TableInstance i JOIN cfg.TableDef t ON t.Id=i.TableDefId WHERE i.DocumentId=@d AND i.PeriodKey=@p ORDER BY NEWID()", ("@d", doc), ("@p", period));
            using var s = root.CreateScope(); var db = s.ServiceProvider.GetRequiredService<EcrDbContext>(); var g = s.ServiceProvider.GetRequiredService<ISheetEditGate>(); await db.Database.CreateExecutionStrategy().ExecuteAsync(async () => { await using var tx = await db.Database.BeginTransactionAsync(); await g.EnterStructureForPeriodAsync(doc, false, period, default); await g.EnterSubmitAsync(doc, (int)sh[0], new PeriodKey(period), default); await tx.RollbackAsync(); });
        }
        async Task Press(long doc)
        {
            var id = "IRecalculationJob-press" + Guid.NewGuid().ToString("N"); await One("DECLARE @now datetime2(3)=SYSUTCDATETIME(); INSERT INTO itg.JobProgress(JobId,JobCode,[State],[Percent],StartedAt,UpdatedAt,HeartbeatAt,CreatedAt,CreatedByUserId,DocumentId,Lane,Payload,AvailableAt,TargetKey,ReclaimCount) VALUES(@i,'Ecr.Application.Ports.IRecalculationJob','Queued',0,@now,@now,@now,@now,9,@d,'recalc',@l,@now,CONCAT('IRecalculationJob~doc',@d,'-p',@p),0)", ("@i", id), ("@d", doc), ("@p", period), ("@l", $$"""{"projectId":0,"documentId":{{doc}},"periodKey":{{period}},"triggeredByUserId":9,"forceFull":true}"""));
            while (true) { await Task.Delay(200); var st = (string)(await One("SELECT State FROM itg.JobProgress WHERE JobId=@i", ("@i", id)))[0]; if (st == "Succeeded") return; if (st is "Failed" or "Cancelled") throw new InvalidOperationException(st); }
        }
        var own = docs.ToArray(); await Task.WhenAll(Loop("edit", 1000, Edit), Loop("edit", 1300, Edit), Loop("submission lock", 700, Submit), Loop("press of one month, until done", 5000, Press));
        foreach (var (n, b) in lat.OrderBy(x => x.Key)) { var ok = b.Where(x => x.Error is null).Select(x => x.Ms).Order().ToList(); Console.WriteLine($"PEOPLE {n}: {ok.Count} ok, median {Pc(ok, .5):0}, p95 {Pc(ok, .95):0}, max {(ok.Count == 0 ? 0 : ok[^1]):0} ms; errors {b.Count(x => x.Error is not null)}"); foreach (var e in b.Where(x => x.Error is not null).GroupBy(x => x.Error).Take(4)) Console.WriteLine($"      {e.Count()} x {e.Key}"); }
    }
    static double Pc(List<double> l, double q) => l.Count == 0 ? 0 : l[Math.Min(l.Count - 1, (int)(l.Count * q))];
}
sealed class InputChanged : Exception;
