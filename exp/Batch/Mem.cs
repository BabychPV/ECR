using System.Collections.Concurrent; using System.Data; using System.Globalization; using System.Reflection;
using Ecr.Application.Ports; using Ecr.Domain.Entities.Configuration; using Ecr.Domain.Enums; using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
namespace Exp;

/// <summary>Whole document-year in memory: instances, live rows, cells, stored results, sheet states.</summary>
public sealed class Year
{
    public int Project; public long Rep; public IReadOnlyDictionary<string, Ecr.Expressions.Evaluation.ExpressionValue> Headers; public List<FormulaErrorRow> Errors; public Dictionary<int, IReadOnlyList<RowStatusInput>> Statuses = new();
    public static (int, long, CellRecord) Cell(SqlDataReader r) { var p = r.GetInt32(0); return (p, r.GetInt64(1), new CellRecord(new CellAddress(new PeriodKey(p), r.GetInt64(2), r.GetInt32(3)), r.GetInt32(4), new CellValueData { ValueString = r.IsDBNull(5) ? null : r.GetString(5), ValueNumeric = r.IsDBNull(6) ? null : r.GetDecimal(6), ValueDate = r.IsDBNull(7) ? null : r.GetDateTime(7), ValueBool = r.IsDBNull(8) ? null : r.GetBoolean(8), ValueRegistryEntryId = r.IsDBNull(9) ? null : Convert.ToInt64(r.GetValue(9), CultureInfo.InvariantCulture), ValueUnitId = r.IsDBNull(10) ? null : r.GetInt32(10), IsCalculated = r.GetBoolean(11), IsEmpty = r.GetBoolean(12) })); }
    public static Res ResOf(SqlDataReader r) => new(r.GetInt32(0), r.GetInt64(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetDecimal(6), r.GetInt32(7), r.IsDBNull(8) ? null : Convert.ToInt64(r.GetValue(8)), (byte)r.GetInt32(9));
    public long Doc; public IReadOnlyList<int> Periods;
    public Dictionary<long, TableInstanceRef> Inst = new();
    public Dictionary<int, IReadOnlyList<TableInstanceRef>> InstByPeriod = new();
    public Dictionary<(int P, int T), TableInstanceRef> Original = new();
    public Dictionary<long, Dictionary<string, long>> Rows = new();
    public Dictionary<long, string> KeyOfRow = new();
    public Dictionary<long, long> InstOfRow = new();
    public Dictionary<long, List<CellRecord>> Cells = new();
    public Dictionary<CellAddress, CellValueData> ByAddr = new();
    public List<Res> Stored = new();
    public Dictionary<(int Sheet, int P, long Copy), byte> Status = new();
    public ConcurrentDictionary<long, ConcurrentBag<CalculationOutput>> Runs = new();
    public ConcurrentDictionary<long, List<Res>> RunRows = new();
    public Dictionary<int, long> RunOfPeriod = new();
    public List<(CellAddress A, CellValueData Old, CellValueData New)> Written = new();
    public Dictionary<CellAddress, CellValueData> Before = new();
    public int AuditRows, ErrUp, ErrDel; public int Inputs, Steps; public List<object[]> InputRows = new();
    public double SqlCpu; public static async Task<double> SpidCpu(SqlConnection c) { var k = c.CreateCommand(); k.CommandText = "SELECT cpu_time FROM sys.dm_exec_sessions WHERE session_id=@@SPID"; return Convert.ToDouble(await k.ExecuteScalarAsync()); }
    public readonly object L = new(); public ConcurrentDictionary<long, IReadOnlyList<CellRecord>> Routed = new(); public ConcurrentDictionary<string, Lazy<Task<SourceDocumentData>>> Source = new(); public object SeedInst, SeedDoc;
    public sealed record Res(int P, long Run, int V, long? T, string Row, string Code, decimal Val, int Unit, long? Sub, byte Kind);

    static readonly string CellSql = @"
SELECT c.PeriodKey,r.TableInstanceId,c.TableRowId,c.ColumnDefId,c.TableDefId,c.ValueString,c.ValueNumeric,c.ValueDate,c.ValueBool,c.ValueRegistryEntryId,c.ValueUnitId,c.IsCalculated,c.IsEmpty
FROM doc.TableInstance t JOIN doc.TableRow r ON r.PeriodKey=t.PeriodKey AND r.TableInstanceId=t.Id AND r.IsDeleted=0
JOIN doc.CellValue c ON c.PeriodKey=r.PeriodKey AND c.TableRowId=r.Id
WHERE t.DocumentId=@d AND t.PeriodKey IN (SELECT value FROM OPENJSON(@p) WITH(value int '$')) ORDER BY c.PeriodKey,c.TableRowId,c.ColumnDefId OPTION(RECOMPILE, MAXDOP 1);";

    public List<(int P, long I, CellRecord C)> RawCells = new(); public List<(long Id, long I, string K)> RawRows = new();
    public async Task ReadBulkAsync(string cs, long doc, IReadOnlyList<int> periods, Dictionary<string, double> t)
    {
        Doc = doc; Periods = periods; var pj = string.Join(",", periods); var inl = pj;
        await using var c = new SqlConnection(cs); await c.OpenAsync(); var cpu0 = await SpidCpu(c);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        async Task<SqlDataReader> Q(string sql) { var k = c.CreateCommand(); k.CommandText = sql.Replace("SELECT value FROM OPENJSON(@p) WITH(value int '$')", inl); k.CommandTimeout = 300; k.Parameters.AddWithValue("@d", doc); return await k.ExecuteReaderAsync(); }
        await using (var r = await Q("SELECT r.Id,r.TableInstanceId,r.RowKey FROM doc.TableInstance t JOIN doc.TableRow r ON r.PeriodKey=t.PeriodKey AND r.TableInstanceId=t.Id AND r.IsDeleted=0 WHERE t.DocumentId=@d AND t.PeriodKey IN (" + inl + ") OPTION(RECOMPILE,MAXDOP 1)"))
            while (await r.ReadAsync()) RawRows.Add((r.GetInt64(0), r.GetInt64(1), r.GetString(2)));
        t["read rows"] = sw.Elapsed.TotalMilliseconds; sw.Restart();
        await using (var r = await Q(CellSql))
            while (r.Read())
            {
                var v = new CellValueData
                {
                    ValueString = r.IsDBNull(5) ? null : r.GetString(5), ValueNumeric = r.IsDBNull(6) ? null : r.GetDecimal(6),
                    ValueDate = r.IsDBNull(7) ? null : r.GetDateTime(7), ValueBool = r.IsDBNull(8) ? null : r.GetBoolean(8),
                    ValueRegistryEntryId = r.IsDBNull(9) ? null : Convert.ToInt64(r.GetValue(9), CultureInfo.InvariantCulture),
                    ValueUnitId = r.IsDBNull(10) ? null : r.GetInt32(10), IsCalculated = r.GetBoolean(11), IsEmpty = r.GetBoolean(12),
                };
                var p = r.GetInt32(0);
                RawCells.Add((p, r.GetInt64(1), new CellRecord(new CellAddress(new PeriodKey(p), r.GetInt64(2), r.GetInt32(3)), r.GetInt32(4), v)));
            }
        t["read cells"] = sw.Elapsed.TotalMilliseconds; sw.Restart();
        await using (var r = await Q("SELECT x.PeriodKey,x.CalculationRunId,x.MethodologyVersionId,x.TableInstanceId,x.SourceRowKey,x.OutputCode,x.Value,x.UnitId,x.SubstanceEntryId,CAST(x.Kind AS int) FROM calc.CalculationRun r JOIN calc.CalculationResult x ON x.CalculationRunId=r.Id AND x.PeriodKey=r.PeriodKey WHERE r.DocumentId=@d AND r.Status='Current' AND r.PeriodKey IN (" + inl + ") AND x.PeriodKey IN (" + inl + ") AND x.DocumentId=@d OPTION(RECOMPILE,MAXDOP 1)"))
            while (await r.ReadAsync()) Stored.Add(new Res(r.GetInt32(0), r.GetInt64(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetDecimal(6), r.GetInt32(7), r.IsDBNull(8) ? null : Convert.ToInt64(r.GetValue(8)), (byte)r.GetInt32(9)));
        t["read old results"] = sw.Elapsed.TotalMilliseconds; sw.Restart();
        await using (var r = await Q("SELECT SheetDefId,PeriodKey,ISNULL(SheetCopyId,0),CAST(Status AS int) FROM wf.ApprovalState WHERE DocumentId=@d"))
            while (await r.ReadAsync()) Status[(r.GetInt32(0), r.GetInt32(1), Convert.ToInt64(r.GetValue(2)))] = (byte)r.GetInt32(3);
        t["read sheet states"] = sw.Elapsed.TotalMilliseconds; SqlCpu = await SpidCpu(c) - cpu0;
    }
    public void Build()
    {
        foreach (var i in InstByPeriod.Values.SelectMany(x => x)) { Inst[i.TableInstanceId] = i; if (i.SheetCopyId is null) Original.TryAdd((i.PeriodKey, i.TableDefId), i); }
        foreach (var (id, inst, k) in RawRows) { if (!Rows.TryGetValue(inst, out var m)) Rows[inst] = m = new(StringComparer.Ordinal); m[k] = id; KeyOfRow[id] = k; InstOfRow[id] = inst; }
        ByAddr.EnsureCapacity(RawCells.Count);
        foreach (var (_, i, c) in RawCells) { if (!Cells.TryGetValue(i, out var l)) Cells[i] = l = new(); l.Add(c); ByAddr[c.Address] = c.Value; }
    }
    public static decimal R16(decimal v) => Math.Round(v, 16, MidpointRounding.AwayFromZero);
    public IReadOnlyList<CellRecord> Slice(long i) => Cells.TryGetValue(i, out var l) ? l : Array.Empty<CellRecord>();
    public void Apply(CellChangeSet s)
    {
        lock (L)
        {
            var list = Cells.TryGetValue(s.TableInstanceId, out var l) ? new List<CellRecord>(l) : new List<CellRecord>();
            var at = new Dictionary<CellAddress, int>(list.Count); for (var i = 0; i < list.Count; i++) at[list[i].Address] = i;
            if (s.Deletes.Count > 0) { var del = s.Deletes.ToHashSet(); list.RemoveAll(c => del.Contains(c.Address)); foreach (var d in del) ByAddr.Remove(d); at.Clear(); for (var i = 0; i < list.Count; i++) at[list[i].Address] = i; }
            foreach (var u in s.Upserts)
            {
                var v = u.Value.ValueNumeric is { } n ? u.Value with { ValueNumeric = R16(n) } : u.Value; var c = u with { Value = v };
                var old = ByAddr.GetValueOrDefault(u.Address); Written.Add((u.Address, old, v)); Before.TryAdd(u.Address, old);
                if (at.TryGetValue(u.Address, out var ix)) list[ix] = c; else { at[u.Address] = list.Count; list.Add(c); }
                ByAddr[u.Address] = v;
            }
            Cells[s.TableInstanceId] = list; Routed.Clear();
        }
    }
    public long Watermark; public List<(CellAddress A, CellValueData Old, CellValueData New, int Table, string RowKey)> Final = new();
    public void Finish(int touch)
    {
        foreach (var (a, old) in Before) { var v = ByAddr.GetValueOrDefault(a); if (v is null || (old is not null && old.ValueNumeric == v.ValueNumeric && old.ValueString == v.ValueString && old.IsEmpty == v.IsEmpty)) continue; var i = InstOfRow[a.TableRowId]; Final.Add((a, old, v, Inst[i].TableDefId, KeyOfRow[a.TableRowId])); }
        if (touch > 0) { var have = Final.Select(f => f.A).ToHashSet(); foreach (var g in RawCells.Where(c => c.C.Value.IsCalculated && c.C.Value.ValueNumeric is not null && !have.Contains(c.C.Address) && InstOfRow.ContainsKey(c.C.Address.TableRowId) && (Status.Count == 0 || c.P != 202602)).OrderBy(c => (c.C.Address.TableRowId * 2654435761L + c.C.Address.ColumnDefId) & 0xffffff).Take(touch)) Final.Add((g.C.Address, g.C.Value, g.C.Value with { ValueNumeric = R16(g.C.Value.ValueNumeric.Value + 0.0001m) }, g.C.TableDefId, KeyOfRow[g.C.Address.TableRowId])); }
    }
    public int PeriodOfRun(long run) => (int)(run % 1_000_000);
    static bool Match(Res r, CurrentResultFilter f) => f.MethodologyVersionIds.Contains(r.V) && f.OutputCodes.Contains(r.Code, StringComparer.OrdinalIgnoreCase) && (r.T is null || f.TableInstanceIds.Contains(r.T.Value));
    public IReadOnlyList<CalculationResultRow> Read(IEnumerable<Res> src, CurrentResultFilter f)
        => src.Where(r => f is null || Match(r, f)).OrderBy(r => r.Row, StringComparer.Ordinal).ThenBy(r => r.Code, StringComparer.Ordinal).ThenBy(r => r.T).ThenBy(r => r.Sub)
            .Select(r => new CalculationResultRow(r.V, r.Row, r.Code, r.Val, r.Unit, r.Sub, r.T)).ToList();
    public IEnumerable<Res> CurrentOf(int p) => RunOfPeriod.TryGetValue(p, out var run) && RunRows.TryGetValue(run, out var x) ? Snap(x) : Stored.Where(s => s.P == p);
    public static List<Res> Snap(List<Res> l) { lock (l) return new List<Res>(l); }
}

/// <summary>Physical cells from memory; month routing is the product rule (router) over memory instead of the three SQL queries of MonthRoutedCellStore.</summary>
public sealed class MemCells(Year y, IMonthColumnRouter router, IMetadataCache metadata) : ICellStore, IOwnerReadSession
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TemplateVersionSnapshot, Dictionary<int, TableDef>> Tables = new();
    sealed class D : IDisposable { public void Dispose() { } }
    public IDisposable BeginOwnerReadSession() => new D();
    public static int Foreign;
    async Task<IReadOnlyList<CellRecord>> One(long id, CancellationToken ct) { if (y.Routed.TryGetValue(id, out var c)) return c; return y.Routed[id] = await Route(id, ct); }
    async Task<IReadOnlyList<CellRecord>> Route(long id, CancellationToken ct)
    {
        var own = y.Slice(id); if (!router.Enabled || !y.Inst.TryGetValue(id, out var inst) || inst.SheetCopyId is not null) return own;
        var res = await router.ResolveInstancesAsync([id], new PeriodKey(inst.PeriodKey), ct);
        if (!res.TryGetValue(id, out var ri)) return own;
        var snap = await metadata.GetAsync(ri.Document.TemplateVersionId, ct);
        var tables = Tables.GetValue(snap, s => { var m = new Dictionary<int, TableDef>(); foreach (var t in s.Sheets.Where(q => !q.IsDeleted).SelectMany(q => q.Tables)) m.TryAdd(t.Id, t); return m; });
        if (!tables.TryGetValue(ri.TableDefId, out var table) || !router.AppliesToTable(table)) return own;
        var f = await router.ForeignColumnsAsync(ri.Document, table, ri.PeriodKey, ct); if (f.Count == 0) return own;
        Interlocked.Increment(ref Foreign);
        var by = f.ToDictionary(x => x.Column.Id);
        var result = own.Where(c => !by.TryGetValue(c.Address.ColumnDefId, out var fc) || (c.Value.IsCalculated && !fc.Column.IsComputed)).ToList();
        var rows = y.Rows.GetValueOrDefault(id); if (rows is null) return result;
        var calc = new Dictionary<(long, int), CellRecord>(); foreach (var c in result) if (c.Value.IsCalculated) calc[(c.Address.TableRowId, c.Address.ColumnDefId)] = c;
        foreach (var g in f.GroupBy(x => x.OwnerPeriod.Value))
        {
            if (!y.Original.TryGetValue((g.Key, ri.TableDefId), out var oi)) continue; var cols = g.ToDictionary(x => x.Column.Id);
            foreach (var c in y.Slice(oi.TableInstanceId))
            {
                if (!cols.TryGetValue(c.Address.ColumnDefId, out var fc) || (!fc.Column.IsComputed && c.Value.IsCalculated)) continue;
                if (!y.KeyOfRow.TryGetValue(c.Address.TableRowId, out var k) || !rows.TryGetValue(k, out var view)) continue;
                if (!fc.Column.IsComputed && calc.TryGetValue((view, c.Address.ColumnDefId), out var o)) { if (Carries(o.Value, fc.Column.DataType)) continue; result.Remove(o); calc.Remove((view, c.Address.ColumnDefId)); }
                result.Add(new CellRecord(new CellAddress(ri.PeriodKey, view, c.Address.ColumnDefId), c.TableDefId, c.Value));
            }
        }
        return result;
    }
    static bool Carries(CellValueData v, CellDataType t) => t switch { CellDataType.String => v.ValueString is not null, CellDataType.Bool => v.ValueBool is not null, CellDataType.Date => v.ValueDate is not null, CellDataType.Lookup => v.ValueRegistryEntryId is not null, CellDataType.Unit => v.ValueUnitId is not null, _ => v.ValueNumeric is not null };
    void Known(long id) { if (!y.Inst.ContainsKey(id)) throw new InvalidOperationException("instance outside the year: " + id); }
    public Task<IReadOnlyList<CellRecord>> ReadSliceAsync(long id, CancellationToken ct) { Known(id); return One(id, ct); }
    public Task<IReadOnlyList<CellRecord>> ReadSliceAsync(long id, PeriodKey p, CancellationToken ct) { Known(id); return One(id, ct); }
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(IReadOnlyList<long> ids, PeriodKey p, CancellationToken ct) => ReadSlicesAsync(ids, ct);
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(IReadOnlyList<long> ids, CancellationToken ct)
    { var d = new Dictionary<long, IReadOnlyList<CellRecord>>(); foreach (var i in ids.Distinct()) { Known(i); var s = await One(i, ct); if (s.Count > 0) d[i] = s; } return d; }
    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsAsync(IReadOnlyCollection<CellAddress> a, CancellationToken ct)
    { var d = new Dictionary<CellAddress, CellValueData>(); foreach (var x in a) if (y.ByAddr.TryGetValue(x, out var v)) d[x] = v; return Task.FromResult<IReadOnlyDictionary<CellAddress, CellValueData>>(d); }
    public Task<IReadOnlyDictionary<long, string>> ApplyAsync(CellChangeSet c, CancellationToken ct) { y.Apply(c); return Task.FromResult<IReadOnlyDictionary<long, string>>(new Dictionary<long, string>()); }
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>> ApplyBatchAsync(IReadOnlyCollection<CellChangeSet> c, CancellationToken ct) { foreach (var x in c) y.Apply(x); return Task.FromResult<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>>(new Dictionary<long, IReadOnlyDictionary<long, string>>()); }
}

/// <summary>Generic wrapper: handler answers from memory, or falls through to the product store (reads) / throws (writes).</summary>
public class Over<T> : DispatchProxy where T : class
{
    public T Inner; public Func<MethodInfo, object[], (bool, object)> H; public static readonly ConcurrentDictionary<string, int> Fell = new();
    protected override object Invoke(MethodInfo m, object[] a)
    {
        var (ok, r) = H(m, a); if (ok) return r; Fell.AddOrUpdate(typeof(T).Name + "." + m.Name, 1, (_, n) => n + 1);
        if (Inner is null) throw new NotSupportedException(typeof(T).Name + "." + m.Name);
        try { return m.Invoke(Inner, a); } catch (TargetInvocationException e) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw(); throw; }
    }
    public static T Make(T inner, Func<MethodInfo, object[], (bool, object)> h) { var p = Create<T, Over<T>>(); var o = (Over<T>)(object)p; o.Inner = inner; o.H = h; return p; }
}

