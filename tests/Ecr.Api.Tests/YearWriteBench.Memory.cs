// tests/Ecr.Api.Tests/YearWriteBench.Memory.cs
#nullable disable
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Api.Tests;

/// <summary>Measurement only: one document-year in memory (cells, rows, instances, current results), taken over from lane/exp-write-2312.</summary>
internal sealed class BenchYear
{
    internal sealed record Res(int P, long Run, int V, long? T, string Row, string Code, decimal Val, int Unit, long? Sub, byte Kind);

    internal static readonly AsyncLocal<BenchYear> Ambient = new();

    public long Doc;
    public int Project;
    public long Watermark;
    public long BytesHeld;
    public Dictionary<int, IReadOnlyList<TableInstanceRef>> InstByPeriod = [];
    public Dictionary<long, TableInstanceRef> Inst = [];
    public Dictionary<long, Dictionary<string, long>> Rows = [];
    public Dictionary<long, (long Instance, string Key)> RowOf = [];
    public Dictionary<long, List<CellRecord>> Cells = [];
    public Dictionary<CellAddress, CellValueData> ByAddress = [];
    public Dictionary<CellAddress, CellValueData> Before = [];
    public List<Res> Stored = [];
    public ConcurrentDictionary<int, List<Res>> Results = new();
    public ConcurrentDictionary<int, IReadOnlyList<RowStatusInput>> Statuses = new();
    public List<(int P, long? T, string Row, string Code, decimal? Val, string Text, int? Unit)> Inputs = [];
    public List<(CellAddress A, CellValueData Old, CellValueData New, int Table, string Key)> Changed = [];
    public ConcurrentDictionary<string, int> Fell = new();

    /// <summary>Error state of the formula cells left by the months calculated so far; the state stored before is not read.</summary>
    public Dictionary<CellAddress, FormulaErrorRow> Errors = [];

    /// <summary>Off only in a test that shows which number is wrong without the error state.</summary>
    public bool KeepsErrors = true;

    /// <summary>What a number goes through on its way into the memory; the storage keeps 16 digits.</summary>
    public Func<decimal, decimal> Rounding = R16;

    /// <summary>The run id used during the calculation: only its month matters.</summary>
    public long RunOf(int period) => (Doc * 1_000_000) + period;

    public static decimal R16(decimal v) => Math.Round(v, 16, MidpointRounding.AwayFromZero);

