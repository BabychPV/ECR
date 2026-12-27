// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.OtherMonth.cs
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F59: sheet B again (OUT = [A].[FX] * 3), and the number of A it reads is old for another reason: it is the number of another month, or the job
/// that works out the formulas of an edit was lost. A submission calculates neither.
/// </summary>
/// <remarks>
/// The scenario month is the month of A that is read; the reader month is the one after it (in December the one before, so that both are in one
/// year). A lost edit takes C2 from 21 to 42 with one entry in the registry: FX = 42, OUT = 126, as two entries do with C2 = 21.
/// </remarks>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-of-other-month")]
    public async Task A_sheet_that_reads_an_old_registry_number_of_another_month_is_not_submitted_with_it(bool byNumberOfMonth)
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = await AddReaderMonthAsync(s, b).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, MonthRead(s, later, byNumberOfMonth)).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithOneEntry).ConfigureAwait(true);

        await AddEntryAsync(s, "E2").ConfigureAwait(true);
        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.True((await FreshnessAsync(s).ConfigureAwait(true)).Stale, "precondition: the month that is read is marked");

        await ExpectRefusedOrRightAsync(app, submitter, later, laterB).ConfigureAwait(true);

        await SubmitAfterRecalculationAsync(app, author, submitter, s, later, laterB).ConfigureAwait(true);
    }

    /// <summary>
    /// F216: sheet A of one month is calculated alone, and sheet B of another month reads its new number. The job of the formulas that follows works that number
    /// out, so the other month gets no mark: nothing would end it there, no run calculates that month, and its sheets would be refused with the right numbers.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F216")]
    public async Task A_sheet_calculated_alone_in_one_month_leaves_no_mark_in_the_month_that_gets_its_new_number()
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (other, otherB) = await AddReaderMonthAsync(s, b).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, MonthRead(s, other, byNumberOfMonth: false)).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, other, otherB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        var (row, input) = (s.Document.RowIds[0], s.Document.ColumnDefIds[1]);
        await using (var db = s.Builder.CreateContext())
        {
            // No job and no entry of the journal says it: only the calculation of the sheet finds the new value.
            Assert.Equal(1, await db.CellValues
                .Where(c => c.PeriodKeyValue == s.PeriodKey && c.TableRowId == row && c.ColumnDefId == input && c.ValueNumeric == Input)
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.ValueNumeric, 2 * Input)).ConfigureAwait(true));
        }

        await RecalculateAsync(app, author, s, s.Document.SheetDefId).ConfigureAwait(true);

        await ExpectOutAsync(app, other, otherB, OutWithTwoEntries).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(0, await db.Database
                .SqlQuery<int>(
                    $"""
                    SELECT COUNT(*) AS Value FROM aud.RowChange
                     WHERE DocumentId = {s.Document.DocumentId} AND PeriodKey = {other.PeriodKey} AND Origin = {CellChangeOrigins.FormulasNotWorkedOut}
                    """)
                .SingleAsync().ConfigureAwait(true));
        }

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, other, otherB.SheetDefId)).ConfigureAwait(true);
        Assert.Equal(OutWithTwoEntries, await OutAsync(other, otherB).ConfigureAwait(true));
    }

    /// <summary>The job of the formulas of an edit is lost: the number of A in the month, or in the month that is read, is the one before the edit.</summary>
    /// <remarks><paramref name="calculated"/>: the month has a current run, so that the mark is not the only thing known about it.</remarks>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-of-lost-formula-job")]
    public async Task A_sheet_that_reads_a_number_of_a_lost_formula_job_is_not_submitted_with_it(bool otherMonth, bool calculated)
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = otherMonth ? await AddReaderMonthAsync(s, b).ConfigureAwait(true) : (s, b);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, otherMonth ? MonthRead(s, later, byNumberOfMonth: false) : string.Empty).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        if (calculated)
        {
            await RecalculateAsync(app, author, s).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        }

        await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        await ExpectRefusedOrRightAsync(app, submitter, later, laterB).ConfigureAwait(true);

        await SubmitAfterRecalculationAsync(app, author, submitter, s, later, laterB).ConfigureAwait(true);
    }

    /// <summary>
    /// The person sees only the month of the sheet: neither the refusal nor the question of the approval tells which other month is behind. A person who
    /// sees both is told.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-of-other-month")]
    public async Task A_month_the_person_may_not_see_is_not_named()
    {
        var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"]).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = await AddReaderMonthAsync(s, b).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        using var narrow = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit, later.PeriodKey).ConfigureAwait(true)).ConfigureAwait(true);
        using var approver = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve).ConfigureAwait(true)).ConfigureAwait(true);
        using var narrowApprover = await SignInAsync(app, await PersonAsync(s, GrantLevel.Approve, later.PeriodKey).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, MonthRead(s, later, byNumberOfMonth: false)).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        var month = string.Create(CultureInfo.InvariantCulture, $"{s.PeriodKey / 100}-{s.PeriodKey % 100:D2}");

        var hidden = await ExpectAsync(app, HttpStatusCode.UnprocessableEntity, SubmitAsync(narrow, later, laterB.SheetDefId)).ConfigureAwait(true);
        Assert.Contains($"\"{SubmitBlockChecks.StaleMonthsHiddenMessageKey}\"", hidden, StringComparison.Ordinal);
        Assert.DoesNotContain(month, hidden, StringComparison.Ordinal);
        Assert.DoesNotContain("{months}", hidden, StringComparison.Ordinal);
        var named = await ExpectAsync(app, HttpStatusCode.UnprocessableEntity, SubmitAsync(submitter, later, laterB.SheetDefId)).ConfigureAwait(true);
        Assert.Contains($"\"{SubmitBlockChecks.StaleMonthsNoRightMessageKey}\"", named, StringComparison.Ordinal);
        Assert.Contains(month, named, StringComparison.Ordinal);

        // Submitted before the next edit is lost: the approval asks, and its question keeps the same rule.
        await RecalculateAsync(app, author, s).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithTwoEntries).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, later, laterB.SheetDefId)).ConfigureAwait(true);
        await LoseAnEditAsync(app, s, from: 2 * Input, to: 3 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        Assert.Null(await MonthOfChangeAsync(narrowApprover).ConfigureAwait(true));
        Assert.Equal(s.PeriodKey, await MonthOfChangeAsync(approver).ConfigureAwait(true));

        static bool Has(JsonElement change, string name) => change.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

        async Task<int?> MonthOfChangeAsync(HttpClient client)
        {
            var refused = await ExpectAsync(app, HttpStatusCode.Conflict, ApproveAsync(client, later, laterB, confirmed: null)).ConfigureAwait(true);
            using var body = JsonDocument.Parse(refused);
            var changes = body.RootElement.GetProperty("outOfDate").GetProperty("changes").EnumerateArray().ToList();

            // The month approved is named too: its formulas were to be worked out by the same job.
            var own = Assert.Single(changes, c => c.GetProperty("sheetDefId").GetInt32() == laterB.SheetDefId);
            Assert.Equal(later.PeriodKey, own.GetProperty("periodKey").GetInt32());
            var read = Assert.Single(changes, c => c.GetProperty("sheetDefId").GetInt32() == s.Document.SheetDefId);
            Assert.Equal(2, changes.Count);
            var told = Has(read, "periodKey") ? read.GetProperty("periodKey").GetInt32() : (int?)null;

            // Without its month the change has no time either: that would tell it.
            Assert.Equal(told is not null, Has(read, "changedAt"));
            return told;
        }
    }

    /// <summary>The sheet of the lost job itself is calculated by its own submission: it needs no refusal.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-of-lost-formula-job")]
    public async Task The_sheet_of_a_lost_formula_job_is_submitted_with_the_new_number()
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, s, b, OutWithOneEntry).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
        await LoseAnEditAsync(app, s, from: Input, to: 2 * Input).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, s, s.Document.SheetDefId)).ConfigureAwait(true);
        await ExpectFormulaAsync(app, author, s, 0, s.FormulaCode, 42m).ConfigureAwait(true);
    }

    /// <summary>
    /// The month that is read is closed and the window of the project has ended: no recalculation may write it, so a refusal could never be
    /// taken away. Its number stays what it was, and the sheet goes through with it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-of-other-month")]
    public async Task A_closed_month_that_nobody_may_recalculate_does_not_hold_the_sheet_that_reads_it()
    {
        var s = await ArrangeAsync(rowCount: 1).ConfigureAwait(true);
        var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
        var (later, laterB) = await AddReaderMonthAsync(s, b).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
        using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
        using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
        await PublishReaderAsync(app, author, s, b, MonthRead(s, later, byNumberOfMonth: false)).ConfigureAwait(true);
        await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
        await ExpectOutAsync(app, later, laterB, OutWithOneEntry).ConfigureAwait(true);
        await AddEntryAsync(s, "E2").ConfigureAwait(true);
        await ChangeRegistryAsync(s).ConfigureAwait(true);
        await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

        await using (var db = s.Builder.CreateContext())
        {
            // A project that is not active has no window; the rule for one that has ended is the same.
            Assert.Equal(1, await db.Projects.Where(p => p.Id == s.Document.ProjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, ProjectStatus.Draft)).ConfigureAwait(true));
            Assert.Equal(1, await db.Periods.Where(p => p.ProjectId == s.Document.ProjectId && p.PeriodKeyValue == s.PeriodKey)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.State, PeriodState.Closed)).ConfigureAwait(true));
        }

        _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, later, b.SheetDefId)).ConfigureAwait(true);
        Assert.Equal(OutWithOneEntry, await OutAsync(later, laterB).ConfigureAwait(true));
    }

    /// <summary>What the refusal asks for is enough: the month with the old number is recalculated and the sheet goes through with the new one.</summary>
    private static async Task SubmitAfterRecalculationAsync(
        EcrApiFactory app, HttpClient author, HttpClient submitter, Scenario ofOldNumber, Scenario later, Reader b)
    {
        await RecalculateAsync(app, author, ofOldNumber).ConfigureAwait(false);
        await ExpectOutAsync(app, later, b, OutWithTwoEntries).ConfigureAwait(false);
        await QueueIsEmptyAsync(app, ofOldNumber).ConfigureAwait(false);
        if (await StatusOfAsync(later, b).ConfigureAwait(false) != DocumentStatus.Submitted)
        {
            _ = await ExpectAsync(app, HttpStatusCode.NoContent, SubmitAsync(submitter, later, b.SheetDefId)).ConfigureAwait(false);
        }

        Assert.Equal(OutWithTwoEntries, await OutAsync(later, b).ConfigureAwait(false));
    }

    /// <summary>How a formula of the reader month names the month of the scenario: by the distance, or by its number in the year.</summary>
    private static string MonthRead(Scenario read, Scenario reader, bool byNumberOfMonth)
        => byNumberOfMonth ? $"[Period:#{read.PeriodKey % 100}]."
            : read.PeriodKey < reader.PeriodKey ? "[Period:-1]." : "[Period:+1].";

    /// <summary>One more open month with both sheets: the given one, or the next one of the year (in December the one before).</summary>
    private async Task<(Scenario Month, Reader Sheet)> AddReaderMonthAsync(Scenario s, Reader b, int? of = null)
    {
        var month = of ?? (s.PeriodKey % 100 == 12 ? s.PeriodKey - 1 : s.PeriodKey + 1);
        var key = new PeriodKey(month);
        _ = await s.Builder.AddPeriodInstanceAsync(s.Document, key).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        await using var db = s.Builder.CreateContext();
        var project = await db.Projects.SingleAsync(p => p.Id == s.Document.ProjectId).ConfigureAwait(false);
        var policy = await db.PeriodPolicies.SingleAsync(p => p.Id == project.PeriodPolicyId).ConfigureAwait(false);
        var period = await db.Periods.SingleAsync(p => p.ProjectId == project.Id && p.PeriodKeyValue == month).ConfigureAwait(false);
        period.RecomputeBoundaries(policy, SiteZone);
        period.AdvanceTo(PeriodState.Open, now);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(key, instanceId, s.Document.DocumentId, b.TableDefId, now));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create("B1"), 1, now));
        _ = await db.SaveChangesAsync().ConfigureAwait(false);
        return (s with { PeriodKey = month }, b with { RowId = rowId });
    }
}
