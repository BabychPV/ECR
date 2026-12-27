// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.Reopening.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// R4: rows hidden in a month that was approved before the update (<c>wf.ApprovedHiddenRow</c>) come back when the month returns to work.
/// The usual catch-up does not do it: it never brings back a key that is there as a deleted row.
/// </summary>
/// <remarks>
/// MUTATIONS in <c>WorkflowStore.ShowHiddenRowsAsync</c>: no check of the row of the year, records left behind - each is red here.
/// </remarks>
public sealed partial class MonthMirrorRowsApiTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Reopening_shows_the_hidden_rows_with_their_ids_and_values()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await MayReopenAsync(s).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, "HIDDEN")).ConfigureAwait(true);
        await ApproveAndHideAsync(s, 11, "HIDDEN").ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, "NEXT")).ConfigureAwait(true);
        var before = await RowAsync(s, 202611, "HIDDEN").ConfigureAwait(true);
        Assert.True(before.IsDeleted);
        Assert.Empty((await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true)).Intersect(["HIDDEN", "NEXT"]));

        await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11)).ConfigureAwait(true);

        // The hidden one is back as it was; the one that never was here comes by the usual catch-up.
        Assert.Equal(before with { IsDeleted = false }, await RowAsync(s, 202611, "HIDDEN").ConfigureAwait(true));
        Assert.Equal(
            ["HIDDEN", "NEXT"],
            (await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true)).Intersect(["HIDDEN", "NEXT"]).Order(StringComparer.Ordinal));
        Assert.Equal((0, null), await RecordsAndMarkAsync(s, 11).ConfigureAwait(true));

        // Once more: refused as before, nothing changes.
        await ExpectAsync(app, HttpStatusCode.Conflict, ReopenAsync(client, s, 11)).ConfigureAwait(true);
        Assert.False((await RowAsync(s, 202611, "HIDDEN").ConfigureAwait(true)).IsDeleted);

        // Approved again, the month holds both rows; a second return to work finds nothing hidden.
        await ApproveAgainAsync(s, 11).ConfigureAwait(true);
        Assert.Equal(
            ["HIDDEN", "NEXT"],
            (await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true)).Intersect(["HIDDEN", "NEXT"]).Order(StringComparer.Ordinal));
        await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11)).ConfigureAwait(true);
        Assert.Equal(before with { IsDeleted = false }, await RowAsync(s, 202611, "HIDDEN").ConfigureAwait(true));
    }

    /// <summary>Somebody deleted the row of the year meanwhile: the hidden row of the month must not outlive it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Reopening_does_not_bring_back_a_row_that_was_deleted_from_the_year()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await MayReopenAsync(s).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;
        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, "GONE")).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, "STAYS")).ConfigureAwait(true);
        await ApproveAndHideAsync(s, 11, "GONE", "STAYS").ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.TableRows.Where(r => r.RowKeyValue == "GONE" && db.TableInstances.Any(
                    i => i.Id == r.TableInstanceId && i.PeriodKeyValue == r.PeriodKeyValue && i.DocumentId == s.Doc.DocumentId))
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.IsDeleted, true)).ConfigureAwait(true);
        }

        await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11)).ConfigureAwait(true);

        Assert.Equal(["STAYS"], (await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true)).Intersect(["GONE", "STAYS"]));
        Assert.True((await RowAsync(s, 202611, "GONE").ConfigureAwait(true)).IsDeleted);
        Assert.Equal((0, null), await RecordsAndMarkAsync(s, 11).ConfigureAwait(true));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Reopening_takes_the_same_number_of_commands_for_more_hidden_rows()
    {
        var one = await MeasureReopeningAsync(1).ConfigureAwait(true);
        var many = await MeasureReopeningAsync(9).ConfigureAwait(true);

        output.WriteLine($"1 hidden row = {one.Total}, 9 = {many.Total}\n{one.Format()}");
        Assert.True(one.Total == many.Total, $"{one.Total} and {many.Total}\n--- one:\n{one.Format()}\n--- many:\n{many.Format()}");
    }

    private async Task<CommandTallySnapshot> MeasureReopeningAsync(int rows)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(false);
        await MayReopenAsync(s).ConfigureAwait(false);
        var (app, client) = await BootAsync(s, flag: true, measured: true, cachesStay: true).ConfigureAwait(false);
        using var _ = app;
        using var __ = client;
        var keys = Enumerable.Range(0, rows).Select(i => $"HIDDEN{i}").ToArray();
        foreach (var key in keys)
        {
            await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, key)).ConfigureAwait(false);
        }

        await ApproveAndHideAsync(s, 11, keys).ConfigureAwait(false);
        await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(false);
        var seen = await MeasureAsync(() => ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11))).ConfigureAwait(false);
        foreach (var key in keys)
        {
            Assert.False((await RowAsync(s, 202611, key).ConfigureAwait(false)).IsDeleted);
        }

        return seen;
    }
}

