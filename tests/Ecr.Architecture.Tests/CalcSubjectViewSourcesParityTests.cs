using System.Reflection;
using System.Text.RegularExpressions;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// fx-stream-clone-viewcolumns-422 (review of #1443): the save validator's Permit/Service view column sources
/// (<c>CalcSubjectStreamService.PermitViewSources</c>/<c>ServiceViewSources</c>) are the same lists that
/// <c>rpt.usp_GenerateCalcSubjectViews</c> accepts for Kind 3 and Kind 4 — neither side can drift alone.
/// </summary>
[Trait("Category", "LaneGuard")]
public sealed class CalcSubjectViewSourcesParityTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [InlineData(3, "PermitViewSources")]
    [InlineData(4, "ServiceViewSources")]
    public void Validator_view_sources_match_the_view_generator(int kind, string field)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Ecr.sln")))
        {
            root = root.Parent;
        }

        var sql = File.ReadAllText(Path.Combine(
            root?.FullName ?? throw new InvalidOperationException("Ecr.sln not found."),
            "src", "Ecr.Infrastructure", "Persistence", "Sql", "17-rpt-datasets.sql"));
        var procedure = sql[sql.IndexOf("CREATE OR ALTER PROCEDURE rpt.usp_GenerateCalcSubjectViews", StringComparison.Ordinal)..];
        var list = Regex.Match(procedure, $@"c\.Kind = {kind} AND c\.SourceName NOT IN \(([^)]*)\)", RegexOptions.None, TimeSpan.FromSeconds(1));
        Assert.True(list.Success, $"Kind {kind} source list not found in rpt.usp_GenerateCalcSubjectViews.");
        var generator = Regex.Matches(list.Groups[1].Value, "N'([^']+)'", RegexOptions.None, TimeSpan.FromSeconds(1))
            .Select(m => m.Groups[1].Value)
            .Order(StringComparer.OrdinalIgnoreCase);

        var validator = (IEnumerable<string>)typeof(CalcSubjectStreamService)
            .GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

        Assert.Equal(generator, validator.Order(StringComparer.OrdinalIgnoreCase));
    }
}
