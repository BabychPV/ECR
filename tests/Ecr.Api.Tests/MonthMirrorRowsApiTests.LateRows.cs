// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.LateRows.cs
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

public abstract partial class MonthMirrorTestsBase
{
    private protected static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();
}

/// <summary>R4: a row added after a month was approved does not get into that month until the month is reopened.</summary>
/// <remarks>MUTATION: in <c>MirroredRowCreation.BatchesAsync</c> do not leave the approved months out - the first test is red.</remarks>
[Collection("SqlServer")]
public sealed partial class MonthMirrorLateRowsTests(SqlServerFixture sql, ITestOutputHelper output) : MonthMirrorTestsBase(sql, output)
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData(true)]
    [InlineData(false)] // approved before the row mark was stored: as before
    public async Task Added_row_gets_into_an_approved_month_only_after_it_is_reopened(bool markIsKnown)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await ApproveAsync(s, 11, markIsKnown).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;

        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, "LATE")).ConfigureAwait(true);

        int[] expected = markIsKnown ? [202601, Oct] : [202601, Oct, 202611];
        Assert.Equal(expected, (await LiveRowsAsync(s, "LATE").ConfigureAwait(true)).Select(r => r.Period));

        // Opening the approved month adds nothing either.
        Assert.Equal(!markIsKnown, (await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true)).Contains("LATE"));
        Assert.Equal(expected, (await LiveRowsAsync(s, "LATE").ConfigureAwait(true)).Select(r => r.Period));

        await using (var db = s.Builder.CreateContext())
        {
            await db.ApprovalStates.Where(a => a.DocumentId == s.Doc.DocumentId).ExecuteDeleteAsync().ConfigureAwait(true);
        }

        Assert.Contains("LATE", await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true));
        Assert.Equal([202601, Oct, 202611], (await LiveRowsAsync(s, "LATE").ConfigureAwait(true)).Select(r => r.Period));
    }

    /// <summary>
    /// The user looks at an approved month and adds a row: it would not appear there. Refused, with the month and what to do; the row
    /// is added nowhere. Without a known mark too: an additional empty row changes what was approved.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData(11, true)]
    [InlineData(11, false)]
    [InlineData(1, true)] // the first month of the year, which holds the rows of all months
    public async Task Row_is_not_added_while_an_approved_month_is_shown(int month, bool markIsKnown)
    {
        var shown = 202600 + month;
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await ApproveAsync(s, month, markIsKnown).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;

        var body = await ExpectAsync(app, HttpStatusCode.Forbidden, PostRowAsync(client, s, shown, "HERE")).ConfigureAwait(true);

        Assert.Contains("err.ECR-ACCS-0403.addRowMonthApproved", body, StringComparison.Ordinal);
        Assert.Contains(month == 11 ? "November 2026" : "January 2026", body, StringComparison.Ordinal);
        Assert.Empty(await LiveRowsAsync(s, "HERE").ConfigureAwait(true));

        // The second way the text names.
        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, "HERE")).ConfigureAwait(true);
    }

    /// <summary>
    /// The same with values typed or pasted into the new row (PATCH): refused as a whole, with the month and the rows, and nothing is
    /// written. From a month that is not approved the row goes in, but not into the approved months.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    [InlineData(11, true, "PLAIN")]
    [InlineData(11, false, "PLAIN")]
    [InlineData(11, true, "M11")] // the value of the approved month itself
    [InlineData(1, true, "PLAIN")] // the first month of the year, which holds the rows of all months
    public async Task Row_with_values_is_not_added_while_an_approved_month_is_shown(int month, bool markIsKnown, string column)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await ApproveAsync(s, month, markIsKnown).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;

        var body = await ExpectAsync(
            app, HttpStatusCode.Forbidden, PatchNewRowAsync(client, s, 202600 + month, "HERE", (column, 4m))).ConfigureAwait(true);

        Assert.Contains("err.ECR-ACCS-0403.addRowsMonthApproved", body, StringComparison.Ordinal);
        Assert.Contains(month == 11 ? "November 2026" : "January 2026", body, StringComparison.Ordinal);
        Assert.Contains("HERE", JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
        // With a reason the grid would show its short text instead of this one, without the month and the ways out.
        Assert.False(JsonDocument.Parse(body).RootElement.TryGetProperty("reason", out var reason), reason.ToString());
        Assert.Empty(await LiveRowsAsync(s, "HERE").ConfigureAwait(true));

        await ExpectAsync(app, HttpStatusCode.OK, PatchNewRowAsync(client, s, Oct, "HERE", ("PLAIN", 4m))).ConfigureAwait(true);
        // The first month holds the rows of the year whatever was approved; without a mark nothing in the month counts as later.
        int[] expected = month == 11 && markIsKnown ? [202601, Oct] : [202601, Oct, 202611];
        Assert.Equal(expected, (await LiveRowsAsync(s, "HERE").ConfigureAwait(true)).Select(r => r.Period));
    }

    /// <summary>A new row with values: the approved months and the number of new rows change nothing in the number of commands.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Adding_rows_with_values_takes_the_same_number_of_commands_for_more_approved_months()
    {
        var one = await MeasurePatchAsync([2], "ONE").ConfigureAwait(true);
        var many = await MeasurePatchAsync([2, 3, 4], "ONE", "TWO", "THREE").ConfigureAwait(true);

        output.WriteLine($"1 approved, 1 row = {one.Total}; 3 approved, 3 rows = {many.Total}\n{one.Format()}");
        Assert.True(one.Total == many.Total, $"{one.Total} and {many.Total}\n--- one:\n{one.Format()}\n--- many:\n{many.Format()}");
    }

    private async Task<CommandTallySnapshot> MeasurePatchAsync(int[] approved, params string[] keys)
    {
        int[] months = [1, 2, 3, 4, 10, 11];
        var s = await ArrangeAsync(instanceMonths: months).ConfigureAwait(false);
        foreach (var month in approved)
        {
            await ApproveAsync(s, month, markIsKnown: true).ConfigureAwait(false);
        }

        var (app, client) = await BootAsync(s, flag: true, measured: true, cachesStay: true).ConfigureAwait(false);
        using var _ = app;
        using var __ = client;
        await ExpectAsync(app, HttpStatusCode.OK, PatchNewRowAsync(client, s, Oct, "WARMUP", ("PLAIN", 1m))).ConfigureAwait(false);

        var seen = await MeasureAsync(() => ExpectAsync(app, HttpStatusCode.OK, PatchNewRowsAsync(client, s, Oct, keys, ("PLAIN", 2m))))
            .ConfigureAwait(false);
        foreach (var key in keys)
        {
            Assert.Equal(
                months.Except(approved).Select(m => 202600 + m),
                (await LiveRowsAsync(s, key).ConfigureAwait(false)).Select(r => r.Period));
        }

        return seen;
    }

    /// <summary>The number of commands does not depend on how many months the table was opened in or approved in.</summary>
    /// <remarks>Both documents have an approved month with the table: the answer that names it (F13) takes two commands, for one month as for three.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Adding_a_row_takes_the_same_number_of_commands_for_more_months()
    {
        var few = await MeasureAddingAsync([1, 2, 10], [2]).ConfigureAwait(true);
        var many = await MeasureAddingAsync([1, 2, 3, 4, 5, 6, 10, 11], [2, 3, 4]).ConfigureAwait(true);

        output.WriteLine($"3 months, 1 approved = {few.Total}; 8 months, 3 approved = {many.Total}\n{few.Format()}");
        Assert.True(few.Total == many.Total, $"{few.Total} and {many.Total}\n--- few:\n{few.Format()}\n--- many:\n{many.Format()}");
    }

    /// <summary>
    /// The approved month lacks its late rows at every opening. It must not take locks for them each time: one more command, for one
    /// late row and for many.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "R4-approved-rows")]
    public async Task Opening_an_approved_month_costs_one_more_command_when_rows_were_added_later()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await ApproveAsync(s, 11, markIsKnown: true).ConfigureAwait(true);
        var (app, client) = await BootAsync(s, flag: true, measured: true).ConfigureAwait(true);
        using var _ = app;
        using var __ = client;

        await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true);
        var none = await LeastAsync(_ => KeysOnScreenAsync(client, s, 202611)).ConfigureAwait(true);
        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, "LATE0")).ConfigureAwait(true);
        await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true);
        var one = await LeastAsync(_ => KeysOnScreenAsync(client, s, 202611)).ConfigureAwait(true);
        for (var i = 1; i <= 6; i++)
        {
            await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, $"LATE{i}")).ConfigureAwait(true);
        }

        await KeysOnScreenAsync(client, s, 202611).ConfigureAwait(true);
        var many = await LeastAsync(_ => KeysOnScreenAsync(client, s, 202611)).ConfigureAwait(true);

        output.WriteLine($"no late row = {none.Total}, 1 = {one.Total}, 7 = {many.Total}");
        Assert.True(
            (none.Total + 1, none.Total + 1) == (one.Total, many.Total),
            $"{none.Total}, {one.Total}, {many.Total}\n--- none:\n{none.Format()}\n--- one:\n{one.Format()}");
    }

    private async Task<CommandTallySnapshot> MeasureAddingAsync(int[] months, int[] approved)
    {
        var s = await ArrangeAsync(instanceMonths: months).ConfigureAwait(false);
        foreach (var month in approved)
        {
            await ApproveAsync(s, month, markIsKnown: true).ConfigureAwait(false);
        }

        var (app, client) = await BootAsync(s, flag: true, measured: true).ConfigureAwait(false);
        using var _ = app;
        using var __ = client;
        await ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, "WARMUP")).ConfigureAwait(false);

        var seen = await LeastAsync(i => ExpectAsync(app, HttpStatusCode.Created, PostRowAsync(client, s, Oct, $"COUNTED{i}"))).ConfigureAwait(false);
        Assert.Equal(
            months.Except(approved).Select(m => 202600 + m), (await LiveRowsAsync(s, "COUNTED0").ConfigureAwait(false)).Select(r => r.Period));
        return seen;
    }

    /// <summary>The cheapest of three: on a slow machine what the process keeps for a while is read again in the middle of a measurement.</summary>
    private static async Task<CommandTallySnapshot> LeastAsync(Func<int, Task> action)
    {
        var seen = new List<CommandTallySnapshot>();
        for (var i = 0; i < 3; i++)
        {
            seen.Add(await MeasureAsync(() => action(i)).ConfigureAwait(false));
        }

        return seen.MinBy(t => t.Total)!;
    }
}

