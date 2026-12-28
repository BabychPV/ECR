// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearNumberSubmitted.cs
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Recalculation;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The number of the year is made of an input of January, and January is submitted or approved before the job of the edit has run: what is
/// frozen has to agree with itself. The same rule for a sheet of one month: <c>SubmitRecalculationRaceTests</c>.
/// </summary>
public sealed partial class MonthMirrorYearNumberTests
{
    /// <param name="approval">January is submitted already, and its input was changed before the approval; otherwise January is submitted.</param>
    /// <param name="monthFormula">The template has a calculated column of a month too.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task January_is_frozen_with_the_number_of_the_year_of_the_input_it_shows(bool approval, bool monthFormula)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await OldNumberOfTheYearAsync(s).ConfigureAwait(true);
                if (approval)
                {
                    await SubmittedAsync(s, 1).ConfigureAwait(true);
                    await ExpectAsync(
                        app, HttpStatusCode.NoContent,
                        WorkflowStepAsync(client, s, "approve", new { sheetDefId = s.Doc.SheetDefId, periodKey = Jan, approved = true }))
                        .ConfigureAwait(true);
                }
                else
                {
                    await ExpectAsync(
                        app, HttpStatusCode.NoContent,
                        WorkflowStepAsync(client, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = Jan, acknowledgeWarnings = true }))
                        .ConfigureAwait(true);
                }

                Assert.Equal((5m, 10m), await FrozenAsync(s).ConfigureAwait(true));
                Assert.Equal((Jan, s.RowKey, 10m), Assert.Single(await CalculatedAsync(s, "YF").ConfigureAwait(true)));
            },
            databaseQueue: true,
            beforeStart: s => AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula, source: "M1"));

    /// <summary>October was submitted with the old number of the year. The submission of January changes it, so October gets its mark, once.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    [InlineData(false)]
    [InlineData(true)]
    public Task The_submission_of_january_marks_october_when_the_number_of_the_year_changes(bool monthFormula)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await OldNumberOfTheYearAsync(s).ConfigureAwait(true);
                await SubmittedAsync(s, 10).ConfigureAwait(true);

                await ExpectAsync(
                    app, HttpStatusCode.NoContent,
                    WorkflowStepAsync(client, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = Jan, acknowledgeWarnings = true }))
                    .ConfigureAwait(true);

                Assert.Equal((5m, 10m), await FrozenAsync(s).ConfigureAwait(true));
                Assert.Equal((1, 0), (await RecalculatedMarksAsync(s, Oct).ConfigureAwait(true), await RecalculatedMarksAsync(s, Jan).ConfigureAwait(true)));
            },
            databaseQueue: true,
            beforeStart: s => AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula, source: "M1"));

    /// <summary>Two people submit two months of one sheet at the same moment. January waits for October, and nobody is refused.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    public Task January_and_october_are_submitted_at_the_same_moment()
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await OldNumberOfTheYearAsync(s).ConfigureAwait(true);

                await Task.WhenAll(new[] { Jan, Oct }.Select(period => ExpectAsync(
                    app, HttpStatusCode.NoContent,
                    WorkflowStepAsync(client, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = period, acknowledgeWarnings = true }))))
                    .ConfigureAwait(true);

                Assert.Equal((5m, 10m), await FrozenAsync(s).ConfigureAwait(true));
                Assert.Equal([Jan, Oct], await SubmittedMonthsAsync(s).ConfigureAwait(true));
            },
            databaseQueue: true,
            beforeStart: s => AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false, source: "M1"));

    /// <summary>
    /// October is held by a step of somebody else while January is submitted. A short step is waited for; a long one is refused with the busy
    /// month, and nothing has changed.
    /// </summary>
    /// <param name="ends">The step of October ends while January waits.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    [InlineData(true)]
    [InlineData(false)]
    public Task The_submission_of_january_waits_for_a_step_of_october(bool ends)
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await OldNumberOfTheYearAsync(s).ConfigureAwait(true);
                await using var other = s.Builder.CreateContext();
                await using var step = await other.Database.BeginTransactionAsync().ConfigureAwait(true);
                await new SheetEditGate(other)
                    .EnterSubmitAsync(s.Doc.DocumentId, s.Doc.SheetDefId, new PeriodKey(Oct), CancellationToken.None).ConfigureAwait(true);

                var submission = ExpectAsync(
                    app, ends ? HttpStatusCode.NoContent : HttpStatusCode.Conflict,
                    WorkflowStepAsync(client, s, "submit", new { sheetDefId = s.Doc.SheetDefId, periodKey = Jan, acknowledgeWarnings = true }));
                if (ends)
                {
                    await UntilAsync(() => SheetIsWaitedForAsync(s)).ConfigureAwait(true);
                    Assert.True(await SheetIsWaitedForAsync(s).ConfigureAwait(true), "January does not wait for October");
                    await step.RollbackAsync().ConfigureAwait(true);
                }

                var answer = await submission.ConfigureAwait(true);
                if (!ends)
                {
                    Assert.Contains("err.ECR-DOC-4091.otherMonthBusy", answer, StringComparison.Ordinal);
                    Assert.Contains("October 2026", JsonDocument.Parse(answer).RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
                }

                Assert.Equal((Jan, s.RowKey, ends ? 10m : 8m), Assert.Single(await CalculatedAsync(s, "YF").ConfigureAwait(true)));
                Assert.Equal(ends ? [Jan] : [], await SubmittedMonthsAsync(s).ConfigureAwait(true));
            },
            databaseQueue: true,
            beforeStart: s => AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false, source: "M1"));

    /// <summary>A pass that writes a number of the year locks the sheet for all months: in one command, not in one for each month.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    public Task A_new_number_of_the_year_locks_all_months_in_one_command()
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await OldNumberOfTheYearAsync(s).ConfigureAwait(true);
                var ofMonths = $":{s.Doc.SheetDefId}:2026";
                var (locks, states) = (0, new List<string>());
                await using var scope = app.Services.CreateAsyncScope();
                using (new SqlClientCommandCounter(new CommandTally(), c =>
                {
                    if (Measuring.Value is { Value: true })
                    {
                        locks += c.CommandText.Contains("sp_getapplock", StringComparison.Ordinal)
                                 && c.Parameters.Cast<System.Data.Common.DbParameter>()
                                     .Any(p => p.Value is string v && v.Contains(ofMonths, StringComparison.Ordinal))
                            ? 1 : 0;

                        // F216: the command that reads the state of the month asks in passing whether anything is approved; it is no command more.
                        if (c.CommandText.Contains("[ApprovalState]", StringComparison.Ordinal)
                            && !c.CommandText.Contains("[WindowOffsetDays]", StringComparison.Ordinal))
                        {
                            states.Add(c.CommandText);
                        }
                    }

                    return true;
                }))
                {
                    Measuring.Value = new StrongBox<bool>(true);
                    try
                    {
                        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<RecalculationService>()
                            .RecalculateAllAsync(s.Doc.DocumentId, new PeriodKey(Jan), CancellationToken.None).ConfigureAwait(true));
                    }
                    finally
                    {
                        Measuring.Value = null;
                    }
                }

                Assert.Equal((Jan, s.RowKey, 10m), Assert.Single(await CalculatedAsync(s, "YF").ConfigureAwait(true)));
                Assert.True(locks == 1 && states.Count <= 2, $"locks: {locks}, readings of states: {states.Count}\n{string.Join("\n---\n", states)}");
            },
            databaseQueue: true,
            beforeStart: s => AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false, source: "M1"));
}

