using System.Collections.Concurrent;
using System.Diagnostics;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What the rule costs while no month of the year is approved, the usual state during the year.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>
    /// The reads of approvals, sheet locks and bindings of a run of the year, with the rule and without it. The rule locks all months in one
    /// command and reads the states once; the switch then takes the sheets of its own month from there, two commands less for each of them.
    /// </summary>
    [Theory]
    [InlineData(1, 2)]
    [InlineData(6, 0)]
    public async Task Without_an_approved_month_the_rule_costs_no_command_per_sheet(int sheets, int most)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        for (var i = 1; i < sheets; i++)
        {
            await AddSheetWithYearResultAsync(w, i);
        }

        var hold = new HoldSwitch();
        using var app = Boot(
            services =>
            {
                var router = services.Last(d => d.ServiceType == typeof(IMonthColumnRouter)).ImplementationFactory!;
                services.AddScoped<IMonthColumnRouter>(p => new SwitchedRouter((IMonthColumnRouter)router(p), hold));
            },
            // With the window of seconds the clock decides which of the two presses reads the revision of the dependency graph again.
            revisionWindow: RequestCommands.TemplateWindow);
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RunYearAsync(app, w);
        await RunYearAsync(app, w);

        using var commands = new CommandsOfRule();
        var without = await CountAsync(off: true, value: 20m);
        var with = await CountAsync(off: false, value: 30m);

        Assert.True(hold.Hits > 0, "The rule was not asked.");
        Assert.True(
            with.Count - without.Count <= most,
            $"{sheets} sheets: {without.Count} -> {with.Count}\nWITHOUT\n{string.Join("\n--\n", without)}\nWITH\n{string.Join("\n--\n", with)}");

        async Task<IReadOnlyList<string>> CountAsync(bool off, decimal value)
        {
            await PatchMayAsync(app, writer, w, value);
            hold.Off = off;
            commands.Clear();
            await RunYearAsync(app, w);
            var seen = commands.Seen;
            hold.Off = false;
            Assert.Equal(value * 2, await ShownAsync(writer, w, 3));
            return seen;
        }
    }

    /// <summary>Another sheet of the same template with one table, one row and a result of the year.</summary>
    private static async Task AddSheetWithYearResultAsync(World w, int number)
    {
        int sheetId;
        await using (var db = w.Builder.CreateContext())
        {
            var sheet = new SheetDef(w.Doc.TemplateVersionId, EcrCode.Create($"MORE{number}"), Name($"More {number}"), 10 + number);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            sheetId = sheet.Id;
            db.DocumentSheets.Add(new DocumentSheet(w.Doc.DocumentId, sheetId));
            await db.SaveChangesAsync();
        }

        var table = await w.Builder.AddTableAsync(
            w.Doc with { SheetDefId = sheetId }, TableLayoutKind.MonthsInColumns, monthColumns: 0, columnCount: 1, rowCount: 1);
        await using var context = w.Builder.CreateContext();
        var column = new ColumnDef(table.TableDefId, EcrCode.Create($"ZMORE{number}"), Name("Z"), 99, CellDataType.Calculated);
        context.ColumnDefs.Add(column);
        await context.SaveChangesAsync();
        var code = context.TableDefs.Where(t => t.Id == table.TableDefId).Select(t => t.Code).Single();
        await PublishAsync(context, $"rows from {code};\noutput Z: kg = {number};", "Z", column);
    }

    /// <summary>Whether the rule of the held results is out of the run: then it works as before the repair.</summary>
    private sealed class HoldSwitch
    {
        private int _hits;

        public volatile bool Off;

        public int Hits => Volatile.Read(ref _hits);

        public void Hit() => Interlocked.Increment(ref _hits);
    }

    /// <summary>The router of the product. With the switch off the rule of the held results is told that the document is not routed.</summary>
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
            if (new StackFrame(1).GetMethod()?.DeclaringType?.Name.Contains("HeldYearResultsAsync", StringComparison.Ordinal) != true)
            {
                return inner.GetDocumentAsync(documentId, period, ct);
            }

            hold.Hit();
            return hold.Off ? Task.FromResult<MonthRoutingDocument?>(null) : inner.GetDocumentAsync(documentId, period, ct);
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

    /// <summary>
    /// The commands that read approvals, row locks or bindings, or lock a sheet. The revision of the dependency graph is left out: it is asked
    /// again when its few seconds are over, whichever run comes then.
    /// </summary>
    private sealed class CommandsOfRule : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private static readonly string[] Names = ["ApprovalState", "RowLock", "CalculationBinding", "sp_getapplock"];
        private readonly ConcurrentBag<IDisposable> _subscriptions = [];
        private readonly ConcurrentQueue<string> _seen = new();

        public CommandsOfRule() => _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));

        public IReadOnlyList<string> Seen => [.. _seen];

        public void Clear() => _seen.Clear();

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                _subscriptions.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key.EndsWith("WriteCommandBefore", StringComparison.Ordinal)
                && value.Value?.GetType().GetProperty("Command")?.GetValue(value.Value) is SqlCommand { CommandText: var text }
                && Names.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase))
                && !IsRevisionOfBindings(text)
                && !text.Contains("ecr:jobqueue", StringComparison.Ordinal))   // The queue looks for work by the clock, whatever is measured.
            {
                _seen.Enqueue(text);
            }
        }

        private static bool IsRevisionOfBindings(string text)
            => text.StartsWith("SELECT TOP(1) COUNT(*)", StringComparison.Ordinal)
               && text.Contains("[CalculationBinding]", StringComparison.Ordinal)
               && !text.Contains("WHERE", StringComparison.Ordinal);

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
