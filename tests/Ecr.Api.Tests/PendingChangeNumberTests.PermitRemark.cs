using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A limit of a permit that an approved month holds back.</summary>
public sealed partial class PendingChangeNumberTests
{
    /// <summary>
    /// A sheet of the year, February is approved, the permit now gives another limit. The approved month keeps the old one, and the answer of
    /// «Refresh from the permit» says so - on whatever page of the year the person presses the button.
    /// </summary>
    /// <remarks>
    /// The later months are opened while the binding is off, so they get the rows of January and nothing from the permit: with the binding on
    /// they cannot be opened today (<see cref="A_later_month_of_a_year_sheet_with_rows_of_a_permit_opens"/>).
    /// </remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task A_limit_held_back_by_an_approved_month_is_named_after_a_refresh(int month)
    {
        var (doc, h) = await PermitDocumentAsync();
        await using var _ = h;
        await using var db = Context();
        var page = new PeriodKey(202600 + month);
        try
        {
            var userName = await YearOfPermitAsync(doc);
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await OpenAsync(app, January);
            await SwitchBindingAsync(false);
            using (var other = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
            {
                await OpenAsync(other, new PeriodKey(202602));
                await OpenAsync(other, new PeriodKey(202603));
            }

            await SwitchBindingAsync(true);

            await ApprovedMonths.ApproveAsync(sql, doc.DocumentId, doc.SheetDefId, new PeriodKey(202602));
            var limitColumn = await ColumnCodeAsync(db, doc.ColumnDefIds[1]);
            var rowKey = await db.CellValues.AsNoTracking()
                .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.ColumnDefId == doc.ColumnDefIds[1] && c.ValueNumeric == 12.5m)
                .Join(db.TableRows, c => c.TableRowId, r => r.Id, (c, r) => r.RowKeyValue).SingleAsync();
            var permitRow = long.Parse(rowKey[1..], CultureInfo.InvariantCulture);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE dic.RegistryValue SET ValueNumeric = 99 WHERE RegistryEntryId = {permitRow} AND ValueNumeric = 12.5"));

            using var client = await SignInAsync(app, userName);
            var binding = await db.PermitSheetBindings.Where(b => b.SheetTableDefId == doc.TableDefId).Select(b => b.Code).SingleAsync();
            using var response = await client.PostAsync(
                new Uri($"/api/v1/documents/{doc.DocumentId}/permit-bindings/{binding}/refresh?periodKey={page.Value}", UriKind.Relative), content: null);
            var answer = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {answer}\n{app.ErrorsText}");

            var shown = await ShownLimitAsync(client, page, rowKey, limitColumn);
            var february = await ShownLimitAsync(client, new PeriodKey(202602), rowKey, limitColumn);
            var waiting = await db.WaitingCellValues.AsNoTracking().Where(v => v.DocumentId == doc.DocumentId).ToListAsync();
            var line = Assert.Single(waiting);
            Assert.Equal(
                (rowKey, doc.ColumnDefIds[1], Ecr.Domain.Entities.External.WaitingValueOrigin.Permit, "99"),
                (line.RowKey, line.ColumnDefId, line.Origin, line.Value));
            var remarks = JsonDocument.Parse(answer).RootElement.GetProperty("warnings").EnumerateArray().Select(w => w.GetRawText()).ToList();
            Assert.True(
                february == 12.5m && shown == 12.5m && remarks.Exists(r => r.Contains("approvedMonths", StringComparison.Ordinal)
                                                                         && r.Contains("02.2026", StringComparison.Ordinal)),
                $"The permit gives the limit 99 instead of 12.5. After «Refresh from the permit» on the page of {page.Value} that page shows "
                + $"{Shown(shown)} and the approved February shows {Shown(february)}. Expected: 12.5 on both and a remark that February holds the new "
                + $"limit back. Remarks: [{string.Join("; ", remarks)}]. Whole answer: {answer}");
        }
        finally
        {
            await YearLayoutCleanup.ResetAsync(db, [doc.TemplateVersionId]);
        }

        async Task SwitchBindingAsync(bool on)
            => Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.PermitSheetBinding SET IsActive = {on} WHERE SheetTableDefId = {doc.TableDefId}"));

        async Task OpenAsync(EcrApiFactory app, PeriodKey period)
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IRowStore>()
                .EnsureTableInstancesAsync(doc.DocumentId, period, CancellationToken.None);
        }

        async Task<decimal?> ShownLimitAsync(HttpClient client, PeriodKey period, string rowKey, string column)
        {
            var instance = await db.TableInstances.AsNoTracking()
                .Where(i => i.DocumentId == doc.DocumentId && i.TableDefId == doc.TableDefId && i.PeriodKeyValue == period.Value)
                .Select(i => i.Id).SingleAsync();
            var text = await client.GetStringAsync(new Uri($"/api/v1/documents/{doc.DocumentId}/tables/{instance}", UriKind.Relative));
            var row = JsonDocument.Parse(text).RootElement.GetProperty("rows").EnumerateArray()
                .Single(r => r.GetProperty("rowKey").GetString() == rowKey);
            return row.GetProperty("cells").TryGetProperty(column, out var value)
                ? decimal.Parse(value.ToString(), CultureInfo.InvariantCulture)
                : null;
        }

        static string Shown(decimal? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "nothing";
    }

    /// <summary>The template with month routing, published; January to March open; a person who may refresh.</summary>
    private async Task<string> YearOfPermitAsync(TestDocument doc)
    {
        await using var db = Context();
        await db.TableDefs.Where(t => t.Id == doc.TableDefId)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns));
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == doc.TemplateVersionId);
        version.SetLayout(TemplateLayout.YearWithMonthColumns);
        version.Publish(1, Before);
        db.Periods.Add(new Period(doc.ProjectId, new PeriodKey(202602), 2, new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28)));
        db.Periods.Add(new Period(doc.ProjectId, new PeriodKey(202603), 3, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31)));
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        await db.SaveChangesAsync();

        var now = DateTime.UtcNow;
        var project = await db.Projects.Include(p => p.Periods).SingleAsync(p => p.Id == doc.ProjectId);
        project.Activate(Before);
        foreach (var period in project.Periods)
        {
            period.AdvanceTo(PeriodState.Closed, Before);
            period.Reopen(now.AddDays(1), "correction", now);
        }

        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Project SET WindowOffsetDays = {Project.MaxWindowOffsetDays} WHERE Id = {doc.ProjectId}");

        var name = await NewUserAsync(db, doc.ProjectId);
        var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == name)).Select(a => a.RoleId).SingleAsync();
        db.RolePermissions.Add(new RolePermission(role, "Registry.View"));
        await db.SaveChangesAsync();
        return name;
    }
}
