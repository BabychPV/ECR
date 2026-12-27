using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Calculations.Tests.Library;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions;
using Ecr.Expressions.Evaluation;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests.Registries;

/// <summary>
/// Аудит L7-06: <c>REGFIELD(@Stream, 'MW')</c> — довідник запису з Lookup-колонки
/// потрапляє в знімок прив'язки.
/// </summary>
/// <remarks>
/// ⛔ Що було. Перелік довідників знімка збирався лише з літеральних кодів
/// <c>REGFIND</c>/<c>REGONE</c>/агрегатів. <c>REGFIELD(@Stream, …)</c> коду не
/// має — у версії без інших функцій довідників знімок був <c>null</c>, і кожен
/// рядок давав <c>#REF</c>: вихід мовчки не писався.
/// </remarks>
public sealed class LookupArgumentRegistryTests
{
    private const int MethodologyId = 6;
    private const int VersionId = 63;
    private const int StreamRegistryId = 77;
    private const long StreamEntryId = 9001;
    private const long DocumentId = 702;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task REGFIELD_над_Lookup_аргументом_читає_поле()
    {
        var bindings = Substitute.For<ICalculationBindingStore>();
        bindings.ListLookupRegistryIdsAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns([StreamRegistryId]);

        var snapshot = new InMemoryRegistrySnapshot().AddRegistry("STREAM", ["MW"]);
        snapshot.AddEntry("STREAM", StreamEntryId, "S1", new() { ["MW"] = ExpressionValue.Number(16.04m) }, ordinal: 1);

        var loader = Substitute.For<IRegistrySnapshotLoader>();
        loader.LoadAsync(
                Arg.Is<IReadOnlyCollection<int>>(ids => ids.Contains(StreamRegistryId)),
                Arg.Any<DateOnly>(),
                Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>())
              .Returns(snapshot);

        var output = await Module(bindings, loader).ExecuteAsync(Input(), CancellationToken.None);

        Assert.Equal(32.08m, Assert.Single(output.Values).Value);
    }