public abstract partial class MonthMirrorTestsBase
{
    /// <summary>The input of the month is 5 and the number of the year still that of 4: the edit is saved, its job has not run.</summary>
    private protected static async Task OldNumberOfTheYearAsync(Scenario s, int period = Jan, string column = "M1")
    {
        await PutAsync(s, period, s.RowKey, column, 5m).ConfigureAwait(false);
        var row = await RowAsync(s, Jan, s.RowKey).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT {Jan}, {row.Id}, c.Id, c.TableDefId, 8, 1 FROM cfg.ColumnDef AS c WHERE c.TableDefId = {s.Doc.TableDefId} AND c.Code = N'YF'
            """).ConfigureAwait(false));
    }

    private protected static async Task SubmittedAsync(Scenario s, int month)
    {
        await using var db = s.Builder.CreateContext();
        var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, 202600 + month);
        state.Submit(userId: 1, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private protected static async Task<List<int>> SubmittedMonthsAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Doc.DocumentId && a.Status == DocumentStatus.Submitted)
            .Select(a => a.PeriodKey).Order().ToListAsync().ConfigureAwait(false);
    }

    /// <summary>Whether somebody waits for a sheet of the document.</summary>
    private protected static async Task<bool> SheetIsWaitedForAsync(Scenario s)
    {
        var resource = $"%ecr:sheet-edit:{s.Doc.DocumentId}:%";
        await using var db = s.Builder.CreateContext();
        return (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM sys.dm_tran_locks
             WHERE resource_type = 'APPLICATION' AND resource_database_id = DB_ID() AND request_status = 'WAIT' AND resource_description LIKE {resource}
            """).ToListAsync().ConfigureAwait(false)).Single() > 0;
    }

    private protected static Task<HttpResponseMessage> WorkflowStepAsync(HttpClient client, Scenario s, string step, object body)
        => client.PostAsJsonAsync(new Uri($"/api/v1/documents/{s.Doc.DocumentId}/{step}", UriKind.Relative), body);
}

public sealed partial class MonthMirrorYearNumberTests
{
    /// <summary>The input of January and the number of the year in the last snapshot of January.</summary>
    private static async Task<(decimal? Input, decimal? OfYear)> FrozenAsync(Scenario s)
    {
        var row = await RowAsync(s, Jan, s.RowKey).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        var payload = (await db.Database.SqlQuery<string>($"""
            SELECT TOP (1) PayloadJson AS [Value] FROM calc.SubmissionSnapshot
             WHERE DocumentId = {s.Doc.DocumentId} AND SheetDefId = {s.Doc.SheetDefId} AND PeriodKey = {Jan} ORDER BY Id DESC
            """).ToListAsync().ConfigureAwait(false)).Single();
        var ofYear = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == "YF").Select(c => c.Id).SingleAsync().ConfigureAwait(false);
        var cells = SubmissionPayload.Read(payload).Where(c => c.Row == row.Id && c.Value is not null).ToList();

        decimal? Of(int column) => cells
            .Where(c => c.Column == column)
            .Select(c => (decimal?)decimal.Parse(c.Value!, System.Globalization.CultureInfo.InvariantCulture))
            .SingleOrDefault();

        return (Of(s.ColumnIds["M1"]), Of(ofYear));
    }

    /// <summary>How many times the journal says that a submitted month was calculated again.</summary>
    private static async Task<int> RecalculatedMarksAsync(Scenario s, int period)
    {
        var sheetAndMonth = RecalculationSkips.AuditCorrelation(s.Doc.DocumentId, s.Doc.SheetDefId, period);
        await using var db = s.Builder.CreateContext();
        return (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM aud.StructureChange
             WHERE CorrelationId = {sheetAndMonth} AND Operation = {RecalculationSkips.AuditRecalculatedAfterSubmission}
            """).ToListAsync().ConfigureAwait(false)).Single();
    }
}
