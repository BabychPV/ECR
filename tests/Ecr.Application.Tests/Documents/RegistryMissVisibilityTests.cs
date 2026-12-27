// tests/Ecr.Application.Tests/Documents/RegistryMissVisibilityTests.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// F159: the reason of <c>#N/A</c> names the registry and the value only for a reader who may read that registry and every input; everybody else
/// gets the answer of before. The same rule in the table, in the list of issues and in the steps of a methodology. Synthetic data only.
/// </summary>
public sealed class RegistryMissVisibilityTests
{
    private const long Document = 700;
    private const long TableInstance = 500;
    private const long RowId = 1001;
    private const int Period = 202601;
    private const int Registry = 41;
    private static readonly DateTime Since = new(2026, 1, 11, 10, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly ColumnDef _input;
    private readonly ColumnDef _result;
    private readonly TableDef _table;
    private readonly TemplateVersionSnapshot _snapshot;
    private readonly IRegistryStore _registries = Substitute.For<IRegistryStore>();

    public RegistryMissVisibilityTests()
    {
        var template = new TemplateBuilder();
        _table = template.Table(template.Sheet("S1"), "T1");
        _input = template.Column(_table, "A", CellDataType.String);
        _result = template.Column(_table, "C", CellDataType.Formula);
        _snapshot = template.Build();

        var definition = new RegistryDef(
            EcrCode.Create("STREAMS"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Streams" }), isTemporal: false);
        typeof(Ecr.Domain.Abstractions.Entity<int>).GetProperty("Id")!.SetValue(definition, Registry);
        _registries.FindDefinitionsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([definition]);
    }

    public enum Reader
    {
        OfEverything,
        WithAGrantOnTheRegistry,
        WithoutTheRegistry,
        DeniedTheRegistry,
        DeniedTheRegistryInThisProject,
        WithoutTheInput,
    }

    public enum Record
    {
        Now,
        BeforeItWasKept,
        AnotherId,
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(Reader.OfEverything, true)]
    [InlineData(Reader.WithAGrantOnTheRegistry, true)]
    [InlineData(Reader.WithoutTheRegistry, false)]
    [InlineData(Reader.DeniedTheRegistry, false)]
    [InlineData(Reader.DeniedTheRegistryInThisProject, false)]
    [InlineData(Reader.WithoutTheInput, false)]
    public async Task The_table_says_it_only_to_who_may_know(Reader reader, bool told)
    {
        var slice = await SliceAsync(reader, Record.Now);

        Assert.Equal(("#N/A", told ? "Streams|Gas B" : null), Told(slice.CalcErrors!["R7:C"]));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(Reader.OfEverything, true)]
    [InlineData(Reader.WithAGrantOnTheRegistry, true)]
    [InlineData(Reader.WithoutTheRegistry, false)]
    [InlineData(Reader.DeniedTheRegistry, false)]
    [InlineData(Reader.DeniedTheRegistryInThisProject, false)]
    [InlineData(Reader.WithoutTheInput, false)]
    public async Task The_list_of_issues_says_it_only_to_who_may_know(Reader reader, bool told)
    {
        var issue = Assert.Single((await IssuesAsync(reader, Record.Now)).FormulaErrors!);

        Assert.Equal(("#N/A", told ? "Streams|Gas B" : null), Told(issue));

        // The search is not a cell: it is not listed among the inputs and hides nothing.
        string[] inputs = reader == Reader.WithoutTheInput ? [] : ["A=Gas B"];
        Assert.Equal(inputs, issue.Inputs!.Select(i => $"{i.ColumnCode}={i.Value}"));
        Assert.Equal(reader == Reader.WithoutTheInput, issue.Formula is null);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(Reader.OfEverything, true)]
    [InlineData(Reader.WithAGrantOnTheRegistry, true)]
    [InlineData(Reader.WithoutTheRegistry, false)]
    [InlineData(Reader.DeniedTheRegistry, false)]
    [InlineData(Reader.DeniedTheRegistryInThisProject, false)]
    [InlineData(Reader.WithoutTheInput, false)]
    public async Task The_steps_of_a_methodology_say_it_only_to_who_may_know(Reader reader, bool told)
    {
        const string Trace = """{"v":1,"error":"#N/A","miss":{"registry":"STREAMS","value":"Gas B"},"inputs":[]}""";

        Assert.Equal(("#N/A", told ? "Streams|Gas B" : null), Told(await StepAsync(reader, Trace)));
    }

    /// <summary>
    /// The panel follows the rights of the reader and says the same as the page: only who is denied a registry is told that a part of a step
    /// is not shown. A step recorded before says nothing of registries; it counts as such a step for who is denied one.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "trace-dependencies")]
    [InlineData(Reader.OfEverything, "\"registries\":[\"STREAMS\"],", true)]
    [InlineData(Reader.WithAGrantOnTheRegistry, "\"registries\":[\"STREAMS\"],", true)]
    [InlineData(Reader.WithoutTheRegistry, "\"registries\":[\"STREAMS\"],", true)]
    [InlineData(Reader.WithoutTheRegistry, "\"registries\":[\"GONE\"],", true)]
    [InlineData(Reader.WithoutTheRegistry, "\"registries\":null,", true)]
    [InlineData(Reader.DeniedTheRegistry, "\"registries\":[\"GONE\"],", false)]
    [InlineData(Reader.DeniedTheRegistry, "\"registries\":[\"STREAMS\"],", false)]
    [InlineData(Reader.DeniedTheRegistryInThisProject, "\"registries\":[\"STREAMS\"],", false)]
    [InlineData(Reader.DeniedTheRegistry, "\"registries\":[],", true)]
    [InlineData(Reader.OfEverything, "\"registries\":null,", true)]
    [InlineData(Reader.DeniedTheRegistry, "\"registries\":null,", false)]
    [InlineData(Reader.OfEverything, "", true)]
    [InlineData(Reader.WithoutTheRegistry, "", true)]
    [InlineData(Reader.DeniedTheRegistry, "", false)]
    [InlineData(Reader.DeniedTheRegistryInThisProject, "", false)]
    public async Task The_panel_follows_the_rights_of_the_reader(Reader reader, string registries, bool shown)
    {
        var trace = $$"""
            {"v":1,{{registries}}"inputs":[{"kind":"arg","code":"A","value":"5"},{"kind":"formula","code":"f","value":"0.7"}],"depends":[],"reads":[{"tables":[501],"columns":["V"],"conditions":[],"rows":1,"row":null,"value":"2","unit":null,"times":1}]}
            """;

        var step = await StepAsync(reader, trace, 0.7m);

        Assert.Equal(shown ? "A=5,f=0.7" : "A=5,f=", string.Join(',', step.Inputs.Select(i => $"{i.Code}={i.Value}")));
        Assert.Equal(shown ? "0.7" : null, step.Value);
        Assert.Equal(shown, step.Reads is { Count: 1 });
        Assert.Equal(!shown, step.ReadsHidden);
    }

    /// <summary>A result of the page keeps its number in the panel; a value of a library with the same code is not that result.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "trace-dependencies")]
    [InlineData(Reader.DeniedTheRegistry, "\"registries\":[\"STREAMS\"],", true, "0.7")]
    [InlineData(Reader.DeniedTheRegistryInThisProject, "\"registries\":[\"STREAMS\"],", true, "0.7")]
    [InlineData(Reader.DeniedTheRegistry, "", true, "0.7")]
    [InlineData(Reader.DeniedTheRegistry, "\"registries\":[\"STREAMS\"],", false, null)]
    [InlineData(Reader.DeniedTheRegistry, "\"source\":{\"methodology\":\"LIB\",\"versionId\":7},\"registries\":[\"STREAMS\"],", true, null)]
    public async Task A_result_of_the_page_keeps_its_number(Reader reader, string part, bool isResult, string? value)
    {
        var trace = $$"""{"v":1,{{part}}"inputs":[{"kind":"arg","code":"A","value":"5"},{"kind":"formula","code":"f","value":"0.35"}]}""";

        var step = await StepAsync(reader, trace, 0.7m, isResult);

        Assert.Equal(value, step.Value);
        Assert.Equal("A=5,f=", string.Join(',', step.Inputs.Select(i => $"{i.Code}={i.Value}")));
        Assert.True(step.ReadsHidden);
    }

    /// <summary>The step of the category rule carries the key in its text: the key follows the same rights.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "trace-dependencies")]
    [InlineData(Reader.OfEverything, "REGFIELD(@A, 'K') → K1")]
    [InlineData(Reader.DeniedTheRegistry, "REGFIELD(@A, 'K')")]
    public async Task The_key_of_a_category_follows_the_rights_of_the_reader(Reader reader, string expression)
    {
        var step = await StepAsync(
            reader, """{"v":1,"inputs":[],"registries":["STREAMS"]}""", code: "CategoryRule", expression: "REGFIELD(@A, 'K') → K1");

        Assert.Equal(expression, step.Expression);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task What_was_recorded_before_is_shown_as_before_and_reads_no_registry()
    {
        var cell = (await SliceAsync(Reader.OfEverything, Record.BeforeItWasKept)).CalcErrors!["R7:C"];
        var issue = Assert.Single((await IssuesAsync(Reader.OfEverything, Record.BeforeItWasKept)).FormulaErrors!);
        var step = await StepAsync(Reader.OfEverything, """{"v":1,"error":"#N/A","inputs":[]}""");

        Assert.Equal(("#N/A", null), Told(cell));
        Assert.Equal(("#N/A", null), Told(issue));
        Assert.Equal(("#N/A", null), Told(step));
        Assert.Empty(_registries.ReceivedCalls());
    }

    /// <summary>A key that is the id of a record is shown by the name of the record, as the inputs are.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task An_id_that_was_looked_for_is_shown_by_its_name()
    {
        Assert.Equal(("#N/A", "Streams|Diesel"), Told((await SliceAsync(Reader.OfEverything, Record.AnotherId)).CalcErrors!["R7:C"]));
        Assert.Equal(("#N/A", "Streams|Diesel"), Told(Assert.Single((await IssuesAsync(Reader.OfEverything, Record.AnotherId)).FormulaErrors!)));
    }

    // By the text of the answer, as the page reads it.
    private static (string? Error, string? Miss) Told<T>(T part)
    {
        var json = JsonSerializer.SerializeToElement(part, Web);
        var error = json.TryGetProperty("errorCode", out var code) ? code : json.GetProperty("error");
        return (error.GetString(),
            json.TryGetProperty("miss", out var miss) && miss.ValueKind == JsonValueKind.Object
                ? $"{miss.GetProperty("registry").GetString()}|{miss.GetProperty("value").GetString()}"
                : null);
    }

    private AccessProfile Profile(Reader reader)
    {
        var ofProject = new ScopedProjectAccess(
            new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
        {
            RegistryDenies = new HashSet<int> { Registry },
        };
        var builder = new AccessBuilder
            {
                UserId = 9,
                ScopedAccess = reader == Reader.DeniedTheRegistryInThisProject
                    ? new Dictionary<int, ScopedProjectAccess> { [AccessBuilder.ProjectId] = ofProject }
                    : new Dictionary<int, ScopedProjectAccess>(),
            }
            .Permission("Document.View")
            .Permission("Calculation.View")
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        return (reader switch
        {
            Reader.WithoutTheRegistry => builder,
            Reader.WithAGrantOnTheRegistry => builder.Grant(ResourceKind.Registry, Registry, GrantLevel.Read),
            Reader.DeniedTheRegistry => builder.Permission("Registry.View").Deny(ResourceKind.Registry, Registry),
            Reader.WithoutTheInput => builder.Permission("Registry.View").Deny(ResourceKind.Column, _input.Id),
            _ => builder.Permission("Registry.View"),
        }).Build();
    }

    private IAccessDecisionService Access(AccessProfile profile)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
              .Returns(_ => DocumentReadScope.For(profile, AccessBuilder.ProjectId, _snapshot));
        access.CanEditSliceAsync(Arg.Any<AccessProfile>(), TableInstance, Arg.Any<CancellationToken>())
              .Returns(new Dictionary<CellAddress, EditDecision>());
        return access;
    }

    private static ICurrentUser User()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        user.Language.Returns("en");
        return user;
    }

    private FormulaErrorRow Row(Record record)
    {
        var value = record == Record.AnotherId ? "37" : "Gas B";
        var cell = $$"""{"tableDefId":{{_table.Id}},"tableCode":"T1","rowKey":"R7","columnDefId":{{_input.Id}},"columnCode":"A","periodOffset":0,"value":"{{value}}"}""";
        var search = $$"""{"tableDefId":0,"tableCode":"STREAMS","rowKey":"","columnDefId":0,"columnCode":null,"periodOffset":0,"value":"{{value}}"}""";
        return new FormulaErrorRow(
            Document, Period, TableInstance, _table.Id, null, RowId, "R7", _result.Id, 1, FormulaError.ErrorKind, "#N/A",
            record == Record.BeforeItWasKept ? $"[{cell}]" : $"[{cell},{search}]", null, null, null, null, Since);
    }

    private IFormulaErrorStore Errors(Record record)
    {
        var row = Row(record);
        var errors = Substitute.For<IFormulaErrorStore>();
        errors.ReadInstancesAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns([row]);
        errors.ListAsync(Document, Period, null, Arg.Any<CancellationToken>()).Returns(
        [
            new FormulaErrorView(
                row, "T1", "C", new LocalizedText(new Dictionary<string, string> { ["en"] = "C" }), 7, "REGFIND('STREAMS', [A])", null, null, null),
        ]);
        errors.LookupNamesAsync(Arg.Any<IReadOnlyCollection<(int ColumnDefId, long EntryId)>>(), Arg.Any<CancellationToken>())
              .Returns(new Dictionary<(int ColumnDefId, long EntryId), LocalizedText>
              {
                  [(_input.Id, 37)] = new(new Dictionary<string, string> { ["en"] = "Diesel" }),
              });
        return errors;
    }

    private async Task<Ecr.Application.Documents.Dto.TableSliceDto> SliceAsync(Reader reader, Record record)
    {
        var profile = Profile(reader);
        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(TableInstance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(TableInstance, Document, _table.Id, _snapshot.TemplateVersionId, Period, HasFormulaErrors: true));
        rows.GetRowIdsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, long> { ["R7"] = RowId });
        rows.GetRowVersionsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, string>());
        rows.GetOrphanFlagsAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<long, bool>());
        var cells = Substitute.For<ICellStore>();
        cells.ReadSliceAsync(TableInstance, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns([]);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_snapshot);
        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var styles = Substitute.For<IStyleCatalog>();
        styles.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<int, StyleDef>());
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetMethodologyIdsBoundToTableAsync(_table.Id, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<int>>([]));