public sealed class MemResults(Year y, Ecr.Infrastructure.Persistence.CalculationResultStore real) : ICalculationResultStore, ICurrentResultFilterReader, ICalculationYearReader
{
    public Task WriteResultsAsync(long run, IReadOnlyList<CalculationOutput> outs, CancellationToken ct)
    {
        var l = y.RunRows.GetOrAdd(run, _ => new()); var p = y.PeriodOfRun(run);
        lock (l) foreach (var o in outs) foreach (var v in o.Values) l.Add(new Year.Res(p, run, v.MethodologyVersionId, o.TableInstanceId, o.SourceRowKey, v.OutputCode, Year.R16(v.Value), v.UnitId, v.SubstanceEntryId, (byte)v.Kind));
        return Task.CompletedTask;
    }
    public Task WriteTraceAsync(long run, IReadOnlyList<CalculationOutput> outs, TraceLevel t, CancellationToken ct)
    {
        if (t == TraceLevel.Off) return Task.CompletedTask; var p = y.PeriodOfRun(run);
        lock (y.InputRows) foreach (var o in outs) { y.Steps += o.Trace.Count; foreach (var a in (o.Inputs ?? []).DistinctBy(a => a.ArgumentCode, StringComparer.OrdinalIgnoreCase)) y.InputRows.Add([p, o.DocumentId, o.TableInstanceId, o.SourceRowKey, a.ArgumentCode, (object)(a.Value ?? a.EntryId), a.ValueString, a.UnitId]); }
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<CalculationResultRow>> ReadRunAsync(long run, long d, int p, CurrentResultFilter f, CancellationToken ct) => Task.FromResult(y.Read(y.RunRows.TryGetValue(run, out var l) ? Year.Snap(l) : [], f));
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentMatchingAsync(long d, int p, CurrentResultFilter f, CancellationToken ct) => d != y.Doc ? real.ReadCurrentMatchingAsync(d, p, f, ct) : Task.FromResult(y.Read(y.CurrentOf(p), f));
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(long d, int p, CancellationToken ct) => d != y.Doc ? real.ReadCurrentAsync(d, p, ct) : Task.FromResult(y.Read(y.CurrentOf(p), null));
    public Task<IReadOnlyList<TableInstanceRef>> ReadTableInstancesAsync(long d, IReadOnlyList<int> ps, CancellationToken ct) => d != y.Doc ? real.ReadTableInstancesAsync(d, ps, ct) : Task.FromResult<IReadOnlyList<TableInstanceRef>>(ps.SelectMany(p => y.InstByPeriod.GetValueOrDefault(p) ?? []).ToList());
    public static int YearReads;
    public Task<CalculationYearFacts> ReadYearAsync(CalculationYearReadRequest q, CancellationToken ct)
    {
        if (q.DocumentId != y.Doc) return real.ReadYearAsync(q, ct); if (q.IncludeRows || q.Aggregate) throw new NotSupportedException(); Interlocked.Increment(ref YearReads); var ids = q.TableInstanceIds.ToHashSet();
        return Task.FromResult(CalculationYearFacts.Empty with { Results = q.PeriodKeys.SelectMany(y.CurrentOf).Where(r => r.T is null || ids.Contains(r.T.Value)).Select(r => new YearResult(r.P, r.V, r.T, r.Row, r.Code, r.Sub, r.Unit, r.Val)).ToList() });
    }
    public Task<IReadOnlyList<YearRow>> ReadRowsAsync(IReadOnlyList<int> a, IReadOnlyCollection<long> b, CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<SupersededRun>> SwitchCurrentRunAsync(long a, string b, CancellationToken ct) => throw new NotSupportedException();
    public Task<int> PurgeSupersededRunsAsync(IReadOnlyList<SupersededRun> a, CancellationToken ct) => throw new NotSupportedException();
    public Task<int> CarryOverResultsAsync(long a, long b, IReadOnlyCollection<int> c, CancellationToken ct, IReadOnlyCollection<long> d = null) => throw new NotSupportedException();
    public Task<IReadOnlyList<ChangedResultScope>> ChangedResultsAsync(long a, long b, IReadOnlyCollection<int> c, CancellationToken ct) => throw new NotSupportedException();
    public Task<CurrentRunProfile> ReadCurrentRunProfileAsync(long a, int b, CancellationToken ct) => throw new NotSupportedException();
}
