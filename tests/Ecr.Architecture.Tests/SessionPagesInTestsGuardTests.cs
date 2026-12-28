using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A test does not judge a price by the pages of the session: they hold what the server reads to compile, and it compiles again when it had to drop a plan.
/// </summary>
/// <remarks>
/// Three such tests were red without a defect. <see cref="PagesOf"/> counts a call that can be repeated, <see cref="PlanRecorder"/> with
/// <see cref="PlanStep"/> one that writes or remembers. The files below are older. The list only gets shorter: a file that counts in the new way is taken off it.
/// </remarks>
public sealed partial class SessionPagesInTestsGuardTests
{
    private static readonly string[] Older =
    [
        "Ecr.Api.Tests/DocumentVersionMigrationTests.KeptPathCost.cs",
        "Ecr.Api.Tests/DocumentVersionMigrationTests.MonthsJobReads.cs",
        "Ecr.Api.Tests/MethodologyScriptEndToEndTests.ApproveOutdated.cs",
        "Ecr.Api.Tests/MonthMirrorRowsApiTests.MovedFormulaCases.cs",
        "Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumberPages.cs",
        "Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumberWays.cs",
        "Ecr.Api.Tests/MonthMirrorRowsApiTests.SubmissionPrice.cs",
        "Ecr.Api.Tests/PermitListStoreTopEntriesTests.cs",
        "Ecr.Api.Tests/RecalcProjectHoldBenchTests.cs",
        "Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.DocumentsCost.cs",
        "Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.cs",
        "Ecr.Api.Tests/SourceRefreshTests.Review.cs",
        "Ecr.Api.Tests/SourceRefreshTests.Windows.cs",
        "Ecr.Api.Tests/TableTotalsUnitColumnsCostTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/ChangedColumnsBigJournalTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/CrossPeriodRoutedSqlTests.OffsetPrice.cs",
        "Ecr.Infrastructure.Tests/Jobs/CrossPeriodRoutedSqlTests.OnePress.cs",
        "Ecr.Infrastructure.Tests/Jobs/CrossPeriodRoutedSqlTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/JobListPagesCostTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/MonthRowsCheckTests.Pages.cs",
        "Ecr.Infrastructure.Tests/Jobs/NightlyDependentDocumentsTests.Fifty.cs",
        "Ecr.Infrastructure.Tests/Jobs/NightlyInputChangePriceTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/ProjectRecalculationFailuresTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.Routing.cs",
        "Ecr.Infrastructure.Tests/Jobs/ReaderMonthMarksTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/RecalcIntentsAtCommitTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/RecalculationJobDocumentTablesCostTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.ClearedNumber.cs",
        "Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.Outdated.cs",
        "Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.Portions.cs",
        "Ecr.Infrastructure.Tests/Jobs/RunSetupFingerprintTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/SheetReturnMaterializationTests.LargeCatalog.cs",
        "Ecr.Infrastructure.Tests/Jobs/SourceCascadePendingGateUpstreamTests.AllJobs.cs",
        "Ecr.Infrastructure.Tests/Jobs/SourceDeletionReadersTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.SiblingFilter.cs",
        "Ecr.Infrastructure.Tests/Jobs/SourceImpactCascadeParityTests.VersionQuestions.cs",
        "Ecr.Infrastructure.Tests/Jobs/SourceImpactPerfTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/SourceMonthChangeSqlTests.cs",
        "Ecr.Infrastructure.Tests/Jobs/StatementCost.cs",
        "Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.Stall.cs",
        "Ecr.Infrastructure.Tests/Persistence/ArchivedSliceCostTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/BindingMonthStoreCostTests.JournalOrder.cs",
        "Ecr.Infrastructure.Tests/Persistence/BindingMonthStoreCostTests.Published.cs",
        "Ecr.Infrastructure.Tests/Persistence/CalculationRowStatusStoreTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/DocumentIssueTileCostTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/DocumentListLoadCeilingTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/DocumentListSourceIssuesCostTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/DocumentListYearIssuesTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Pages.cs",
        "Ecr.Infrastructure.Tests/Persistence/DocumentSourceIssuesAnyTests.Year.cs",
        "Ecr.Infrastructure.Tests/Persistence/FrozenVersionTriggerPagesTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/GasCompositionArchivedLockTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/GasCompositionStoreLockTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/JobProgressHotQueriesScanTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/LateRowReaderTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/MethodologyReadCacheTests.Pages.cs",
        "Ecr.Infrastructure.Tests/Persistence/MonthOwnerPrefetchReadsTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/OtherPeoplesDataCostTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/PermitClones.cs",
        "Ecr.Infrastructure.Tests/Persistence/PermitRuntimeRowsTests.JournalPrice.cs",
        "Ecr.Infrastructure.Tests/Persistence/PermitUsageAfterMoveTests.Cost.cs",
        "Ecr.Infrastructure.Tests/Persistence/PlanForSmallTablesTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/Q17SliceReadModelTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/RawDataPointReadersScanTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/RegistryImpactRunPagesTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/RegistryImpactScanTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/RegistryUseSearchTests.Recorded.cs",
        "Ecr.Infrastructure.Tests/Persistence/RegistryUseSearchTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/RowMonthAnchorsPagesTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/RptCalculationResultPlaceTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/SharedReadChangesReaderTests.Cost.cs",
        "Ecr.Infrastructure.Tests/Persistence/SourceChoiceTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/SourceDocumentReaderTests.MixedYears.cs",
        "Ecr.Infrastructure.Tests/Persistence/SourceLinksQueryShapeTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/TableDiscussionStoreTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/TableDiscussionSummaryReadsTests.cs",
        "Ecr.Infrastructure.Tests/Persistence/TemplateFormulaRegistryStalenessTests.Cost.cs",
        "Ecr.Infrastructure.Tests/Persistence/YearLookupPagesTests.cs",
        "Ecr.Infrastructure.Tests/Reporting/ReportViewColumnBudgetTests.cs",
        "Ecr.Infrastructure.Tests/Reporting/RptColumnsAddedLaterTests.cs",
        "Ecr.Infrastructure.Tests/Reporting/RptPermitCellCostTests.cs",
        "Ecr.TestKit/ConnectionCost.cs",
        "Ecr.TestKit/SessionPages.cs",
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void No_new_test_counts_the_pages_of_the_session()
    {
        var tests = Path.Combine(SourceTree.Root, "tests");
        var found = SourceTree.Walk(tests)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal))
            .Where(f => Path.GetFileName(f) is not (nameof(PagesOf) + ".cs" or nameof(SessionPagesInTestsGuardTests) + ".cs"))
            .Where(f => CountsTheSession(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(tests, f).Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);

        var added = found.Except(Older).Order(StringComparer.Ordinal).ToList();
        Assert.True(added.Count == 0, "Count with PagesOf, or with PlanRecorder and PlanStep:\n" + string.Join('\n', added));
        var gone = Older.Except(found).Order(StringComparer.Ordinal).ToList();
        Assert.True(gone.Count == 0, "Take off the list, it no longer counts the session:\n" + string.Join('\n', gone));
    }

    [Theory]
    [InlineData("SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID", true)]
    [InlineData("SELECT r.logical_reads FROM sys.dm_exec_requests AS r", true)]
    [InlineData("var pages = new SessionPages();", true)]
    [InlineData("await ConnectionCost.OfAsync(db, work)", true)]
    [InlineData("var cost = new StatementCost();", true)]
    [InlineData("SELECT blocking_session_id FROM sys.dm_exec_requests", false)]
    [InlineData("SELECT total_logical_reads FROM sys.dm_exec_query_stats", false)]
    [InlineData("await PagesOf.SmallestAsync(db, AskAsync)", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_guard_knows_the_ways_to_count(string text, bool counts) => Assert.Equal(counts, CountsTheSession(text));

    private static bool CountsTheSession(string text)
        => (text.Contains("logical_reads", StringComparison.Ordinal) && SessionRegex().IsMatch(text)) || HelperRegex().IsMatch(text);

    [GeneratedRegex(@"dm_exec_(sessions|requests)\b", RegexOptions.CultureInvariant)]
    private static partial Regex SessionRegex();

    [GeneratedRegex(@"\b(SessionPages|ConnectionCost|StatementCost)\b", RegexOptions.CultureInvariant)]
    private static partial Regex HelperRegex();
}
