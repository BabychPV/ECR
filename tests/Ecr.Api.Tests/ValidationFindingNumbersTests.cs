// tests/Ecr.Api.Tests/ValidationFindingNumbersTests.cs
using System.Text.Json;
using Ecr.Api.Controllers;
using Ecr.Application.Validation;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F12: the panel counts the line "and 37 more numbers are not listed" as the document list does, so the answer has the number.</summary>
public sealed class ValidationFindingNumbersTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [InlineData(ValidationMessageTemplates.UnitMore, "37", 37)]
    [InlineData(ValidationMessageTemplates.UnitOutside, "37", null)]
    [InlineData(ValidationMessageTemplates.UnitMore, "many", null)]
    public void The_line_about_unlisted_numbers_says_how_many_they_are(string key, string count, int? expected)
    {
        var finding = ValidationFindingDto.From(new ValidationMessage(
            ValidationSeverity.Error, UnitLimitIssues.RuleCode, "synthetic", 1, null, null, false, MessageKey: key,
            Params: new Dictionary<string, string> { ["count"] = count }));

        using var json = JsonSerializer.SerializeToDocument(finding);

        Assert.True(json.RootElement.TryGetProperty("Numbers", out var numbers), "the answer has no number");
        int? answered = numbers.ValueKind == JsonValueKind.Null ? null : numbers.GetInt32();
        Assert.Equal(expected, answered);
    }
}
