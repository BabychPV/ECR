// tests/Ecr.Calculations.Tests/Registries/HiddenOwnerRunTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Calculations.Tests.Scripting;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using static Ecr.Calculations.Tests.Registries.HiddenOwnerReasonTests;

namespace Ecr.Calculations.Tests.Registries;

/// <summary>F400, portion 1, through a whole run: the position of the switch decides between the number with a note and the reason.</summary>
public sealed class HiddenOwnerRunTests
{
    private const int Methodology = 7, Version = 70, Table = 3, Template = 1, OwnerColumn = 31, PeriodValue = 209906;
    private const long Document = 9001, Instance = 501;

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    // Off: 0 as today, and the run says that the owner had ended.
    [InlineData(false, false, EndedBefore, 0, RegistryNote.Ended)]
    // On: no number; the reason belongs to the row, so there is no note.
    [InlineData(true, false, EndedBefore, null, null)]
    // The permit of the table has a history: the number stays, whatever the switch.
    [InlineData(true, true, EndedBefore, 0, RegistryNote.HistoryNotRead)]
    [InlineData(true, false, InForce, 7, null)]
    public async Task The_switch_of_a_run_decides(bool on, bool withHistory, long owner, int? expected, RegistryNote? note)
    {
        var store = Substitute.For<IMethodologyStore, IRunSwitchReader>();
        ((IRunSwitchReader)store).ReadRunSwitchesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new RunSwitches([], new HiddenOwnerRules(
                on, withHistory ? new HashSet<(long, int?)> { (Document, Table) } : new HashSet<(long, int?)>())));
        var written = new List<CalculationOutput>();
        await using var provider = Services(store, owner, written);

