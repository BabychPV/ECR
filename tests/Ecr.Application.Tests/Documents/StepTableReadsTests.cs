// tests/Ecr.Application.Tests/Documents/StepTableReadsTests.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// What a step of a calculation read from another table, with the names of the template. The panel follows the rights of the reader: it shows
/// this part of a step to who may read all the step rests on, and tells the others that a part is not shown.
/// </summary>
public sealed class StepTableReadsTests
{
    private const long Document = 700;
    private const long Own = 500;
    private const long Other = 501;
    private const int Period = 202601;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly TableDef _own;
    private readonly TableDef _other;
    private readonly ColumnDef _ofRow;
    private readonly ColumnDef _key;
    private readonly ColumnDef _value;
    private readonly TemplateVersionSnapshot _snapshot;

    public StepTableReadsTests()
    {
        var template = new TemplateBuilder();
        _own = template.Table(template.Sheet("S1"), "T1");
        template.Column(_own, "A");
        _ofRow = template.Column(_own, "C");
        _other = template.Table(template.Sheet("S2"), "T2");
        _key = template.Column(_other, "K", CellDataType.String);
        _value = template.Column(_other, "V", isMonthColumn: true);
        template.Row(_other, "R1");
        _other.Rename(En("Purchased volumes"));
        _key.Rename(En("Kind"));
        _value.Rename(En("Volume"));
        Assert.Single(_other.Rows).Rename(En("Station A"));
        _snapshot = template.Build();
    }

    public enum Reader
    {
        OfEverything,
        OfAnotherTable,
        WithoutTheTable,
        WithoutTheColumn,
        WithoutTheColumnOfTheCondition,
        WithoutAColumnOfTheRow,
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    [InlineData(Reader.OfEverything, false)]
    [InlineData(Reader.OfAnotherTable, false)]
    [InlineData(Reader.WithoutTheTable, true)]
    [InlineData(Reader.WithoutTheColumn, true)]
    [InlineData(Reader.WithoutTheColumnOfTheCondition, true)]
    [InlineData(Reader.WithoutAColumnOfTheRow, true)]
    public async Task The_panel_follows_the_rights_of_the_reader(Reader reader, bool hidden)
    {
        var step = await StepAsync(reader, Read("""["V"]""", 3, null, "6", null, 1));

        Assert.Equal(hidden ? string.Empty : "Purchased volumes: Volume (2), 3 rows = 6", ReadsOf(step));
        Assert.Equal(hidden, Flag(step, "readsHidden"));
        Assert.False(Flag(step, "readsLeftOut"));
        Assert.Equal(hidden ? "A" : "A,B", InputsOf(step));
        if (hidden)
        {
            Assert.DoesNotContain("Purchased", step.GetRawText(), StringComparison.Ordinal);
        }
    }

    /// <summary>A record that names no tables, or a table the document has no more: only who may read everything sees this part.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    [InlineData("null", Reader.OfEverything, false)]
    [InlineData("null", Reader.OfAnotherTable, true)]
    [InlineData("""[{"table":999,"columns":["K"]}]""", Reader.OfEverything, false)]
    [InlineData("""[{"table":999,"columns":["K"]}]""", Reader.OfAnotherTable, true)]
    [InlineData("""[{"table":501,"columns":["Gone"]}]""", Reader.OfAnotherTable, true)]
    [InlineData("[]", Reader.OfAnotherTable, false)]
    public async Task What_the_record_does_not_prove_is_not_shown(string depends, Reader reader, bool hidden)
    {
        var step = await StepAsync(reader, $$"""{"v":1,"inputs":[],"readsLeftOut":true,"depends":{{depends}}}""");

        Assert.Equal(hidden, Flag(step, "readsHidden"));
        Assert.Equal(!hidden, Flag(step, "readsLeftOut"));
    }

