using System.Net.Http.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A person changes the state of a month at a chosen moment of the run of the year.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>The moment of the run of the first month.</summary>
    public enum Moment
    {
        /// <summary>Everything is worked out, the states are read again after this.</summary>
        BeforeTheLocks,

        /// <summary>The sheets are held and their states are read; the switch comes next.</summary>
        AfterTheStatesAreRead,
    }

    /// <summary>
    /// March is reopened while the run that still keeps its number is about to switch. The reopening commits a recalculation of the first month
    /// with itself, so the number of today comes without anybody's help, and nothing is named as held any more.
    /// </summary>
    [Theory]
    [InlineData(Moment.BeforeTheLocks)]
    [InlineData(Moment.AfterTheStatesAreRead)]
    public async Task A_month_reopened_during_the_switch_gets_the_number_of_today(Moment moment)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var once = new Once(moment);
        using var app = Boot(services => once.Into(services, w));
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RunYearAsync(app, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);

        once.Do(async () =>
        {
            using var reopened = await approver.PostAsJsonAsync(
                Uri(w, "reopen"), new { sheetDefId = w.Doc.SheetDefId, periodKey = Period(3), reason = "correction" });
            await AssertOkAsync(app, "reopen", reopened);
        });
        await PatchMayAsync(app, writer, w, 30m);
        await RunYearAsync(app, w);

        await once.Done;
        Assert.Equal((60m, 60m), (await ShownAsync(writer, w, 3), await ShownAsync(writer, w, 5)));
        Assert.Empty(await HeldAsync(writer, w));
    }

    /// <summary>
    /// The opposite: from the reading of the states to the switch nobody can approve March. An approval takes the sheet alone
    /// (<see cref="ISheetEditGate.EnterSubmitAsync"/>), and the run shares it until its transaction ends.
    /// </summary>
    [Fact]
    public async Task No_month_can_be_approved_between_the_reading_of_the_states_and_the_switch()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        var once = new Once(Moment.AfterTheStatesAreRead);
        using var app = Boot(services => once.Into(services, w));
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RunYearAsync(app, w);
        await SubmitMarchAsync(app, writer, w);

        Exception? refused = null;
        once.Do(async () =>
        {
            await using var db = w.Builder.CreateContext();
            await using var approval = await db.Database.BeginTransactionAsync();
            refused = await Record.ExceptionAsync(() => new SheetEditGate(db, new SheetEditGatePolicy(TimeSpan.FromSeconds(1)))
                .EnterSubmitAsync(w.Doc.DocumentId, w.Doc.SheetDefId, new PeriodKey(Period(3)), CancellationToken.None));
            await approval.RollbackAsync();
        });
        await PatchMayAsync(app, writer, w, 30m);
        await RunYearAsync(app, w);

        await once.Done;
        Assert.IsType<ConcurrencyConflictException>(refused);
        Assert.Equal(60m, await ShownAsync(writer, w, 3));

        await ApproveMarchAsync(app, approver, w);
        await PatchMayAsync(app, writer, w, 50m);
        await RunYearAsync(app, w);
        Assert.Equal(60m, await ShownAsync(writer, w, 3));
    }

    /// <summary>Does something one time, at the chosen moment of the run of January.</summary>
    private sealed class Once(Moment at)
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<Task>? _action;

        public Task Done => _done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void Do(Func<Task> action) => Volatile.Write(ref _action, action);

        public void Into(IServiceCollection services, World w)
        {
            services.AddScoped<ICalculationRunner>(sp => new MeanwhileRunner(
                sp.GetRequiredService<CalculationOrchestrator>(),
                (document, period) => document == w.Doc.DocumentId && period == Period(1)
                    ? ReachedAsync(Moment.BeforeTheLocks)
                    : Task.CompletedTask));
            var gate = services.Last(d => d.ServiceType == typeof(ISheetEditGate));
            services.AddScoped<ISheetEditGate>(sp => new GateOfRun(
                gate.ImplementationFactory is { } factory
                    ? (ISheetEditGate)factory(sp)
                    : (ISheetEditGate)ActivatorUtilities.CreateInstance(sp, gate.ImplementationType!),
                document => document == w.Doc.DocumentId ? ReachedAsync(Moment.AfterTheStatesAreRead) : Task.CompletedTask));
        }

        private async Task ReachedAsync(Moment reached)
        {
            if (reached != at || Interlocked.Exchange(ref _action, null) is not { } action)
            {
                return;
            }

            try
            {
                await action();
                _done.SetResult();
            }
            catch (Exception error)
            {
                _done.SetException(error);
            }
        }
    }

    /// <summary>The gate of the product; only the run of the year takes the sheets of all months in this one call.</summary>
    private sealed class GateOfRun(ISheetEditGate inner, Func<long, Task> statesRead) : ISheetEditGate
    {
        public async Task<IReadOnlyList<DocumentStatus>> EnterSheetsWaitingForFirstAsync(
            long documentId, IReadOnlyList<SheetPeriod> sheets, bool holdsAny, CancellationToken ct)
        {
            var states = await inner.EnterSheetsWaitingForFirstAsync(documentId, sheets, holdsAny, ct);
            await statesRead(documentId);
            return states;
        }

        public Task<DocumentStatus> EnterEditAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
            => inner.EnterEditAsync(documentId, sheetDefId, periodKey, ct);

        public Task<DocumentStatus> EnterEditNoWaitAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
            => inner.EnterEditNoWaitAsync(documentId, sheetDefId, periodKey, ct);

        public Task EnterSubmitAsync(long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
            => inner.EnterSubmitAsync(documentId, sheetDefId, periodKey, ct);

        public Task<int?> EnterStructureAsync(long documentId, bool exclusive, CancellationToken ct)
            => inner.EnterStructureAsync(documentId, exclusive, ct);

        public Task EnterHeaderAsync(long documentId, bool exclusive, CancellationToken ct)
            => inner.EnterHeaderAsync(documentId, exclusive, ct);
    }
}
