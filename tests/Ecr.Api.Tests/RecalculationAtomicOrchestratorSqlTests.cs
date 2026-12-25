using System.Globalization;
using Ecr.Application;
using Ecr.Application.Calculations;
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

namespace Ecr.Api.Tests;

/// <summary>
/// integ-recalc-atomic-visibility, L review MED-5: AC-2, AC-U and AC-3 through the REAL container - <c>RecalculationJob</c>
/// -> <c>CalculationOrchestrator</c> -> <c>ScriptCalculationModule</c> -> month router -> stores on SQL Server - over a
/// Land-shaped yearly template created in the test (YearWithMonthColumns: month columns owned by their month, a template
/// formula on a month column and a script methodology that reads that formula column).
/// </summary>
/// <remarks>
/// World: table T with <c>IN_M01..12</c> (input), <c>F_M01..12</c> (template formula target; <c>F_M02 = IN_M02 * 3</c>,
/// <c>F_M03 = IN_M03 * 3</c>) and <c>X_M01..12</c> (<c>Calculated</c>); methodology S (<c>output M02: kg = row.F[2] * 2</c>)
/// bound to <c>X_M02</c>. The previous state: F = -1 in its owner month, no results.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "integ-recalc-atomic-visibility")]
public sealed class RecalculationAtomicOrchestratorSqlTests(SqlServerFixture sql)
{
    private const int Year = 2097;
    private const decimal Stale = -1m;
    private static readonly DateTime Now = new(Year, 1, 15, 9, 0, 0, DateTimeKind.Utc);

    private sealed record World(
        TestDocumentBuilder Builder,
        TestDocument Doc,
        IReadOnlyDictionary<int, long> Rows,
        IReadOnlyDictionary<int, int> Inputs,
        IReadOnlyDictionary<int, int> Formulas);

    /// <summary>
    /// AC-2 without the database queue (Quartz, the default): the year runs month by month; the methodology of month two
    /// reads month two's NEW formula value (not yet written while it computes) and both are switched together.
    /// </summary>
    [Fact]
    public async Task Year_run_switches_formula_and_the_methodology_result_computed_from_it_together()
    {
        var world = await ArrangeAsync();
        await SetAsync(world, world.Inputs[2], 2, 10m, calculated: false);
        await SetAsync(world, world.Inputs[3], 3, 20m, calculated: false);

        await using var provider = Provider(queue: null, lease: null);
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
        await RunAsync(provider, YearRequest(world));

        Assert.Equal(30m, await FormulaAsync(world, 2));
        Assert.Equal(60m, await FormulaAsync(world, 3));
        Assert.Equal("M02|60", await ResultAsync(world, 2));
    }

    /// <summary>
    /// AC-U + AC-3 with the database queue (one month per chain step) and a lease lost at month three's switch: a reader
    /// outside the job, at the moment month two switches, sees month two's previous state (F = -1, no result); after the
    /// loss months one and two are new and month three keeps its previous state - nothing of month three is visible.
    /// </summary>
    [Fact]
    public async Task Lease_lost_at_month_three_leaves_months_one_and_two_new_and_month_three_previous()
    {
        var world = await ArrangeAsync();
        await SetAsync(world, world.Inputs[2], 2, 10m, calculated: false);
        await SetAsync(world, world.Inputs[3], 3, 20m, calculated: false);

        var fences = 0;
        (decimal? Formula, string Result)? seenAtMonthTwo = null;
        var queue = Substitute.For<IJobQueue>();
        queue.SupportsContinuation.Returns(true);
        queue.ListQueuedForDocumentAsync(default, default)
            .ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<QueuedDocumentJob>>([]));
        queue.TryContinueInPlaceAsync(default!, default!, default, default, default).ReturnsForAnyArgs(default(InPlaceDecision));
        queue.FenceAsync(default!, default).ReturnsForAnyArgs(async _ =>
        {
            fences++;
            if (fences == 2)
            {
                // Inside month two's switch transaction, before anything of it is written: another reader.
                seenAtMonthTwo = (await FormulaAsync(world, 2), await ResultAsync(world, 2));
            }

            return fences < 3;
        });
        var lease = new FixedLease(new JobClaimToken($"IRecalculationJob-orch-{Guid.NewGuid():N}", Guid.NewGuid()));

