using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class CrossSheetFormulaRecalculationTests
{
    /// <summary>
    /// F216: formulas only. B reads a formula of A, C reads a formula of B. A value of A is another one, and A alone is calculated: B and C keep the numbers
    /// of before. The month is out of date, and C is not submitted: its submission doesn't calculate B. A calculation of B, which then is one of the document,
    /// ends it. An approved B keeps its number; the calculation of the document says that it would be another one today.
    /// </summary>
    /// <param name="approved">Sheet B is approved before A is calculated.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F216")]
    public async Task A_sheet_that_reads_a_sheet_calculated_alone_is_out_of_date_until_it_is_calculated(bool approved)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var column = await AddHeaderFieldAsync(s, value: 3m).ConfigureAwait(true);
        var c = await AddSheetCAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishAloneAsync(app, client, s, column, (c.TableDefId, c.ColumnDefId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, c.ColumnDefId, 61m).ConfigureAwait(true);
        await DocumentJobs.EndAsync(s.Builder, RecalcDeadline, s.Document.DocumentId).ConfigureAwait(true);
        var (sheetA, sheetB) = (s.Document.SheetDefId, await SheetBAsync(s).ConfigureAwait(true));

        await RecalculateAsync(app, client, s, sheetA).ConfigureAwait(true);
        Assert.Empty(await SheetsBehindAsync(s).ConfigureAwait(true)); // No number of A is another one.
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "sheet A has the numbers it had");

        if (approved)
        {
            await ApproveSheetBAsync(s).ConfigureAwait(true);
        }

        await ChangeInputUnseenAsync(s, from: 10m, to: 20m).ConfigureAwait(true);
        await RecalculateAsync(app, client, s, sheetA).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, c.ColumnDefId, 61m).ConfigureAwait(true);
        Assert.Equal(new[] { sheetB, c.SheetDefId }.Order(), await SheetsBehindAsync(s).ConfigureAwait(true));
        Assert.True(await IsOutOfDateAsync(s).ConfigureAwait(true), "sheet B holds the number of A of before");
        if (!approved)
        {
            var (status, body) = await SubmitAsync(client, s, c.SheetDefId).ConfigureAwait(true);
            Assert.True(
                status == HttpStatusCode.UnprocessableEntity && body.Contains(SubmitBlockChecks.StaleSourcesMessageKey, StringComparison.Ordinal),
                $"Sheet C was submitted with an old number of B, or refused for another reason: {(int)status} {body}\n{app.ErrorsText}");
        }

        await RecalculateAsync(app, client, s, approved ? null : sheetB).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: approved ? 60m : 120m, out2: 0m).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, c.ColumnDefId, approved ? 61m : 121m).ConfigureAwait(true);
        Assert.Empty(await SheetsBehindAsync(s).ConfigureAwait(true));
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "sheet B was calculated, or keeps the number of its approval");
        Assert.Equal(approved ? [s.Out1ColumnId] : Array.Empty<int>(), await ApprovedMarksAsync(s).ConfigureAwait(true));

        var (after, answer) = await SubmitAsync(client, s, c.SheetDefId).ConfigureAwait(true);
        Assert.True(after == HttpStatusCode.NoContent, $"Nothing is behind any more: {(int)after} {answer}\n{app.ErrorsText}");
    }

    /// <summary>
    /// The calculation of A stops at the moment it marks the sheets that read A, and the queue repeats it. The new number of A must not be there without the
    /// mark: the repeat would find no changed number and mark nobody.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F216")]
    public async Task A_calculation_that_stops_at_the_mark_marks_when_it_is_repeated()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var column = await AddHeaderFieldAsync(s, value: 3m).ConfigureAwait(true);
        var stop = new StopsAtTheMark();
        using var app = new EcrApiFactory(sql)
        {
            ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(stop)),
        };
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishAloneAsync(app, client, s, column).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        await DocumentJobs.EndAsync(s.Builder, RecalcDeadline, s.Document.DocumentId).ConfigureAwait(true);
        var sheetB = await SheetBAsync(s).ConfigureAwait(true);
        await ChangeInputUnseenAsync(s, from: 10m, to: 20m).ConfigureAwait(true);

        stop.Arm();
        await RecalculateAsync(app, client, s, s.Document.SheetDefId).ConfigureAwait(true);

        Assert.True(stop.Stopped, "The calculation has not come to the mark.");
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        Assert.Equal([sheetB], await SheetsBehindAsync(s).ConfigureAwait(true));
        Assert.True(await IsOutOfDateAsync(s).ConfigureAwait(true), "sheet B holds the number of A of before");
    }

    /// <summary>
    /// The same from an edit: A is edited, B is approved and gets its mark, and the open sheet C goes on reading the approved number of B, not the one B would
    /// have today. Its submission gives the same number.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F216")]
    public async Task An_open_sheet_reads_the_approved_number_of_another_sheet_after_an_edit()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var column = await AddHeaderFieldAsync(s, value: 3m).ConfigureAwait(true);
        var c = await AddSheetCAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishAloneAsync(app, client, s, column, (c.TableDefId, c.ColumnDefId)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, c.ColumnDefId, 61m).ConfigureAwait(true);
        await DocumentJobs.EndAsync(s.Builder, RecalcDeadline, s.Document.DocumentId).ConfigureAwait(true);
        await ApproveSheetBAsync(s).ConfigureAwait(true);

        await PatchAsync(app, client, s, (s.RowKeys[0], 20m)).ConfigureAwait(true);
        var deadline = DateTime.UtcNow + RecalcDeadline;
        while ((await ApprovedMarksAsync(s).ConfigureAwait(true)).Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200).ConfigureAwait(true);
        }

        // The mark and the number of C are written by one transaction.
        Assert.Equal([s.Out1ColumnId], await ApprovedMarksAsync(s).ConfigureAwait(true));
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            var stored = await db.CellValues.AsNoTracking()
                .Where(v => v.PeriodKeyValue == s.PeriodKey && v.ColumnDefId == c.ColumnDefId)
                .Select(v => v.ValueNumeric)
                .SingleAsync().ConfigureAwait(true);
            Assert.Equal(61m, stored);
        }

        // The mark is written before the job ends, and while it is open the submission is refused.
        await DocumentRecalculationWait.UntilSettledAsync(app, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);
        var (status, body) = await SubmitAsync(client, s, c.SheetDefId).ConfigureAwait(true);
        Assert.True(status == HttpStatusCode.NoContent, $"The submission: {(int)status} {body}\n{app.ErrorsText}");
        await ExpectNumberAsync(app, s, c.ColumnDefId, 61m).ConfigureAwait(true);
    }

    /// <summary>
    /// The sheet that reads the sheet calculated alone is submitted: the submission works out its own formulas from the new numbers, so it needs no refusal.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F216")]
    public async Task A_sheet_that_reads_a_sheet_calculated_alone_is_submitted_with_the_new_number()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var column = await AddHeaderFieldAsync(s, value: 3m).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishAloneAsync(app, client, s, column).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        await DocumentJobs.EndAsync(s.Builder, RecalcDeadline, s.Document.DocumentId).ConfigureAwait(true);
        await ChangeInputUnseenAsync(s, from: 10m, to: 20m).ConfigureAwait(true);
        await RecalculateAsync(app, client, s, s.Document.SheetDefId).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);

        var (status, body) = await SubmitSheetBAsync(client, s).ConfigureAwait(true);

        Assert.True(status == HttpStatusCode.NoContent, $"The submission calculates sheet B itself: {(int)status} {body}\n{app.ErrorsText}");
        await ExpectSheetBAsync(app, client, s, out1: 120m, out2: 0m).ConfigureAwait(true);
    }

    /// <summary>
    /// Two sheets that read each other, each calculated alone: a run marks the other sheet as long as it gives a number the other one reads. The third press
    /// ends it, no press asks for one more without end.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F216")]
    public async Task Two_sheets_that_read_each_other_are_up_to_date_after_the_third_press()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        var column = await AddHeaderFieldAsync(s, value: 3m).ConfigureAwait(true);
        var back = await AddFormulaColumnAsync(s, "OF_B", 31).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        await PublishAloneAsync(app, client, s, column, (s.Document.TableDefId, back.Id)).ConfigureAwait(true);
        await PatchAsync(app, client, s, (s.RowKeys[0], 10m), (s.RowKeys[1], 0m)).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 60m, out2: 0m).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, back.Id, 61m).ConfigureAwait(true);
        await DocumentJobs.EndAsync(s.Builder, RecalcDeadline, s.Document.DocumentId).ConfigureAwait(true);
        var (sheetA, sheetB) = (s.Document.SheetDefId, await SheetBAsync(s).ConfigureAwait(true));
        await ChangeInputUnseenAsync(s, from: 10m, to: 20m).ConfigureAwait(true);

        await RecalculateAsync(app, client, s, sheetA).ConfigureAwait(true);
        Assert.Equal([sheetB], await SheetsBehindAsync(s).ConfigureAwait(true));

        await RecalculateAsync(app, client, s, sheetB).ConfigureAwait(true);
        await ExpectSheetBAsync(app, client, s, out1: 120m, out2: 0m).ConfigureAwait(true);
        Assert.Equal([sheetA], await SheetsBehindAsync(s).ConfigureAwait(true));

        await RecalculateAsync(app, client, s, sheetA).ConfigureAwait(true);
        await ExpectNumberAsync(app, s, back.Id, 121m).ConfigureAwait(true);
        Assert.Empty(await SheetsBehindAsync(s).ConfigureAwait(true));
        Assert.False(await IsOutOfDateAsync(s).ConfigureAwait(true), "each sheet has read the last numbers of the other one");
    }

    /// <summary>
    /// Publishes: the formula of A reads its input, B reads that formula, and <paramref name="readerOfB"/> is OUT1 of B plus one.
    /// </summary>
    private static async Task PublishAloneAsync(
        EcrApiFactory app, HttpClient client, Scenario s, (int Id, string Code) ofA, (int TableDefId, int ColumnDefId)? readerOfB = null)
    {
        var a = s with { TableBId = s.Document.TableDefId };
        await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, a, ofA.Id, $"[{s.InputColumn}] * HDR.{HeaderField}")).ConfigureAwait(false);
        foreach (var (output, row) in new[] { (s.Out1ColumnId, s.RowKeys[0]), (s.Out2ColumnId, s.RowKeys[1]) })
        {
            var formula = $"[{s.SheetA}].[{s.TableA}].[{row}].[{ofA.Code}] * 2";
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s, output, formula)).ConfigureAwait(false);
        }

        if (readerOfB is { } reader)
        {
            await using var db = s.Builder.CreateContext();
            var b = await db.TableDefs.AsNoTracking().Where(t => t.Id == s.TableBId)
                .Select(t => new { Table = t.Code, Sheet = db.SheetDefs.Where(x => x.Id == t.SheetDefId).Select(x => x.Code).First() })
                .SingleAsync().ConfigureAwait(false);
            var formula = $"[{b.Sheet}].[{b.Table}].[{s.RowB}].[{s.Out1Code}] + 1";
            await ExpectAsync(app, HttpStatusCode.OK, SaveFormulaAsync(client, s with { TableBId = reader.TableDefId }, reader.ColumnDefId, formula))
                .ConfigureAwait(false);
        }

        await ExpectAsync(app, HttpStatusCode.OK, PublishAsync(client, s.VersionId)).ConfigureAwait(false);
    }

    /// <summary>Sheet C: one table, one row, one column for a formula.</summary>
    private async Task<(int SheetDefId, int TableDefId, int ColumnDefId)> AddSheetCAsync(Scenario s)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        await using var db = s.Builder.CreateContext();
        var sheet = new SheetDef(s.VersionId, EcrCode.Create($"XC{tag}"), Name("Sheet C"), 3);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var table = new TableDef(sheet.Id, EcrCode.Create($"TC{tag}"), Name("Table C"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var column = new ColumnDef(table.Id, EcrCode.Create("OUT"), Name("OUT"), 1, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("C1"), 1, Name("C1"), RowKind.Item));
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var key = new PeriodKey(s.PeriodKey);
        db.TableInstances.Add(new TableInstance(key, instance, s.Document.DocumentId, table.Id, now));
        db.TableRows.Add(new TableRow(key, row, instance, RowKey.Create("C1"), 1, now));
        db.DocumentSheets.Add(new DocumentSheet(s.Document.DocumentId, sheet.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (sheet.Id, table.Id, column.Id);
    }

    /// <summary>Waits until every number of the column in the month is <paramref name="expected"/>: each row has the same formula.</summary>
    private static async Task ExpectNumberAsync(EcrApiFactory app, Scenario s, int columnDefId, decimal expected)
    {
        var deadline = DateTime.UtcNow + RecalcDeadline;
        List<decimal?> seen;
        do
        {
            await using var db = s.Builder.CreateContext();
            seen = await db.CellValues.AsNoTracking()
                .Where(v => v.PeriodKeyValue == s.PeriodKey && v.ColumnDefId == columnDefId)
                .Select(v => v.ValueNumeric)
                .ToListAsync().ConfigureAwait(false);
            if (seen.Count > 0 && seen.TrueForAll(v => v == expected))
            {
                return;
            }

            await Task.Delay(200).ConfigureAwait(false);
        }
        while (DateTime.UtcNow < deadline);

        Assert.Fail($"Expected {Show(expected)}, stored [{string.Join(", ", seen.Select(Show))}]\n{app.ErrorsText}");
    }

    private static async Task<(HttpStatusCode Status, string Body)> SubmitAsync(HttpClient client, Scenario s, int sheetDefId)
    {
        using var response = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Document.DocumentId}/submit", UriKind.Relative),
            new { sheetDefId, periodKey = s.PeriodKey, acknowledgeWarnings = true }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    /// <summary>Asks for the calculation of the month, of one sheet or of the document, and waits for its end.</summary>
    private static async Task RecalculateAsync(EcrApiFactory app, HttpClient client, Scenario s, int? sheetDefId)
    {
        var accepted = await ExpectAsync(
                app, HttpStatusCode.Accepted,
                client.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Document.DocumentId}/recalculate", UriKind.Relative),
                    new { periodKey = s.PeriodKey.ToString(CultureInfo.InvariantCulture), sheetDefId }))
            .ConfigureAwait(false);
        var jobId = JsonDocument.Parse(accepted).RootElement.GetProperty("jobId").GetString()!;
        var state = await EndOfJobAsync(s, jobId).ConfigureAwait(false);
        Assert.True(state == "Succeeded", $"The calculation ended as {state}\n{app.ErrorsText}");
    }

    /// <summary>A value of sheet A is another one, and no job and no entry of the journal says so: only a calculation finds it.</summary>
    private static async Task ChangeInputUnseenAsync(Scenario s, decimal from, decimal to)
    {
        var column = s.Document.ColumnDefIds[1];
        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.CellValues
            .Where(c => c.PeriodKeyValue == s.PeriodKey && c.ColumnDefId == column && c.ValueNumeric == from)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.ValueNumeric, to)).ConfigureAwait(false));
    }

    /// <summary>The sheets with a mark that their formulas have not been worked out and that no later run has ended, one entry each.</summary>
    private static async Task<List<int>> SheetsBehindAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        return await db.Database
            .SqlQuery<int>(
                $"""
                SELECT t.SheetDefId AS Value
                  FROM aud.RowChange AS m
                  JOIN cfg.TableDef AS t ON t.Id = m.TableDefId
                 WHERE m.DocumentId = {s.Document.DocumentId} AND m.PeriodKey = {s.PeriodKey} AND m.Origin = {CellChangeOrigins.FormulasNotWorkedOut}
                   AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS r
                                    WHERE r.DocumentId = m.DocumentId AND r.PeriodKey = m.PeriodKey AND r.Status = N'Current' AND r.StartedAt > m.ChangedAt)
                 ORDER BY t.SheetDefId
                """)
            .ToListAsync().ConfigureAwait(false);
    }

    /// <summary>Stops the first command after <see cref="Arm"/> that marks a sheet whose formulas have not been worked out.</summary>
    private sealed class StopsAtTheMark : DbCommandInterceptor
    {
        private int _armed;

        /// <summary>It has stopped one.</summary>
        public bool Stopped { get; private set; }

        /// <summary>From now on.</summary>
        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        /// <inheritdoc />
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT aud.RowChange", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(p => p.Value is CellChangeOrigins.FormulasNotWorkedOut)
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Stopped = true;
                throw new InvalidOperationException("The process stops here.");
            }

            return ValueTask.FromResult(result);
        }
    }
}
