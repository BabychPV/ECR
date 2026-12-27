// tests/Ecr.Application.Tests/Calculations/MethodologyPublishRecalculationTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// Template batch AC-3 (D-NEW, human 20.12: «Так але на час дії нової версії методології, версія методології має діапазон»):
/// publishing a version recalculates only the periods inside its validity range [EffectiveFrom, next EffectiveFrom).
/// </summary>
/// <remarks>
/// Mutation proof: drop the <c>VersionOn</c> filter in <see cref="MethodologyPublishRecalculation.InRange"/> (return every
/// candidate) — <see cref="Публікація_v2_перераховує_лише_її_діапазон"/> and the AC-U case go red.
/// Closed periods and approved sheets are filtered by <see cref="ICalculationTrigger.RequestManyAsync(IReadOnlyCollection{CalculationTarget}, CascadeOrigins, CancellationToken)"/> (its own tests).
/// </remarks>
public sealed class MethodologyPublishRecalculationTests
{
    private const long FailingDocument = 5_000;

    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Decision", "D-NEW-template-batch-AC3")]
    public async Task Публікація_v2_перераховує_лише_її_діапазон()
    {
        var (methodology, versions) = Methodology("LAND_5_1", new DateOnly(2026, 1, 1), new DateOnly(2026, 4, 1), new DateOnly(2026, 9, 1));
        var bindings = new FakeBindings(Months(101, 2026));
        var trigger = new FakeTrigger();

        var queued = await MethodologyPublishRecalculation.EnqueueAsync(
            bindings, trigger, null, methodology, versions[1], CancellationToken.None);

        Assert.Equal([202604, 202605, 202606, 202607, 202608], trigger.Periods(101));

        // Review MED (1000 docs): ONE job per document and year, not one per period.
        Assert.Equal(new PublishRecalculationOutcome(5, 1, 0, Failed: false), queued);
        Assert.Single(trigger.Jobs);

        // The store is asked for the range only: [2026-04-01, 2026-09-01).
        Assert.Equal((new DateOnly(2026, 4, 1), (DateOnly?)new DateOnly(2026, 9, 1)), bindings.Asked);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Остання_версія_відкрита_до_кінця_наявних_періодів()
    {
        var (methodology, versions) = Methodology("LAND_5_1", new DateOnly(2026, 1, 1), new DateOnly(2026, 4, 1), new DateOnly(2026, 9, 1));
        var trigger = new FakeTrigger();

        await MethodologyPublishRecalculation.EnqueueAsync(
            new FakeBindings(Months(101, 2026)), trigger, null, methodology, versions[2], CancellationToken.None);

        Assert.Equal([202609, 202610, 202611, 202612], trigger.Periods(101));
    }

    /// <summary>AC-U: another methodology, another template's documents, a mid-month EffectiveFrom and a deprecated version.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task AC_U_інша_методологія_і_шаблон_дата_посеред_місяця()
    {
        // Version resolves on the period END: from 2025-03-15 covers March (ends 03-31); next from 2025-06-20 takes June.
        var (methodology, versions) = Methodology("HSE400_FLARE", new DateOnly(2025, 1, 1), new DateOnly(2025, 3, 15), new DateOnly(2025, 6, 20));
        versions[2].Deprecate();
        var candidates = Months(555, 2025).Concat(Months(556, 2025)).ToList();
        var trigger = new FakeTrigger();

        await MethodologyPublishRecalculation.EnqueueAsync(
            new FakeBindings(candidates), trigger, null, methodology, versions[1], CancellationToken.None);

        Assert.Equal([202503, 202504, 202505], trigger.Periods(555));
        Assert.Equal([202503, 202504, 202505], trigger.Periods(556));
        Assert.Empty(trigger.Periods(101));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Збій_постановки_не_валить_публікацію()
    {
        var (methodology, versions) = Methodology("LAND_5_1", new DateOnly(2026, 1, 1));

        var queued = await MethodologyPublishRecalculation.EnqueueAsync(
            new FakeBindings([], fail: true), new FakeTrigger(), null, methodology, versions[0], CancellationToken.None);

        // fx-publish-failed-run-counts AC-2: the failure is returned to the publisher, not only logged.
        Assert.Equal(new PublishRecalculationOutcome(0, 0, 0, Failed: true), queued);
    }

    /// <summary>Review MED (year layout, Land): a mid-year EffectiveFrom recalculates exactly the months in range, one job.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Річна_розкладка_дата_посеред_року_рахує_рівно_місяці_діапазону()
    {
        // Year layout: month m of the year document lives in period m (12 monthly periods, one document).
        var (methodology, versions) = Methodology("LAND_YEAR", new DateOnly(2026, 1, 1), new DateOnly(2026, 7, 15));
        var trigger = new FakeTrigger();

        var queued = await MethodologyPublishRecalculation.EnqueueAsync(
            new FakeBindings(Months(96, 2026)), trigger, null, methodology, versions[1], CancellationToken.None);

        // July ends 07-31 >= 07-15: July belongs to the new version; June does not.
        var job = Assert.Single(trigger.Jobs);
        Assert.Equal((96L, 2026), (job.DocumentId, job.Year));
        Assert.Equal([202607, 202608, 202609, 202610, 202611, 202612], job.Periods);
        Assert.Equal(new PublishRecalculationOutcome(6, 1, 0, Failed: false), queued);
    }

    /// <summary>Review MED: 1000 documents ⇒ 1000 jobs (document × year), not 12 000; one failing document does not stop the rest.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Тисяча_документів_тисяча_задач_і_збій_одного_не_зупиняє_решту()
    {
        var (methodology, versions) = Methodology("LAND_5_1", new DateOnly(2026, 1, 1));
        var candidates = Enumerable.Range(1, 1000).SelectMany(d => Months(d == 500 ? FailingDocument : d, 2026)).ToList();
        var trigger = new FakeTrigger();

        var queued = await MethodologyPublishRecalculation.EnqueueAsync(
            new FakeBindings(candidates), trigger, null, methodology, versions[0], CancellationToken.None);

        // fx-publish-failed-run-counts AC-2: the failing document's 12 periods are counted as not queued.
        Assert.Equal(new PublishRecalculationOutcome(999 * 12, 999, 12, Failed: false), queued);
        Assert.Equal(999, trigger.Jobs.Count);
        Assert.All(trigger.Jobs, j => Assert.Equal(12, j.Periods.Length));
    }

    /// <summary>Library (review HIGH): the importer's document periods resolved by the LIBRARY version range.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Бібліотека_рахує_періоди_імпортерів_за_діапазоном_версії_бібліотеки()
    {
        // The store returns the importers' bound periods for the library id (CalculationBindingStoreBoundPeriodsTests).
        var (library, versions) = Methodology("LIB_GWP", new DateOnly(2026, 1, 1), new DateOnly(2026, 10, 1));
        var trigger = new FakeTrigger();

        await MethodologyPublishRecalculation.EnqueueAsync(
            new FakeBindings(Months(321, 2026)), trigger, null, library, versions[1], CancellationToken.None);

        Assert.Equal([202610, 202611, 202612], trigger.Periods(321));
    }

    /// <summary>
    /// fx-publish-failed-run-counts AC-D / AC-P: every candidate period (the store returns exactly the periods with results)
    /// is queued — 12 periods of one document are one job, like 1 period; periods the trigger refuses (closed, approved) are
    /// not counted as queued and are not failures.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Кожен_період_з_результатами_поставлено_одна_задача_на_рік()
    {
        var (methodology, versions) = Methodology("FX_RUNS", new DateOnly(2026, 1, 1));
        var one = new FakeTrigger();
        var twelve = new FakeTrigger { Refused = [202612] };

        var single = await MethodologyPublishRecalculation.EnqueueAsync(
            new FakeBindings([.. Months(77, 2026).Take(1)]), one, null, methodology, versions[0], CancellationToken.None);
        var year = await MethodologyPublishRecalculation.EnqueueAsync(
            new FakeBindings(Months(78, 2026)), twelve, null, methodology, versions[0], CancellationToken.None);

        Assert.Equal(new PublishRecalculationOutcome(1, 1, 0, Failed: false), single);
        Assert.Equal(new PublishRecalculationOutcome(11, 1, 0, Failed: false), year);
        Assert.Single(one.Jobs);
        Assert.Single(twelve.Jobs);
        Assert.Equal([.. Enumerable.Range(1, 12).Select(m => 202600 + m)], twelve.Periods(78));
    }

    private static (Methodology Methodology, List<MethodologyVersion> Versions) Methodology(string code, params DateOnly[] froms)
    {
        var methodology = new Methodology(EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }));
        var versions = new List<MethodologyVersion>();
        for (var i = 0; i < froms.Length; i++)
        {
            var version = new MethodologyVersion(methodology.Id, $"{i + 1}.0.0.0", CalculationLevel.Configuration, 7, Now);
            methodology.AddVersion(version);
            methodology.PublishVersion(version, 9, "range test", froms[i], testsPassed: true, Now);
            versions.Add(version);
        }

        return (methodology, versions);
    }