        await using var provider = Provider(queue, lease);
        await provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);

        object payload = YearRequest(world);
        Exception? failure = null;
        for (var step = 0; step < 6 && failure is null; step++)
        {
            try
            {
                await RunAsync(provider, payload);
                break;
            }
            catch (JobContinuedException next)
            {
                payload = next.PayloadJson;
            }
            catch (JobLeaseLostException lost)
            {
                failure = lost;
            }
        }

        Assert.IsType<JobLeaseLostException>(failure);
        Assert.Equal(3, fences);
        Assert.Equal((Stale, "M02×0"), seenAtMonthTwo);

        Assert.Equal(30m, await FormulaAsync(world, 2));
        Assert.Equal("M02|60", await ResultAsync(world, 2));
        Assert.Equal(Stale, await FormulaAsync(world, 3));
        Assert.Equal(0, await CurrentRunsAsync(world, 3));
    }

    private static RecalculationRequest YearRequest(World world)
        => new(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7) { Year = Year };

    private static async Task RunAsync(ServiceProvider provider, object payload)
    {
        await using var scope = provider.CreateAsyncScope();
        var job = scope.ServiceProvider.GetRequiredService<IRecalculationJob>();
        await job.ExecuteAsync(payload, new NoOpProgress(), CancellationToken.None);
    }

    private ServiceProvider Provider(IJobQueue? queue, IJobLeaseContext? lease)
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
        if (queue is not null)
        {
            services.AddScoped(_ => queue);
            services.AddScoped(_ => lease!);
        }

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    // -- reads ------------------------------------------------------------

    /// <summary>The formula column's stored value in its owner month.</summary>
    private async Task<decimal?> FormulaAsync(World world, int month)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {Period(month)} AND TableRowId = {world.Rows[month]} " +
            $"AND ColumnDefId = {world.Formulas[month]}";
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? null : (decimal)result;
    }

    /// <summary>The current result M02 of the month: <c>M02|value</c>, or <c>M02×count</c>.</summary>
    private static async Task<string> ResultAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var rows = await new CalculationResultStore(db, new TestClock(Now))
            .ReadCurrentAsync(world.Doc.DocumentId, Period(month), default);
        var m02 = rows.Where(r => r.OutputCode == "M02").ToList();
        return m02.Count == 1 ? FormattableString.Invariant($"M02|{m02[0].Value:0.####}") : $"M02×{m02.Count}";
    }

    private async Task<int> CurrentRunsAsync(World world, int month)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT COUNT(*) FROM calc.CalculationRun WHERE DocumentId = {world.Doc.DocumentId} AND PeriodKey = {Period(month)} " +
            $"AND Status = N'{CalculationRun.CurrentStatus}'";
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    // -- world ------------------------------------------------------------

    private static async Task SetAsync(World world, int column, int month, decimal value, bool calculated)
    {
        await using var db = world.Builder.CreateContext();
        db.CellValues.Add(new CellValue(
            new CellAddress(Key(month), world.Rows[month], column), world.Doc.TableDefId,
            new CellValueData { ValueNumeric = value, IsCalculated = calculated }));
        await db.SaveChangesAsync();
    }

    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            periodKey: Period(1), columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 0);

        var rows = new Dictionary<int, long> { [1] = doc.RowIds[0] };
        for (var p = 2; p <= 3; p++)
        {
            rows[p] = (await builder.AddPeriodInstanceAsync(doc, Key(p))).RowIds[0];
        }

        var inputs = new Dictionary<int, int>();
        var formulas = new Dictionary<int, int>();
        int resultColumn;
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
            }

            resultColumn = columns.Single(c => c.Code == Code("X", 2)).Id;
            foreach (var m in new[] { 2, 3 })
            {
                var formula = new FormulaDef(table.Id, FormulaScope.Column, $"[{Code("IN", m)}] * 3", ExpressionDialect.Template);
                formula.AssignColumn(formulas[m]);
                db.FormulaDefs.Add(formula);
            }

            unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {doc.TemplateVersionId}");
        }

        var world = new World(builder, doc, rows, inputs, formulas);
        await SetAsync(world, formulas[2], 2, Stale, calculated: true);
        await SetAsync(world, formulas[3], 3, Stale, calculated: true);
        await PublishAsync(
            builder, doc, unitId, "S" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(),
            "rows from " + tableCode + ";\noutput M02: kg = row.F[2] * 2;", "M02", resultColumn);
        return world;
    }

    /// <summary>Publishes a script version: text through the domain, output, binding and read tables directly.</summary>
    private static async Task PublishAsync(
        TestDocumentBuilder builder, TestDocument doc, int unitId, string key, string text, string output, int columnId)
    {
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));

        await using var db = builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create("SC" + key), Name("script"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var outputRow = new MethodologyOutput(version.Id, EcrCode.Create(output), unitId, 1);
        outputRow.SetPerSubstance(false);
        db.MethodologyOutputs.Add(outputRow);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, columnId, methodology.Id, output, "{}"));
        foreach (var code in compiled.Script!.ReadTables)
        {
            db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, code));
        }

        await db.SaveChangesAsync();
    }

    private sealed class FixedLease(JobClaimToken claim) : IJobLeaseContext
    {
        public JobClaimToken? Current { get; } = claim;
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
