using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// integ-recalc-atomic-visibility, coordinator handoff 21.12 (Quartz regression x2, review MED-1(b)): the SQL cost of a
/// Quartz (no database queue, the default <c>Jobs:Queue:Mode</c>) year press of one document through the REAL container -
/// <c>RecalculationJob</c> -> <c>CalculationOrchestrator</c> -> script module -> month router -> stores on SQL Server.
/// </summary>
/// <remarks>
/// World: a Land-shaped YearWithMonthColumns table, <see cref="Rows"/> rows in each of 12 open months; per month m an input
/// <c>IN_Mm</c>, a template formula <c>F_Mm = IN_Mm * 3</c> and a script methodology <c>output Mm: kg = row.F[m] * 2</c>
/// bound to <c>X_Mm</c>. The measured press is the second one (the first computes the year from nothing), as on a live
/// document pressed again.
/// ⛔ Ceiling = the command count of main (one job computing the whole year) on this world: 1134 at 53695721a (1159 at
/// 1b6a4a22f, before PR5 AC-7 read the binding pairs once per press). The in-process month chain of #1431 must not cost more
/// SQL than the year job it replaced. 53cccb63e (each month a full step: lock, registry wait, watermark, period states,
/// approvals, bindings, owner year prefetch, S1 comparison) - 1431.
/// The template metadata cache is pinned (<see cref="Ecr.Infrastructure.Caching.CacheLifetimes"/>): with the default 5 s
/// revision window the count followed the wall clock (+-33 on a loaded machine).
/// The scripts have their reads recorded, as every published one has: <c>F</c> of a month, no result (<c>X</c>). So a run has no
/// reason to compare its results for the months that read them.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "integ-recalc-atomic-visibility")]
public sealed partial class RecalculationQuartzYearRunSqlTests(ITestOutputHelper output) : IAsyncLifetime
{
    /// <summary>
    /// Own database: the count must not depend on what other classes left in the collection's one - a source link of a
    /// foreign template there added the source hook's queries (CI run 50947688219: 1135).
    /// </summary>
    private readonly SqlServerFixture sql = SqlServerFixture.WithOwnDatabase("_qyear");

    private const int Year = 2095;
    private const int Rows = 20;

