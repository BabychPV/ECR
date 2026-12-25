using System.Globalization;
using System.Text.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>The composition an approved month was calculated with.</summary>
public sealed partial class PendingChangeNumberTests
{
    /// <summary>
    /// The sheet that reads the density itself is approved. The page refuses to change the density an approved month was calculated with: it does
    /// so when a methodology reads it, and a template formula is no different for the person who approved.
    /// </summary>
    [Theory]
    [InlineData(Middle.Methodology)]
    [InlineData(Middle.Formula)]
    public async Task Gas_composition_of_an_approved_month_is_not_changed(Middle kind)
    {
        var (w, change) = await GasWorldAsync(kind);
        await using var db = Context();
        var sheet = w.Read?.SheetDefId ?? w.Doc.SheetDefId;
        var state = new ApprovalState(w.Doc.DocumentId, sheet, PeriodKeyValue);
        state.Submit(1, DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();

        using var app = WorkingHost(w.Kind);
        var refusal = await Record.ExceptionAsync(() => change(app, 0.9m));
        await DispatchAsync(app, db);
        await SettledAsync(db);
        var shown = w.Read is { } read ? await CellAsync(db, read) : await NumberAsync(db, w);
        using var client = await SignInAsync(app, w.UserName);
        await Task.Delay(TimeSpan.FromSeconds(6)); // the answer of the calculation status is kept for a few seconds
        var status = JsonDocument.Parse(await client.GetStringAsync(new Uri(
            $"/api/v1/documents/{w.Doc.DocumentId}/calc-status?periodKey={PeriodKeyValue}", UriKind.Relative))).RootElement;
        var marks = status.GetProperty("staleMonths").GetRawText();

        Assert.True(
            refusal is not null && refusal.Message.Contains("Conflict", StringComparison.Ordinal),
            $"{kind}: the approved January was calculated with the density 0.8 (5 x 0.8 = 4). The page took 0.9 for the same dates "
            + $"({refusal?.Message ?? "200 OK"}). January shows {shown?.ToString("0.###", CultureInfo.InvariantCulture)}, with today's density it "
            + $"would be 4.5. Marked months: {marks}");
    }
}
