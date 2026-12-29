using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Submit and approve wait for every job that will change calculated numbers of a document (<see cref="SourceCascadePendingGate"/>). A new
/// kind of job, or a new target of a known kind, must be decided on here: an approved number that a waiting job would change stays wrong for
/// good, because later recalculations skip an approved sheet.
/// </summary>
public sealed class GateKnowsEveryRecalculationJobTests
{
    /// <summary>Jobs that write calculated numbers or queue the jobs that do: the gate reads them.</summary>
    private static readonly Type[] Recalculate =
    [
        typeof(IRecalculationJob), typeof(IFormulaRecalculationJob), typeof(IProjectMonthsRecalculationJob), typeof(IRegistryImpactRecalculationJob),

        // Asked for by a person for one document: it reads and writes before the recalculation is queued. The collection itself does not hold.
        typeof(ISourceRefreshJob),
    ];

    /// <summary>Jobs that do not: why the gate need not know them.</summary>
    private static readonly Dictionary<string, string> Others = new(StringComparer.Ordinal)
    {
        ["ICollectionJob"] = "collects points; no cell changes yet",
        ["IMaterializeCollectedDataJob"] = "writes cells first, then queues a recalculation; the sheet it would change is still being filled",
        ["ISourceEventSyncJob"] = "the same with events",
        ["IRowWindowFetchJob"] = "the same with row windows",
        ["IExcelImportJob"] = "the same with a file",
        ["IMigrateDocumentVersionJob"] = "moves the project first; its recalculation is an intent or a job of the project",
        ["IUnarchiveProjectJob"] = "opens an archived project; its recalculation is an intent or a job of the project",
        ["IRevalidateDocumentJob"] = "only validates",
        ["IExcelExportJob"] = "only reads",
        ["IReportViewsJob"] = "only views",
        ["IRegistryUseCompletionJob"] = "records which registries a version reads; recalculates nothing, queues nothing",
        ["IConsistencyCheckJob"] = "only reads",
        ["IOrphanScanJob"] = "marks references, no numbers",
        ["IArchiveTransferJob"] = "archived years are read-only",
        ["IOutboxFlushJob"] = "notifications",
        ["IFlertCompositionSyncJob"] = "changes registries; its recalculation is a registry job",
        ["ISourceDeletionPurgeJob"] = "deletes collected points",
        ["ICalcSubjectSyncJob"] = "calculations without a document",
        ["ICalcSubjectRunJob"] = "calculations without a document",
        ["ICalcSubjectStreamRunJob"] = "calculations without a document",
        ["ICalcSubjectCompositionJob"] = "calculations without a document",
    };

    [Fact]
    [Trait("Requirement", "F5")]
    public void Every_kind_of_job_is_decided_on()
    {
        var kinds = typeof(IBackgroundJob).Assembly.GetTypes()
            .Where(t => t.IsInterface && t != typeof(IBackgroundJob) && typeof(IBackgroundJob).IsAssignableFrom(t))
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal)
            .ToList();
        var known = Recalculate.Select(t => t.Name).Concat(Others.Keys).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(kinds.Except(known));
        Assert.Empty(known.Except(kinds));
    }

    /// <summary>
    /// The targets of a change of a registry: a new builder must say how the gate finds its documents. All but the change of a source go by
    /// the payload (<c>documentIds</c>, or <c>year</c> with the registries).
    /// </summary>
    [Fact]
    [Trait("Requirement", "F5")]
    public void Every_target_of_a_registry_job_is_decided_on()
    {
        var builders = typeof(RegistryImpactRecalculationTarget)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(m => m.Name).Distinct().Order(StringComparer.Ordinal);

        Assert.Equal(
            [nameof(RegistryImpactRecalculationTarget.ForDirectSourceChange), nameof(RegistryImpactRecalculationTarget.ForYear), nameof(RegistryImpactRecalculationTarget.Of)],
            builders);
    }

    /// <summary>
    /// The start of the night has nothing but its id, made of its payload. Another payload is another id: the gate must be told of it.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F5")]
    public void Start_of_the_night_has_the_id_the_gate_looks_for()
    {
        Assert.Equal(
            "IRecalculationJob:1679EF863878FC81",
            QuartzJobScheduler.RecurringJobId<IRecalculationJob>(NightlyRecalculationStart.PayloadOf(1, skipUnchanged: true)));

        var (start, skipping, every) = NightlyRecalculationStart.Parts;
        Assert.Equal(QuartzJobScheduler.RecurringPayload(NightlyRecalculationStart.PayloadOf(42, skipUnchanged: true)), $"{start}42{skipping}");
        Assert.Equal(QuartzJobScheduler.RecurringPayload(NightlyRecalculationStart.PayloadOf(42, skipUnchanged: false)), $"{start}42{every}");
    }

    /// <summary>What a job means when it names no documents: from the payload, and from the target when the payload cannot be read.</summary>
    [Fact]
    [Trait("Requirement", "F5")]
    public void Meaning_comes_from_the_payload_first()
    {
        static string Shape(RegistryImpactJobs.Meaning? m) => m is null ? "none" : $"{string.Join('+', m.RegistryDefIds)} {m.Year}";
        const string target = "IRegistryImpactRecalculationJob~registry-impact-r4+5-y2026";

        Assert.Equal("4+5 2026", Shape(RegistryImpactJobs.Of("IRegistryImpactRecalculationJob~something-new", """{"registryDefId":4,"year":2026,"alsoRegistryDefIds":[5]}""")));
        Assert.Equal("none", Shape(RegistryImpactJobs.Of("IRegistryImpactRecalculationJob~registry-impact-r4-ABCDEF012345", """{"registryDefId":4}""")));
        Assert.Equal("4+5 2026", Shape(RegistryImpactJobs.Of(target, null)));
        Assert.Equal("4 ", Shape(RegistryImpactJobs.Of("IRegistryImpactRecalculationJob~registry-impact-r4-ABCDEF012345", null)));
        Assert.Equal("none", Shape(RegistryImpactJobs.Of("IRegistryImpactRecalculationJob~something-new", null)));
    }
}
