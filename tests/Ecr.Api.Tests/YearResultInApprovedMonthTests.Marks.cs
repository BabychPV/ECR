using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Calculations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>What people see: the held column with its month, the calculation after the reopening, the marks of the changed months.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>The list of issues names the column and the approved month, and only while the number is held.</summary>
    [Fact]
    public async Task A_held_result_is_named_with_its_column_and_the_approved_month()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        Assert.Empty(await HeldAsync(writer, w));

        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        var held = Assert.Single(await HeldAsync(writer, w));
        Assert.Equal(
            ("ZRES", "001000000000", 1),
            (Assert.Single(held.GetProperty("columns").EnumerateArray()).GetProperty("code").GetString(),
             held.GetProperty("errorCode").GetString(), held.GetProperty("affectedCount").GetInt32()));

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);
        Assert.Empty(await HeldAsync(writer, w));
    }

    /// <summary>The reopened month gets the number of today without a press of the button: it is worked out in the first month.</summary>
    [Theory]
    [InlineData(SharedColumn.BesideMonthColumns)]
    [InlineData(SharedColumn.InYearTable)]
    public async Task Reopening_calculates_the_result_of_the_year(SharedColumn place)
    {
        var w = await ArrangeAsync(place);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        await ReopenMarchAsync(app, approver, w);

        Assert.Equal(60m, await ShownAsync(writer, w, 3));
    }

    /// <summary>A submitted month shows another number of the year than the one it was submitted with: its approver is told, once.</summary>
    [Fact]
    public async Task A_submitted_month_is_marked_when_the_result_of_the_year_changes()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal(0, await JournalOfMarchAsync(w, RecalculationSkips.AuditRecalculatedAfterSubmission));

        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        Assert.Equal(60m, await ShownAsync(writer, w, 3));
        Assert.Equal(1, await JournalOfMarchAsync(w, RecalculationSkips.AuditRecalculatedAfterSubmission));
    }

    private static async Task<List<JsonElement>> HeldAsync(HttpClient client, World w)
    {
        var issues = await client.GetFromJsonAsync<JsonElement>(Uri(w, $"calculation-issues?periodKey={Period(5)}&year=true"));
        return [.. issues.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").GetString() == "YearResultHeld")];
    }

    private static async Task<int> JournalOfMarchAsync(World w, string operation)
    {
        var sheetAndMonth = RecalculationSkips.AuditCorrelation(w.Doc.DocumentId, w.Doc.SheetDefId, Period(3));
        await using var db = w.Builder.CreateContext();
        return await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM aud.StructureChange WHERE CorrelationId = {sheetAndMonth} AND Operation = {operation}")
            .SingleAsync();
    }
}