        return await new GetTableSliceHandler(
                rows, cells, metadata, units, Access(profile), methodologies, Substitute.For<IPeriodStore>(), styles,
                registries: _registries, formulaErrors: Errors(record))
            .HandleAsync(Document, TableInstance, profile, "en", CancellationToken.None);
    }

    private Task<Ecr.Application.Calculations.Dto.CalculationIssuesDto> IssuesAsync(Reader reader, Record record)
    {
        var issues = Substitute.For<ICalculationIssueStore>();
        issues.ListAsync(Document, Period, null, Arg.Any<CancellationToken>()).Returns([]);
        return Built<GetCalculationIssuesHandler>(issues, Access(Profile(reader)), User(), Errors(record), _registries)
            .HandleAsync(Document, Period, null, CancellationToken.None);
    }

    private async Task<CalculationStepDto> StepAsync(
        Reader reader, string trace, decimal? value = null, bool isResult = false, string code = "X",
        string expression = "REGFIND('STREAMS', row.A)")
    {
        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(TableInstance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(TableInstance, Document, _table.Id, _snapshot.TemplateVersionId, Period));
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentRunProfileAsync(Document, Period, Arg.Any<CancellationToken>()).Returns(new CurrentRunProfile(1, Since, null));
        var traces = Substitute.For<ICalculationTraceReader>();
        traces.ReadRowStepsAsync(1, Period, Document, TableInstance, "R7", Arg.Any<int>(), Arg.Any<CancellationToken>())
              .Returns([Recorded(code, expression, value, trace, isResult)]);

        var answer = await Built<GetCalculationStepsHandler>(traces, results, rows, Access(Profile(reader)), User(), _registries)
            .HandleAsync(Document, Period, TableInstance, "R7", CancellationToken.None);
        return Assert.Single(answer.Steps);
    }

    // The last part is absent in a record that doesn't say yet whether the step is a result.
    private static CalculationStepRecord Recorded(string code, string expression, decimal? value, string trace, bool isResult)
    {
        var constructor = Assert.Single(typeof(CalculationStepRecord).GetConstructors());
        object?[] parts = [1L, 1, code, expression, value, trace, MaskedZeroReason.None, null, isResult];
        return (CalculationStepRecord)constructor.Invoke(parts[..constructor.GetParameters().Length]);
    }

    // By the types of the parameters: the same test runs on a handler that doesn't take the registries yet. The others stay absent.
    private static T Built<T>(params object[] services)
        where T : class
    {
        var constructor = Assert.Single(typeof(T).GetConstructors());
        return (T)constructor.Invoke([.. constructor.GetParameters().Select(p => Array.Find(services, p.ParameterType.IsInstanceOfType))]);
    }
}