        var profile = await new CalculationOrchestrator(
                provider.GetRequiredService<MethodologyResolver>(),
                provider.GetRequiredService<IPeriodStore>(),
                provider.GetRequiredService<IServiceScopeFactory>())
            .RunAsync(
                1, Document, new PeriodKey(PeriodValue), [new CalculationBindingRef(Instance, Methodology)], Substitute.For<IJobProgress>(),
                new DateTime(2099, 7, 1, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);

        // Two rows, one answer each.
        var values = written.SelectMany(o => o.Values).Where(v => v.OutputCode == "X").Select(v => v.Value).ToList();
        Assert.Equal(expected is { } number ? [number, number] : [], values);
        Assert.Equal(note is { } told ? [(told, 2)] : [], profile.HiddenOwners.Select(h => (h.Note, h.Count)));
        Assert.Equal(on, profile.ToJson().Contains("\"hiddenGivesReason\":true", StringComparison.Ordinal));
        await ((IRunSwitchReader)store).Received(1).ReadRunSwitchesAsync(Document, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().GetTraceStepMethodologyIdsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The compiled script asks for the second value only where the first is absent for a known cause.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Requirement", "F400-1")]
    [InlineData(EndedBefore, true, 5)]
    [InlineData(EndedBefore, false, 0)]
    [InlineData(InForce, true, 7)]
    public async Task IfAbsent_works_in_a_compiled_script(long owner, bool on, int expected)
    {
        var loader = Substitute.For<IRegistrySnapshotLoader>();
        loader.LoadAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateOnly>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(new HiddenOwnerReasons(on, historyNotRead: false, MonthStart).OfMonth(Source().Build(MonthEnd)));
        var stand = new ScriptStand(
            "rows from T1;\nvar amount = REGSUM(\"PART\", ROW.VARIANT == row.O, ROW.AMOUNT);\noutput X : t = IfAbsent(amount, 5);\n")
        {
            RegistryLoader = loader,
        };
        stand.RegistryDefinitions.Add(Def(3, "PART"));
        stand.AddTable("T1").Column("O", CellDataType.Lookup).Row("R1", ("O", new StandEntry(owner)));

        Assert.Equal(expected, ScriptStand.Value((await stand.RunAsync("R1")).Output, "X"));
    }

    private static ServiceProvider Services(IMethodologyStore store, long owner, List<CalculationOutput> written)
    {
        var formula = new MethodologyFormula(Version, EcrCode.Create("X"), Sum);
        formula.SetEvaluationOrder(1);
        store.GetPublishedVersionsAsync(Methodology, Arg.Any<CancellationToken>()).Returns([Published()]);
        store.GetRulesAsync(Version, Arg.Any<CancellationToken>()).Returns([new MethodologyRule(Version, EcrCode.Create("ALL"), "{}", priority: 10)]);
        store.GetFormulasAsync(Version, Arg.Any<CancellationToken>()).Returns([formula]);
        store.GetSubstancesAsync(Version, Arg.Any<CancellationToken>()).Returns([]);
        store.GetOutputsAsync(Version, Arg.Any<CancellationToken>()).Returns([new MethodologyOutput(Version, EcrCode.Create("X"), 1)]);
        store.GetConstantsAsync(Version, Arg.Any<CancellationToken>()).Returns([]);

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(Document, PeriodValue, Arg.Any<CancellationToken>()).Returns(new PeriodBounds(MonthStart, MonthEnd));
        var bindings = Substitute.For<ICalculationBindingStore>();
        bindings.ListOutputScalesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, byte?>());
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef> { ["t"] = new(1, "t", 1, 1m) }, new Dictionary<string, int>()));
        var registries = Substitute.For<IRegistryStore>();
        registries.FindDefinitionsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([Def(3, "PART")]);
        var loader = Substitute.For<IRegistrySnapshotLoader>();
        loader.LoadAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<DateOnly>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>())
            .Returns(Source().Build(MonthEnd));

        IReadOnlyDictionary<string, long> ids = new Dictionary<string, long> { ["R1"] = 11, ["R2"] = 12 };
        IReadOnlyList<CellRecord> slice =
            [.. ids.Values.Select(id => new CellRecord(
                new CellAddress(new PeriodKey(PeriodValue), id, OwnerColumn), Table, new CellValueData { ValueRegistryEntryId = owner }))];
        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(Instance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(Instance, Document, Table, Template, PeriodValue));
        rows.GetRowIdsAsync(Instance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(ids);
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>> { [Instance] = ids });
        var cells = Substitute.For<ICellStore>();
        cells.ReadSliceAsync(Instance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(slice);
        cells.ReadSlicesAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyList<CellRecord>> { [Instance] = slice });
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Template, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            Template, 0, [],
            new Dictionary<int, ColumnDef> { [OwnerColumn] = new(Table, EcrCode.Create("Owner"), Text("Owner"), 0, CellDataType.Lookup) },
            new Dictionary<(int TableDefId, string RowKey), RowDef>()));
        var results = Substitute.For<ICalculationResultStore>();
        results.WriteResultsAsync(
                Arg.Any<long>(), Arg.Do<IReadOnlyList<CalculationOutput>>(o => { lock (written) { written.AddRange(o); } }), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var work = Substitute.For<IUnitOfWork>();
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));

        var services = new ServiceCollection();
        services.AddSingleton(store).AddSingleton(periods).AddSingleton(bindings).AddSingleton(units).AddSingleton(registries).AddSingleton(loader);
        services.AddSingleton(rows).AddSingleton(cells).AddSingleton(metadata).AddSingleton(results).AddSingleton(work);
        services.AddSingleton(Substitute.For<IConstantStore>()).AddSingleton<IFormulaEngine, RealFormulaEngine>().AddSingleton<CalendarContext>();
        services.AddScoped<ConstantResolver>().AddScoped<MethodologyResolver>().AddScoped<CalculationInputBuilder>().AddScoped<CalculationOutputWriter>();
        services.AddScoped<ICalculationModule, GenericCalculationModule>();
        return services.BuildServiceProvider();
    }

    private static MethodologyVersion Published()
    {
        var now = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var version = new MethodologyVersion(Methodology, "1.0.0.0", CalculationLevel.Configuration, createdByUserId: 1, now);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.ErrorsOnly);
        version.Publish(publishedByUserId: 2, changeReason: "test", effectiveFrom: new DateOnly(2098, 1, 1), testsPassed: true, now);
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(version, Version);
        return version;
    }
}