public abstract partial class MonthMirrorTestsBase
{
    private protected static async Task<CommandTallySnapshot> MeasureAsync(Func<Task> action)
    {
        // The setting of the server is read again every ten minutes, whatever is measured.
        using var counter = new SqlClientCommandCounter(
            new CommandTally(),
            command => Measuring.Value is { Value: true } && command.CommandText != StaleMapQueryHintInterceptor.ServerDopSql);
        counter.Tally.Reset();
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        return counter.Tally.Snapshot();
    }

    private protected static async Task ApproveAsync(Scenario s, int month, bool markIsKnown)
    {
        await using var db = s.Builder.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, 202600 + month);
        state.Submit(userId: 1, Now);
        state.Approve(1, Now);
        if (markIsKnown)
        {
            var content = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(false);
            state.HoldApprovedContent(content.BindingSetId, content.RowMark);
        }

        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
    }

    private protected static async Task<List<string>> KeysOnScreenAsync(HttpClient client, Scenario s, int period)
    {
        var table = period == s.Doc.PeriodKey.Value ? s.Doc.TableInstanceId : s.Others[period].TableInstanceId;
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/tables/{table}?periodKey={period}", UriKind.Relative)).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}\n{text}");
        return [.. JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("rowKey").GetString()!)];
    }
}
