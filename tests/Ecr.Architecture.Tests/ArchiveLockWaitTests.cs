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
        var script = File.ReadAllText(Path.Combine(Root(), "src", "Ecr.Infrastructure", "Persistence", "Sql", "03-archive-proc.sql"));
        var limits = Regex.Matches(script, @"SET LOCK_TIMEOUT (\d+);", RegexOptions.None, TimeSpan.FromSeconds(5));

        var perLock = int.Parse(Assert.Single(limits).Groups[1].Value, CultureInfo.InvariantCulture);

        Assert.InRange(perLock * LockedTables, 1, LockWaitGuard.LockTimeoutMs - 1);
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
