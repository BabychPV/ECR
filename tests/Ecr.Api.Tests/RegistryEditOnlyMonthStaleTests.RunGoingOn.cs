// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.RunGoingOn.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The mark of a changed registry is written by a job, some seconds after the change: a run may have begun in between. It has read the changed
/// registry, so its end takes the mark away. A run that began before the change has not, and nothing takes the mark away for it.
/// </summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    /// <summary>What happens around the marking; the registry changes first in all of them unless the name says otherwise.</summary>
    public enum Around
    {
        /// <summary>A run begins, the month is marked, the run ends.</summary>
        RunGoingOn,

        /// <summary>A run has taken its start, but its row is written only after the marking.</summary>
        RunRowAfterTheMark,

        /// <summary>
        /// The run began so soon after the change that the clocks of two machines cannot say which came first: it does not count as later.
        /// </summary>
        RunRightAfterTheChange,

        /// <summary>The run began before the change and ends after the marking.</summary>
        RunBeganBefore,

        /// <summary>The run fails after the marking.</summary>
        RunFails,

        /// <summary>The run is put off after the marking: its row is removed.</summary>
        RunPutOff,

        /// <summary>The registry changes a second time after the run has begun, and only then the month is marked.</summary>
        ChangedAgain,

        /// <summary>The sheet is approved before the change: no run calculates it.</summary>
        Approved,
    }

    [Theory]
    [InlineData(Around.RunGoingOn, false)]
    [InlineData(Around.RunRowAfterTheMark, false)]
    [InlineData(Around.RunRightAfterTheChange, true)]
    [InlineData(Around.RunBeganBefore, true)]
    [InlineData(Around.RunFails, true)]
    [InlineData(Around.RunPutOff, true)]
    [InlineData(Around.ChangedAgain, true)]
    [InlineData(Around.Approved, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task A_run_that_began_after_the_change_takes_the_mark_away_whenever_it_is_written(Around around, bool stale)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
        await ExpectNoRunAsync(s).ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        if (around == Around.Approved)
        {
            var state = new ApprovalState(s.Document.DocumentId, s.Document.SheetDefId, s.PeriodKey);
            state.Submit(1, DateTime.UtcNow);
            state.Approve(1, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(true);
            await Apart().ConfigureAwait(true);
        }

        CalculationRun? run = null;
        if (around == Around.RunBeganBefore)
        {
            run = await BeginAsync().ConfigureAwait(true);
        }

        await BumpRegistryAsync(s).ConfigureAwait(true);
        await Task.Delay(500).ConfigureAwait(true);
        var began = around == Around.RunRightAfterTheChange
            ? (await db.RegistryDefs.AsNoTracking().Where(r => r.Id == s.RegistryId).Select(r => r.DataChangedAt).SingleAsync().ConfigureAwait(true))!.Value.AddMilliseconds(RegistryMonthMarks.ClockMargin)
            : DateTime.UtcNow;
        await Apart().ConfigureAwait(true);
        if (around is not (Around.RunBeganBefore or Around.RunRowAfterTheMark))
        {
            run = await BeginAsync(began).ConfigureAwait(true);
        }

        if (around == Around.ChangedAgain)
        {
            await BumpRegistryAsync(s).ConfigureAwait(true);
            await Apart().ConfigureAwait(true);
        }

        await MarkRegistryMonthsAsync(s).ConfigureAwait(true);
        var marked = await FreshnessAsync(s).ConfigureAwait(true);
        Assert.True(marked.Stale, "no run has ended yet: the month is out of date");

        run ??= await BeginAsync(began).ConfigureAwait(true);
        await Apart().ConfigureAwait(true);
        switch (around)
        {
            case Around.RunPutOff:
                db.CalculationRuns.Remove(run);
                break;
            case Around.RunFails:
                run.Complete("Failed", DateTime.UtcNow, profileJson: null, errorMessage: "test");
                break;
            default:
                run.Complete("Succeeded", DateTime.UtcNow, $$"""{"modules":[],"inputsScope":"{{ModuleProfile.DocumentInputsScope}}"}""", errorMessage: null);
                run.MakeCurrent();
                break;
        }

        await db.SaveChangesAsync().ConfigureAwait(true);

        // A second marking, as after a repeated intent, changes nothing.
        await MarkRegistryMonthsAsync(s).ConfigureAwait(true);
        var freshness = await FreshnessAsync(s).ConfigureAwait(true);
        Assert.True(
            freshness.Stale == stale,
            $"{around}: expected out of date = {stale}, is {freshness.Stale} [{freshness.Registries}]; the run began {run.StartedAt:O}");

        async Task<CalculationRun> BeginAsync(DateTime? at = null)
        {
            var row = new CalculationRun(s.Document.ProjectId, s.PeriodKey, 1, at ?? DateTime.UtcNow, s.Document.DocumentId);
            db.CalculationRuns.Add(row);
            await db.SaveChangesAsync().ConfigureAwait(false);
            await Apart().ConfigureAwait(false);
            return row;
        }

        // The moments are compared in whole milliseconds.
        static Task Apart() => Task.Delay(30);
    }

    /// <summary>A second change so soon after the first that the mark of the first is later than it: it has a mark of its own, and a repeated job adds none.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task A_change_right_after_another_one_is_not_hidden_by_the_mark_of_the_first()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishFormulasAsync(app, client, s).ConfigureAwait(true);
        await PatchAsync(app, client, s, 0, s.InputCode, 21m).ConfigureAwait(true);
        await ExpectFormulaAsync(app, client, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
        await BumpRegistryAsync(s).ConfigureAwait(true);
        await MarkRegistryMonthsAsync(s).ConfigureAwait(true);
        await using var db = s.Builder.CreateContext();
        var first = Assert.Single(await MarksAsync().ConfigureAwait(true));

        var second = first.AddMilliseconds(-RegistryMonthMarks.ClockMargin / 2);
        await db.RegistryDefs.Where(r => r.Id == s.RegistryId)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.DataChangedAt, (DateTime?)second)).ConfigureAwait(true);
        await MarkRegistryMonthsAsync(s).ConfigureAwait(true);
        await MarkRegistryMonthsAsync(s).ConfigureAwait(true);
        Assert.Equal([first, second.AddMilliseconds(RegistryMonthMarks.ClockMargin)], await MarksAsync().ConfigureAwait(true));

        Task<List<DateTime>> MarksAsync()
            => db.Database.SqlQuery<DateTime>(
                    $"SELECT ChangedAt AS Value FROM aud.RowChange WHERE DocumentId = {s.Document.DocumentId} AND Origin = {CellChangeOrigins.RegistryChanged}")
                .OrderBy(at => at).ToListAsync();
    }
}
