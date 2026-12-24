using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A measurement, never for a merge: commands and time of the year's calculation of 200 documents. It always fails with the numbers.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    private const int Documents = 200;

    [Fact]
    public async Task Price_of_the_year_for_200_documents()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var switched = new HoldSwitch();
        using var app = Boot(services =>
        {
            var router = services.Last(d => d.ServiceType == typeof(IMonthColumnRouter)).ImplementationFactory!;
            services.AddScoped<IMonthColumnRouter>(p => new SwitchedRouter((IMonthColumnRouter)router(p), switched));
        });
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        var all = await CloneAsync(w);

        var text = new List<string>();
        using var counter = new AllCommands();
        text.Add(await MeasureAsync("warm-up, after", app, w, all, counter));
        await ChangeInputsAsync(w, all);
        text.Add(await MeasureAsync("warm-up 2, after", app, w, all, counter));
        await RoundsAsync("no month approved");

        await using (var db = w.Builder.CreateContext())
        {
            db.ApprovalStates.AddRange(all.Select(d => new ApprovalState(d, w.Doc.SheetDefId, Period(3))));
            await db.SaveChangesAsync();
            await db.ApprovalStates.Where(a => all.Contains(a.DocumentId) && a.PeriodKey == Period(3))
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, DocumentStatus.Approved).SetProperty(a => a.ApprovedAt, DateTime.UtcNow));
        }

        await RoundsAsync("March approved");
        Assert.Fail("MEASURED\n" + string.Join('\n', text));

        async Task RoundsAsync(string state)
        {
            foreach (var before in new[] { true, false, false, true })
            {
                await ChangeInputsAsync(w, all);
                switched.Off = before;
                switched.Hits = 0;
                text.Add(await MeasureAsync($"{state}, {(before ? "before" : "after")}", app, w, all, counter) + $", rule asked {switched.Hits}");
                switched.Off = false;
            }
        }
    }

    /// <summary>Whether the rule of the held results is out of the job: then it works as before the repair.</summary>
    private sealed class HoldSwitch
    {
        public volatile bool Off;
        public int Hits;
    }

    /// <summary>The router of the product. With the switch off the rule of the held results is told that the document is not routed, and stops.</summary>
    private sealed class SwitchedRouter(IMonthColumnRouter inner, HoldSwitch hold) : IMonthColumnRouter
    {
        public bool Enabled => inner.Enabled;

        public bool AllVersions => inner.AllVersions;

        public bool RoutesComputedVersion(int templateVersionId) => inner.RoutesComputedVersion(templateVersionId);

        public bool AppliesToTable(TableDef table) => inner.AppliesToTable(table);

        public Task<MonthRoutingDocument?> GetDocumentAsync(long documentId, CancellationToken ct) => inner.GetDocumentAsync(documentId, ct);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public Task<MonthRoutingDocument?> GetDocumentAsync(long documentId, PeriodKey period, CancellationToken ct)
        {
            // Asked in both ways, so that the question itself costs the same.
            var ofRule = new StackFrame(1).GetMethod()?.DeclaringType?.Name.Contains("HeldYearResultsAsync", StringComparison.Ordinal) == true;
            if (ofRule)
            {
                Interlocked.Increment(ref hold.Hits);
            }

            return ofRule && hold.Off ? Task.FromResult<MonthRoutingDocument?>(null) : inner.GetDocumentAsync(documentId, period, ct);
        }

        public Task<IReadOnlyDictionary<long, MonthRoutingInstance>> ResolveInstancesAsync(
            IReadOnlyCollection<long> tableInstanceIds, PeriodKey? periodKey, CancellationToken ct)
            => inner.ResolveInstancesAsync(tableInstanceIds, periodKey, ct);

        public Task<PeriodKey?> AnchorOfAsync(int projectId, int year, CancellationToken ct) => inner.AnchorOfAsync(projectId, year, ct);

        public Task<IReadOnlyList<int>> YearPeriodKeysAsync(int projectId, int year, CancellationToken ct)
            => inner.YearPeriodKeysAsync(projectId, year, ct);

        public Task PrimeDocumentsAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
            => inner.PrimeDocumentsAsync(documentId, periodKeys, ct);

        public Task<PeriodKey> OwnerPeriodAsync(
            MonthRoutingDocument document, TableDef table, ColumnDef column, PeriodKey viewPeriod, CancellationToken ct)
            => inner.OwnerPeriodAsync(document, table, column, viewPeriod, ct);

        public Task<bool> HasForeignOwnerAsync(
            MonthRoutingDocument document, TableDef table, ColumnDef column, PeriodKey viewPeriod, CancellationToken ct)
            => inner.HasForeignOwnerAsync(document, table, column, viewPeriod, ct);

        public Task<IReadOnlyList<ForeignColumn>> ForeignColumnsAsync(
            MonthRoutingDocument document, TableDef table, PeriodKey viewPeriod, CancellationToken ct)
            => inner.ForeignColumnsAsync(document, table, viewPeriod, ct);

        public Task<IReadOnlyList<ForeignColumn>> ForeignColumnsOfTableAsync(
            int projectId, TableDef table, PeriodKey viewPeriod, CancellationToken ct)
            => inner.ForeignColumnsOfTableAsync(projectId, table, viewPeriod, ct);
    }

    /// <summary>CPU of the server and pages read from memory, of the whole instance: nothing else runs on this machine.</summary>
    private static async Task<(long CpuMs, long Pages, TimeSpan Host)> LoadAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var cpu = await db.Database.SqlQuery<long>(
            $"SELECT SUM(CAST(total_cpu_usage_ms AS bigint)) AS [Value] FROM sys.dm_os_schedulers").SingleAsync();
        var pages = await db.Database.SqlQuery<long>($"""
            SELECT cntr_value AS [Value] FROM sys.dm_os_performance_counters
             WHERE counter_name = N'Page lookups/sec' AND object_name LIKE N'%Buffer Manager%'
            """).SingleAsync();
        return (cpu, pages, Process.GetCurrentProcess().TotalProcessorTime);
    }

    private static async Task<string> MeasureAsync(string what, EcrApiFactory app, World w, List<long> all, AllCommands counter)
    {
        var jobs = new List<string>();
        var load = await LoadAsync(w);
        var watch = Stopwatch.StartNew();
        counter.Reset();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var scheduler = scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>();
            foreach (var d in all)
            {
                jobs.Add(await scheduler.EnqueueCoalescedAsync<IRecalculationJob>(
                    RecalculateDocumentHandler.YearScopedTargetOf(d, Year, null),
                    new { DocumentId = d, PeriodKey = (int?)null, Year, SheetDefId = (int?)null },
                    CancellationToken.None));
            }
        }

        while (true)
        {
            await using var db = w.Builder.CreateContext();
            var open = await db.JobProgresses.AsNoTracking().CountAsync(j => jobs.Contains(j.JobId) && (j.State == "Queued" || j.State == "Running"));
            if (open == 0)
            {
                var failed = await db.JobProgresses.AsNoTracking().CountAsync(j => jobs.Contains(j.JobId) && j.State != "Succeeded");
                var (commands, elapsed) = (counter.Count, watch.ElapsedMilliseconds);
                var end = await LoadAsync(w);
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{what}: {all.Count} documents, not succeeded {failed}, per document: {(double)commands / all.Count:F1} commands, {(double)(end.Pages - load.Pages) / all.Count:F0} pages, {(double)(end.CpuMs - load.CpuMs) / all.Count:F1} ms CPU of the server, {(end.Host - load.Host).TotalMilliseconds / all.Count:F1} ms CPU of the host; {elapsed} ms");
            }

            Assert.True(watch.Elapsed < TimeSpan.FromMinutes(6), $"{what}: {open} open\n{app.ErrorsText}");
            await Task.Delay(250);
        }
    }

    private static async Task ChangeInputsAsync(World w, List<long> all)
    {
        var ids = string.Join(',', all);
        await using var db = w.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE c SET ValueNumeric = c.ValueNumeric + 1
              FROM doc.CellValue AS c
              JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey = {Period(5)} AND i.DocumentId IN (SELECT CAST(s.value AS bigint) FROM STRING_SPLIT({ids}, ',') AS s)
               AND c.ValueNumeric IS NOT NULL
            """);
    }

    private static async Task<List<long>> CloneAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        db.Database.SetCommandTimeout(120);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var documents = Enumerable.Range(1, Documents).Select(i => new Document(w.Doc.ProjectId, $"YR{tag}-{i}", 1, Now)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync();
        db.DocumentSheets.AddRange(documents.Select(d => new DocumentSheet(d.Id, w.Doc.SheetDefId)));
        await db.SaveChangesAsync();
        var loader = new Ecr.Infrastructure.Persistence.BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var firstInstance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", Documents * Months, CancellationToken.None);
        var firstRow = await loader.ReserveIdsAsync("doc.TableRowSeq", Documents * Months, CancellationToken.None);
        var source = await db.TableRows.AsNoTracking().Where(r => w.Inputs.Values.Contains(r.TableInstanceId)).ToListAsync();
        var n = 0;
        var pairs = new List<(int Period, long From, long To)>();
        foreach (var d in documents)
        {
            foreach (var row in source)
            {
                var period = new Ecr.Domain.ValueObjects.PeriodKey(row.PeriodKeyValue);
                db.TableInstances.Add(new TableInstance(period, firstInstance + n, d.Id, w.Doc.TableDefId, Now));
                db.TableRows.Add(new TableRow(
                    period, firstRow + n, firstInstance + n, Ecr.Domain.ValueObjects.RowKey.Create(row.RowKeyValue), row.Ordinal, Now));
                pairs.Add((row.PeriodKeyValue, row.Id, firstRow + n));
                n++;
            }
        }

        await db.SaveChangesAsync();
        var json = System.Text.Json.JsonSerializer.Serialize(pairs.Select(p => new { p = p.Period, f = p.From, t = p.To }));
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @columns nvarchar(max) = (
                SELECT STRING_AGG(CAST(QUOTENAME(c.name) AS nvarchar(max)), N',')
                  FROM sys.columns AS c
                 WHERE c.object_id = OBJECT_ID(N'doc.CellValue') AND c.is_computed = 0 AND c.is_identity = 0 AND c.generated_always_type = 0
                   AND c.system_type_id <> 189 AND c.name <> N'TableRowId');
            DECLARE @sql nvarchar(max) = N'INSERT INTO doc.CellValue (TableRowId,' + @columns + N')
                SELECT j.t,' + (SELECT REPLACE(N',' + @columns, N',[', N',c.[')) + N'
                  FROM OPENJSON(@pairs) WITH (p int, f bigint, t bigint) AS j
                  JOIN doc.CellValue AS c ON c.PeriodKey = j.p AND c.TableRowId = j.f';
            SET @sql = REPLACE(@sql, N'j.t,,', N'j.t,');
            EXEC sp_executesql @sql, N'@pairs nvarchar(max)', @pairs = {json};
            """);
        return [.. documents.Select(d => d.Id)];
    }

    private sealed class AllCommands : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly System.Collections.Concurrent.ConcurrentBag<IDisposable> _subscriptions = [];
        private int _count;

        public AllCommands() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

        public int Count => Volatile.Read(ref _count);

        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _count);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            foreach (var subscription in _subscriptions)
            {
                subscription.Dispose();
            }
        }
    }
}
