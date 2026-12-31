using System.Text.Json;
using Ecr.Application.ReportDatasets;
using Xunit;

namespace Ecr.Application.Tests.ReportDatasets;

/// <summary>
/// F399: sources that start from a permit, a table of a permit, a registry or the gas composition. The descriptions are read from JSON, as an exchange
/// file is.
/// </summary>
public sealed partial class ReportDatasetValidatorTests
{
    private const string Answers = """ "drafts": "leaveOut", "notInForce": "leaveOut", "inForce": "today" """;

    /// <summary>One source of a new base and the column <c>Note</c>, taken by <paramref name="map"/>.</summary>
    private static ReportDatasetSpec Based(
        string shape, string start, string answers = Answers, string more = "", string map = """{ "kind": "column", "column": "Number" }""")
        => JsonSerializer.Deserialize<ReportDatasetSpec>(
            $$"""
            {
              "schema": 1, "code": "Permits", "name": { "en": "Permits" }, "columns": [{ "code": "Note", "kind": "text" }],
              "sources": [{
                "templateCode": "", "sheetCode": "", "tableCode": "", "shape": "{{shape}}", {{more}}
                "base": { {{start}}{{(answers.Length == 0 ? "" : ", " + answers)}} },
                "map": { "Note": {{map}} }
              }]
            }
            """,
            ReportDatasetSpec.SerializerOptions)!;

    private static List<string> BaseErrors(ReportDatasetSpec spec)
        => Errors(ReportDatasetValidator.Validate(spec, null, new Dictionary<int, DatasetSourceSchema>(), Limits));

    [Theory]
    [InlineData("permit", """ "permitType": "TYPE_A" """)]
    [InlineData("permitTable", """ "permitType": "TYPE_A", "table": "LIMITS" """)]
    [InlineData("registry", """ "registry": "PLACES" """)]
    [InlineData("gasComposition", """ "gasLevel": "variant" """)]
    public void A_source_of_each_new_base_with_both_answers_is_complete(string shape, string start)
    {
        var spec = Based(shape, start);

        var found = ReportDatasetValidator.Validate(spec, null, new Dictionary<int, DatasetSourceSchema>(), Limits);
        Assert.Empty(Errors(found));

        // Such rows belong to no project: a report that filters by one does not show them.
        Assert.Contains(found, d => d.MessageKey == "rds.check.baseNoProject" && d.SourceOrdinal == 1);

        // The exchange file keeps the whole description.
        var file = JsonSerializer.Serialize(spec, ReportDatasetSpec.SerializerOptions);
        Assert.Contains("\"drafts\": \"leaveOut\"", file, StringComparison.Ordinal);
        Assert.Equal(file, JsonSerializer.Serialize(JsonSerializer.Deserialize<ReportDatasetSpec>(file, ReportDatasetSpec.SerializerOptions), ReportDatasetSpec.SerializerOptions));
    }

    [Theory]
    [InlineData(""" "notInForce": "show" """, "rds.check.baseDrafts")]
    [InlineData(""" "drafts": "show" """, "rds.check.baseNotInForce")]
    [InlineData("", "rds.check.baseDrafts,rds.check.baseNotInForce")]
    public void A_permit_source_without_an_answer_about_drafts_is_not_complete(string answers, string expected)
        => Assert.Equal(expected.Split(','), BaseErrors(Based("permit", """ "permitType": "TYPE_A" """, answers)));

    [Theory]
    [InlineData("""  """, false)]
    [InlineData(""" , "inForce": "date" """, false)]
    [InlineData(""" , "inForce": "date", "inForceFrom": "2026-06-15" """, true)]
    [InlineData(""" , "inForce": "range", "inForceFrom": "2026-06-15" """, false)]
    [InlineData(""" , "inForce": "range", "inForceFrom": "2026-06-15", "inForceTo": "2026-06-14" """, false)]
    [InlineData(""" , "inForce": "range", "inForceFrom": "2026-06-15", "inForceTo": "2026-06-15" """, true)]
    public void Leaving_out_what_is_not_in_force_needs_the_day_it_is_asked_for(string day, bool complete)
    {
        var errors = BaseErrors(Based("registry", """ "registry": "PLACES" """, """ "drafts": "show", "notInForce": "leaveOut" """ + day));

        Assert.Equal(complete ? [] : ["rds.check.baseInForceDay"], errors);
    }

    [Theory]
    [InlineData(""" "fromYearMonth": 202601, """)]
    [InlineData(""" "toYearMonth": 202612, """)]
    public void A_month_bound_on_a_source_without_a_month_is_refused(string bound)
        => Assert.Equal(["rds.check.baseMonthBounds"], BaseErrors(Based("permit", """ "permitType": "TYPE_A" """, more: bound)));

    [Fact]
    public void One_row_for_every_month_is_refused_while_it_is_not_there()
        => Assert.Equal(
            ["rds.check.baseMonthForm"],
            BaseErrors(Based("permit", """ "permitType": "TYPE_A" """, Answers + """, "time": "eachMonth" """, """ "fromYearMonth": 202601, "toYearMonth": 202612, """)));

    [Theory]
    [InlineData("permit", """ "table": "LIMITS" """)]
    [InlineData("permitTable", """ "permitType": "TYPE_A" """)]
    [InlineData("registry", """ "permitType": "TYPE_A" """)]
    [InlineData("gasComposition", """ "registry": "PLACES" """)]
    [InlineData("permit", """ "permitType": "TYPE_A", "registry": "PLACES" """)]
    public void A_base_names_exactly_what_it_starts_from(string shape, string start)
        => Assert.Equal(["rds.check.baseSource"], BaseErrors(Based(shape, start)));

    [Fact]
    public void A_base_and_a_template_table_in_one_source_are_refused_both_ways()
    {
        var based = Based("permit", """ "permitType": "TYPE_A" """);
        Assert.Equal(["rds.check.baseMixed"], BaseErrors(based with { Sources = [based.Sources[0] with { TemplateCode = "Land" }] }));

        var table = JsonSerializer.Serialize(TwoTables(), ReportDatasetSpec.SerializerOptions)
            .Replace("\"shape\": \"wide\"", "\"shape\": \"wide\", \"base\": { \"permitType\": \"TYPE_A\" }", StringComparison.Ordinal);
        Assert.Equal(["rds.check.baseMixed"], BaseErrors(JsonSerializer.Deserialize<ReportDatasetSpec>(table, ReportDatasetSpec.SerializerOptions)!));
    }

    [Theory]
    [InlineData("", """{ "kind": "service", "service": "month" }""", "rds.check.baseService")]
    [InlineData("", """{ "kind": "column", "column": "Operator", "join": "header" }""", "rds.check.joinUnknown")]
    [InlineData(
        """ "joins": [{ "alias": "other", "kind": "templateTable", "target": { "sheet": "S", "table": "T" }, "keys": [{ "source": "A", "target": "B" }] }], """,
        """{ "kind": "column", "column": "Number", "join": "other" }""",
        "rds.check.baseJoin")]
    public void What_only_a_document_has_is_refused(string more, string map, string expected)
        => Assert.Equal([expected], BaseErrors(Based("permit", """ "permitType": "TYPE_A" """, more: more, map: map)));

    [Fact]
    public void A_base_neither_continues_a_source_nor_is_continued()
    {
        var based = Based("permit", """ "permitType": "TYPE_A" """);
        var two = based with { Sources = [based.Sources[0], based.Sources[0] with { Succeeds = 1 }] };

        Assert.Equal(["rds.check.baseSucceeds"], BaseErrors(two));
    }
}
