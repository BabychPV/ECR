// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearNumberSubmitted.cs
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Recalculation;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The number of the year is made of an input of January, and January is submitted or approved before the job of the edit has run: what is
/// frozen has to agree with itself. The same rule for a sheet of one month: <c>SubmitRecalculationRaceTests</c>.
/// </summary>
public sealed partial class MonthMirrorRowsApiTests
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
                var (locks, states) = (0, 0);
                await using var scope = app.Services.CreateAsyncScope();
                using (new SqlClientCommandCounter(new CommandTally(), c =>
                {
                    if (Measuring.Value is { Value: true })
                    {
                        locks += c.CommandText.Contains("sp_getapplock", StringComparison.Ordinal)
                                 && c.Parameters.Cast<System.Data.Common.DbParameter>()
                                     .Any(p => p.Value is string v && v.Contains(ofMonths, StringComparison.Ordinal))
                            ? 1 : 0;
                        states += c.CommandText.Contains("[ApprovalState]", StringComparison.Ordinal) ? 1 : 0;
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
                Assert.True(locks == 1 && states <= 2, $"locks: {locks}, readings of states: {states}");
            },
            databaseQueue: true,
            beforeStart: s => AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false, source: "M1"));

    /// <summary>The input of the month is 5 and the number of the year still that of 4: the edit is saved, its job has not run.</summary>
    private static async Task OldNumberOfTheYearAsync(Scenario s, int period = Jan, string column = "M1")
    {
        await PutAsync(s, period, s.RowKey, column, 5m).ConfigureAwait(false);
        var row = await RowAsync(s, Jan, s.RowKey).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT {Jan}, {row.Id}, c.Id, c.TableDefId, 8, 1 FROM cfg.ColumnDef AS c WHERE c.TableDefId = {s.Doc.TableDefId} AND c.Code = N'YF'
            """).ConfigureAwait(false));
    }

    private static async Task SubmittedAsync(Scenario s, int month)
    {
        await using var db = s.Builder.CreateContext();
        var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, 202600 + month);
        state.Submit(userId: 1, Now);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static Task<HttpResponseMessage> WorkflowStepAsync(HttpClient client, Scenario s, string step, object body)
        => client.PostAsJsonAsync(new Uri($"/api/v1/documents/{s.Doc.DocumentId}/{step}", UriKind.Relative), body);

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
