using System.Net;
using System.Text.Json;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>J09: the month to submit stands on an older version of the template than the month on screen.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>
    /// The project has a new version from December, the page shows December, and the button submits November, which stayed on the old version
    /// with an old number. The page is told of it before the click, from December as from November; the submission is refused.
    /// </summary>
    /// <param name="december">December is on screen; otherwise November.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H01")]
    public async Task An_old_number_of_a_month_of_an_older_version_is_said_before_the_submission(bool december)
    {
        Stand s;
        string calculations;
        using (var before = AppWithoutAutomaticRecalculation())
        {
            (s, _, var u) = await UnseenStandAsync(before, calculate: true).ConfigureAwait(true);
            await PatchCellAsync(before, u.Worker, s, rowIndex: 0, 30m).ConfigureAwait(true);
            await NothingQueuedAsync(before, u, s).ConfigureAwait(true);

            // The formulas of the edit too: a program stopped before they are done stores the month, and the next program calculates all of it.
            await DocumentRecalculationWait.UntilSettledAsync(before, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);
            calculations = await CalculationsAsync(s).ConfigureAwait(true);
        }

        var newer = await AddMonthOfNewVersionAsync(s, s.PeriodKey + 1).ConfigureAwait(true);
        using var app = AppWithoutAutomaticRecalculation();
        using var author = await SignInAsync(app, ["Document.View"], s, GrantLevel.Submit).ConfigureAwait(true);

        // A recalculation that waits is the first reason of a refusal, and only then the old number. F439: a request nobody closed comes back after a
        // minute and calculates the number, and there is no old one to tell about: the count says so.
        await DocumentRecalculationWait.UntilSettledAsync(app, s.Document.DocumentId, s.PeriodKey).ConfigureAwait(true);
        Assert.Equal(calculations, await CalculationsAsync(s).ConfigureAwait(true));

        var (sheet, page) = december ? (newer, s.PeriodKey + 1) : (s.Document.SheetDefId, s.PeriodKey);
        var target = await JsonAsync(
            await author.GetAsync(new Uri(
                $"/api/v1/documents/{s.Document.DocumentId}/submission-target?sheetDefId={sheet}&periodKey={page}", UriKind.Relative)).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);
        var month = target.GetProperty("periods").EnumerateArray().Single(p => p.GetProperty("periodKey").GetInt32() == s.PeriodKey);
        var (status, body) = await SubmitAsync(author, s).ConfigureAwait(true);

        Assert.True(status == HttpStatusCode.UnprocessableEntity, $"{(int)status}: {body}");
        Assert.True(body.Contains(SubmitBlockChecks.StaleMethodologyMessageKey, StringComparison.Ordinal), $"Refused for another reason: {body}");
        Assert.Equal(s.PeriodKey, target.GetProperty("targetPeriodKey").GetInt32());
        Assert.True(
            month.TryGetProperty("outOfDate", out var mark) && mark.ValueKind == JsonValueKind.Object
            && mark.GetProperty("messageKey").GetString() == SubmitBlockChecks.StaleMethodologyMessageKey,
            $"Nothing was said before the submission was refused: {month.GetRawText()}");
    }

    /// <summary>The calculations of the document, as "month x number of runs".</summary>
    private static async Task<string> CalculationsAsync(Stand s)
    {
        await using var db = s.Builder.CreateContext();
        var months = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == s.Document.DocumentId || (r.DocumentId == null && r.ProjectId == s.Document.ProjectId))
            .GroupBy(r => r.PeriodKey)
            .Select(g => new { Month = g.Key, Runs = g.Count() })
            .ToListAsync().ConfigureAwait(false);
        return string.Join(", ", months.OrderBy(m => m.Month).Select(m => $"{m.Month} x {m.Runs}"));
    }

    /// <summary>A new version with the same sheet and table, and an open month of it with the table.</summary>
    /// <returns>The sheet in the new version.</returns>
    private async Task<int> AddMonthOfNewVersionAsync(Stand s, int periodKey)
    {
        var now = DateTime.UtcNow;
        var key = new PeriodKey(periodKey);
        var (year, month) = (periodKey / 100, periodKey % 100);
        await using var db = s.Builder.CreateContext();
        var version = new TemplateVersion(s.Document.TemplateId, $"2.0.0.{periodKey}", 1, now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var sheet = new SheetDef(version.Id, EcrCode.Create(s.Document.SheetCode), Name("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var table = new TableDef(sheet.Id, EcrCode.Create(s.TableCode), Name("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.ColumnDefs.Add(new ColumnDef(table.Id, EcrCode.Create("NOTE"), Name("note"), 1, CellDataType.String));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Published}, PublishedAt = {now}, PublishedByUserId = 1 WHERE Id = {version.Id};").ConfigureAwait(false);

        var id = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var period = new Period(
            s.Document.ProjectId, key, (byte)month, new DateOnly(year, month, 1), new DateOnly(year, month, DateTime.DaysInMonth(year, month)));
        period.AdvanceTo(PeriodState.Open, now);
        db.Periods.Add(period);
        db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(s.Document.ProjectId, s.Document.TemplateId, 200001, s.Document.TemplateVersionId));
        db.ProjectTemplateVersions.Add(new ProjectTemplateVersion(s.Document.ProjectId, s.Document.TemplateId, periodKey, version.Id));
        db.TableInstances.Add(new TableInstance(key, id, s.Document.DocumentId, table.Id, now));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return sheet.Id;
    }
}
