// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.ForeignData.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// PR5 AC-5 (hard DoD from review #1354): a whole-document press keeps ONE job cache for all months, so the source stamp
/// (HSE400 composition, <see cref="SourceDocumentCompositionReader"/>) taken in the first month would serve every later month. A source
/// write in the middle of the chain enqueues the consumer's auto recalculation; the chain parks it (its month is covered) and
/// must then read the source again — otherwise the parked job is closed as done and the new source value never arrives.
/// </summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>Months after the source write show the new value, in the same claim, and the covered auto job is closed.</summary>
    /// <remarks>
    /// MUTATION (run 21.12, recorded in the card): <c>CalculationJobCache.Current?.ForgetForeignData()</c> in
    /// <c>RecalculationJob.ParkAsync</c> removed — red: months 2026-03…06 keep 0.51 (the stamp of generation 0 is reused,
    /// the composition cache returns the old rows) while the auto job is settled by the chain.
    /// </remarks>
    [Fact]
    public async Task Запис_джерела_посеред_ланцюга_з_авто_задачею_видно_пізнішим_місяцям()
    {
        var (builder, document) = await ArrangeAsync();
        var source = await builder.BuildAsync(periodKey: 202601, columnCount: 1, rowCount: 1, monthColumns: 1);
        string templateCode;
        await using (var db = builder.CreateContext())
        {
            templateCode = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        }

        await WriteSourceAsync(builder, source, 0.51m);

        var composition = new SourceDocumentCompositionCache();
        string? autoJob = null;
        _runnerFactory = at => new CompositionRunner(
            builder, _methodologyVersionId, _unitId, at, templateCode, source.ProjectId, composition,
            async period =>
            {
                if (period != 202602 || autoJob is not null)
                {
                    return;
                }

                // The source is written while the chain runs; its edit hook queues the consumer's auto recalculation of a
                // later month (the shape CalculationTrigger enqueues).
                await WriteSourceAsync(builder, source, 0.52m);
                await using var host = NewHost();
                autoJob = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                    CalculationTrigger.AutoTargetOf(document.DocumentId, new PeriodKey(202603)),
                    new { document.DocumentId, PeriodKey = 202603 },
                    CancellationToken.None);
            });
        _stepBudget = 600_000;

        var claims = new List<List<int>>();
        await using (var host = NewHost())
        {
            await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
                PressPayload(document, 202601, full: true), CancellationToken.None, Presser);
            List<int> steps;
            while (await StepAsync(builder, host, Press, steps = [], null))
            {
                claims.Add(steps);
            }
        }

        Assert.NotNull(autoJob);

        // The chain covered the auto job: one claim, and the job is no longer waiting.
        Assert.Equal(Months, claims[0]);
        Assert.Single(claims);
        Assert.NotEqual("Queued", (await RowAsync(autoJob!))!.State);

        var values = await CurrentValuesAsync(builder, document.DocumentId);
        Assert.Equal(
            [(202601, 0.51m), (202602, 0.51m), (202603, 0.52m), (202604, 0.52m), (202605, 0.52m), (202606, 0.52m)],
            values);
    }

    /// <summary>
    /// The same scene with the source-state fingerprint (<c>CalculationRun.SourceStateJson</c>): the month whose step parked the auto
    /// job records the source state it calculated with. A later press then sees the change as already seen - only the screen month.
    /// </summary>
    /// <remarks>
    /// Defect found by this test (21.12, row 600000 red, row 0 green): the press memo of source states (PR5) was taken before the step parked the job, so the month
    /// recorded the state of the first month - the next press woke it again and its Issues showed a source change already calculated.
    /// </remarks>
    /// <param name="stepBudget">0 - one month per claim (before PR5, the control row); otherwise the in-place chain of PR5.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(600_000)]
    public async Task Місяць_що_запаркував_авто_задачу_записує_новий_стан_джерела(int stepBudget)
    {
        var (builder, document, sources) = await SeenSourceAsync();
        var source = sources[0];
        var pressAt = SeenSource.AddMinutes(5);
        string? autoJob = null;
        _runnerFactory = at => new AfterRunRunner(
            new WritingRunner(builder, _methodologyVersionId, _unitId, at),
            async period =>
            {
                if (period != 202602 || autoJob is not null)
                {
                    return;
                }

                await TouchRowAsync(source);
                await CellChangeAsync(source, 202603, source.MonthColumnDefIds[2], CellChangeOrigins.UserEdit, pressAt);
                await using var host = NewHost();
                autoJob = await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
                    CalculationTrigger.AutoTargetOf(document.DocumentId, new PeriodKey(202603)),
                    new { document.DocumentId, PeriodKey = 202603 },
                    CancellationToken.None);
            });
        _stepBudget = stepBudget;

        var press = await PressAsync(builder, document, screen: 202601, pressAt, full: true);
        Assert.NotNull(autoJob);
        Assert.Equal(Months, press.Steps);
        Assert.NotEqual("Queued", (await RowAsync(autoJob!))!.State);

        _runnerFactory = null;
        var next = await PressAsync(builder, document, screen: 202601, SeenSource.AddMinutes(10));

        Assert.Equal([202601], next.Steps);
    }

    /// <summary>The value of output "tons" of the current run of each month of the document.</summary>
    private static async Task<List<(int Period, decimal Value)>> CurrentValuesAsync(TestDocumentBuilder builder, long documentId)
    {
        await using var db = builder.CreateContext();
        var store = new CalculationResultStore(db, new TestClock(Press));
        var values = new List<(int, decimal)>();
        foreach (var month in Months)
        {
            var rows = await store.ReadCurrentAsync(documentId, month, CancellationToken.None);
            values.Add((month, rows.Single(r => r.OutputCode == "tons").Value));
        }

        return values;
    }

    /// <summary>The ordinary cell write of the source (the row version grows, as on every edit).</summary>
    private static async Task WriteSourceAsync(TestDocumentBuilder builder, TestDocument source, decimal value)
    {
        await using var db = builder.CreateContext();
        var store = new NormalizedCellStore(db, new ArchiveAwareCellReader(db));
        await store.ApplyAsync(
            new CellChangeSet(
                source.TableInstanceId,
                [new CellRecord(new CellAddress(source.PeriodKey, source.RowIds[0], source.MonthColumnDefIds[0]), source.TableDefId,
                    new CellValueData { ValueNumeric = value })],
                [],
                [source.RowIds[0]],
                ChangedByUserId: 1,
                IsLateEdit: false),
            CancellationToken.None);
    }

    /// <summary>Runs <paramref name="inner"/>, then <paramref name="afterRun"/> with the month.</summary>
    private sealed class AfterRunRunner(ICalculationRunner inner, Func<int, Task> afterRun) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            var profile = await inner.RunAsync(calculationRunId, documentId, periodKey, bindings, progress, ct);
            await afterRun(periodKey.Value);
            return profile;
        }
    }

    /// <summary>
    /// Orchestrator stand-in that reads the source composition through the production reader (job cache, process cache) and
    /// writes its value as the month's result; <paramref name="afterRun"/> runs after the month is written.
    /// </summary>
    private sealed class CompositionRunner(
        TestDocumentBuilder builder, int methodologyVersionId, int unitId, DateTime at, string templateCode, int sourceProjectId,
        SourceDocumentCompositionCache composition, Func<int, Task> afterRun)
        : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            if (bindings.Count == 0)
            {
                return new ModuleProfile();
            }

            var results = Substitute.For<ICalculationResultStore>();
            results.ReadCurrentAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<CalculationResultRow>>([]));

            await using (var db = builder.CreateContext())
            {
                var read = await new SourceDocumentCompositionReader(db, results, templateCode, composition)
                    .ReadDocumentsAsync(approvedOnly: false, ct, sourceProjectId);
                var value = read.Rows.Single().Value;

                var store = new CalculationResultStore(db, new TestClock(at));
                await store.WriteResultsAsync(
                    calculationRunId,
                    [new CalculationOutput(documentId, "R-1", [new CalculationOutputValue(methodologyVersionId, null, "tons", value, unitId)], [])],
                    ct);
                await db.SaveChangesAsync(ct);
            }

            await afterRun(periodKey.Value);
            return new ModuleProfile();
        }
    }
}