    /// <summary>
    /// A step of a formula records the registries its value rests on: its own reads, those of another formula and those of a formula of a library.
    /// A step that rests on none records that too.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "trace-dependencies")]
    public async Task A_step_of_a_formula_records_the_registries_it_rests_on()
    {
        const int Library = 910;
        var bindings = Substitute.For<ICalculationBindingStore>();
        bindings.ListLookupRegistryIdsAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns([StreamRegistryId]);
        var snapshot = new InMemoryRegistrySnapshot().AddRegistry("STREAM", ["MW"]);
        snapshot.AddEntry("STREAM", StreamEntryId, "S1", new() { ["MW"] = ExpressionValue.Number(16.04m) }, ordinal: 1);
        var loader = Substitute.For<IRegistrySnapshotLoader>();
        loader.LoadAsync(default!, default, default, default).ReturnsForAnyArgs(snapshot);

        List<MethodologyFormula> library = [LibraryStand.Formula(Library, "LibMw", "REGFIELD(@Stream, 'MW')", 1, MethodologyFormulaScope.Row)];
        var module = Module(
            bindings,
            loader,
            formulas:
            [
                LibraryStand.Formula(VersionId, "Mw", "REGFIELD(@Stream, 'MW')", 1, MethodologyFormulaScope.Row),
                LibraryStand.Formula(VersionId, "Plain", "2 * 3", 2, MethodologyFormulaScope.Row),
                LibraryStand.Formula(VersionId, "Mass", "!Mw * 2", 3, MethodologyFormulaScope.Substance),
                LibraryStand.Formula(VersionId, "OfLibrary", "!LibMw + 1", 4, MethodologyFormulaScope.Substance),
                LibraryStand.Formula(VersionId, "OfPlain", "!Plain + 1", 5, MethodologyFormulaScope.Substance),
            ],
            library: new MethodologyLibraryContent(
                new MethodologyLibrary(900, "LIB", Library, ["LibMw"]), NumericMode.Strict, CalendarMode.Actual, library, []));

        var output = await module.ExecuteAsync(
            Input() with { Methodology = Descriptor() with { TraceLevel = TraceLevel.Full } }, CancellationToken.None);

        Assert.Equal(32.08m, Assert.Single(output.Values).Value);
        Assert.Equal("STREAM", RegistriesOf(output, "Mw"));
        Assert.Equal("STREAM", RegistriesOf(output, "LibMw"));
        Assert.Equal("STREAM", RegistriesOf(output, "Mass"));
        Assert.Equal("STREAM", RegistriesOf(output, "OfLibrary"));
        Assert.Equal(string.Empty, RegistriesOf(output, "Plain"));
        Assert.Equal(string.Empty, RegistriesOf(output, "OfPlain"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "trace-dependencies")]
    public async Task A_step_of_a_methodology_without_registries_records_that()
    {
        var output = await Module(Substitute.For<ICalculationBindingStore>(), Substitute.For<IRegistrySnapshotLoader>(), "2 * 3")
            .ExecuteAsync(Input() with { Methodology = Descriptor() with { TraceLevel = TraceLevel.Full } }, CancellationToken.None);

        Assert.Equal(string.Empty, RegistriesOf(output, "Mass"));
    }

    // Nothing at all: the step doesn't say it.
    private static string? RegistriesOf(CalculationOutput output, string code)
    {
        using var trace = JsonDocument.Parse(Assert.Single(output.Trace, s => s.StepCode == code && s.Detail is not null).Detail!);
        return trace.RootElement.TryGetProperty("registries", out var codes) && codes.ValueKind == JsonValueKind.Array
            ? string.Join(',', codes.EnumerateArray().Select(c => c.GetString()))
            : null;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Без_REGFIELD_підстановки_прив_язки_не_читаються()
    {
        var bindings = Substitute.For<ICalculationBindingStore>();
        var loader = Substitute.For<IRegistrySnapshotLoader>();

        await Module(bindings, loader, "@Volume * 2").PrepareAsync(
            Descriptor(), DocumentId, new PeriodKey(202601), CancellationToken.None);

        await bindings.DidNotReceiveWithAnyArgs().ListLookupRegistryIdsAsync(default, default);
        await loader.DidNotReceiveWithAnyArgs().LoadAsync(default!, default, default, default);
    }

    /// <summary>
    /// Рев'ю AN-38, P3-7: у прогоні перелік довідників прив'язки розв'язується раз, а не на
    /// кожен документ (300 документів — 300 однакових пар запитів).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Перелік_довідників_розв_язується_раз_на_прогін_а_не_на_документ()
    {
        var bindings = Substitute.For<ICalculationBindingStore>();
        bindings.ListLookupRegistryIdsAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns([StreamRegistryId]);
        var registries = Substitute.For<IRegistryStore>();
        registries.FindDefinitionsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                  .Returns([]);
        var loader = Substitute.For<IRegistrySnapshotLoader>();
        loader.LoadAsync(default!, default, default, default).ReturnsForAnyArgs(new InMemoryRegistrySnapshot());

        var module = Module(bindings, loader, "REGFIELD(@Stream, 'MW') + REGFIELD(REGFIND('COMPONENT', @Stream), 'MW')", registries);
        var run = new RegistrySnapshotCache(registryAsOfUtc: null);

        foreach (var document in new long[] { DocumentId, DocumentId + 1, DocumentId + 2 })
        {
            await module.PrepareAsync(Descriptor(), document, new PeriodKey(202601), run, CancellationToken.None);
        }

        await bindings.Received(1).ListLookupRegistryIdsAsync(MethodologyId, Arg.Any<CancellationToken>());
        await registries.ReceivedWithAnyArgs(1).FindDefinitionsAsync(default!, default);
    }

    private static MethodologyDescriptor Descriptor()
        => new(
            MethodologyId,
            VersionId,
            Code: "LOOKUP",
            VersionNumber: "1.0.0.0",
            Level: CalculationLevel.Configuration,
            NumericMode: NumericMode.Strict,
            CalendarMode: CalendarMode.Actual,
            TraceLevel: TraceLevel.Off);

    private static CalculationInput Input()
        => new(
            Descriptor(),
            DocumentId,
            TableInstanceId: 500,
            PeriodKey: new PeriodKey(202601),
            SourceRowKey: "R1",
            Arguments: [new CalculationArgument("Stream", null, null, null, StreamEntryId)]);

    private static GenericCalculationModule Module(
        ICalculationBindingStore bindings,
        IRegistrySnapshotLoader loader,
        string expression = "REGFIELD(@Stream, 'MW') * 2",
        IRegistryStore? registryStore = null,
        List<MethodologyFormula>? formulas = null,
        MethodologyLibraryContent? library = null)
    {
        var formula = new MethodologyFormula(VersionId, EcrCode.Create("Mass"), expression);
        formula.SetEvaluationOrder(1);

        var store = Substitute.For<IMethodologyStore>();
        store.GetFormulasAsync(VersionId, Arg.Any<CancellationToken>()).Returns(formulas ?? [formula]);
        if (library is not null)
        {
            store.GetLibraryContentsAsync(VersionId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
                 .Returns(new List<MethodologyLibraryContent> { library });
        }

        store.GetOutputsAsync(VersionId, Arg.Any<CancellationToken>())
             .Returns([new MethodologyOutput(VersionId, EcrCode.Create("Mass"), 1)]);
        store.GetSubstancesAsync(VersionId, Arg.Any<CancellationToken>()).Returns([]);

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(Arg.Any<long>(), 202601, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(new UnitCatalogSnapshot(
            new Dictionary<string, UnitRef>(StringComparer.OrdinalIgnoreCase) { ["kg"] = new(1, "kg", 1, 1m) },
            new Dictionary<string, int>(StringComparer.Ordinal)));

        var registries = registryStore ?? Substitute.For<IRegistryStore>();
        if (registryStore is null)
        {
            registries.FindDefinitionsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                      .Returns([]);
        }

        return new GenericCalculationModule(
            new RealFormulaEngine(),
            store,
            new ConstantResolver(Substitute.For<IConstantStore>()),
            new CalendarContext(),
            units,
            periods,
            bindings,
            registries,
            loader);
    }
}
