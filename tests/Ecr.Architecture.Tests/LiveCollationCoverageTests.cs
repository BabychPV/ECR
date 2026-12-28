using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// The tests see both collations: the reference one, and the one of databases created without COLLATE, where the same statement may
/// have another plan or none (8622). The job tests in CI and the stands of the smoke and browser tests run on the second.
/// </summary>
public sealed partial class LiveCollationCoverageTests
{
    private const string LiveCollation = "SQL_Latin1_General_CP1_CI_AS";

    /// <summary>
    /// The classes that must run on it, by the start of their names: the queue and its locks, the recalculation and the marks it
    /// leaves, the pending gate, the nightly work and the nightly check. The name of the part says nothing: classes move between parts.
    /// </summary>
    private static readonly string[] MustRunOnIt =
    [
        "DbJobQueue", "EnqueueCoalescedDbTests", "JobQueueSchemaTests", "SqlDistributedLockTests",
        "RecalcOutboxTests", "RecalculationDocumentLock", "FormulaRecalculationDocumentLockTests", "RecalculationJobTests",
        "ReaderMonthMarksTests", "OutOfDateMarksTests", "CalculationTriggerQueueTests", "RegistryImpactRecalculationJobTests",
        "SourceCascadePendingGate", "SourceApprovalChangeTriggerTests", "NightlyRecalculation", "NightlyInputChangePriceTests",
        "ConsistencyCheckJob", "CalculationConsistencyChecksTests", "PeriodStateJobTests", "ArchiveTransferJobTests",
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_tests_of_the_jobs_run_on_the_collation_of_the_stand()
    {
        var script = Read("tools", "verify-all.ps1");
        Assert.Contains($"$standCollation = '{LiveCollation}'\n", script, StringComparison.Ordinal);
        Assert.Contains($"$env:{SqlServerFixture.CollationVariable} = $standCollation\n", script, StringComparison.Ordinal);
        var filters = CiCoreShardsTests.Steps.ToDictionary(s => s, s => CiCoreShardsTests.StepFilter(script, s));
        var onIt = CiCoreShardsTests.Steps
            .Where(s => RunOnIt().IsMatch(CiCoreShardsTests.StepBody(script, s)))
            .ToHashSet(StringComparer.Ordinal);
        const string Jobs = "Ecr.Infrastructure.Tests.Jobs.";
        var classes = CiCoreShardsTests.TestClasses().Where(c => c.StartsWith(Jobs, StringComparison.Ordinal)).ToList();

        var gone = MustRunOnIt.Where(n => !classes.Exists(c => c.StartsWith(Jobs + n, StringComparison.Ordinal)));
        Assert.True(!gone.Any(), "No such test class any more; name the one that took its place: " + string.Join(", ", gone));

        var elsewhere = classes
            .Where(c => MustRunOnIt.Any(n => c.StartsWith(Jobs + n, StringComparison.Ordinal)))
            .Where(c => !CiCoreShardsTests.Steps.Any(s => onIt.Contains(s) && CiCoreShardsTests.Matches(filters[s], c)))
            .ToList();
        Assert.True(elsewhere.Count == 0, "Not on the collation of the stand (Invoke-OnStandCollation in verify-all.ps1):\n" + string.Join("\n", elsewhere));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_stand_is_created_with_a_chosen_collation()
    {
        var script = Read("tools", "setup-dev-db.ps1");

        Assert.Contains($"[string] $Collation = '{LiveCollation}'", script, StringComparison.Ordinal);
        Assert.True(
            script.IndexOf("COLLATE $Collation;", StringComparison.Ordinal) > script.IndexOf("CREATE DATABASE [$Database]", StringComparison.Ordinal),
            "CREATE DATABASE has no COLLATE $Collation");
    }

    private static string Read(params string[] path)
        => File.ReadAllText(Path.Combine([SourceTree.Root, .. path])).ReplaceLineEndings("\n");

    /// <summary>The command of the step stands inside the wrapper, not beside it.</summary>
    [GeneratedRegex(@"Invoke-OnStandCollation \{\s*& dotnet test", RegexOptions.CultureInvariant)]
    private static partial Regex RunOnIt();
}
