using System.Reflection;
using System.Text.RegularExpressions;
using Ecr.Application.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Every origin of a change that the server knows (<see cref="CellChangeOrigins"/>) has a name for people. An origin the client does not
/// know is shown as its code: nothing fails, and the reader sees <c>RegistryChanged</c> in the middle of a sentence.
/// </summary>
/// <remarks>
/// Mutation: remove an origin from <c>OriginIcons</c>, a text from the seed or a case from <c>outOfDateHint</c>, or add an origin to
/// <see cref="CellChangeOrigins"/> only - red, with the name of the origin.
/// </remarks>
public sealed partial class CellChangeOriginLabelTests
{
    private const string TableFile = "src/Ecr.Web/src/features/audit/CellChangesTable.tsx";
    private const string LogFile = "src/Ecr.Web/src/features/documents/inspector/SheetLog.tsx";

    private static readonly string[] Languages = ["en", "ru", "kz"];

    /// <summary>Text constants of the class that are no origin: conditions of queries and the mark of a calculation of a submission.</summary>
    private static readonly string[] NotOrigins =
        [nameof(CellChangeOrigins.SubmitRecalculationCorrelation)];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_origin_is_named_in_the_client_and_in_three_languages()
    {
        var known = Entry().Matches(Block(TableFile, "const OriginIcons")).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var seed = SeedSql.Text;

        List<string> missing =
        [
            .. Origins().Where(o => !known.Contains(o)).Select(o => $"{o}: no line in OriginIcons ({TableFile})"),
            .. Origins().SelectMany(o => Languages
                .Where(lang => !Regex.IsMatch(seed, $@"\(N'audit\.originLabel\.{Regex.Escape(o)}',\s*N'{lang}'"))
                .Select(lang => $"{o}: no text audit.originLabel.{o} in '{lang}' ({SeedSql.DisplayPath}features)")),
        ];

        Assert.True(missing.Count == 0, "People see the code of the origin instead of its name:\n" + string.Join('\n', missing));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_reason_of_an_out_of_date_month_is_explained()
    {
        var explained = Case().Matches(Block(LogFile, "function outOfDateHint")).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

        var missing = OutOfDateMarks.Origins.Where(o => !explained.Contains(o)).ToList();

        Assert.True(
            missing.Count == 0,
            $"Without a case in outOfDateHint ({LogFile}) the sheet log says that the template version changed: {string.Join(", ", missing)}");
    }

    /// <summary>The origins: constants whose text is their own name.</summary>
    private static List<string> Origins()
    {
        var constants = typeof(CellChangeOrigins).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (f.Name, Value: (string)f.GetRawConstantValue()!))
            .ToList();

        // An origin whose text differs from its name must not slip through unseen.
        Assert.Equal(
            NotOrigins,
            constants.Where(c => c.Name != c.Value && !c.Name.EndsWith("Sql", StringComparison.Ordinal)).Select(c => c.Name));

        var origins = constants.Where(c => c.Name == c.Value).Select(c => c.Value).ToList();
        Assert.Contains(CellChangeOrigins.UserEdit, origins);
        return origins;
    }

    /// <summary>The declaration that starts with <paramref name="start"/>, up to the closing brace in the first column.</summary>
    private static string Block(string file, string start)
    {
        var text = File.ReadAllText(Path.Combine(SourceTree.Root, file)).ReplaceLineEndings("\n");
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' is not in {file} any more: the test has to follow it");
        return text[from..text.IndexOf("\n}", from, StringComparison.Ordinal)];
    }

    [GeneratedRegex(@"^  (\w+):", RegexOptions.Multiline)]
    private static partial Regex Entry();

    [GeneratedRegex(@"^\s*case '(\w+)':", RegexOptions.Multiline)]
    private static partial Regex Case();
}