    /// <summary>One row is named as the sheet names it: by its name, or by its number when a person added it.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    [InlineData("R1", "Station A")]
    [InlineData("added", "row 2")]
    public async Task A_single_row_is_named(string key, string expected)
    {
        var step = await StepAsync(Reader.OfEverything, Read("""["V"]""", 1, key, "6", "t", 1));

        Assert.Equal($"Purchased volumes: Volume (2), {expected} = 6 t", ReadsOf(step));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    public async Task What_was_left_out_is_said()
    {
        Assert.True(Flag(await StepAsync(Reader.OfEverything, """{"v":1,"inputs":[],"readsLeftOut":true,"depends":[]}"""), "readsLeftOut"));
    }

    /// <summary>Steps of before say nothing of it and ask nothing more.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "trace-table-reads")]
    public async Task A_step_recorded_before_asks_nothing_more()
    {
        var rows = Rows();
        var step = await StepAsync(Reader.OfEverything, """{"v":1,"inputs":[]}""", rows);

        Assert.Equal(string.Empty, ReadsOf(step));
        await rows.DidNotReceiveWithAnyArgs().GetTableInstancesAsync(default, default, default);
        await rows.DidNotReceiveWithAnyArgs().GetRowIdsBatchAsync(default!, default, default);
    }

    private static string Read(string columns, int rows, string? row, string value, string? unit, int times)
        => $$"""
            {"v":1,"inputs":[{"kind":"arg","code":"A"},{"kind":"arg","code":"B","shownOnly":true}],"depends":[{"table":{{Own}},"columns":["C"]},{"table":{{Other}},"columns":["K","V"]}],"reads":[{"tables":[{{Other}}],"columns":{{columns}},"conditions":["K"],"rows":{{rows}},"row":{{Text(row)}},"value":{{Text(value)}},"unit":{{Text(unit)}},"times":{{times}}}]}
            """;

    private static LocalizedText En(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static string Text(string? value) => JsonSerializer.Serialize(value);

    // By the text of the answer, as the page reads it.
    private static string ReadsOf(JsonElement step)
        => step.TryGetProperty("reads", out var reads) && reads.ValueKind == JsonValueKind.Array
            ? string.Join("; ", reads.EnumerateArray().Select(Told))
            : string.Empty;

    private static string InputsOf(JsonElement step)
        => string.Join(',', step.GetProperty("inputs").EnumerateArray().Select(i => i.GetProperty("code").GetString()));

    private static string Told(JsonElement read)
    {
        var columns = string.Join(", ", read.GetProperty("columns").EnumerateArray()
            .Select(c => $"{c.GetProperty("name").GetString()} ({c.GetProperty("month")})"));
        var rows = read.GetProperty("row").GetString() is { } name
            ? name
            : read.GetProperty("rowNumber").ValueKind == JsonValueKind.Number
                ? $"row {read.GetProperty("rowNumber").GetInt32()}"
                : $"{read.GetProperty("rows").GetInt32()} rows";
        var unit = read.GetProperty("unit").GetString() is { } code ? $" {code}" : string.Empty;
        return $"{read.GetProperty("table").GetString()}: {columns}, {rows} = {read.GetProperty("value").GetString()}{unit}";
    }

    private static bool Flag(JsonElement step, string name) => step.TryGetProperty(name, out var flag) && flag.GetBoolean();

    private AccessProfile Profile(Reader reader)
    {
        var builder = new AccessBuilder { UserId = 9 }
            .Permission("Document.View")
            .Permission("Calculation.View")
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        return (reader switch
        {
            Reader.OfAnotherTable => builder.Deny(ResourceKind.Column, _own.Columns.First().Id),
            Reader.WithoutTheTable => builder.Deny(ResourceKind.Table, _other.Id),
            Reader.WithoutTheColumn => builder.Deny(ResourceKind.Column, _value.Id),
            Reader.WithoutAColumnOfTheRow => builder.Deny(ResourceKind.Column, _ofRow.Id),
            Reader.WithoutTheColumnOfTheCondition => builder.Deny(ResourceKind.Column, _key.Id),
            _ => builder,
        }).Build();
    }

    private IRowStore Rows()
    {
        var own = new TableInstanceRef(Own, Document, _own.Id, _snapshot.TemplateVersionId, Period);
        var other = new TableInstanceRef(Other, Document, _other.Id, _snapshot.TemplateVersionId, Period);
        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(Own, Arg.Any<CancellationToken>()).Returns(own);
        rows.GetTableInstancesAsync(Document, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>()).Returns([own, other]);
        rows.GetRowIdsBatchAsync(Arg.Any<IReadOnlyList<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, IReadOnlyDictionary<string, long>>
            {
                [Other] = new Dictionary<string, long> { ["added"] = 1, ["R1"] = 2 },
            });
        return rows;
    }

    private async Task<JsonElement> StepAsync(Reader reader, string trace, IRowStore? rowStore = null)
    {
        var profile = Profile(reader);
        var rows = rowStore ?? Rows();
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentRunProfileAsync(Document, Period, Arg.Any<CancellationToken>())
            .Returns(new CurrentRunProfile(1, new DateTime(2026, 1, 11, 10, 0, 0, DateTimeKind.Utc), null));
        var traces = Substitute.For<ICalculationTraceReader>();
        traces.ReadRowStepsAsync(1, Period, Document, Own, "R7", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new CalculationStepRecord(1, 1, "X", "Sum(G.V)", 6m, trace, MaskedZeroReason.None, null)]);
        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_snapshot);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile);
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(_ => DocumentReadScope.For(profile, AccessBuilder.ProjectId, _snapshot));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        user.Language.Returns("en");

        var answer = await Built<GetCalculationStepsHandler>(traces, results, rows, metadata, access, user)
            .HandleAsync(Document, Period, Own, "R7", CancellationToken.None);
        return JsonSerializer.SerializeToElement(Assert.Single(answer.Steps), Web);
    }

    // By the types of the parameters: the same test runs on a handler that does not take the metadata yet. The others stay absent.
    private static T Built<T>(params object[] services)
        where T : class
    {
        var constructor = Assert.Single(typeof(T).GetConstructors());
        return (T)constructor.Invoke([.. constructor.GetParameters().Select(p => Array.Find(services, p.ParameterType.IsInstanceOfType))]);
    }
}
