using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The key of a period says its number in the year: 202602 is February, the second quarter or a period of the project's own. A text names it
/// by the kind of the project (<c>UiStringResolver</c>), so a key is not put into a text by hand.
/// </summary>
/// <remarks>
/// Two forms are found: a key cut into a year and a month in the code, and a refusal whose text has a place for a period while its parameters
/// have the bare key and neither the kind of the periods nor the document or the project the kind is found by. A key that comes in a variable
/// under another name is not seen; the client half is <c>periodKeyText.ratchet.test.ts</c>.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class PeriodNameGuardTests
{
    /// <summary>File (from <c>src/</c>) - how many places, and why they are right.</summary>
    private static readonly Dictionary<string, (int Count, string Why)> Allowed = new(StringComparer.Ordinal)
    {
        ["Ecr.Api/Health/RecalcOutboxHealthCheck.cs"] = (1, "facts of the server's own health check"),
        ["Ecr.Application/Permits/PermitTypeErrors.cs"] = (1, "months of a permit"),
        ["Ecr.Infrastructure/Jobs/RecalculationJob.ReaderPasses.cs"] = (1, "months of a monthly source"),
        ["Ecr.Infrastructure/Jobs/RecalculationJob.Selective.cs"] = (1, "months left out of a year pass"),
        ["Ecr.Application/Calculations/MethodologyQueryHandlers.cs"] = (1, "the key is refused as no month"),
        ["Ecr.Application/Calculations/Scripting/MethodologyScriptHandlers.cs"] = (2, "the key is refused as no month"),
        ["Ecr.Application/Calculations/Subjects/RunCalcSubjectHandler.cs"] = (1, "the key is refused as no month"),
        ["Ecr.Application/Calculations/RecalculationWritePolicy.cs"] = (1, "the document or the project is added below"),
        ["Ecr.Application/Documents/PatchCellsHandler.cs"] = (1, "two keys of a request that do not agree"),
        ["Ecr.Application/Documents/PatchCellStylesHandler.cs"] = (1, "two keys of a request that do not agree"),
        ["Ecr.Application/Documents/SourceRefresh/RefreshFromSourceHandler.cs"] = (1, "the text says: this period"),
        ["Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs"] = (1, "number of a month of a column, 1-12"),
        ["Ecr.Application/Templates/ColumnResultHandlers.cs"] = (1, "number of a month of a column, 1-12"),
        ["Ecr.Application/Workflow/SourceCascadePendingCheck.cs"] = (2, "the texts have only the months, named before"),
        ["Ecr.Infrastructure/Persistence/SheetEditGate.cs"] = (1, "the text has no period in it"),
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void A_period_key_is_not_put_into_a_text_without_the_kind_of_the_project()
    {
        var src = Path.Combine(SourceTree.Root, "src");
        var files = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Name: Path.GetRelativePath(src, f).Replace('\\', '/'), Path: f))
            .Where(f => !f.Name.Contains("/obj/", StringComparison.Ordinal) && !f.Name.Contains("/bin/", StringComparison.Ordinal)
                        && !f.Name.Contains("/node_modules/", StringComparison.Ordinal))
            .Select(f => (f.Name, Code: CodeOf(File.ReadAllText(f.Path))))
            .ToList();
        var constants = files.SelectMany(f => KeyConstant().Matches(f.Code).Select(m => (Name: m.Groups[1].Value, File: f.Name, Key: m.Groups[2].Value)))
            .ToLookup(c => c.Name, StringComparer.Ordinal);
        var english = English();
        Assert.NotEmpty(english);

        var found = files
            .Select(f => (f.Name, Places: Places(f.Name, f.Code, constants, english)))
            .Where(f => f.Places.Count > 0)
            .ToDictionary(f => f.Name, f => f.Places, StringComparer.Ordinal);

        var added = found.Where(f => f.Value.Count > (Allowed.TryGetValue(f.Key, out var a) ? a.Count : 0))
            .Select(f => $"{f.Key}: {string.Join("; ", f.Value)}");
        var gone = Allowed.Where(a => (found.TryGetValue(a.Key, out var places) ? places.Count : 0) < a.Value.Count).Select(a => a.Key);
        Assert.True(
            !added.Any(),
            "A period key goes into a text without the kind of the project. Give documentId, projectId or periodKind beside it, or name it by "
            + $"UiStringResolver.PeriodName:\n{string.Join("\n", added)}");
        Assert.True(!gone.Any(), $"Fewer places than allowed: lower the number:\n{string.Join("\n", gone)}");
    }

    [Theory]
    [InlineData("""["messageKey"] = "err.a", ["periodKey"] = key.ToString(c),""", 1)]
    [InlineData("""["messageKey"] = KeyA, ["periodKey"] = key.ToString(c),""", 1)]
    [InlineData("""["messageKey"] = "err.a", ["documentId"] = id, ["periodKey"] = key.ToString(c),""", 0)]
    [InlineData("""["messageKey"] = "err.a", ["periodKind"] = kind, ["periodKey"] = key.ToString(c),""", 0)]
    [InlineData("""["messageKey"] = "err.none", ["periodKey"] = key.ToString(c),""", 0)]
    [InlineData("""["text"] = $"{key % 100:00}.{key / 100}",""", 1)]
    [InlineData("""["text"] = $"{key / 100:D4}-{key % 100:D2}",""", 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_scan_knows_the_forms(string line, int places)
    {
        var constants = new[] { (Name: "KeyA", File: "A.cs", Key: "err.a") }.ToLookup(c => c.Name, StringComparer.Ordinal);
        var english = new[] { ("err.a", "Period {periodKey} is closed."), ("err.none", "It is closed.") }
            .ToLookup(e => e.Item1, e => e.Item2, StringComparer.Ordinal);

        Assert.Equal(places, Places("A.cs", $"new() {{ {line.Replace(", [", ",\n[", StringComparison.Ordinal)} }}", constants, english).Count);
    }

    private static List<string> Places(
        string file, string code, ILookup<string, (string Name, string File, string Key)> constants, ILookup<string, string> english)
    {
        var places = CutKey().Matches(code).Select(m => m.Value).ToList();
        foreach (Match m in MessageKey().Matches(code))
        {
            var block = Around(code, m.Index);
            var parameters = PeriodParameter().Matches(block).Select(p => p.Groups[1].Value).ToList();
            if (parameters.Count == 0 || Kinded().IsMatch(block))
            {
                continue;
            }

            var value = m.Groups[1].Value;
            var keys = Literal().Matches(value).Select(k => k.Groups[1].Value)
                .Concat(Word().Matches(value).SelectMany(w => constants[w.Value]
                    .Where(c => c.File == file || constants[w.Value].Count() == 1).Select(c => c.Key)))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // A key that is not known here may be of any text, so it is asked about too.
            if (keys.Count == 0 || keys.Any(k => english[k].Any(t => parameters.Any(p => t.Contains($"{{{p}}}", StringComparison.Ordinal)))))
            {
                places.Add(value.Trim());
            }
        }

        return places;
    }

    /// <summary>The innermost braces around a place.</summary>
    private static string Around(string code, int at)
    {
        var from = at;
        for (var depth = 0; from > 0; from--)
        {
            if (code[from] == '}')
            {
                depth++;
            }
            else if (code[from] == '{' && depth-- == 0)
            {
                break;
            }
        }

        var to = at;
        for (var depth = 0; to < code.Length; to++)
        {
            if (code[to] == '{')
            {
                depth++;
            }
            else if (code[to] == '}' && depth-- == 0)
            {
                break;
            }
        }

        return code[from..to];
    }

    private static string CodeOf(string text) => CommentLine().Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), string.Empty);

    private static ILookup<string, string> English()
        => Directory.EnumerateFiles(
                Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure", "Persistence", "Sql", "seed"), "*.sql", SearchOption.AllDirectories)
            .SelectMany(f => EnglishText().Matches(File.ReadAllText(f)))
            .ToLookup(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);

    [GeneratedRegex(@"/ 100(?::\w+)?\}[^""\n]*% 100(?::\w+)?\}|% 100(?::\w+)?\}[^""\n]*/ 100(?::\w+)?\}")]
    private static partial Regex CutKey();

    [GeneratedRegex(@"\[""messageKey""\] = ([^\n]*)")]
    private static partial Regex MessageKey();

    [GeneratedRegex(@"\[""(period|periods|periodKey|month|months)""\] = [^\n]*ToString\(")]
    private static partial Regex PeriodParameter();

    [GeneratedRegex(@"""(?:documentId|projectId|periodKind)""|PeriodKindDetail")]
    private static partial Regex Kinded();

    [GeneratedRegex(@"""(err\.[^""]+)""")]
    private static partial Regex Literal();

    [GeneratedRegex(@"\w+")]
    private static partial Regex Word();

    [GeneratedRegex(@"const string (\w+)\s*=\s*""(err\.[^""]+)""")]
    private static partial Regex KeyConstant();

    [GeneratedRegex(@"N'(err\.[^']+)',\s*N'en',\s*N'((?:[^']|'')*)'")]
    private static partial Regex EnglishText();

    [GeneratedRegex(@"(?m)^\s*//.*$")]
    private static partial Regex CommentLine();
}
