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
    /// <summary>Writers that do not take the order, and why that leaves no old number without a mark.</summary>
    private static readonly Dictionary<string, (int Inserts, string Reason)> Exceptions = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Jobs/RegistryMonthMarks.cs"] =
            (1, "written by a job after the change of the registry is committed: a run that starts later has read it"),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.cs"] =
            (3, "the migration of a project to another version queues a calculation of every month it changes"),
    };

    private static readonly Regex Insert = new(
        @"INSERT\s+(INTO\s+)?aud\.(CellChange|RowChange)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "fx-mark-order")]
    public void Every_writer_of_the_journal_puts_its_entries_in_order()
    {
        var root = RepositoryRoot();
        var writers = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(file => (Path: Path.GetRelativePath(root, file).Replace('\\', '/'), Text: File.ReadAllText(file)))
            .Where(f => !f.Path.Contains("/obj/", StringComparison.Ordinal) && !f.Path.Contains("/Migrations/", StringComparison.Ordinal))
            .Select(f => (f.Path, f.Text, Inserts: Insert.Count(f.Text)))
            .Where(f => f.Inserts > 0)
            .ToList();

        Assert.True(writers.Count > Exceptions.Count, "The writers of the journal were not found.");
        var findings = writers
            .Where(f => Exceptions.TryGetValue(f.Path, out var known)
                ? known.Inserts != f.Inserts
                : !f.Text.Contains("JournalOrder.", StringComparison.Ordinal))
            .Select(f => $"{f.Path}: {f.Inserts}")
            .Concat(Exceptions.Keys.Except(writers.Select(f => f.Path)).Select(path => $"{path}: no insert any more"))
            .ToList();
        Assert.True(findings.Count == 0, "Writers of the journal without JournalOrder:\n" + string.Join("\n", findings));
    }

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
