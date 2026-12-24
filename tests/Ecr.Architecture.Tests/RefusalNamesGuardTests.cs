using System.Text.RegularExpressions;
using Ecr.Application.Localization;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// fx-names-in-refusals: a refusal whose text shows the code or the number of a sheet, a table or a column gives its name beside it
/// (<see cref="MessageNames"/>), so that a person reads "Sheet Pumps cannot be submitted" and not "Sheet 1234".
/// </summary>
/// <remarks>
/// The places that have no name yet are counted by file. ⛔ A number only goes down: a new place in the list needs a reason (there is
/// no such column at all, or the person has typed the code). The rest of the list is the card fx-names-in-config-refusals.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class RefusalNamesGuardTests
{
    /// <summary>Texts for those who configure templates, permits and sources, and "no such table or column".</summary>
    private static readonly Dictionary<string, int> WithoutName = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Adapters.Excel/ExcelImporter.cs"] = 3,
        ["src/Ecr.Application/Calculations/MethodologyAuthoringHandlers.cs"] = 5,
        ["src/Ecr.Application/Documents/CreateRowHandler.cs"] = 1,
        ["src/Ecr.Application/Documents/DeleteRowHandler.cs"] = 1,
        ["src/Ecr.Application/Documents/GetTableSliceHandler.cs"] = 1,
        ["src/Ecr.Application/Documents/PatchCellStylesHandler.cs"] = 1,
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs"] = 3,
        ["src/Ecr.Application/Permits/Bindings/PermitBindingErrors.cs"] = 9,
        ["src/Ecr.Application/Permits/Lists/ChangePermitListItemsHandler.cs"] = 4,
        ["src/Ecr.Application/Permits/PermitErrors.cs"] = 1,
        ["src/Ecr.Application/Sources/CellBindings/CellBindingHandlers.cs"] = 1,
        ["src/Ecr.Application/Sources/EntityFieldMapHandlers.cs"] = 1,
        ["src/Ecr.Application/Sources/RowWindowMapHandlers.cs"] = 2,
        ["src/Ecr.Application/Sources/SourceEventMapHandlers.cs"] = 3,
        ["src/Ecr.Application/Templates/ColumnDefBatchHandler.cs"] = 4,
        ["src/Ecr.Application/Templates/ColumnDefHandlers.cs"] = 9,
        ["src/Ecr.Application/Templates/ColumnUsageHandler.cs"] = 1,
        ["src/Ecr.Application/Templates/ConditionalFormatHandlers.cs"] = 2,
        ["src/Ecr.Application/Templates/FormulaDefHandlers.cs"] = 6,
        ["src/Ecr.Application/Templates/LookupRegistryGuard.cs"] = 3,
        ["src/Ecr.Application/Templates/PeriodAccessRuleHandlers.cs"] = 4,
        ["src/Ecr.Application/Templates/RowDefHandlers.cs"] = 4,
        ["src/Ecr.Application/Templates/SheetDefHandlers.cs"] = 2,
        ["src/Ecr.Application/Templates/TableDefHandlers.cs"] = 8,
        ["src/Ecr.Application/Templates/TableRelationHandlers.cs"] = 1,
        ["src/Ecr.Application/Templates/ValidationRuleHandlers.cs"] = 5,
        ["src/Ecr.Domain/Entities/Configuration/ColumnDef.cs"] = 7,
        ["src/Ecr.Domain/Entities/Configuration/ConditionalFormatRule.cs"] = 1,
        ["src/Ecr.Domain/Entities/Configuration/SheetDef.cs"] = 2,
        ["src/Ecr.Domain/Entities/Configuration/TableDef.cs"] = 5,
        ["src/Ecr.Domain/Entities/Configuration/TableRelationDef.cs"] = 1,
        ["src/Ecr.Domain/Entities/Configuration/TemplateVersion.cs"] = 1,
        ["src/Ecr.Domain/Entities/External/SourceEventMap.cs"] = 1,
        ["src/Ecr.Infrastructure/Persistence/SheetEditGate.cs"] = 1,
        ["src/Ecr.Infrastructure/Persistence/TemplateVersionCloner.cs"] = 2,
        ["src/Ecr.Infrastructure/Persistence/TemplateVersionStore.HeaderGroups.cs"] = 1,
        ["src/Ecr.Infrastructure/Persistence/UnitOfWork.cs"] = 1,
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void A_refusal_that_shows_a_code_gives_the_name_beside_it()
    {
        var found = SourceTree.Production()
            .Select(f => (f.Path, Count: Check(f.Text, EnglishTexts()).Count))
            .Where(f => f.Count > 0)
            .ToDictionary(f => f.Path, f => f.Count, StringComparer.Ordinal);

        var wrong = found.Keys.Union(WithoutName.Keys)
            .Select(f => (File: f, Found: found.GetValueOrDefault(f), Known: WithoutName.GetValueOrDefault(f)))
            .Where(f => f.Found != f.Known)
            .Select(f => $"{f.File}: {f.Found} without a name, {f.Known} known")
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(found.Values.Sum() > 50, "The guard finds almost nothing: is the pattern broken?");
        Assert.True(
            wrong.Count == 0,
            "The text of a refusal shows the code or number of a sheet, a table or a column. Put its name beside it (MessageNames: "
            + "sheetName, tableName, columnName), only for somebody who may see it. Fewer than known - lower the number here:"
            + Environment.NewLine + string.Join(Environment.NewLine, wrong));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_guard_sees_a_code_without_its_name()
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["err.X.shown"] = "Column {columnCode} expects a number.",
            ["err.X.silent"] = "Not saved.",
        };
        const string sample = """
            throw A(new() { ["messageKey"] = "err.X.shown", ["columnCode"] = c });
            throw B(new() { ["messageKey"] = "err.X.shown", ["columnCode"] = c, ["columnName"] = n });
            throw C(new() { ["messageKey"] = "err.X.silent", ["columnCode"] = c });
            throw D(new() { ["messageKey"] = key, ["sheetDefId"] = $"{id}" });
            return new() { ["columnCode"] = c };
            throw E(await RefusedSheet.NameAsync(
                new Dictionary<string, object?>
                {
                    ["messageKey"] = key, ["sheetDefId"] = id,
                },
                documents, id));
            """;

        Assert.Equal(["columnCode", "sheetDefId"], Check(sample, texts));
    }

    private static List<string> Check(string text, Dictionary<string, string> texts)
    {
        var found = new List<string>();
        foreach (Match code in Code().Matches(text))
        {
            var (block, before) = Block(text, code.Index);
            var parameter = code.Groups[1].Value;
            if (!block.Contains("\"messageKey\"", StringComparison.Ordinal)
                || block.Contains($"\"{MessageNames.NameOf[parameter]}\"", StringComparison.Ordinal)
                || Named().IsMatch(before))
            {
                continue;
            }

            var key = LiteralKey().Match(block);
            if (!key.Success || texts.GetValueOrDefault(key.Groups[1].Value, string.Empty).Contains($"{{{parameter}}}", StringComparison.Ordinal))
            {
                found.Add(parameter);
            }
        }

        return found;
    }

    /// <summary>What stands between the nearest braces around the position, and what stands before them.</summary>
    private static (string Block, string Before) Block(string text, int position)
    {
        var start = position;
        for (var depth = 0; start >= 0; start--)
        {
            if (text[start] == '}')
            {
                depth++;
            }
            else if (text[start] == '{' && depth-- == 0)
            {
                break;
            }
        }

        var end = position;
        for (var depth = 0; end < text.Length; end++)
        {
            if (text[end] == '{')
            {
                depth++;
            }
            else if (text[end] == '}' && depth-- == 0)
            {
                break;
            }
        }

        start = Math.Max(start, 0);

        return (text[start..end], text[..start]);
    }

    private static Dictionary<string, string> EnglishTexts() => Texts.Value;

    private static readonly Lazy<Dictionary<string, string>> Texts = new(() => EnglishText().Matches(SeedSql.Text)
        .DistinctBy(m => m.Groups[1].Value)
        .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal));

    [GeneratedRegex("""\["(sheetDefId|sheetCode|tableDefId|tableCode|columnDefId|columnCode)"\]\s*=""")]
    private static partial Regex Code();

    [GeneratedRegex("""\["messageKey"\]\s*=\s*"([^"]+)" """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex LiteralKey();

    /// <summary>The dictionary goes to the helper that adds the name of the sheet.</summary>
    [GeneratedRegex("""RefusedSheet\.NameAsync\(\s*new Dictionary<string, object\?>\s*$""")]
    private static partial Regex Named();

    /// <summary>A row of the English catalogue; a changed text has another text after it, not a number.</summary>
    [GeneratedRegex("""\(N'(err\.[^']+)',\s*N'en',\s*N'((?:[^']|'')*)',\s*\d\)""")]
    private static partial Regex EnglishText();
}