public abstract partial class MonthMirrorTestsBase
{
    private protected static Task<HttpResponseMessage> ReopenAsync(HttpClient client, Scenario s, int month)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/reopen", UriKind.Relative),
            new { sheetDefId = s.Doc.SheetDefId, periodKey = 202600 + month, reason = "A row was added" });

    /// <summary>The user of the scenario may return sheets to work.</summary>
    private protected static async Task MayReopenAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var roleId = await db.RoleAssignments
            .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
            .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(roleId, "Document.Reopen"));
        await db.ResourceGrants.Where(g => g.RoleId == roleId)
            .ExecuteUpdateAsync(u => u.SetProperty(g => g.Level, GrantLevel.Approve)).ConfigureAwait(false);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>What <c>Freeze-ApprovedBindings.sql</c> leaves: the approval has its mark, the later rows are hidden and recorded.</summary>
    private protected static async Task ApproveAndHideAsync(Scenario s, int month, params string[] keys)
    {
        await ApproveAsync(s, month, markIsKnown: true).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        foreach (var key in keys)
        {
            var row = await RowAsync(s, 202600 + month, key).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                VALUES ({202600 + month}, {row.Id}, {s.ColumnIds["PLAIN"]}, {s.Doc.TableDefId}, 7, 1);
                INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId)
                SELECT Id, {row.Id} FROM wf.ApprovalState WHERE DocumentId = {s.Doc.DocumentId} AND PeriodKey = {202600 + month};
                UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {202600 + month} AND Id = {row.Id};
                """).ConfigureAwait(false);
        }
    }

    private protected static async Task ApproveAgainAsync(Scenario s, int month)
    {
        await using var db = s.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == 202600 + month).ConfigureAwait(false);
        state.Submit(userId: 1, Now);
        state.Approve(1, Now);
        var content = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(false);
        state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
    }

    private protected static async Task<(long Id, bool IsDeleted, decimal? Value)> RowAsync(Scenario s, int period, string rowKey)
    {
        await using var db = s.Builder.CreateContext();
        var row = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == period && r.RowKeyValue == rowKey && db.TableInstances.Any(
                i => i.PeriodKeyValue == period && i.Id == r.TableInstanceId && i.DocumentId == s.Doc.DocumentId))
            .Select(r => new
            {
                r.Id,
                r.IsDeleted,
                Value = db.CellValues.Where(c => c.PeriodKeyValue == period && c.TableRowId == r.Id).Select(c => c.ValueNumeric).FirstOrDefault(),
            })
            .SingleAsync().ConfigureAwait(false);
        return (row.Id, row.IsDeleted, row.Value);
    }
}

public sealed partial class MonthMirrorRowsApiTests
{
    private static async Task<(int Records, long? Mark)> RecordsAndMarkAsync(Scenario s, int month)
    {
        await using var db = s.Builder.CreateContext();
        var state = await db.ApprovalStates.AsNoTracking()
            .SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == 202600 + month).ConfigureAwait(false);
        return (await db.ApprovedHiddenRows.CountAsync(h => h.ApprovalStateId == state.Id).ConfigureAwait(false), state.ApprovedRowMark);
    }
}
