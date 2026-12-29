// tests/Ecr.Architecture.Tests/ArchiveLockWaitTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The transfer of a year asks for the lock of six whole tables, one after the other. Who saves a cell meanwhile stands behind it, so an attempt gives
/// up before the save does: otherwise a person gets "the data are busy" because of the archive.
/// </summary>
/// <remarks>Mutation: <c>SET LOCK_TIMEOUT 2500</c> in step 2 of <c>03-archive-proc.sql</c> - red.</remarks>
public sealed class ArchiveLockWaitTests
{
    /// <summary>Cells, rows, instances, parts of permits, styles, overrides of formulas.</summary>
    private const int LockedTables = 6;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Finding", "D-L3")]
    public void An_attempt_of_the_transfer_ends_before_a_cell_save_gives_up()
    {
        Assert.InRange(LimitOf("arc.usp_ArchiveYear") * LockedTables, 1, LockWaitGuard.LockTimeoutMs - 1);
    }

    /// <summary>The keys are given back one after the other, each wants its own table and the one it points to.</summary>
    /// <remarks>Mutation: remove the limit of <c>arc.usp_RestoreArchiveConstraints</c>, or make it 8000 - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Finding", "D-L3")]
    public void Giving_the_keys_back_ends_before_a_cell_save_gives_up()
        => Assert.InRange(LimitOf("arc.usp_RestoreArchiveConstraints") * 2, 1, LockWaitGuard.LockTimeoutMs - 1);

    /// <summary>The one limit of waiting for a lock that a procedure sets, in milliseconds.</summary>
    private static int LimitOf(string procedure)
    {
        var script = File.ReadAllText(Path.Combine(Root(), "src", "Ecr.Infrastructure", "Persistence", "Sql", "03-archive-proc.sql"));
        var text = Assert.Single(
            script.Split("CREATE OR ALTER PROCEDURE ", StringSplitOptions.None), p => p.StartsWith(procedure + "\n", StringComparison.Ordinal)
                                                                                      || p.StartsWith(procedure + "\r", StringComparison.Ordinal));
        var limits = Regex.Matches(text, @"SET LOCK_TIMEOUT (\d+);", RegexOptions.None, TimeSpan.FromSeconds(5));

        return int.Parse(Assert.Single(limits).Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln not found.");
    }
}