    private static readonly DateTime Now = new(Year, 1, 15, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Only the measured press is counted (the counter sees the whole process).</summary>
    private static readonly AsyncLocal<bool> Measuring = new();

    private sealed record World(
        TestDocumentBuilder Builder,
        TestDocument Doc,
        IReadOnlyDictionary<int, IReadOnlyList<long>> Rows,
        IReadOnlyDictionary<int, int> Formulas);

    /// <inheritdoc />
    public Task InitializeAsync() => sql.InitializeAsync();

    /// <inheritdoc />
    public Task DisposeAsync() => sql.DisposeAsync();

    /// <summary>The ceiling test of the class remarks, on a year of open months and on one with an approved month.</summary>
    /// <param name="approvedMonth">June is approved before the measured press (its sheet is skipped and logged once).</param>
    /// <param name="ceiling">SQL commands of main's Quartz year press on the same world (53695721a, measured locally).</param>
    [Theory]
    [InlineData(false, 1134)]
    [InlineData(true, 1051)]
    public async Task Quartz_year_press_makes_no_more_sql_commands_than_the_year_job_of_main(bool approvedMonth, int ceiling)
    {
        var world = await ArrangeAsync();
        await using var provider = Provider();
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);

        // First press: the year from nothing (not measured).
        await RunAsync(provider, YearRequest(world));
        if (approvedMonth)
        {
            await ApproveAsync(world, 6);
        }

        // Kept for a minute by a clock of its own.
        await using (var scope = provider.CreateAsyncScope())
        {
            await provider.GetRequiredService<SourceBindingGateCache>()
                .ReloadAsync(scope.ServiceProvider.GetRequiredService<EcrDbContext>(), CancellationToken.None);
        }

        var texts = new ConcurrentQueue<string>();
        var commits = 0;
        var clock = Stopwatch.StartNew();
        using (var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            // The setting of the server is read again every ten minutes, whatever is measured: it is no part of the press.
            if (!Measuring.Value || command.CommandText == StaleMapQueryHintInterceptor.ServerDopSql)
            {
                return false;
            }

            texts.Enqueue(command.CommandText ?? string.Empty);
            return true;
        }))
        using (new CommitListener(() => Measuring.Value, () => Interlocked.Increment(ref commits)))
        {
            Measuring.Value = true;
            try
            {
                await RunAsync(provider, YearRequest(world));
            }
            finally
            {
                Measuring.Value = false;
            }

            counter.AssertObserved();
        }

        clock.Stop();

        // Every month computed: formula and methodology result from it.
        for (var m = 1; m <= 12; m++)
        {
            Assert.Equal(m * 3m, await FormulaAsync(world, m));
            Assert.Equal(ExpectedResults(m), await ResultAsync(world, m));
        }

        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Quartz year press: {texts.Count} SQL commands, {commits} explicit commits, {clock.ElapsedMilliseconds} ms");
        output.WriteLine(summary);
        WriteProfile(texts, summary);

        Assert.True(texts.Count <= ceiling, $"{summary}; main: {ceiling}");
    }

    /// <summary>Histogram of the measured commands (normalised text) - to the test output and, if set, to a file.</summary>
    private void WriteProfile(IEnumerable<string> texts, string summary)
    {
        var lines = texts
            .Select(t => Regex.Replace(t.Replace('\n', ' ').Replace('\r', ' '), @"\s+", " ").Trim())
            .Select(t => t.Length > 160 ? t[..160] : t)
            .GroupBy(t => t, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => string.Create(CultureInfo.InvariantCulture, $"{g.Count(),5} {g.Key}"))
            .Prepend(summary)
            .ToList();
        foreach (var line in lines.Take(60))
        {
            output.WriteLine(line);
        }

        if (Environment.GetEnvironmentVariable("ECR_RECALC_PROFILE_OUT") is { Length: > 0 } path)
        {
            File.WriteAllLines(path, lines);
        }
    }

    private static RecalculationRequest YearRequest(World world)
        => new(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7) { Year = Year };

    private static async Task RunAsync(ServiceProvider provider, object payload)
    {
        await using var scope = provider.CreateAsyncScope();
        var job = scope.ServiceProvider.GetRequiredService<IRecalculationJob>();
        await job.ExecuteAsync(payload, new NoOpProgress(), CancellationToken.None);
    }

    /// <summary>Quartz mode: no database queue, no lease.</summary>
    private ServiceProvider Provider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton<ICurrentUser>(Substitute.For<ICurrentUser>());
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());

        // A draft template's metadata snapshot lives the revision window (5 s): on a slow machine the press reloaded it
        // more often (10..15 loads of 10 queries) - the count must not depend on the wall clock.
        services.AddSingleton(new Ecr.Infrastructure.Caching.CacheLifetimes(
            TimeSpan.FromMinutes(240), TimeSpan.FromMinutes(60), TimeSpan.FromHours(1)));
        PinnedCaches.Keep(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    // -- reads ------------------------------------------------------------

    /// <summary>The formula column's stored value in its owner month (first row).</summary>
    private async Task<decimal?> FormulaAsync(World world, int month)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = string.Create(
            CultureInfo.InvariantCulture,
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {Period(month)} AND TableRowId = {world.Rows[month][0]} " +
            $"AND ColumnDefId = {world.Formulas[month]}");
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? null : (decimal)result;
    }

    /// <summary>The month's current results of its methodology, ordered: <c>Mm|v1,v2,..</c>.</summary>
    private static async Task<string> ResultAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var rows = await new CalculationResultStore(db, new TestClock(Now))
            .ReadCurrentAsync(world.Doc.DocumentId, Period(month), default);
        var code = Code("M", month);
        return code + "|" + string.Join(
            ",",
            rows.Where(r => r.OutputCode == code).Select(r => r.Value).Order()
                .Select(v => v.ToString("0.####", CultureInfo.InvariantCulture)));
    }

    /// <summary>Expected results of a month: <c>(m + 100 r) * 3 * 2</c> per row.</summary>
    private static string ExpectedResults(int month)
        => Code("M", month) + "|" + string.Join(
            ",",
            Enumerable.Range(0, Rows).Select(r => ((month + (r * 100)) * 6).ToString(CultureInfo.InvariantCulture)));

    // -- world ------------------------------------------------------------

    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: Period(1), columnCount: 1, rowCount: Rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 0);

        var rows = new Dictionary<int, IReadOnlyList<long>> { [1] = doc.RowIds };
        for (var p = 2; p <= 12; p++)
        {
            rows[p] = (await builder.AddPeriodInstanceAsync(doc, Key(p))).RowIds;
        }

        var inputs = new Dictionary<int, int>();
        var formulas = new Dictionary<int, int>();
        var results = new Dictionary<int, int>();
        string tableCode;
        int unitId;
        await using (var db = builder.CreateContext())
        {
            foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
            {
                period.AdvanceTo(PeriodState.Open, Now);
            }

            var table = await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId);
            tableCode = table.Code;
            var columns = new List<ColumnDef>();
            for (var m = 1; m <= 12; m++)
            {
                foreach (var (prefix, ordinal, type) in new[]
                         {
                             ("IN", 10, CellDataType.Decimal), ("F", 30, CellDataType.Decimal), ("X", 50, CellDataType.Calculated),
                         })
                {
                    var column = new ColumnDef(table.Id, EcrCode.Create(Code(prefix, m)), Name(prefix), ordinal + m, type);
                    column.SetMonth(true, (byte)m);
                    columns.Add(column);
                }
            }

            db.ColumnDefs.AddRange(columns);
            await db.SaveChangesAsync();

            for (var m = 1; m <= 12; m++)
            {
                inputs[m] = columns.Single(c => c.Code == Code("IN", m)).Id;
                formulas[m] = columns.Single(c => c.Code == Code("F", m)).Id;
                results[m] = columns.Single(c => c.Code == Code("X", m)).Id;
                var formula = new FormulaDef(table.Id, FormulaScope.Column, $"[{Code("IN", m)}] * 3", ExpressionDialect.Template);
                formula.AssignColumn(formulas[m]);
                db.FormulaDefs.Add(formula);
                for (var r = 0; r < Rows; r++)
                {
                    db.CellValues.Add(new CellValue(
                        new CellAddress(Key(m), rows[m][r], inputs[m]), doc.TableDefId,
                        new CellValueData { ValueNumeric = m + (r * 100) }));
                }
            }

            unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {doc.TemplateVersionId}");
        }

        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        for (var m = 1; m <= 12; m++)
        {
            var code = Code("M", m);
            await PublishAsync(
                builder, doc, unitId, string.Create(CultureInfo.InvariantCulture, $"Q{tag}{m:00}"),
                string.Create(CultureInfo.InvariantCulture, $"rows from {tableCode};\noutput {code}: kg = row.F[{m}] * 2;"),
                code, results[m]);
        }

        return new World(builder, doc, rows, formulas);
    }

    /// <summary>Publishes a script version: text through the domain, output, binding and read tables directly.</summary>
    private static async Task PublishAsync(
        TestDocumentBuilder builder, TestDocument doc, int unitId, string key, string text, string outputCode, int columnId)
    {
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));

        await using var db = builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create("SC" + key), Name("script"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, Ecr.Domain.Enums.TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var outputRow = new MethodologyOutput(version.Id, EcrCode.Create(outputCode), unitId, 1);
        outputRow.SetPerSubstance(false);
        db.MethodologyOutputs.Add(outputRow);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, columnId, methodology.Id, outputCode, "{}"));
        foreach (var code in compiled.Script!.ReadTables)
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, code));
        }

        // As publication does: a version without a record of its reads may read anything, and no published one is without it.
        db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, MethodologyReadField.RecordedMarker, otherMonths: false));
        db.MethodologyReadFields.AddRange(
            ScriptReadFields.Of(compiled.Script!).Select(f => new MethodologyReadField(version.Id, f.FieldCode, f.OtherMonths)));

        await db.SaveChangesAsync();
    }

    /// <summary>Counts committed SqlClient transactions of the measured flow (the provider's diagnostic event).</summary>
    private sealed class CommitListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly Func<bool> _measuring;
        private readonly Action _commit;
        private readonly List<IDisposable> _subscriptions = [];
        private readonly IDisposable _all;

        public CommitListener(Func<bool> measuring, Action commit)
        {
            _measuring = measuring;
            _commit = commit;
            _all = DiagnosticListener.AllListeners.Subscribe(this);
        }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "SqlClientDiagnosticListener")
            {
                lock (_subscriptions)
                {
                    _subscriptions.Add(value.Subscribe(this));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == "Microsoft.Data.SqlClient.WriteTransactionCommitAfter" && _measuring())
            {
                _commit();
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
            _all.Dispose();
            lock (_subscriptions)
            {
                foreach (var subscription in _subscriptions)
                {
                    subscription.Dispose();
                }
            }
        }
    }

    private sealed class NoOpProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }

    private static string Code(string prefix, int month) => prefix + "_M" + month.ToString("00", CultureInfo.InvariantCulture);

    private static int Period(int month) => (Year * 100) + month;

    private static PeriodKey Key(int month) => new(Period(month));

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