    public async Task ReadAsync(SqlConnection c, long doc, int year, Func<string, Task> mark)
    {
        Doc = doc;
        var (from, to) = ((year * 100) + 1, (year * 100) + 12);
        async Task<SqlDataReader> Q(string text)
        {
            var k = c.CreateCommand();
            k.CommandText = text;
            k.CommandTimeout = 300;
            k.Parameters.AddWithValue("@d", doc);
            k.Parameters.AddWithValue("@a", from);
            k.Parameters.AddWithValue("@b", to);
            return await k.ExecuteReaderAsync();
        }

        await using (var r = await Q("SELECT CAST(ISNULL(IDENT_CURRENT('aud.CellChange'),0) AS bigint), d.ProjectId, v.TemplateVersionId FROM doc.Document d CROSS APPLY (SELECT TOP 1 s.TemplateVersionId FROM doc.TableInstance t JOIN cfg.TableDef b ON b.Id=t.TableDefId JOIN cfg.SheetDef s ON s.Id=b.SheetDefId WHERE t.DocumentId=d.Id AND t.PeriodKey=@a) v WHERE d.Id=@d AND @b>0"))
        {
            await r.ReadAsync();
            Watermark = r.GetInt64(0);
            Project = r.GetInt32(1);
            var version = r.GetInt32(2);
            await r.DisposeAsync();
            await using var i = await Q("SELECT t.PeriodKey,t.Id,t.TableDefId FROM doc.TableInstance t WHERE t.DocumentId=@d AND t.PeriodKey BETWEEN @a AND @b ORDER BY t.PeriodKey,t.Id OPTION(RECOMPILE,MAXDOP 1)");
            var all = new List<TableInstanceRef>();
            while (await i.ReadAsync()) { all.Add(new TableInstanceRef(i.GetInt64(1), doc, i.GetInt32(2), version, i.GetInt32(0), null, false, Project, 1)); }
            foreach (var g in all.GroupBy(x => x.PeriodKey)) { InstByPeriod[g.Key] = [.. g]; }
            foreach (var x in all) { Inst[x.TableInstanceId] = x; }
        }

        await mark("read instances");
        await using (var r = await Q("SELECT r.Id,r.TableInstanceId,r.RowKey FROM doc.TableInstance t JOIN doc.TableRow r ON r.PeriodKey=t.PeriodKey AND r.TableInstanceId=t.Id AND r.IsDeleted=0 WHERE t.DocumentId=@d AND t.PeriodKey BETWEEN @a AND @b OPTION(RECOMPILE,MAXDOP 1,LOOP JOIN,FORCE ORDER)"))
        {
            while (r.Read())
            {
                var (id, inst, key) = (r.GetInt64(0), r.GetInt64(1), r.GetString(2));
                if (!Rows.TryGetValue(inst, out var m)) { Rows[inst] = m = new(StringComparer.Ordinal); }
                m[key] = id;
                RowOf[id] = (inst, key);
            }
        }

        await mark("read rows");
        await using (var r = await Q("SELECT c.PeriodKey,r.TableInstanceId,c.TableRowId,c.ColumnDefId,c.TableDefId,c.ValueString,c.ValueNumeric,c.IsCalculated,c.IsEmpty FROM doc.TableInstance t JOIN doc.TableRow r ON r.PeriodKey=t.PeriodKey AND r.TableInstanceId=t.Id AND r.IsDeleted=0 JOIN doc.CellValue c ON c.PeriodKey=r.PeriodKey AND c.TableRowId=r.Id WHERE t.DocumentId=@d AND t.PeriodKey BETWEEN @a AND @b OPTION(RECOMPILE,MAXDOP 1,LOOP JOIN,FORCE ORDER)"))
        {
            while (r.Read())
            {
                var v = new CellValueData
                {
                    ValueString = r.IsDBNull(5) ? null : r.GetString(5),
                    ValueNumeric = r.IsDBNull(6) ? null : r.GetDecimal(6),
                    IsCalculated = r.GetBoolean(7),
                    IsEmpty = r.GetBoolean(8),
                };
                var a = new CellAddress(new PeriodKey(r.GetInt32(0)), r.GetInt64(2), r.GetInt32(3));
                var inst = r.GetInt64(1);
                if (!Cells.TryGetValue(inst, out var l)) { Cells[inst] = l = []; }
                l.Add(new CellRecord(a, r.GetInt32(4), v));
                ByAddress[a] = v;
            }
        }

        await mark("read cells");
        await using (var r = await Q("SELECT x.PeriodKey,x.CalculationRunId,x.MethodologyVersionId,x.TableInstanceId,x.SourceRowKey,x.OutputCode,x.Value,x.UnitId,x.SubstanceEntryId,CAST(x.Kind AS int) FROM calc.CalculationRun r JOIN calc.CalculationResult x ON x.CalculationRunId=r.Id AND x.PeriodKey=r.PeriodKey AND x.DocumentId=r.DocumentId WHERE r.DocumentId=@d AND r.Status='Current' AND r.PeriodKey BETWEEN @a AND @b AND x.PeriodKey BETWEEN @a AND @b OPTION(RECOMPILE,MAXDOP 1)"))
        {
            while (r.Read()) { Stored.Add(new Res(r.GetInt32(0), r.GetInt64(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetDecimal(6), r.GetInt32(7), r.IsDBNull(8) ? null : Convert.ToInt64(r.GetValue(8), CultureInfo.InvariantCulture), (byte)r.GetInt32(9))); }
        }

        await mark("read current results");
    }

    public void Apply(CellChangeSet s)
    {
        lock (Rows)
        {
            var list = Cells.TryGetValue(s.TableInstanceId, out var l) ? new List<CellRecord>(l) : [];
            var at = new Dictionary<CellAddress, int>(list.Count);
            for (var i = 0; i < list.Count; i++) { at[list[i].Address] = i; }
            foreach (var u in s.Upserts)
            {
                var v = u.Value.ValueNumeric is { } n ? u.Value with { ValueNumeric = Rounding(n) } : u.Value;
                Before.TryAdd(u.Address, ByAddress.GetValueOrDefault(u.Address));
                if (at.TryGetValue(u.Address, out var ix)) { list[ix] = u with { Value = v }; }
                else { at[u.Address] = list.Count; list.Add(u with { Value = v }); }
                ByAddress[u.Address] = v;
            }

            Cells[s.TableInstanceId] = list;
        }
    }

    /// <summary>A cell with an error stays as it was, and so does each cell that reads it, in later months too: they ask for this state.</summary>
    public void ApplyErrors(IReadOnlyCollection<FormulaErrorRow> upserts, IReadOnlyCollection<CellAddress> deletes)
    {
        if (!KeepsErrors || upserts.Count + deletes.Count == 0) { return; }
        foreach (var a in deletes) { Errors.Remove(a); }
        foreach (var e in upserts) { Errors[e.Address] = e; }
        var wrong = Errors.Values.Select(e => e.TableInstanceId).ToHashSet();
        foreach (var p in InstByPeriod.Keys.ToList())
        {
            InstByPeriod[p] = [.. InstByPeriod[p].Select(i => i with { HasFormulaErrors = wrong.Contains(i.TableInstanceId) })];
            foreach (var i in InstByPeriod[p]) { Inst[i.TableInstanceId] = i; }
        }
    }

    /// <summary>What the calculation really changed; or, for a measurement of the write, a fixed share of the formula cells.</summary>
    public void Finish(int touch, int turn)
    {
        Changed.Clear();
        if (touch < 0)
        {
            foreach (var (a, old) in Before)
            {
                var v = ByAddress[a];
                if (old is not null && old.ValueNumeric == v.ValueNumeric && old.ValueString == v.ValueString && old.IsEmpty == v.IsEmpty) { continue; }
                var (inst, key) = RowOf[a.TableRowId];
                Changed.Add((a, old, v, Inst[inst].TableDefId, key));
            }

            return;
        }

        foreach (var c in Cells.Values.SelectMany(x => x).Where(c => c.Value.IsCalculated)
            .OrderBy(c => ((c.Address.TableRowId * 2654435761L) + c.Address.ColumnDefId) & 0xffffff).Take(touch))
        {
            var (inst, key) = RowOf[c.Address.TableRowId];
            Changed.Add((c.Address, c.Value, c.Value with { ValueNumeric = R16(c.Value.ValueNumeric.Value + (0.0001m * turn)) }, Inst[inst].TableDefId, key));
        }
    }

    private static bool Match(Res r, CurrentResultFilter f)
        => f is null || (f.MethodologyVersionIds.Contains(r.V) && f.OutputCodes.Contains(r.Code, StringComparer.OrdinalIgnoreCase)
                         && (r.T is null || f.TableInstanceIds.Contains(r.T.Value)));

    public IReadOnlyList<CalculationResultRow> Read(int period, CurrentResultFilter f)
    {
        IEnumerable<Res> src = Stored.Where(s => s.P == period);
        if (Results.TryGetValue(period, out var own)) { lock (own) { src = own.ToList(); } }
        return [.. src.Where(r => Match(r, f)).Select(r => new CalculationResultRow(r.V, r.Row, r.Code, r.Val, r.Unit, r.Sub, r.T))];
    }
}

/// <summary>Cells of the loaded year; another document is an error, not a silent query.</summary>
internal sealed class BenchCells(BenchYear y) : ICellStore
{
    private IReadOnlyList<CellRecord> One(long id)
        => y.Inst.ContainsKey(id) ? y.Cells.TryGetValue(id, out var l) ? l : [] : throw new InvalidOperationException($"instance {id} is outside the loaded year");

