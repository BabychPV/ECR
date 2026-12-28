using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The schema document names the archive procedures and their files, and prints none of them.
/// </summary>
/// <remarks>
/// It used to print <c>arc.usp_ArchiveYear</c>. The procedure moved on for three months, the copy did not: it lacked parameters, guards and the
/// snapshot of results, and nobody could see that from the document.
/// </remarks>
public sealed class SchemaDocumentCopiesTests
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private static readonly string[] Scripts = ["03-archive-proc.sql", "04-partition-maintenance.sql"];

    private static readonly Regex Procedure = new(
        @"\b(?:CREATE(?:\s+OR\s+ALTER)?|ALTER)\s+PROC(?:EDURE)?\s+\[?(?<schema>\w+)\]?\.\[?(?<name>\w+)\]?", Options);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void The_schema_document_prints_no_procedure()
    {
        // The pattern must still find procedures where they are, otherwise an empty answer below says nothing.
        Assert.All(Scripts, script => Assert.NotEmpty(ProceduresOf(script)));

        var printed = Procedure.Matches(Document()).Select(m => m.Value).ToArray();

        Assert.True(
            printed.Length == 0,
            $"docs/build/02a-db-schema.md prints {string.Join(", ", printed)}. A copy grows old unseen: name the procedure and its file instead.");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Every_archive_procedure_is_named_with_its_file()
    {
        var rows = Document().Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("| `arc.usp_", StringComparison.Ordinal)).ToArray();

        foreach (var script in Scripts)
        {
            var row = Assert.Single(rows, r => r.Contains($"`{script}`", StringComparison.Ordinal));
            var named = Regex.Matches(row, @"`(arc\.usp_\w+)`", Options).Select(m => m.Groups[1].Value);

            Assert.Equal(ProceduresOf(script).Order(StringComparer.Ordinal), named.Order(StringComparer.Ordinal));
        }
    }

    private static string[] ProceduresOf(string script)
        => [.. Procedure.Matches(File.ReadAllText(Path.Combine(Root(), "src", "Ecr.Infrastructure", "Persistence", "Sql", script)))
            .Select(m => $"{m.Groups["schema"].Value}.{m.Groups["name"].Value}")
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    private static string Document() => File.ReadAllText(Path.Combine(Root(), "docs", "build", "02a-db-schema.md"));

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln was not found above the build folder.");
    }
}
