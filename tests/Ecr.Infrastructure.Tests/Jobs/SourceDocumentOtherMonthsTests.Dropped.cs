// tests/Ecr.Infrastructure.Tests/Jobs/SourceDocumentOtherMonthsTests.Dropped.cs
using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F247: a calculation takes a number of another month off a page: its binding was removed, or the new version of the methodology does not work it
/// out. After the calculation the page does not hold that month any more, and the documents that have read it must be told all the same.
/// </summary>
public sealed partial class SourceDocumentOtherMonthsTests
{
    /// <summary>When the numbers of the page were calculated: before everything the test does.</summary>
    private static readonly DateTime Calculated = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// The page of January has a result for January and one for October. The binding was removed while the month was closed; the month is opened,
    /// and the calculation that the opening asks for gives no result.
    /// </summary>
    /// <remarks>MUTATION: do not hand over the replaced runs in <c>RecalculationJob</c> - red: January only.</remarks>
    [Fact]
    [Trait("Finding", "F247")]
    public async Task An_opened_month_that_loses_its_number_of_October_tells_October()
    {
        var source = await SourceAsync();
        var (methodology, version) = await MethodologyAsync();
        await RunAsync(source, version, current: true, (0, 1), (0, 10));
        await RemovedBindingAsync(source, methodology);

        await using (var host = NewHost())
        {
            var service = new UnlockedMonthRecalculation(
                host.Db, Trigger(host), Scheduler(host), Substitute.For<IRecalcOutbox>(), new TestClock(Now));
            await using var transaction = await host.Db.Database.BeginTransactionAsync();
            _ = await service.MarkAsync(
                new UnlockedMonths(source.ProjectId, source.DocumentId, [source.PeriodKey.Value]), CancellationToken.None);
            await transaction.CommitAsync();
        }

        await CalculateWithResultsAsync(source);

        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>The binding is removed, or a methodology is published, while the month is open: the calculation comes as a cascade of the year.</summary>
    /// <remarks>MUTATION: as above; the steps of a chain share the list of the replaced runs.</remarks>
    [Fact]
    [Trait("Finding", "F247")]
    public async Task A_changed_setting_that_takes_the_number_of_October_tells_October()
    {
        var source = await SourceAsync();
        var (_, version) = await MethodologyAsync();
        await RunAsync(source, version, current: true, (0, 1), (0, 10));
        await using (var host = NewHost())
        {
            _ = await Trigger(host).RequestSourceCascadeAsync(
                source.DocumentId, source.PeriodKey.Year, [source.PeriodKey.Value], 1, CascadeOrigins.SettingsChanged, CancellationToken.None);
        }

        await CalculateWithResultsAsync(source);

        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>
    /// A person changes January before the calculation after the setting has run: the edit says January only, and its calculation is the one that
    /// takes the number of October away. The later calculation finds nothing to compare with, so this one has to tell October.
    /// </summary>
    /// <remarks>MUTATION: ask only for the pages whose months are not known - red: January only.</remarks>
    [Fact]
    [Trait("Finding", "F247")]
    public async Task An_edit_of_January_whose_calculation_takes_the_number_of_October_tells_October()
    {
        var source = await SourceAsync();
        var (_, version) = await MethodologyAsync();
        await RunAsync(source, version, current: true, (0, 1), (0, 10));
        await EditAsync(source, [source.MonthColumnDefIds[0]]);

        await CalculateWithResultsAsync(source);

        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>The page had a number of its own month only: nobody else is told when it goes.</summary>
    [Fact]
    [Trait("Finding", "F247")]
    public async Task A_page_that_loses_its_own_month_only_tells_that_month()
    {
        var source = await SourceAsync();
        var (_, version) = await MethodologyAsync();
        await RunAsync(source, version, current: true, (0, 1));
        await EditAsync(source, [source.MonthColumnDefIds[0]]);

        await CalculateWithResultsAsync(source);

        Assert.Equal(January, await ToldMonthsAsync(source));
    }

    /// <summary>
    /// The page still has October in one row and has lost it in another; March stays as it was. October is told, March is not: the edit has changed
    /// nothing there. A run of another document says nothing about this page.
    /// </summary>
    /// <remarks>MUTATION: leave the row out of the comparison in <c>DroppedMonthsAsync</c> - red: January only; no comparison at all - red with March.</remarks>
    [Fact]
    [Trait("Finding", "F247")]
    public async Task Only_a_month_with_a_lost_number_is_told_beside_the_known_ones()
    {
        var source = await SourceAsync();
        var (_, version) = await MethodologyAsync();
        var old = await RunAsync(source, version, current: false, (0, 1), (0, 3), (0, 10), (1, 10));
        _ = await RunAsync(source, version, current: true, (0, 1), (0, 3), (0, 10));

        await using (var host = NewHost())
        {
            await new SourceDocumentChangeHook(host.Db, Scheduler(host)).OnSucceededAsync(
                new ChangedPeriodsDictionary
                {
                    [source.DocumentId] = [source.PeriodKey.Value],
                    SourceMonths = new Dictionary<int, IReadOnlySet<int>> { [source.PeriodKey.Value] = January.ToHashSet() },
                    ReplacedRuns =
                    [
                        new SupersededRun(old, source.PeriodKey.Value, source.DocumentId),
                        new SupersededRun(old, source.PeriodKey.Value, source.DocumentId + 1),
                    ],
                },
                0,
                CancellationToken.None);
        }

        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>
    /// The new run is in use already, and the calculation stops before it tells the readers: an error of the database, or the job is cancelled, also
    /// when the hook has begun. The next attempt replaces a run that has no results, so it cannot tell October any more.
    /// </summary>
    /// <remarks>MUTATION: leave out <c>TellAfterInterruptionAsync</c> in one of the three <c>catch</c> blocks of <c>RecalculationJob</c> - its row is red.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Finding", "F247")]
    public async Task A_calculation_interrupted_after_the_new_run_is_in_use_tells_October(bool cancelled, bool inHook)
    {
        var source = await SourceAsync();
        var (_, version) = await MethodologyAsync();
        await RunAsync(source, version, current: true, (0, 1), (0, 10));
        await EditAsync(source, [source.MonthColumnDefIds[0]]);

        using var stop = new CancellationTokenSource();
        var interrupted = new InterruptedAfterSwitch(cancelled ? stop : null);
        Assert.NotNull(await Record.ExceptionAsync(
            () => CalculateWithResultsAsync(source, inHook ? null : interrupted, inHook ? stop : null, stop.Token)));
        Assert.True(inHook ? stop.IsCancellationRequested : interrupted.Reached, "precondition: the calculation got past the switch");

        await CalculateWithResultsAsync(source);

        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>Stops the calculation at its first command after the switch of the runs.</summary>
    private sealed class InterruptedAfterSwitch(CancellationTokenSource? stop) : DbCommandInterceptor
    {
        public bool Reached { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("SET CellChangeWatermark", StringComparison.Ordinal))
            {
                return ValueTask.FromResult(result);
            }

            Reached = true;
            stop?.Cancel();
            throw stop is null ? new InvalidOperationException("The database does not answer.") : new OperationCanceledException(stop.Token);
        }
    }

    /// <summary>The job is cancelled when the hook begins: its first command is refused.</summary>
    private sealed class CancelledInHook(IRecalculationCompletionHook hook, CancellationTokenSource stop) : IRecalculationCompletionHook
    {
        public bool QueueingFailed => hook.QueueingFailed;

        public async Task OnSucceededAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, int sourceHop, CancellationToken ct)
        {
            await stop.CancelAsync();
            await hook.OnSucceededAsync(periodsByDocument, sourceHop, ct);
        }

        public Task OnCellsEditedAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct)
            => hook.OnCellsEditedAsync(periodsByDocument, ct);
    }

    /// <summary>The own calculation with the real store of results: the new run has none, and the old one goes out of use.</summary>
    private async Task CalculateWithResultsAsync(
        TestDocument source, IInterceptor? interceptor = null, CancellationTokenSource? stopInHook = null, CancellationToken ct = default)
    {
        var row = Assert.Single(await OwnAsync(source));
        await using var host = interceptor is null ? NewHost() : new Host(Sql.CreateContext(interceptor));
        var clock = new TestClock(Now);
        var runs = new RunCalculationHandler(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), new CalculationResultStore(host.Db, clock),
            Substitute.For<IBackgroundJobScheduler>(), new UnitOfWork(host.Db), Substitute.For<IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(), clock);
        IRecalculationCompletionHook hook = new SourceDocumentChangeHook(host.Db, Scheduler(host));
        if (stopInHook is not null)
        {
            hook = new CancelledInHook(hook, stopInHook);
        }

        await SourceImpactCascadeParityTests.NewJob(host.Db, hook, runs)
            .ExecuteAsync(
                JsonSerializer.Deserialize<RecalculationRequest>(row.Payload!, JsonSerializerOptions.Web)!,
                Substitute.For<IJobProgress>(),
                ct);

        await using var db = Sql.CreateContext();
        var current = await db.CalculationRuns.AsNoTracking()
            .SingleAsync(r => r.DocumentId == source.DocumentId && r.Status == CalculationRun.CurrentStatus, ct);
        Assert.True(current.StartedAt > Calculated, "precondition: the calculation has replaced the old run");
    }

    private async Task<(int Methodology, int Version)> MethodologyAsync()
    {
        await using var db = Sql.CreateContext();
        var methodology = new Methodology(
            EcrCode.Create($"F247_{Guid.NewGuid().ToString("N")[..8]}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Module, 1, Calculated.AddDays(-1), MethodologyEngine.Script);
        version.SetScript("rows from T1; var a = 1; output O1 : t = a;", [1]);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        return (methodology.Id, version.Id);
    }

    /// <summary>A run of the page with results: the row and the month of each.</summary>
    private async Task<long> RunAsync(TestDocument source, int version, bool current, params (int Row, int Month)[] results)
    {
        await using var db = Sql.CreateContext();
        var run = new CalculationRun(source.ProjectId, source.PeriodKey.Value, triggeredByUserId: null, Calculated, source.DocumentId);
        run.Complete("Succeeded", Calculated.AddMinutes(1), """{"inputsScope":"doc"}""", errorMessage: null);
        run.MakeCurrent();
        if (!current)
        {
            run.Supersede();
        }

        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();

        var codes = await db.ColumnDefs.Where(c => c.TableDefId == source.TableDefId && c.IsMonthColumn)
            .ToDictionaryAsync(c => (int)c.MonthNumber!, c => c.Code);
        var keys = await db.TableRows.Where(r => r.TableInstanceId == source.TableInstanceId).ToDictionaryAsync(r => r.Id, r => r.RowKeyValue);
        var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await new CalculationResultStore(db, new TestClock(Calculated)).WriteResultsAsync(
            run.Id,
            [
                .. results.Select(r => new CalculationOutput(
                    source.DocumentId, keys[source.RowIds[r.Row]], [new CalculationOutputValue(version, null, codes[r.Month], 1m, unit)], [],
                    TableInstanceId: source.TableInstanceId)),
            ],
            CancellationToken.None);
        await db.SaveChangesAsync();
        return run.Id;
    }

    /// <summary>The binding of the page's table is switched off after the page was calculated, and nothing was calculated then.</summary>
    private async Task RemovedBindingAsync(TestDocument source, int methodology)
    {
        await using var db = Sql.CreateContext();
        var binding = new CalculationBinding(source.TableDefId, source.ColumnDefIds[2], methodology, "tons", "{}");
        db.CalculationBindings.Add(binding);
        await db.SaveChangesAsync();
        await ExecAsync($"UPDATE cfg.CalculationBinding SET IsActive = 0 WHERE Id = {binding.Id}");
        var change = """{"publishedMethodology":true}""";
        await ExecAsync($"""
            INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, NewJson, ChangedByUserId)
            VALUES ({Calculated.AddHours(1)}, {source.TemplateVersionId}, {CalculationBindingChange.BindingEntityType}, {binding.Id}, 0,
                    N'Update', {change}, 1)
            """);
    }
}
