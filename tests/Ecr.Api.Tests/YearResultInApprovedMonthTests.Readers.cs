using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Who else reads the number an approved month holds after the binding of its column changed: one number everywhere.</summary>
public sealed partial class YearResultInApprovedMonthTests
{
    /// <summary>The totals under the table and the file give the number of the screen, seen from the approved month and from another one.</summary>
    [Theory]
    [InlineData(SharedColumn.BesideMonthColumns)]
    [InlineData(SharedColumn.InYearTable)]
    public async Task The_totals_and_the_file_hold_the_approved_number_when_the_binding_changes(SharedColumn place)
    {
        var w = await ArrangeAsync(place);
        await AllowWriterAsync(w, "Document.Export");
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        if (place == SharedColumn.BesideMonthColumns)
        {
            await ChangeBindingAsync(w, BindingChange.OtherMethodology);
        }
        else
        {
            await SwitchOffAsync(w);
        }

        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);

        foreach (var month in new[] { 3, 5 })
        {
            Assert.Equal(20m, await ShownAsync(writer, w, month));
            Assert.Equal(20m, await TotalAsync(writer, w, month));
            var file = await ExportJsonAsync(app, writer, w, month);
            Assert.True(NumbersIn(file, "ZRES") is [20m], $"month {month}: {file}");
        }
    }

    /// <summary>A methodology that reads the changed column goes on with the approved number, and with the new one after the return.</summary>
    [Fact]
    public async Task Open_months_calculate_with_the_held_number_when_the_binding_changes()
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, withReader: true);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RecalculateAsync(app, writer, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);

        await ChangeBindingAsync(w, BindingChange.OtherMethodology);
        await ReaderFollowsTheNewBindingAsync(w);

        await PatchMayAsync(app, writer, w, 30m);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((20m, 21m, 21m), await WithReadersAsync(writer, w));

        await ReopenMarchAsync(app, approver, w);
        await RecalculateAsync(app, writer, w);
        Assert.Equal((150m, 151m, 151m), await WithReadersAsync(writer, w));
    }

    private static async Task SwitchOffAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        Assert.Equal(1, await db.CalculationBindings
            .Where(b => b.IsActive && db.ColumnDefs.Any(c => c.Id == b.ColumnDefId && c.Code == "ZRES")
                && db.TableInstances.Any(i => i.DocumentId == w.Doc.DocumentId && i.TableDefId == b.TableDefId))
            .ExecuteUpdateAsync(u => u.SetProperty(b => b.IsActive, false)));
    }

    private static async Task AllowWriterAsync(World w, string permission)
    {
        await using var db = w.Builder.CreateContext();
        var roleId = await db.RoleAssignments
            .Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == w.Writer)).Select(a => a.RoleId).SingleAsync();
        db.RolePermissions.Add(new RolePermission(roleId, permission));
        await db.SaveChangesAsync();
    }

    private static async Task<decimal?> TotalAsync(HttpClient client, World w, int month)
    {
        using var response = await client.GetAsync(
            Uri(w, $"tables/{w.Results[month].ToString(CultureInfo.InvariantCulture)}/totals"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("columns").TryGetProperty("ZRES", out var total)
            ? decimal.Parse(total.GetProperty("sum").ToString(), CultureInfo.InvariantCulture)
            : null;
    }

    private static async Task<string> ExportJsonAsync(EcrApiFactory app, HttpClient client, World w, int month)
    {
        using var start = await client.PostAsJsonAsync(
            Uri(w, "export"), new { includeFormulas = false, includeStyles = false, language = "en", periodKey = Period(month), format = "json" });
        Assert.True(start.StatusCode == HttpStatusCode.Accepted, $"export: {start.StatusCode}: {app.ErrorsText}");
        var id = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetString()!;
        JsonElement job = default;
        for (var until = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < until; await Task.Delay(200))
        {
            job = await client.GetFromJsonAsync<JsonElement>(new Uri($"/api/v1/jobs/{System.Uri.EscapeDataString(id)}", UriKind.Relative));
            if (job.GetProperty("state").GetString() is not ("Queued" or "Running"))
            {
                break;
            }
        }

        Assert.True(job.GetProperty("state").GetString() == "Succeeded", $"{job.GetRawText()}\n{app.ErrorsText}");
        using var file = await client.GetAsync(Uri(w, $"export/{job.GetProperty("message").GetString()}"));
        Assert.True(file.StatusCode == HttpStatusCode.OK, $"file: {file.StatusCode}: {app.ErrorsText}");
        return await file.Content.ReadAsStringAsync();
    }

    /// <summary>The numbers that follow the code of a column as a property name.</summary>
    private static List<decimal> NumbersIn(string json, string column)
        => [.. Regex.Matches(json, "\"" + Regex.Escape(column) + "\"\\s*:\\s*[^,}]*?(?<n>-?[0-9]+(\\.[0-9]+)?)", RegexOptions.IgnoreCase)
            .Select(m => decimal.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture))];

    /// <summary>
    /// The return of the last approved month brings what an ordinary calculation of the year brings, without anybody's help, also when the
    /// column is bound to nothing any more: the open months stop reading the number that is gone.
    /// </summary>
    [Theory]
    [InlineData(BindingChange.OtherMethodology)]
    [InlineData(BindingChange.SwitchedOff)]
    [InlineData(BindingChange.Removed)]
    public async Task The_return_of_the_month_needs_no_second_calculation_when_the_binding_changed(BindingChange change)
    {
        var w = await ArrangeAsync(SharedColumn.BesideMonthColumns, withReader: true);
        using var app = Boot();
        using var writer = await SignInAsync(app, w.Writer);
        using var approver = await SignInAsync(app, w.Approver);
        await PatchMayAsync(app, writer, w, 10m);
        await RunYearAsync(app, w);
        await SubmitMarchAsync(app, writer, w);
        await ApproveMarchAsync(app, approver, w);
        await ChangeBindingAsync(w, change);
        if (change == BindingChange.OtherMethodology)
        {
            await ReaderFollowsTheNewBindingAsync(w);
        }

        await RunYearAsync(app, w);
        Assert.Equal((20m, 21m, 21m), await WithReadersAsync(writer, w));

        await ReopenMarchAsync(app, approver, w);
        var byItself = await WithReadersAsync(writer, w);
        var named = (await HeldAsync(writer, w)).Count;
        await RunYearAsync(app, w);

        Assert.Equal((await WithReadersAsync(writer, w), 0), (byItself, named));
        Assert.Equal(change == BindingChange.OtherMethodology ? 50m : (decimal?)null, byItself.Shared);
    }

    /// <summary>The product writes this edge when the binding is saved; the tests write the binding themselves.</summary>
    private static async Task ReaderFollowsTheNewBindingAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var bound = await db.CalculationBindings.Where(b => b.TableDefId == w.Doc.TableDefId && b.IsActive)
            .Join(db.ColumnDefs, b => b.ColumnDefId, c => c.Id, (b, c) => new { c.Code, b.MethodologyId }).ToListAsync();
        db.MethodologyDependencies.Add(new MethodologyDependency(
            bound.First(b => b.Code == "Y_M01").MethodologyId, bound.Single(b => b.Code == "ZRES").MethodologyId));
        await db.SaveChangesAsync();
    }
}