    private static List<BoundDocumentPeriod> Months(long documentId, int year)
        => [.. Enumerable.Range(1, 12).Select(m => new BoundDocumentPeriod(
            documentId, (year * 100) + m, new DateOnly(year, m, DateTime.DaysInMonth(year, m))))];

    private sealed class FakeBindings(IReadOnlyList<BoundDocumentPeriod> rows, bool fail = false) : ICalculationBindingStore
    {
        public (DateOnly From, DateOnly? Before) Asked { get; private set; }

        public Task<IReadOnlyList<BoundDocumentPeriod>> ListBoundDocumentPeriodsAsync(
            int methodologyId, DateOnly endFrom, DateOnly? endBefore, CancellationToken ct)
        {
            if (fail)
            {
                throw new InvalidOperationException("store down");
            }

            Asked = (endFrom, endBefore);

            // The real store filters by the bounds in SQL; the fake returns everything to prove the exact VersionOn filter.
            return Task.FromResult(rows);
        }

        public Task<Domain.Entities.Configuration.CalculationBinding?> FindAsync(int columnDefId, int methodologyId, string outputCode, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Domain.Entities.Configuration.CalculationBinding>> ListAsync(int methodologyId, CancellationToken ct) => throw new NotSupportedException();
        public Task<BoundColumnRef?> FindColumnAsync(int columnDefId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<int, string>> ListBoundColumnCodesAsync(int methodologyId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<BindingFact>> ListBindingFactsAsync(int methodologyId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<TableMonthLink>> ListOutputMonthLinksAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyCollection<string> outputCodes, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<BoundTable>> ListBoundTablesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<BoundTemplateVersion>> ListCurrentTemplateVersionsAsync(IReadOnlyCollection<int> templateIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> ListColumnCodesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<int>> ListLiveTableDefIdsAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, string>> ListLookupRegistryCodesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlySet<int>> ListBoundColumnIdsAsync(int templateVersionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<UnpublishedMethodologyBinding>> ListBindingsToUnpublishedMethodologiesAsync(int templateVersionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, byte?>> ListOutputScalesAsync(int methodologyId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<int, BoundTableName>> ListTableNamesAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<int>> ListLookupRegistryIdsAsync(int methodologyId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListLookupRegistryIdsForMethodologiesAsync(IReadOnlyCollection<int> methodologyIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte?>>> ListOutputScalesForMethodologiesAsync(IReadOnlyCollection<int> methodologyIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ActiveColumnBinding>> ListActiveBindingsAsync(int templateVersionId, CancellationToken ct) => throw new NotSupportedException();
        public void Add(Domain.Entities.Configuration.CalculationBinding binding) => throw new NotSupportedException();
    }

    private sealed class FakeTrigger : ICalculationTrigger
    {
        private readonly List<CalculationTarget> _requested = [];

        public List<(long DocumentId, int Year, int[] Periods)> Jobs { get; } = [];

        /// <summary>Periods the trigger does not queue (closed period, approved sheet).</summary>
        public int[] Refused { get; init; } = [];

        public int[] Periods(long documentId)
            => [.. _requested.Where(t => t.DocumentId == documentId).Select(t => t.PeriodKey.Value).Order()];

        public Task<string?> RequestAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
            => throw new InvalidOperationException("per-period enqueue is not used: one job per document and year");

        public Task<IReadOnlyList<CalculationTarget>> FilterRecalculableAsync(
            IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SourceCascadeEnqueued> RequestSourceCascadeAsync(
            long documentId, int year, IReadOnlyCollection<int> periodKeys, int sourceHop, CascadeOrigins origins, CancellationToken ct)
        {
            // A chain that already runs has read the old version: without this mark it could close the cascade.
            Assert.Equal(CascadeOrigins.SettingsChanged, origins);
            Assert.Equal(1, sourceHop);
            if (documentId == FailingDocument)
            {
                throw new InvalidOperationException("enqueue failed");
            }

            var periods = periodKeys.Order().ToArray();
            Jobs.Add((documentId, year, periods));
            _requested.AddRange(periods.Select(p => new CalculationTarget(documentId, new PeriodKey(p))));
            return Task.FromResult(new SourceCascadeEnqueued($"job-{documentId}-{year}", [.. periods.Except(Refused)]));
        }
    }
}
