// tests/Ecr.Api.Tests/CellSourceBindingsApiTests.ChangedFold.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The fold and the window of a binding decide the number of every open month, not only of the months the next collection reads again:
/// a month outside its interval kept the number of the old setting, and nothing said so.
/// </summary>
public sealed partial class CellSourceBindingsApiTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_changed_fold_or_window_is_worked_out_again_for_its_open_month_and_a_closed_month_stays()
    {
        await using var stand = await ArrangeAsync();
        await OpenMonthsAsync(stand);
        using var app = new EcrApiFactory(sql);
        using var queueing = app.WithWebHostBuilder(b => b.UseSetting("Jobs:Queue:Mode", "Database"));
        using var manager = await SignedInAsync(
            app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage, queueing.CreateClient());

        var created = await manager.PostAsJsonAsync(Bindings, Body(stand, [stand.Months[0], stand.Months[1], stand.Months[2]]));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        var ids = (await JsonAsync(created)).GetProperty("bindings").EnumerateArray().Select(b => b.GetProperty("id").GetInt32()).ToList();
        Assert.Empty(await QueuedMonthsAsync(stand));

        // Only the permission to type over the number: the number itself is the same.
        await ChangeAsync(manager, app, ids[0], "TimeWeightedAvg", CustomWindow, allowManual: false);
        Assert.Empty(await QueuedMonthsAsync(stand));

        // The fold: January, whatever the next collection reads.
        await ChangeAsync(manager, app, ids[0], "Sum", CustomWindow, allowManual: false);
        Assert.Equal([202601], await QueuedMonthsAsync(stand));

        // The window: February too.
        await ChangeAsync(manager, app, ids[1], "TimeWeightedAvg", window: null, allowManual: true);
        Assert.Equal([202601, 202602], await QueuedMonthsAsync(stand));

        // March is closed: nothing can be written there.
        await ChangeAsync(manager, app, ids[2], "Sum", window: null, allowManual: true);
        Assert.Equal([202601, 202602], await QueuedMonthsAsync(stand));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_cell_bound_to_a_field_that_is_collected_already_gets_the_number_of_its_open_month()
    {
        await using var stand = await ArrangeAsync();
        await OpenMonthsAsync(stand);
        await using (var db = NewDb())
        {
            db.EntityFieldMaps.Add(EntityFieldMap.ToColumn(stand.EntityId, stand.Field, stand.Months[0]));
            await db.SaveChangesAsync();
        }

        using var app = new EcrApiFactory(sql);
        using var queueing = app.WithWebHostBuilder(b => b.UseSetting("Jobs:Queue:Mode", "Database"));
        using var manager = await SignedInAsync(
            app, ["Integration.Manage"], stand.ProjectId, GrantLevel.Manage, queueing.CreateClient());

        var created = await manager.PostAsJsonAsync(Bindings, Body(stand, [stand.Months[0]]));
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {app.ErrorsText}");
        Assert.Equal([202601], await QueuedMonthsAsync(stand));
    }

    private static object CustomWindow
        => new { kind = "Custom", startMonthOffset = -1, startDay = 26, startHour = 0, endMonthOffset = 0, endDay = 26, endHour = 0 };

    private static async Task ChangeAsync(
        HttpClient client, EcrApiFactory app, int bindingId, string aggregation, object? window, bool allowManual)
    {
        var response = await client.PutAsJsonAsync(
            new Uri($"/api/v1/cell-bindings/{bindingId}", UriKind.Relative),
            new { aggregation, isStep = false, window, allowManualOverride = allowManual });
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {app.ErrorsText}");
    }

    /// <summary>January and February are open, March is closed; each has its table instance.</summary>
    private async Task OpenMonthsAsync(Stand stand)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await builder.AddPeriodInstanceAsync(stand.Doc, new PeriodKey(202602));
        await builder.AddPeriodInstanceAsync(stand.Doc, new PeriodKey(202603));
        var open = (byte)PeriodState.Open;
        var closed = (byte)PeriodState.Closed;
        await using var db = NewDb();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Period SET State = CASE WHEN PeriodKey = 202603 THEN {closed} ELSE {open} END WHERE ProjectId = {stand.ProjectId}");
    }

    /// <summary>Months for which a fold of the source was put into the queue, whatever became of it since.</summary>
    private async Task<List<int>> QueuedMonthsAsync(Stand stand)
    {
        var start = $"materialize:{stand.EntityId.ToString(CultureInfo.InvariantCulture)}:{stand.ProjectId.ToString(CultureInfo.InvariantCulture)}:";
        var like = $"%{start}%";
        await using var db = NewDb();
        var keys = await db.Database
            .SqlQuery<string>($"SELECT TargetKey AS Value FROM itg.JobProgress WHERE TargetKey LIKE {like}")
            .ToListAsync();

        return [.. keys
            .Select(k => int.Parse(k.Split(start)[1].Split(':')[0], CultureInfo.InvariantCulture))
            .Distinct()
            .Order()];
    }
}
