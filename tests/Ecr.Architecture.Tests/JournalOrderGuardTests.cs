// tests/Ecr.Architecture.Tests/JournalOrderGuardTests.cs
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// fx-mark-order: every reader of "out of date" compares the moment of an entry of the journal with the start of a run, so every writer of
/// the journal has to put its entries in order (<c>JournalOrder</c>). A writer that does not is the old fault again, in one place.
/// </summary>
public sealed class JournalOrderGuardTests
{
    /// <summary>Inserts that do not take the order, how many in a file, and why that leaves no old number without a mark.</summary>
    private static readonly Dictionary<string, (int Inserts, string Reason)> Exceptions = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Jobs/RegistryMonthMarks.cs"] =
            (1, "written by a job after the change of the registry is committed: a run that starts later has read it"),
        ["src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.cs"] =
            (1, "an added row is journalled with the time of the row; the entry of its table, which is in order, marks the month"),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.cs"] =
            (3, "the migration of a project to another version queues a calculation of every month it changes"),
        ["tools/document-move/Move-Document.sql"] =
            (1, "offline: run by an operator with the worker stopped, and the document is recalculated afterwards"),
        ["tools/q17/Preview-MonthColumnConsolidation.sql"] =
            (2, "offline: run by an operator, who recalculates the changed documents afterwards"),
    };

    private static readonly Regex Insert = new(
        @"INSERT\s+(INTO\s+)?\[?aud\]?\.\[?(CellChange|RowChange)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] Folders = ["src", "tools"];

    /// <summary>A line that is a comment.</summary>
    private static readonly Regex Comment = new(@"^[ \t]*(//|--).*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>The moment of an entry in order: one per insert.</summary>
    private static readonly Regex Ordered = new(@"JournalOrder\.Moment\(|/\*journal: moment\*/", RegexOptions.CultureInvariant);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-mark-order")]
    public void Every_writer_of_the_journal_puts_its_entries_in_order()
    {
        var root = RepositoryRoot();
        var writers = Folders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*", SearchOption.AllDirectories))
            .Where(file => Path.GetExtension(file) is ".cs" or ".sql" or ".ps1" or ".py")
            .Select(file => (Path: Path.GetRelativePath(root, file).Replace('\\', '/'), File: file))
            .Where(f => !Regex.IsMatch(f.Path, "/(obj|bin|node_modules|Migrations)/", RegexOptions.CultureInvariant))
            .Select(f => (f.Path, Text: WithoutComments(File.ReadAllText(f.File))))
            .Where(f => Insert.IsMatch(f.Text))
            .ToList();

        Assert.True(writers.Count > Exceptions.Count, "The writers of the journal were not found.");
        var findings = writers
            .Where(f => WithoutOrder(f.Text) != Exceptions.GetValueOrDefault(f.Path).Inserts)
            .Select(f => $"{f.Path}: {WithoutOrder(f.Text)}, known {Exceptions.GetValueOrDefault(f.Path).Inserts}")
            .Concat(Exceptions.Keys.Except(writers.Select(f => f.Path)).Select(path => $"{path}: no insert any more"))
            .ToList();
        Assert.True(findings.Count == 0, "Inserts into the journal without JournalOrder:\n" + string.Join("\n", findings));
    }

    /// <summary>One insert in order does not speak for a second one in the same file.</summary>
    [Theory]
    [InlineData("INSERT INTO aud.CellChange (A) SELECT {JournalOrder.Moment(at, d, p)};", 0)]
    [InlineData("INSERT aud.RowChange (A) SELECT /*journal: moment*/, 1;", 0)]
    [InlineData("INSERT aud.RowChange (A) SELECT /*journal: moment*/, 1; INSERT INTO aud.CellChange (A) SELECT @now;", 1)]
    [InlineData("{JournalOrder.Enter(months)} INSERT [aud].[RowChange] (A) SELECT @now;", 1)]
    [InlineData("SELECT ChangedAt FROM aud.CellChange;", 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-mark-order")]
    public void Every_insert_is_counted(string text, int withoutOrder) => Assert.Equal(withoutOrder, WithoutOrder(text));

    private static string WithoutComments(string text) => Comment.Replace(text, string.Empty);

    private static int WithoutOrder(string text) => Insert.Count(text) - Ordered.Count(text);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The root of the repository was not found.");
    }
}
