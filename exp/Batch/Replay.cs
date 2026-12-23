using System.Collections.Concurrent; using System.Data; using System.Data.Common; using System.Diagnostics; using System.Globalization; using System.Text;
using Microsoft.Data.SqlClient; using Microsoft.EntityFrameworkCore.Diagnostics;
namespace Exp;
/// <summary>Residual SELECTs of product code: first use runs live, later uses come from memory. Refresh() reruns every unique statement live.</summary>
public sealed class Replay : DbCommandInterceptor
{
    public sealed class E { public string Sql; public (string N, object V, SqlParameter P)[] Ps; public string[] Cols; public Type[] Types; public string[] TNames; public List<object[]> Rows; public double Ms; public string Where; }
    public ConcurrentDictionary<string, E> Map = new(); public ConcurrentDictionary<string, int> Uses = new(); public int Miss; public bool Passthrough; public double SqlCpu; public string Cs; public List<string> MissSql = new();
    static string Key(DbCommand c) { var b = new StringBuilder(c.CommandText); foreach (DbParameter p in c.Parameters) b.Append('\u0001').Append(p.ParameterName).Append('=').Append(Convert.ToString(p.Value, CultureInfo.InvariantCulture)); return b.ToString(); }
    static string Where() { var l = new List<string>(); foreach (var f in new StackTrace(true).GetFrames()) { var n = f.GetFileName(); if (n != null && n.Contains("src" + '\\' + "Ecr.") ) l.Add(Path.GetFileName(n) + ":" + f.GetFileLineNumber()); } return string.Join(" < ", l.Distinct().Take(3)); }
    static E Load(DbDataReader r) { var e = new E { Rows = new() }; var n = r.FieldCount; e.Cols = Enumerable.Range(0, n).Select(r.GetName).ToArray(); e.Types = Enumerable.Range(0, n).Select(r.GetFieldType).ToArray(); e.TNames = Enumerable.Range(0, n).Select(r.GetDataTypeName).ToArray(); while (r.Read()) { var a = new object[n]; r.GetValues(a); e.Rows.Add(a); } return e; }
    E Get(DbCommand c)
    {
        var k = Key(c); Uses.AddOrUpdate(k, 1, (_, n) => n + 1); if (Map.TryGetValue(k, out var e)) return e;
        Interlocked.Increment(ref Miss); lock (MissSql) MissSql.Add(c.CommandText); var sw = Stopwatch.StartNew(); using (var r = c.ExecuteReader()) e = Load(r);
        e.Ms = sw.Elapsed.TotalMilliseconds; e.Sql = c.CommandText; e.Ps = c.Parameters.Cast<SqlParameter>().Select(p => (p.ParameterName, p.Value, (SqlParameter)((ICloneable)p).Clone())).ToArray(); e.Where = Where(); Map[k] = e; return e;
    }
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand c, CommandEventData d, InterceptionResult<DbDataReader> r) => Passthrough ? r : InterceptionResult<DbDataReader>.SuppressWithResult(new Rdr(Get(c)));
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData d, InterceptionResult<DbDataReader> r, CancellationToken ct = default) => ValueTask.FromResult(ReaderExecuting(c, d, r));
    public override InterceptionResult<int> NonQueryExecuting(DbCommand c, CommandEventData d, InterceptionResult<int> r) => throw new InvalidOperationException("WRITE BLOCKED: " + c.CommandText);
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c, CommandEventData d, InterceptionResult<int> r, CancellationToken ct = default) => throw new InvalidOperationException("WRITE BLOCKED: " + c.CommandText);
    public async Task<(double Ms, int N, long Rows)> RefreshAsync(int lanes)
    {
        SqlCpu = 0; var sw = Stopwatch.StartNew(); long rows = 0; var items = Map.Where(k => Uses.ContainsKey(k.Key)).ToArray();
        await Parallel.ForEachAsync(Partitioner.Create(items).GetPartitions(lanes), new ParallelOptions { MaxDegreeOfParallelism = lanes }, async (part, ct) =>
        {
            await using var cn = new SqlConnection(Cs); await cn.OpenAsync(ct); var c0 = await Year.SpidCpu(cn);
            while (part.MoveNext())
            {
                var (k, e) = part.Current; var c = cn.CreateCommand(); c.CommandTimeout = 300; c.CommandText = e.Sql; foreach (var p in e.Ps) c.Parameters.Add((SqlParameter)((ICloneable)p.P).Clone());
                var s = Stopwatch.StartNew(); E n; await using (var r = await c.ExecuteReaderAsync(ct)) n = Load(r); n.Ms = s.Elapsed.TotalMilliseconds; n.Sql = e.Sql; n.Ps = e.Ps; n.Where = e.Where; Map[k] = n; Interlocked.Add(ref rows, n.Rows.Count);
            }
            var c1 = await Year.SpidCpu(cn); lock (this) SqlCpu += c1 - c0;
        });
        return (sw.Elapsed.TotalMilliseconds, items.Length, rows);
    }
    sealed class Rdr(E e) : DbDataReader
    {
        int _i = -1; object[] Cur => e.Rows[_i];
        public override bool Read() => ++_i < e.Rows.Count; public override Task<bool> ReadAsync(CancellationToken ct) => Task.FromResult(Read());
        public override bool NextResult() => false; public override int Depth => 0; public override int FieldCount => e.Cols.Length; public override bool HasRows => e.Rows.Count > 0; bool _c; public override bool IsClosed => _c; public override void Close() => _c = true; public override int RecordsAffected => -1;
        public override object this[int i] => Cur[i]; public override object this[string n] => Cur[GetOrdinal(n)];
        public override string GetName(int i) => e.Cols[i]; public override int GetOrdinal(string n) { var i = Array.IndexOf(e.Cols, n); return i >= 0 ? i : Array.FindIndex(e.Cols, x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase)) is var j && j >= 0 ? j : throw new IndexOutOfRangeException(n); }
        public override Type GetFieldType(int i) => e.Types[i]; public override string GetDataTypeName(int i) => e.TNames[i]; public override object GetValue(int i) => Cur[i]; public override int GetValues(object[] v) { Cur.CopyTo(v, 0); return Cur.Length; }
        public override bool IsDBNull(int i) => Cur[i] is DBNull; public override bool GetBoolean(int i) => (bool)Cur[i]; public override byte GetByte(int i) => (byte)Cur[i]; public override char GetChar(int i) => (char)Cur[i];
        public override DateTime GetDateTime(int i) => (DateTime)Cur[i]; public override decimal GetDecimal(int i) => (decimal)Cur[i]; public override double GetDouble(int i) => (double)Cur[i]; public override float GetFloat(int i) => (float)Cur[i]; public override Guid GetGuid(int i) => (Guid)Cur[i];
        public override short GetInt16(int i) => (short)Cur[i]; public override int GetInt32(int i) => (int)Cur[i]; public override long GetInt64(int i) => (long)Cur[i]; public override string GetString(int i) => (string)Cur[i];
        public override T GetFieldValue<T>(int i) { var v = Cur[i]; if (v is T t) return t; if (typeof(T) == typeof(DateOnly) && v is DateTime d) return (T)(object)DateOnly.FromDateTime(d); return (T)v; }
        public override long GetBytes(int i, long o, byte[] b, int bo, int l) { var s = (byte[])Cur[i]; if (b == null) return s.Length; var n = (int)Math.Min(l, s.Length - o); Array.Copy(s, o, b, bo, n); return n; }
        public override long GetChars(int i, long o, char[] b, int bo, int l) => throw new NotSupportedException(); public override System.Collections.IEnumerator GetEnumerator() => new DbEnumerator(this);
    }
}
/// <summary>Second guard, for raw commands that bypass EF: anything that is not a read throws before it is sent.</summary>
public sealed class Guard : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object>>
{
    public static int Raw; public static ConcurrentDictionary<string, int> Seen = new(); public static volatile bool AllowTemp;
    public void OnNext(DiagnosticListener l) { if (l.Name == "SqlClientDiagnosticListener") l.Subscribe(this); }
    public void OnNext(KeyValuePair<string, object> e)
    {
        if (!e.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal)) return; var c = (SqlCommand)e.Value.GetType().GetProperty("Command").GetValue(e.Value); var q = c.CommandText.TrimStart();
        Interlocked.Increment(ref Raw);
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"\b(INSERT|UPDATE|DELETE|MERGE|TRUNCATE|EXEC|EXECUTE|CREATE|ALTER|DROP|NEXT VALUE)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) && !(AllowTemp && q.Contains("#dy_", StringComparison.Ordinal))) { Console.WriteLine("BLOCKED: " + q[..Math.Min(300, q.Length)]); throw new InvalidOperationException("WRITE BLOCKED"); }
    }
    public void OnCompleted() { } public void OnError(Exception e) { }
}
