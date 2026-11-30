// tests/Ecr.Application.Tests/Calculations/RuleCoverageRowDefaultTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RowExclusion;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ✎ R3 row-active-condition F2 (AC-10): матриця покриття підставляє дефолт статусу (B175: фіксований рядок з <c>Status =
/// RUNNING</c>, комірки немає) так само, як зріз розрахунку: такий рядок — у покритті, а не «виключений». Явна порожнеча
/// (запис є, значення немає) дефолту не має — виключено, як і в розрахунку.
/// </summary>
/// <remarks>
/// Мутація («build OK»): у <c>RuleCoverageHandler.ReadFilteredAsync</c> класифікувати без дефолтів (<c>rule.Classify(statusOf)</c>)
/// — червоніє: 3 рядки R1 ідуть у <c>ExcludedRows</c>.
/// </remarks>
public sealed class RuleCoverageRowDefaultTests
{
    private const int MethodologyId = 7;
    private const int VersionId = 70;
    private const int TableDefId = 3;
    private const int TemplateVersionId = 2;
    private const int RuleColumn = 42;
    private const int StatusColumn = 12;
    private const long Running = 77;

    private readonly IMethodologyDraftStore _drafts = Substitute.For<IMethodologyDraftStore>();
    private readonly IMethodologyStore _methodologies = Substitute.For<IMethodologyStore>();
    private readonly ICalculationBindingStore _bindings = Substitute.For<ICalculationBindingStore>();
    private readonly IRuleCoverageReader _reader = Substitute.For<IRuleCoverageReader>();
    private readonly IRowActivityFilterSource _activity = Substitute.For<IRowActivityFilterSource>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IMetadataCache _metadata = Substitute.For<IMetadataCache>();
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();
    private readonly IColumnPathMapper _mapper = Substitute.For<IColumnPathMapper>();
    private readonly IClock _clock = Substitute.For<IClock>();

    public RuleCoverageRowDefaultTests()
    {
        _user.UserId.Returns(9);
        _clock.UtcNow.Returns(new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc));

        var version = new MethodologyVersion(
            MethodologyId, "1.0", CalculationLevel.Configuration, 9, new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Utc));
        typeof(Entity<int>).GetProperty(nameof(Entity<int>.Id))!.SetValue(version, VersionId);
        _drafts.GetAllVersionsAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns((IReadOnlyList<MethodologyVersion>)[version]);
        _methodologies.GetRulesAsync(VersionId, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<MethodologyRule>)[new MethodologyRule(VersionId, EcrCode.Create("CO2"), $$"""{"{{RuleColumn}}":"CO2"}""", 10)]);
        _bindings.ListAsync(MethodologyId, Arg.Any<CancellationToken>())
            .Returns(new List<CalculationBinding> { new(TableDefId, 50, MethodologyId, "OUT1", "{}") });
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission(RuleCoverageHandler.Permission)
                .Grant(ResourceKind.Project, 1, GrantLevel.Read)
                .Build());

        _activity.ResolveForVersionAsync(VersionId, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new RowActivityFilterResolution(
                Running.ToString(System.Globalization.CultureInfo.InvariantCulture),
                new Dictionary<int, IReadOnlyList<int>> { [TableDefId] = [StatusColumn] }));

        _mapper.GetTemplateVersionsOfTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int> { [TableDefId] = TemplateVersionId });
        _mapper.MapToVersionAsync(Arg.Any<IReadOnlyCollection<int>>(), TemplateVersionId, Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, int> { [RuleColumn] = RuleColumn });

        // Версія шаблону: фіксований рядок R1 із дефолтом статусу RUNNING (B175).
        var rule = new ColumnDef(TableDefId, EcrCode.Create("Fuel"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Fuel" }), 1, CellDataType.String);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(rule, RuleColumn);
        var status = new ColumnDef(TableDefId, EcrCode.Create("Status"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Status" }), 2, CellDataType.Lookup);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(status, StatusColumn);
        status.SetLookup(5);
        var sheet = new SheetDef(TemplateVersionId, EcrCode.Create("S"), new LocalizedText(new Dictionary<string, string> { ["en"] = "S" }), 1);
        var table = new TableDef(1, EcrCode.Create("Main"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Main" }), 1,
            TableLayoutKind.MonthsInColumns, TableRowMode.Mixed);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(table, TableDefId);
        table.AddColumn(rule);
        table.AddColumn(status);
        var row = new RowDef(TableDefId, RowKey.Create("R1"), 1, new LocalizedText(new Dictionary<string, string> { ["en"] = "R1" }), RowKind.Item);
        row.SetCellDefaults(new Dictionary<string, string> { ["Status"] = "RUNNING" });
        table.AddRow(row);
        sheet.AddTable(table);
        _metadata.GetAsync(TemplateVersionId, Arg.Any<CancellationToken>()).Returns(new TemplateVersionSnapshot(
            TemplateVersionId, 0, [sheet],
            new Dictionary<int, ColumnDef> { [RuleColumn] = rule, [StatusColumn] = status },
            new Dictionary<(int, string), RowDef> { [(TableDefId, "R1")] = row }));

        var running = new RegistryEntry(5, EcrCode.Create("RUNNING"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Running" }));
        typeof(Entity<long>).GetProperty("Id")!.SetValue(running, Running);
        _registries.FindEntriesByCodesAsync(5, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([running]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "R3-F2-AC10")]
    public async Task Дефолт_статусу_рядка_у_покритті_як_у_розрахунку()
    {
        _reader.ReadAsync(
                Arg.Any<IReadOnlyList<int>>(),
                Arg.Is<IReadOnlyList<int>>(c => c.Count == 2 && c[0] == RuleColumn && c[1] == StatusColumn),
                Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                1, Arg.Is<IReadOnlyCollection<string>>(k => k.Contains("R1")), Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<RuleCoverageCombination>)
            [
                // R1: комірки статусу НЕМАЄ — дефолт RUNNING → рахується.
                new RuleCoverageCombination([new CellValueData { ValueString = "CO2" }, null], 3, 1, [false], "R1"),
                // Інші рядки: явна порожнеча статусу (запис є) — без дефолту → виключено.
                new RuleCoverageCombination([new CellValueData { ValueString = "CO2" }, null], 2, 1, [true], null),
            ]);

        var provider = new RowExclusionProvider(_methodologies, _activity, _metadata, _registries);
        var handler = new RuleCoverageHandler(_drafts, _methodologies, _bindings, _reader, _clock, _access, _user, _mapper, provider);

        var result = await handler.HandleAsync(MethodologyId, VersionId, null, 202601, 202612, CancellationToken.None);

        Assert.Equal(3, Assert.Single(result.Combinations).Rows);
        Assert.Equal(2, result.ExcludedRows);
    }
}
