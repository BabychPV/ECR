// tests/Ecr.Api.Tests/YearInMemoryDifferencesTests.cs
#nullable disable
using System.Globalization;
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Templates;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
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
/// A year of a document calculated in memory against the numbers today's job stores: one test for each way the two can differ. Each names
/// the cell that differs and shows what makes the difference go away.
/// </summary>
/// <remarks>
/// Invented data: three months of one row. <c>F = QTY * 2 / PARTS</c>, <c>G</c> = F of another month + QTY, the methodology's <c>R = F / 3</c>;
/// with a source document also <c>S</c>, its number of the month, which R adds. No product code calculates in memory yet: the calculation
/// is the product's own, over the stores of <see cref="BenchPorts"/>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage6)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class YearInMemoryDifferencesTests(SqlServerFixture sql)
{
    private const int Year = 2099;
    private const int Months = 3;
    private const string Previous = "[Period:-1].[F]";
    private const string Following = "[Period:+1].[F]";
    private const string Settled = "M01 F, M01 R, M02 F, M02 G, M02 R, M03 F, M03 G, M03 R";
    private static readonly DateTime Now = new(Year, 1, 15, 9, 0, 0, DateTimeKind.Utc);
    private static readonly decimal[] Quantities = [10m, 11m, 13m];

    private sealed record Source(string TemplateCode, int TableDefId, long[] Rows, int[] Columns);

    private sealed record World(
        TestDocumentBuilder Builder, TestDocument Doc, int MethodologyId, long[] Rows, Dictionary<string, int> Columns, Source Source, string Registry);

    /// <summary>How the calculation in memory is done; the defaults are the right way.</summary>
    private sealed record Way(
        Func<decimal, decimal> Rounding = null, bool MethodologiesFirst = false, bool Backwards = false, int Passes = 1,
        int? HeldMonth = null, bool KeepsErrors = true, DateTime? RegistriesAsOf = null);

    /// <summary>
    /// The kind of the ten differences of the trial: only one month, formula cells and results alike. The stored numbers are the old ones,
    /// because the source changed and nobody recalculated that month; the calculation in memory has read the source as it is now.
    /// </summary>
    [Fact]
    public async Task A_stored_month_that_missed_a_change_of_its_source_differs_until_it_is_pressed()
    {
        var w = await ArrangeAsync(Previous, source: true);
        await PressAsync(w);
        await SettledAsync(w, "M01 F, M01 R, M01 S, M02 F, M02 G, M02 R, M02 S, M03 F, M03 G, M03 R, M03 S");

        await SetAsync(w, w.Source.TableDefId, w.Source.Rows[0], w.Source.Columns[0], 1, 9m);
        var mine = await CalculateAsync(w, new Way());
        await DiffersAsync(w, mine, "M01 R, M01 S");

        await PressAsync(w);
        await DiffersAsync(w, mine, "");
    }

    /// <summary>The calculation rounds to 16 digits itself, so the write cannot add a difference; a write with fewer digits does.</summary>
    [Fact]
    public async Task Rounding_differs_only_if_the_write_keeps_fewer_digits_than_the_calculation()
    {
        var w = await ArrangeAsync(Previous);
        await PressAsync(w);
        await SettledAsync(w, Settled);

        await DiffersAsync(w, await CalculateAsync(w, new Way(Rounding: v => v)), "");
        await DiffersAsync(w, await CalculateAsync(w, new Way(Rounding: v => Math.Round(v, 4))), "M01 R, M02 R, M03 R");
    }

    /// <summary>A methodology calculated before the formulas of its month reads the old formula cell.</summary>
    [Fact]
    public async Task Methodologies_before_formulas_give_the_result_of_the_old_formula_cell()
    {
        var w = await ArrangeAsync(Previous);
        await PressAsync(w);
        await SettledAsync(w, Settled);

        await SetInputAsync(w, "QTY", 2, 12m);
        var right = await CalculateAsync(w, new Way());
        var wrong = await CalculateAsync(w, new Way(MethodologiesFirst: true));
        await PressAsync(w);

        await DiffersAsync(w, right, "");
        await DiffersAsync(w, wrong, "M02 R");
    }

    /// <summary>A cell that reads the month before it is right only if the months are calculated in their order.</summary>
    [Fact]
    public async Task Months_out_of_order_leave_the_reader_of_the_month_before_behind()
    {
        var w = await ArrangeAsync(Previous);
        await PressAsync(w);
        await SettledAsync(w, Settled);

        await SetInputAsync(w, "QTY", 1, 12m);
        var right = await CalculateAsync(w, new Way());
        var wrong = await CalculateAsync(w, new Way(Backwards: true));
        await PressAsync(w);

        await DiffersAsync(w, right, "");
        await DiffersAsync(w, wrong, "M02 G");
    }

    /// <summary>A cell that reads the month after it needs a second pass over the year; one pass leaves the earlier month behind.</summary>
    [Fact]
    public async Task One_pass_leaves_the_reader_of_the_month_after_behind()
    {
        const string all = "M01 F, M01 G, M01 R, M02 F, M02 G, M02 R, M03 F, M03 R";
        var w = await ArrangeAsync(Following);
        await PressAsync(w);
        await PressAsync(w);
        await SettledAsync(w, all);

        await SetInputAsync(w, "QTY", 2, 12m);
        var one = await CalculateAsync(w, new Way());
        var two = await CalculateAsync(w, new Way(Passes: 2));
        await PressAsync(w);
        await PressAsync(w);

        await DiffersAsync(w, two, "");
        await DiffersAsync(w, one, "M01 G");
    }

    /// <summary>An approved month keeps its numbers, and the month after it reads the kept ones.</summary>
    [Fact]
    public async Task An_approved_month_differs_if_the_calculation_does_not_keep_its_numbers()
    {
        var w = await ArrangeAsync(Previous);
        await PressAsync(w);
        await SettledAsync(w, Settled);

        await SetInputAsync(w, "QTY", 2, 12m);
        await ApproveAsync(w, 2);
        var held = await CalculateAsync(w, new Way(HeldMonth: 2));
        var ignored = await CalculateAsync(w, new Way());
        await PressAsync(w);

        await DiffersAsync(w, held, "");
        await DiffersAsync(w, ignored, "M02 F, M02 G, M02 R, M03 G");
    }

    /// <summary>A formula with an error keeps its old number, and so does each cell that reads it: the state has to be carried along.</summary>
    [Fact]
    public async Task The_reader_of_a_cell_with_an_error_differs_if_the_error_state_is_not_carried_along()
    {
        var w = await ArrangeAsync(Previous);
        await PressAsync(w);
        await SettledAsync(w, Settled);

        await SetInputAsync(w, "PARTS", 2, 0m);
        await SetInputAsync(w, "QTY", 3, 14m);
        var carried = await CalculateAsync(w, new Way());
        var forgotten = await CalculateAsync(w, new Way(KeepsErrors: false));
        await PressAsync(w);

        await DiffersAsync(w, carried, "");
        await DiffersAsync(w, forgotten, "M03 G");
    }

    /// <summary>Methodologies read registries as of one moment; a value changed after that moment differs in every month that reads it.</summary>
    [Fact]
    public async Task A_registry_value_changed_after_the_moment_of_reading_differs_in_each_month_that_reads_it()
    {
        var w = await ArrangeAsync(Previous, registry: true);
        await PressAsync(w);
        await SettledAsync(w, Settled);

        var before = await ChangeRegistryAsync(w, 5m);
        var now = await CalculateAsync(w, new Way());
        var then = await CalculateAsync(w, new Way(RegistriesAsOf: before));
        await DiffersAsync(w, then, "");
        await PressAsync(w);

        await DiffersAsync(w, now, "");
        await DiffersAsync(w, then, "M01 R, M02 R, M03 R");
    }

    // ───────────────────────────── the two ways ─────────────────────────────

    /// <summary>Today's way: the job of the button for the whole document.</summary>
    private async Task PressAsync(World w)
    {
        await using var provider = Provider(null);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRecalculationJob>().ExecuteAsync(
            new RecalculationRequest(ProjectId: w.Doc.ProjectId, DocumentId: w.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7),
            Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>The other way: read the year once, calculate its months one after another, write nothing.</summary>
    private async Task<BenchYear> CalculateAsync(World w, Way way)
    {
        await using var provider = Provider(BenchPorts.Register);
        var y = await ReadAsync(w);
        y.KeepsErrors = way.KeepsErrors;
        y.Rounding = way.Rounding ?? BenchYear.R16;
        BenchYear.Ambient.Value = y;
        var months = Enumerable.Range(1, Months).Where(m => m != way.HeldMonth).ToList();
        if (way.Backwards) { months.Reverse(); }

        for (var pass = 0; pass < way.Passes; pass++)
        {
            using var cache = CalculationJobCache.Begin();
            cache.Cache.Announce([w.MethodologyId]);
            await using var scope = provider.CreateAsyncScope();
            var formulas = scope.ServiceProvider.GetRequiredService<RecalculationService>();
            var runner = scope.ServiceProvider.GetRequiredService<ICalculationRunner>();
            foreach (var month in months.Select(Key))
            {
                if (!way.MethodologiesFirst) { await formulas.RecalculateAllAsync(y.Doc, month, CancellationToken.None); }
                y.Results.TryRemove(month.Value, out _);
                var bindings = y.InstByPeriod[month.Value].Select(i => new CalculationBindingRef(i.TableInstanceId, w.MethodologyId)).ToList();
                await runner.RunAsync(
                    y.RunOf(month.Value), y.Doc, month, bindings, Substitute.For<IJobProgress>(), way.RegistriesAsOf ?? Now, CancellationToken.None);
                if (way.MethodologiesFirst) { await formulas.RecalculateAllAsync(y.Doc, month, CancellationToken.None); }
            }
        }

        return y;
    }

    private ServiceProvider Provider(Action<IServiceCollection> stores)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton(Substitute.For<ICurrentUser>());
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
        services.AddSingleton(Substitute.For<IBackgroundJobScheduler>());
        stores?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    // ───────────────────────────── comparison ─────────────────────────────

    private async Task<BenchYear> ReadAsync(World w)
    {
        await using var c = new SqlConnection(sql.ConnectionString);
        await c.OpenAsync();
        var y = new BenchYear();
        await y.ReadAsync(c, w.Doc.DocumentId, Year, _ => Task.CompletedTask);
        return y;
    }

    /// <summary>The numbers a person sees, by month and column; an empty cell is not there.</summary>
    private static SortedDictionary<string, decimal> Shown(World w, BenchYear y)
    {
        var shown = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
        for (var month = 1; month <= Months; month++)
        {
            foreach (var column in w.Columns.Where(c => c.Key is "F" or "G" or "S"))
            {
                if (y.ByAddress.TryGetValue(new CellAddress(Key(month), w.Rows[month - 1], column.Value), out var cell) && cell.ValueNumeric is { } number)
                {
                    shown.Add($"M{month:00} {column.Key}", number);
                }
            }

            foreach (var result in y.Read(Period(month), null)) { shown.Add($"M{month:00} {result.OutputCode}", result.Value); }
        }

        return shown;
    }

    /// <summary>Every number of the arrangement is there, and both ways agree before anything is changed.</summary>
    private async Task SettledAsync(World w, string expected)
    {
        Assert.Equal(expected, string.Join(", ", Shown(w, await ReadAsync(w)).Keys));
        await DiffersAsync(w, await CalculateAsync(w, new Way()), "");
    }

    private async Task DiffersAsync(World w, BenchYear calculated, string expected)
    {
        var (stored, mine) = (Shown(w, await ReadAsync(w)), Shown(w, calculated));
        var different = stored.Keys.Union(mine.Keys).Order(StringComparer.Ordinal).Where(k => Text(stored, k) != Text(mine, k)).ToList();
        var details = string.Join("; ", different.Select(k => $"{k}: stored {Text(stored, k)}, calculated {Text(mine, k)}"));
        Assert.True(expected == string.Join(", ", different), $"expected to differ: [{expected}], different: [{details}]");
    }

    private static string Text(SortedDictionary<string, decimal> shown, string key)
        => shown.TryGetValue(key, out var value) ? value.ToString("0.############################", CultureInfo.InvariantCulture) : "nothing";

    // ───────────────────────────── invented data ─────────────────────────────

    private async Task<World> ArrangeAsync(string otherMonth, bool source = false, bool registry = false)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: Period(1), columnCount: 1, rowCount: 1);
        var rows = new List<long> { doc.RowIds[0] };
        for (var month = 2; month <= Months; month++) { rows.Add((await builder.AddPeriodInstanceAsync(doc, Key(month))).RowIds[0]); }
        var link = source ? await AddSourceAsync(builder, doc.ProjectId) : null;
        var factors = registry ? await AddRegistryAsync(builder) : null;

        await using var db = builder.CreateContext();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync()) { period.AdvanceTo(PeriodState.Open, Now); }
        ColumnDef Column(string code, int ordinal, CellDataType type) => new(doc.TableDefId, EcrCode.Create(code), Name(code), ordinal, type);
        var columns = new List<ColumnDef>
        {
            Column("QTY", 11, CellDataType.Decimal), Column("PARTS", 12, CellDataType.Decimal),
            Column("F", 13, CellDataType.Formula), Column("G", 14, CellDataType.Formula), Column("R", 16, CellDataType.Calculated),
        };
        var formulas = new Dictionary<string, string> { ["F"] = "[QTY] * 2 / [PARTS]", ["G"] = $"{otherMonth} + [QTY]" };
        if (link is not null)
        {
            columns.Add(Column("S", 15, CellDataType.Formula));
            formulas["S"] = $"DOCVALUE('{link.TemplateCode}', 'SRCT', 'S1')";
        }

        db.ColumnDefs.AddRange(columns);
        await db.SaveChangesAsync();
        var ids = columns.ToDictionary(c => c.Code, c => c.Id);
        foreach (var (column, text) in formulas)
        {
            var formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, text, ExpressionDialect.Template);
            formula.AssignColumn(ids[column]);
            db.FormulaDefs.Add(formula);
        }

        for (var month = 1; month <= Months; month++)
        {
            db.CellValues.Add(Cell(month, rows[month - 1], ids["QTY"], doc.TableDefId, Quantities[month - 1]));
            db.CellValues.Add(Cell(month, rows[month - 1], ids["PARTS"], doc.TableDefId, 1m));
        }

        await db.SaveChangesAsync();
        var store = new TemplateVersionStore(db);
        var version = await store.GetWithStructureAsync(doc.TemplateVersionId, CancellationToken.None);
        await store.ReplaceFormulaDependenciesAsync(
            doc.TemplateVersionId, PublishChecks.Dependencies(version, new RealFormulaEngine()), CancellationToken.None);
        await db.SaveChangesAsync();

        var table = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync();
        var script = factors is not null
            ? $"rows from {table};\nvar k = REGFIELD(REGFIND(\"{factors}\", \"C1\"), \"FACTOR\");\noutput R: kg = row.F * k / 3;"
            : $"rows from {table};\noutput R: kg = row.F / 3{(link is null ? "" : " + row.S")};";
        var methodology = await PublishAsync(db, doc.TableDefId, ids["R"], script);
        return new World(builder, doc, methodology, [.. rows], ids, link, factors);
    }

    /// <summary>Another document of the same project: one row, a column for each month, 5 in each month.</summary>
    private async Task<Source> AddSourceAsync(TestDocumentBuilder builder, int projectId)
    {
        var doc = await builder.BuildAsync(periodKey: Period(1), columnCount: 1, rowCount: 1);
        await using var db = builder.CreateContext();
        var table = new TableDef(doc.SheetDefId, EcrCode.Create("SRCT"), Name("Source"), 50, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var columns = new List<ColumnDef>();
        for (var month = 1; month <= Months; month++)
        {
            var column = new ColumnDef(table.Id, EcrCode.Create($"M{month:00}"), Name($"Month {month}"), month, CellDataType.Decimal);
            column.SetMonth(true, (byte)month);
            columns.Add(column);
        }

        db.ColumnDefs.AddRange(columns);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("S1"), 1, Name("S1"), RowKind.Item));
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        await db.SaveChangesAsync();

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", Months, CancellationToken.None);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", Months, CancellationToken.None);
        for (var month = 1; month <= Months; month++)
        {
            db.TableInstances.Add(new TableInstance(Key(month), instance + month - 1, doc.DocumentId, table.Id, Now));
            db.TableRows.Add(new TableRow(Key(month), row + month - 1, instance + month - 1, RowKey.Create("S1"), 1, Now));
        }

        await db.SaveChangesAsync();
        for (var month = 1; month <= Months; month++) { db.CellValues.Add(Cell(month, row + month - 1, columns[month - 1].Id, table.Id, 5m)); }
        await db.SaveChangesAsync();
        await db.Templates.Where(t => t.Id == doc.TemplateId).ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true));
        await DependencyGraphTestKit.MoveDocumentAsync(db, doc.DocumentId, projectId);
        var code = await db.Templates.Where(t => t.Id == doc.TemplateId).Select(t => t.Code).SingleAsync();
        return new Source(code, table.Id, [.. Enumerable.Range(0, Months).Select(i => row + i)], [.. columns.Select(c => c.Id)]);
    }

    /// <summary>A registry with one entry and its factor 2.</summary>
    private static async Task<string> AddRegistryAsync(TestDocumentBuilder builder)
    {
        var code = "YIM_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create(code), Name("Factors"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var field = new RegistryFieldDef(registry.Id, EcrCode.Create("FACTOR"), Name("Factor"), CellDataType.Decimal, 1);
        var entry = new RegistryEntry(registry.Id, EcrCode.Create("C1"), Name("C1"), 1, Now);
        entry.SetOrdinal(1);
        db.RegistryFieldDefs.Add(field);
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        var value = new RegistryValue(entry.Id, field.Id);
        value.Set(CellDataType.Decimal, 2m, null);
        db.RegistryValues.Add(value);
        await db.SaveChangesAsync();
        return code;
    }

    /// <summary>Changes the factor; returns a moment of the server's clock just before the change.</summary>
    private static async Task<DateTime> ChangeRegistryAsync(World w, decimal factor)
    {
        await using var db = w.Builder.CreateContext();
        await Task.Delay(50);
        var before = await db.Database.SqlQuery<DateTime>($"SELECT SYSUTCDATETIME() AS Value").SingleAsync();
        await Task.Delay(50);
        var registry = await db.RegistryDefs.SingleAsync(r => r.Code == w.Registry);
        var value = await db.RegistryValues.SingleAsync(v => db.RegistryEntries.Any(e => e.Id == v.RegistryEntryId && e.RegistryDefId == registry.Id));
        value.Set(CellDataType.Decimal, factor, null);
        registry.BumpDataRevision();
        await db.SaveChangesAsync();
        return before;
    }

    private static async Task<int> PublishAsync(EcrDbContext db, int tableDefId, int columnDefId, string text)
    {
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        var methodology = new Methodology(EcrCode.Create("YIM" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()), Name("Script"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var output = new MethodologyOutput(version.Id, EcrCode.Create("R"), unit, 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);
        db.CalculationBindings.Add(new CalculationBinding(tableDefId, columnDefId, methodology.Id, "R", "{}"));
        foreach (var code in compiled.Script.ReadTables) { db.MethodologyReadTables.Add(new MethodologyReadTable(version.Id, code)); }
        await db.SaveChangesAsync();
        return methodology.Id;
    }

    private static Task SetInputAsync(World w, string column, int month, decimal value)
        => SetAsync(w, w.Doc.TableDefId, w.Rows[month - 1], w.Columns[column], month, value);

    /// <summary>Changes a stored cell without telling anybody: no journal, nothing is recalculated.</summary>
    private static async Task SetAsync(World w, int tableDefId, long row, int column, int month, decimal value)
    {
        await using var db = w.Builder.CreateContext();
        var period = Period(month);
        var cell = await db.CellValues.SingleAsync(
            c => c.PeriodKeyValue == period && c.TableRowId == row && c.ColumnDefId == column && c.TableDefId == tableDefId);
        cell.Apply(new CellValueData { ValueNumeric = value });
        await db.SaveChangesAsync();
    }

    private static async Task ApproveAsync(World w, int month)
    {
        await using var db = w.Builder.CreateContext();
        var state = new ApprovalState(w.Doc.DocumentId, w.Doc.SheetDefId, Period(month));
        state.Submit(userId: 5, Now);
        state.Approve(userId: 6, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
    }

    private static CellValue Cell(int month, long row, int column, int tableDefId, decimal value)
        => new(new CellAddress(Key(month), row, column), tableDefId, new CellValueData { ValueNumeric = value });

    private static int Period(int month) => (Year * 100) + month;

    private static PeriodKey Key(int month) => new(Period(month));

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