    public Task<IReadOnlyList<CellRecord>> ReadSliceAsync(long tableInstanceId, CancellationToken ct) => Task.FromResult(One(tableInstanceId));

    public Task<IReadOnlyList<CellRecord>> ReadSliceAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct) => Task.FromResult(One(tableInstanceId));

    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(IReadOnlyList<long> tableInstanceIds, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>>(tableInstanceIds.Distinct().ToDictionary(i => i, One));

    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct)
        => ReadSlicesAsync(tableInstanceIds, ct);

    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsAsync(IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<CellAddress, CellValueData>>(addresses.Where(y.ByAddress.ContainsKey).Distinct().ToDictionary(a => a, a => y.ByAddress[a]));

    public Task<IReadOnlyDictionary<long, string>> ApplyAsync(CellChangeSet changes, CancellationToken ct)
    {
        y.Apply(changes);
        return Task.FromResult<IReadOnlyDictionary<long, string>>(new Dictionary<long, string>());
    }

    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>> ApplyBatchAsync(IReadOnlyCollection<CellChangeSet> changes, CancellationToken ct)
    {
        foreach (var c in changes) { y.Apply(c); }
        return Task.FromResult<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>>(new Dictionary<long, IReadOnlyDictionary<long, string>>());
    }
}

/// <summary>A port whose answers come from the loaded year; what it does not know goes to the product's store and is counted.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1852", Justification = "DispatchProxy derives from it.")]
internal class BenchPort<T> : DispatchProxy where T : class
{
    private T _inner;
    private Func<MethodInfo, object[], object> _answer;

