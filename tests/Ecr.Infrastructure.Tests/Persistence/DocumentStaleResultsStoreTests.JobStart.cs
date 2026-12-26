// tests/Ecr.Infrastructure.Tests/Persistence/DocumentStaleResultsStoreTests.JobStart.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The mark "out of date" compares the moment of an edit with the start of a run, and two programs write them: the API stamps the edit, the
/// recalculation job the start. Here both are written by the real code (<see cref="UnitOfWork"/>, <see cref="AuditWriter"/>,
/// <see cref="RecalculationJob"/>), each with the clock of its own machine.
/// </summary>
/// <remarks>
/// The edits are made after the run has read its inputs, so its numbers do not have them: without a mark the month stays wrong and nobody
/// is told.
/// </remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    /// <summary>The machine of the job is two seconds ahead: an edit a second after the start is stamped before it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-mark-order")]
    public async Task Edit_after_the_start_marks_the_month_when_the_clock_of_the_job_is_ahead(bool registry)
    {
        var month = await JobMonthAsync();
        var ofApi = new TestClock(Now);
        var ofJob = new TestClock(Now.AddSeconds(2));
        var api = ProgramClock(ofApi, database: Now);
        var job = ProgramClock(ofJob, database: Now);

        await RunJobAsync(month, job);
        Assert.False(await IsMarkedAsync(month));

        ofApi.Advance(TimeSpan.FromSeconds(1));
        ofJob.Advance(TimeSpan.FromSeconds(1));
        await EditInputAsync(month, registry, api);
        Assert.True(await IsMarkedAsync(month), "The run did not see the edit, and the month has no mark.");

        ofJob.Advance(TimeSpan.FromSeconds(1));
        await RunJobAsync(month, job);
        Assert.False(await IsMarkedAsync(month));
    }

    /// <summary>The machine of the job is two seconds behind: a run that has read the edit must still take the mark away.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-mark-order")]
    public async Task Run_after_the_edit_clears_the_mark_when_the_clock_of_the_job_is_behind(bool registry)
    {
        var month = await JobMonthAsync();
        var ofApi = new TestClock(Now);
        var ofJob = new TestClock(Now.AddSeconds(-2));
        var api = ProgramClock(ofApi, database: Now);
        var job = ProgramClock(ofJob, database: Now);

        await RunJobAsync(month, job);
        ofApi.Advance(TimeSpan.FromSeconds(1));
        await EditInputAsync(month, registry, api);
        Assert.True(await IsMarkedAsync(month));

        ofJob.Advance(TimeSpan.FromSeconds(2));
        await RunJobAsync(month, job);
        Assert.False(await IsMarkedAsync(month), "The run has read the edit, and the month is still marked.");
    }

    /// <summary>
    /// Both moments are stored in whole milliseconds. An edit in the millisecond of the start may have come after it, so it marks the month
    /// (a cell by the journal, a registry by its moment, <c>JournalOrder</c>); one run later the mark is gone and stays away.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-mark-order")]
    public async Task Edit_in_the_millisecond_of_the_start_marks_the_month_until_the_next_run(bool registry)
    {
        var month = await JobMonthAsync();
        var clock = new TestClock(Now.AddTicks(2_000));

        await RunJobAsync(month, clock);
        clock.Advance(TimeSpan.FromTicks(2_000));
        await EditInputAsync(month, registry, clock);
        Assert.True(await IsMarkedAsync(month), "The edit came after the start in the same millisecond, and the month has no mark.");

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await RunJobAsync(month, clock);
        Assert.False(await IsMarkedAsync(month));

        clock.Advance(TimeSpan.FromDays(1));
        await RunJobAsync(month, clock);
        Assert.False(await IsMarkedAsync(month));
    }

    /// <summary>A guard, green without the repair too: an edit a millisecond before the start is in the numbers and marks nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-mark-order")]
    public async Task Edit_a_millisecond_before_the_start_leaves_a_quiet_month(bool registry)
    {
        var month = await JobMonthAsync();
        var clock = new TestClock(Now);

        await EditInputAsync(month, registry, clock);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await RunJobAsync(month, clock);

        Assert.False(await IsMarkedAsync(month));
    }

    /// <summary>
    /// A change of the settings of a table asks for the runs that overlap it. The run that started at the very same moment is stored cut
    /// down to its millisecond and must still be found.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-mark-order")]
    public async Task Run_started_at_the_moment_of_a_change_of_the_settings_overlaps_it()
    {
        var month = await JobMonthAsync();
        var clock = new TestClock(Now.AddTicks(9_000));
        await RunJobAsync(month, clock);

        await using var db = month.Builder.CreateContext();
        var store = new BindingMonthStore(db);
        Assert.True(await store.RunOverlapsAsync([month.Chain.TableDefId], clock.UtcNow, alsoRunning: false, CancellationToken.None));
        Assert.False(
            await store.RunOverlapsAsync([month.Chain.TableDefId], clock.UtcNow.AddMilliseconds(2), alsoRunning: false, CancellationToken.None));
    }

    /// <summary>The clock a program works with on a machine that shows <paramref name="machine"/>.</summary>
    /// <param name="machine">Clock of the machine.</param>
    /// <param name="database">What the database shows at the same moment.</param>
    private static DatabaseClock ProgramClock(TestClock machine, DateTime database)
    {
        var clock = new DatabaseClock(machine);
        Assert.True(clock.Observe([new DatabaseClockSample(machine.UtcNow, database, machine.UtcNow)]));
        return clock;
    }

    /// <summary>A document with one bound methodology that reads a registry.</summary>
    private async Task<JobMonth> JobMonthAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();

        var version = await BoundVersionAsync(db, chain, "tons");
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var registry = new RegistryDef(EcrCode.Create($"JS{tag}"), Name("Registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync(CancellationToken.None);
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.VersionId, "F1", registry.Id, "X"));
        await db.SaveChangesAsync(CancellationToken.None);

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync(CancellationToken.None);
        return new JobMonth(builder, chain, version.VersionId, unitId, registry.Id);
    }

    /// <summary>One recalculation of the month. It must end as the current run, or the test would look at the one before it.</summary>
    private static async Task RunJobAsync(JobMonth month, IClock clock)
    {
        var chain = month.Chain;
        await using var db = month.Builder.CreateContext();
        var before = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == chain.DocumentId).MaxAsync(r => (long?)r.Id, CancellationToken.None) ?? 0;

        var runs = new RunCalculationHandler(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            clock);
        var job = new RecalculationJob(db, new OneNumberRunner(month, clock), runs, NoFormulas(), clock);
        await job.ExecuteAsync(
            new RecalculationRequest(chain.ProjectId, chain.DocumentId, chain.PeriodKey.Value, TriggeredByUserId: 1),
            new SilentProgress(),
            CancellationToken.None);

        var current = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == chain.DocumentId && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.Id)
            .ToListAsync(CancellationToken.None);
        Assert.True(Assert.Single(current) > before);
    }

    /// <summary>An edit of an entry of the registry, or of a cell of the document, stamped as the API does it.</summary>
    private static async Task EditInputAsync(JobMonth month, bool registry, IClock clock)
    {
        await using var db = month.Builder.CreateContext();
        if (!registry)
        {
            await new AuditWriter(db).WriteCellChangesAsync(
                [
                    new CellChangeRecord(
                        clock.UtcNow, new CellAddress(month.Chain.PeriodKey, month.Chain.RowIds[0], month.Chain.ColumnDefIds[0]),
                        month.Chain.DocumentId, "R1", "1", "2", ChangedByUserId: 1, "UserEdit", IsLateEdit: false, CorrelationId: null),
                ],
                CancellationToken.None);
            return;
        }

        var work = new UnitOfWork(db, clock);
        var definition = await db.RegistryDefs.SingleAsync(d => d.Id == month.RegistryId, CancellationToken.None);
        await work.ExecuteInTransactionAsync(
            async token =>
            {
                definition.BumpDataRevision();
                await work.SaveChangesAsync(token);
            },
            CancellationToken.None);
    }

    /// <summary>What the list, the card and the panel of the calculation say; they must agree.</summary>
    private static async Task<bool> IsMarkedAsync(JobMonth month)
    {
        var (document, period) = (month.Chain.DocumentId, month.Chain.PeriodKey.Value);
        await using var db = month.Builder.CreateContext();
        var card = (await CardAsync(db, month.Chain, period)).ResultsStale;
        Assert.NotNull(card);
        var marked = card.Value;
        Assert.Equal(marked, await StaleResultsQuery.Documents(db, period).AnyAsync(r => r.DocumentId == document, CancellationToken.None));
        Assert.Equal(
            marked,
            (await new MethodologyStore(db).GetCalculationFreshnessAsync(document, period, null, CancellationToken.None)).IsStale);
        return marked;
    }

    /// <summary>The template has no formulas: only the methodology gives numbers.</summary>
    private static RecalculationService NoFormulas()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new RecalculationService(
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            new TestClock(Now),
            Substitute.For<IUnitOfWork>(),
            Substitute.For<ISheetEditGate>());
    }

    private sealed record JobMonth(TestDocumentBuilder Builder, TestDocument Chain, int VersionId, int UnitId, int RegistryId);

    /// <summary>The methodology: one number of the document, written by the real store.</summary>
    private sealed class OneNumberRunner(JobMonth month, IClock clock) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            if (bindings.Count == 0)
            {
                return new ModuleProfile();
            }

            await using var db = month.Builder.CreateContext();
            await new CalculationResultStore(db, clock).WriteResultsAsync(
                calculationRunId,
                [new CalculationOutput(documentId, "R-1", [new CalculationOutputValue(month.VersionId, null, "tons", 1m, month.UnitId)], [])],
                ct);
            await db.SaveChangesAsync(ct);
            return new ModuleProfile();
        }
    }

    private sealed class SilentProgress : IJobProgress
    {
        public Task ReportAsync(int percent, string? message, CancellationToken ct) => Task.CompletedTask;
    }
}