    protected override object Invoke(MethodInfo targetMethod, object[] args)
    {
        if (_answer(targetMethod, args) is { } known) { return ReferenceEquals(known, BenchPorts.Nothing) ? null : known; }
        BenchYear.Ambient.Value?.Fell.AddOrUpdate($"{typeof(T).Name}.{targetMethod.Name}", 1, (_, n) => n + 1);
        if (_inner is null) { throw new NotSupportedException($"{typeof(T).Name}.{targetMethod.Name}"); }
        try { return targetMethod.Invoke(_inner, args); }
        catch (TargetInvocationException e)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    internal static T Make(T inner, Func<MethodInfo, object[], object> answer)
    {
        var proxy = Create<T, BenchPort<T>>();
        var port = (BenchPort<T>)(object)proxy;
        (port._inner, port._answer) = (inner, answer);
        return proxy;
    }
}

internal static class BenchPorts
{
    internal static readonly object Nothing = new();

    private static Task<T> TR<T>(T value) => Task.FromResult(value);

    /// <summary>The stores of one document-year answer from <see cref="BenchYear.Ambient"/>; everything else stays the product's.</summary>
    internal static void Register(IServiceCollection services)
    {
        services.AddScoped<ICellStore>(_ => new BenchCells(BenchYear.Ambient.Value));
        services.AddScoped<RowStore>();
        services.AddScoped<IRowStore>(sp => BenchPort<IRowStore>.Make(sp.GetRequiredService<RowStore>(), Rows));
        services.AddScoped<IUnitOfWork>(_ => BenchPort<IUnitOfWork>.Make(null, UnitOfWork));
        services.AddScoped<ISheetEditGate>(_ => BenchPort<ISheetEditGate>.Make(null, Gate));
        services.AddScoped<IAuditWriter>(_ => BenchPort<IAuditWriter>.Make(null, Audit));
        services.AddScoped<FormulaErrorStore>();
        services.AddScoped<IFormulaErrorStore>(sp => BenchPort<IFormulaErrorStore>.Make(sp.GetRequiredService<FormulaErrorStore>(), Errors));
        services.AddScoped<PeriodStore>();
        services.AddScoped<IPeriodStore>(sp => BenchPort<IPeriodStore>.Make(sp.GetRequiredService<PeriodStore>(), Periods));
        services.AddScoped<CalculationResultStore>();
        services.AddScoped<ICalculationResultStore>(sp => BenchPort<ICalculationResultStore>.Make(sp.GetRequiredService<CalculationResultStore>(), Results));
        services.AddScoped<ICurrentResultFilterReader>(sp => BenchPort<ICurrentResultFilterReader>.Make(sp.GetRequiredService<CalculationResultStore>(), Results));
    }

    internal static object Rows(MethodInfo m, object[] a)
    {
        var y = BenchYear.Ambient.Value;
        IReadOnlyDictionary<string, long> Of(long i) => y.Rows.TryGetValue(i, out var r) ? r : new Dictionary<string, long>();
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> Many(IEnumerable<long> ids) => ids.Distinct().ToDictionary(i => i, Of);
        return m.Name switch
        {
            "ResolveTableInstanceAsync" => TR(y.Inst[(long)a[0]]),
            "ResolveTableInstancesAsync" => TR<IReadOnlyDictionary<long, TableInstanceRef>>(((IReadOnlyCollection<long>)a[0]).Distinct().ToDictionary(i => i, i => y.Inst[i])),
            "GetRowIdsAsync" => TR(Of((long)a[0])),
            "GetRowIdsBatchAsync" => TR(Many((IReadOnlyList<long>)a[0])),
            "GetRowIdsOfPeriodsAsync" => TR<IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>>(((IReadOnlyDictionary<int, IReadOnlyList<long>>)a[0]).ToDictionary(p => p.Key, p => Many(p.Value))),
            "GetTableInstancesAsync" => TR(y.InstByPeriod.TryGetValue(((PeriodKey)a[1]).Value, out var l) ? l : []),
            "GetTableInstancesOfPeriodsAsync" => TR<IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>>>(((IReadOnlyCollection<int>)a[1]).Distinct().ToDictionary(p => p, p => y.InstByPeriod.TryGetValue(p, out var l) ? l : [])),
            _ => null,
        };
    }

    internal static object UnitOfWork(MethodInfo m, object[] a) => m.Name switch
    {
        "SaveChangesAsync" => TR(0),
        "ExecuteInTransactionAsync" => ((Func<CancellationToken, Task>)a[0])((CancellationToken)a[1]),
        "BypassedClosedPeriod" => false,
        _ => Nothing,
    };

    internal static object Gate(MethodInfo m, object[] a) => m.ReturnType switch
    {
        var t when t == typeof(Task<DocumentStatus>) => TR(DocumentStatus.Draft),
        var t when t == typeof(Task<IReadOnlyList<DocumentStatus>>) => TR<IReadOnlyList<DocumentStatus>>([.. ((IReadOnlyList<SheetPeriod>)a[1]).Select(_ => DocumentStatus.Draft)]),
        var t when t == typeof(Task<int?>) => TR<int?>(BenchYear.Ambient.Value.Inst.Values.First().TemplateVersionId),
        var t when t == typeof(bool) => false,
        _ => Task.CompletedTask,
    };

    internal static object Audit(MethodInfo m, object[] a) => m.Name == "WriteCellChangesAsync" ? Task.CompletedTask : null;

    internal static object Errors(MethodInfo m, object[] a)
    {
        var y = BenchYear.Ambient.Value;
        switch (m.Name)
        {
            case "ApplyAsync":
                y.ApplyErrors((IReadOnlyCollection<FormulaErrorRow>)a[0], (IReadOnlyCollection<CellAddress>)a[1]);
                return Task.CompletedTask;
            case "ReadInstancesAsync":
                var (instances, period) = ((IReadOnlyCollection<long>)a[0], ((PeriodKey)a[1]).Value);
                return TR<IReadOnlyList<FormulaErrorRow>>([.. y.Errors.Values.Where(e => e.PeriodKey == period && instances.Contains(e.TableInstanceId))]);
            default: return null;
        }
    }

    internal static object Periods(MethodInfo m, object[] a)
        => m.Name == "HoldForRecalculationAsync" ? TR(Ecr.Application.Calculations.RecalculationWriteDenial.None) : null;

    internal static object Results(MethodInfo m, object[] a)
    {
        var y = BenchYear.Ambient.Value;
        switch (m.Name)
        {
            case "WriteResultsAsync":
            {
                var p = (int)((long)a[0] % 1_000_000);
                var l = y.Results.GetOrAdd(p, _ => []);
                lock (l)
                {
                    foreach (var o in (IReadOnlyList<CalculationOutput>)a[1])
                    {
                        foreach (var v in o.Values) { l.Add(new(p, (long)a[0], v.MethodologyVersionId, o.TableInstanceId, o.SourceRowKey, v.OutputCode, y.Rounding(v.Value), v.UnitId, v.SubstanceEntryId, (byte)v.Kind)); }
                    }
                }

                return Task.CompletedTask;
            }

            case "WriteTraceAsync":
            {
                if ((TraceLevel)a[2] == TraceLevel.Off) { return Task.CompletedTask; }
                var p = (int)((long)a[0] % 1_000_000);
                lock (y.Inputs)
                {
                    foreach (var o in (IReadOnlyList<CalculationOutput>)a[1])
                    {
                        foreach (var i in (o.Inputs ?? []).DistinctBy(i => i.ArgumentCode, StringComparer.OrdinalIgnoreCase))
                        {
                            y.Inputs.Add((p, o.TableInstanceId, o.SourceRowKey, i.ArgumentCode, i.Value ?? i.EntryId, i.ValueString, i.UnitId));
                        }
                    }
                }

                return Task.CompletedTask;
            }

            // Another document (a source document) keeps its stored results: the product's store answers.
            case "ReadRunAsync" when (long)a[1] == y.Doc: return TR(y.Read((int)a[2], (CurrentResultFilter)a[3]));
            case "ReadCurrentMatchingAsync" when (long)a[0] == y.Doc: return TR(y.Read((int)a[1], (CurrentResultFilter)a[2]));
            case "ReadCurrentAsync" when (long)a[0] == y.Doc: return TR(y.Read((int)a[1], null));
            default: return null;
        }
    }
}
